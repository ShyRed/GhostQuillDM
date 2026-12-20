using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using GhostQuillDM.Accounts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Llm;

/// <summary>One event of the test stream sent to the browser over SSE (ADR-0008).</summary>
public sealed record StreamEvent(string? Text = null, TokenUsage? Usage = null, string? Error = null, string? Message = null);

public static class ProviderEndpoints
{
    private const string DefaultTestPrompt = "Introduce yourself as a Dungeon Master in two sentences.";

    /// <summary>The test prompt travels in the query string (EventSource can only GET), so keep it short.</summary>
    internal const int MaxTestPromptChars = 2000;

    public static void MapProviderEndpoints(this IEndpointRouteBuilder app)
    {
        var providers = app.MapGroup("/api/admin/providers").RequireAuthorization(Policies.Admin);
        providers.MapGet("/", List);
        providers.MapPost("/", Create);
        providers.MapPut("/{id:long}", Update);
        providers.MapDelete("/{id:long}", Delete);
        providers.MapGet("/{id:long}/test-stream", TestStream);
    }

    private static async Task<Ok<List<Provider>>> List(ProviderStore store, CancellationToken ct) =>
        TypedResults.Ok(await store.ListAsync(ct));

    private static async Task<Results<Created<Provider>, BadRequest<ApiError>>> Create(
        ProviderInput input, ProviderStore store, LlmJobQueue queue, CancellationToken ct)
    {
        if (!ProviderStore.IsValid(input))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.InvalidProvider));
        }
        var provider = await store.CreateAsync(input, ct);
        // The queue may already have met this id (SQLite reuses the ids of deleted rows), so tell it the limit now.
        queue.SetMaxParallel(provider.Id, provider.MaxParallel);
        return TypedResults.Created($"/api/admin/providers/{provider.Id}", provider);
    }

    private static async Task<Results<Ok<Provider>, BadRequest<ApiError>, NotFound<ApiError>>> Update(
        long id, ProviderInput input, ProviderStore store, LlmJobQueue queue, CancellationToken ct)
    {
        if (!ProviderStore.IsValid(input))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.InvalidProvider));
        }
        if (await store.UpdateAsync(id, input, ct) is not { } provider)
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        queue.SetMaxParallel(provider.Id, provider.MaxParallel);
        return TypedResults.Ok(provider);
    }

    private static async Task<Results<NoContent, NotFound<ApiError>>> Delete(long id, ProviderStore store, LlmJobQueue queue, CancellationToken ct)
    {
        if (!await store.DeleteAsync(id, ct))
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        queue.RemoveProvider(id);
        return TypedResults.NoContent();
    }

    /// <summary>Streams a completion from the provider's narration model to the browser, token by token.</summary>
    private static async Task<Results<ServerSentEventsResult<StreamEvent>, NotFound<ApiError>>> TestStream(
        long id, string? prompt, ProviderStore store, LlmGateway llm, CancellationToken ct)
    {
        if (prompt?.Length > MaxTestPromptChars)
        {
            return TypedResults.ServerSentEvents(Single(new StreamEvent(Error: "prompt_too_long")));
        }

        LlmTarget? target;
        try
        {
            target = await store.GetNarrationTargetAsync(id, ct);
        }
        catch (CryptographicException)
        {
            // The Data Protection keys that encrypted the API key are gone (e.g. the keys folder was not restored).
            return TypedResults.ServerSentEvents(Single(new StreamEvent(Error: "api_key_unreadable")));
        }
        if (target is null)
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        ChatMessage[] messages = [new("user", string.IsNullOrWhiteSpace(prompt) ? DefaultTestPrompt : prompt)];
        // An admin is waiting for the answer, so the test runs with the priority of a DM turn.
        return TypedResults.ServerSentEvents(Relay(llm.StreamChatAsync(target, LlmJobPriority.Interactive, adventureId: null, messages), ct));
    }

    private static async IAsyncEnumerable<SseItem<StreamEvent>> Single(StreamEvent error)
    {
        await Task.CompletedTask;
        yield return new SseItem<StreamEvent>(error, "error");
    }

    internal static async IAsyncEnumerable<SseItem<StreamEvent>> Relay(
        IAsyncEnumerable<LlmStreamEvent> stream, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var events = stream.GetAsyncEnumerator(ct);
        while (true)
        {
            SseItem<StreamEvent> next;
            try
            {
                if (!await events.MoveNextAsync())
                {
                    break;
                }
                if (events.Current is LlmFinish)
                {
                    continue;
                }
                next = events.Current switch
                {
                    LlmTextDelta d => new SseItem<StreamEvent>(new StreamEvent(Text: d.Text), "delta"),
                    LlmUsage u => new SseItem<StreamEvent>(new StreamEvent(Usage: u.Usage), "usage"),
                    _ => throw new InvalidOperationException("Unknown stream event."),
                };
            }
            catch (LlmException ex)
            {
                next = new SseItem<StreamEvent>(new StreamEvent(Error: ex.Code, Message: ex.Message), "error");
            }
            catch (HttpRequestException ex)
            {
                next = new SseItem<StreamEvent>(new StreamEvent(Error: "connection_failed", Message: ex.Message), "error");
            }

            yield return next;
            if (next.EventType == "error")
            {
                yield break;
            }
        }
        yield return new SseItem<StreamEvent>(new StreamEvent(), "done");
    }
}
