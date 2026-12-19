using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using GhostQuillDM.Accounts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Llm;

/// <summary>One event of the test stream sent to the browser over SSE (ADR-0008).</summary>
public sealed record StreamEvent(string? Text = null, TokenUsage? Usage = null, string? Error = null, string? Message = null);

public static class ProviderEndpoints
{
    private const string DefaultTestPrompt = "Introduce yourself as a Dungeon Master in two sentences.";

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

    private static async Task<Results<Created<Provider>, BadRequest<ApiError>>> Create(ProviderInput input, ProviderStore store, CancellationToken ct)
    {
        if (!ProviderStore.IsValid(input))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.InvalidProvider));
        }
        var provider = await store.CreateAsync(input, ct);
        return TypedResults.Created($"/api/admin/providers/{provider.Id}", provider);
    }

    private static async Task<Results<Ok<Provider>, BadRequest<ApiError>, NotFound<ApiError>>> Update(
        long id, ProviderInput input, ProviderStore store, CancellationToken ct)
    {
        if (!ProviderStore.IsValid(input))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.InvalidProvider));
        }
        return await store.UpdateAsync(id, input, ct) is { } provider
            ? TypedResults.Ok(provider)
            : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
    }

    private static async Task<Results<NoContent, NotFound<ApiError>>> Delete(long id, ProviderStore store, CancellationToken ct) =>
        await store.DeleteAsync(id, ct) ? TypedResults.NoContent() : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    /// <summary>Streams a completion from the provider's narration model to the browser, token by token.</summary>
    private static async Task<Results<ServerSentEventsResult<StreamEvent>, NotFound<ApiError>>> TestStream(
        long id, string? prompt, ProviderStore store, LlmClient llm, CancellationToken ct)
    {
        var endpoint = await store.GetNarrationEndpointAsync(id, ct);
        if (endpoint is null)
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        ChatMessage[] messages = [new("user", string.IsNullOrWhiteSpace(prompt) ? DefaultTestPrompt : prompt)];
        return TypedResults.ServerSentEvents(Relay(llm, endpoint, messages, ct));
    }

    internal static async IAsyncEnumerable<SseItem<StreamEvent>> Relay(
        LlmClient llm, LlmEndpoint endpoint, IReadOnlyList<ChatMessage> messages, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var events = llm.StreamChatAsync(endpoint, messages, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            SseItem<StreamEvent> next;
            try
            {
                if (!await events.MoveNextAsync())
                {
                    break;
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
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                next = new SseItem<StreamEvent>(new StreamEvent(Error: "timeout", Message: "The provider did not answer in time."), "error");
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
