using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using GhostQuillDM.Accounts;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Llm;

/// <summary>
/// One event of the test stream sent to the browser over SSE (ADR-0008). A <c>model</c> event names the model that answered
/// (<see cref="Model"/>) when it is not the one requested (<see cref="RequestedModel"/>): the server substituted it.
/// </summary>
public sealed record StreamEvent(string? Text = null, TokenUsage? Usage = null, string? Error = null, string? Message = null,
    string? Model = null, string? RequestedModel = null);

/// <summary>What the structured-output test asks the utility model for.</summary>
public sealed record JsonTestReply(string Greeting, string Mood, int Roll);

/// <summary>
/// The result of the structured-output test: the JSON mode that worked (<see cref="JsonModes"/>), whether it took the retry, the model that
/// answered and the reply; or the error code and the provider's message.
/// </summary>
public sealed record JsonTestResponse(string RequestedModel, string? Mode = null, bool Retried = false, string? AnsweringModel = null,
    bool ModelSubstituted = false, JsonTestReply? Reply = null, string? Error = null, string? Message = null);

/// <summary>
/// A provider as the admin's providers page shows it (#19): its settings, the smallest context size that leaves a usable DM prompt with
/// <c>GhostQuill:DmMaxTokens</c> for its narration model (<see cref="DmContextMinimum"/>, by its calibration, the worse of the two adventure
/// languages), so the page warns before an adventure fails with <c>context_too_small</c>, and its models' calibrations (ADR-0025); and its optional
/// embeddings endpoint (#24, ADR-0029) with the newest failure of its background embedding since its last success or save
/// (<see cref="EmbeddingError"/>, <see cref="EmbeddingErrorAt"/>), kept while the server runs; in a save's answer, whether the save forgot the
/// provider's key (<see cref="ApiKeyForgotten"/>, #90) or the endpoint's (<see cref="EmbeddingKeyForgotten"/>) because its server changed.
/// </summary>
public sealed record ProviderView(long Id, string Name, string BaseUrl, bool HasApiKey, string NarrationModel, string? UtilityModel, int ContextSize,
    int MaxParallel, int? UtilityContextSize, int DmContextMinimum, int DmMaxTokens, List<CalibrationView> Calibrations, string? EmbeddingBaseUrl = null,
    bool HasEmbeddingApiKey = false, string? EmbeddingModel = null, int? EmbeddingDimension = null, string EmbeddingPrefix = EmbeddingPrefixes.None,
    string? EmbeddingError = null, DateTimeOffset? EmbeddingErrorAt = null, bool EmbeddingKeyForgotten = false,
    bool ApiKeyForgotten = false);

/// <summary>
/// The result of the embeddings test (#24): the model asked for and the dimension configured; the dimension of the vector that came back, the model
/// that answered (and whether it is another one), how long the call took from the request (milliseconds, the queue included); or the error code
/// (<c>embeddings_not_configured</c>, <c>embedding_dimension_mismatch</c>, <c>embedding_model_substituted</c>, or the call's) and its message.
/// </summary>
public sealed record EmbeddingTestResponse(string? RequestedModel, int? ConfiguredDimension, int? Dimension = null, string? AnsweringModel = null,
    bool ModelSubstituted = false, long? LatencyMs = null, string? Error = null, string? Message = null);

/// <summary>The smallest usable context for a provider without calibration (the seeds), for the form of a new provider.</summary>
public sealed record DmContextInfo(int DmContextMinimum, int DmMaxTokens);

public static class ProviderEndpoints
{
    private const string DefaultTestPrompt = "Introduce yourself as a Dungeon Master in two sentences.";

    /// <summary>The test prompt travels in the query string (EventSource can only GET), so keep it short.</summary>
    internal const int MaxTestPromptChars = 2000;

    public static void MapProviderEndpoints(this IEndpointRouteBuilder app)
    {
        var providers = app.MapGroup("/api/admin/providers").RequireAuthorization(Policies.Admin);
        providers.MapGet("/", List);
        providers.MapGet("/dm-context", DmContext);
        providers.MapPost("/", Create);
        providers.MapPut("/{id:long}", Update);
        providers.MapDelete("/{id:long}", Delete);
        providers.MapGet("/{id:long}/test-stream", TestStream);
        providers.MapPost("/{id:long}/test-json", TestJson);
        providers.MapPost("/{id:long}/test-embeddings", TestEmbeddings);
    }

    /// <summary>The schema of the structured-output test: a string, an enum and a bounded integer, all enforced by grammar where supported (Anthropic refuses the bounds, #86).</summary>
    internal static readonly JsonSchema JsonTestSchema = JsonSchema.Object(
        ("greeting", JsonSchema.String("One short sentence greeting the adventurers.")),
        ("mood", JsonSchema.Enum("The mood of the greeting.", "calm", "eager", "grim")),
        ("roll", JsonSchema.Integer("A roll of a twenty-sided die.", 1, 20)));

    /// <summary>The structured-output test's prompt in <paramref name="language"/>.</summary>
    private static ChatMessage[] JsonTestMessages(string language) =>
    [
        new("system", PromptTemplates.Text(language, "json-test-system")),
        new("user", PromptTemplates.Text(language, "json-test-user")),
    ];

    private static async Task<Ok<List<ProviderView>>> List(ProviderStore store, TokenCalibrationStore calibration, MemoryEmbedder embedder,
        IOptions<GhostQuillOptions> options, CancellationToken ct)
    {
        var views = new List<ProviderView>();
        foreach (var provider in await store.ListAsync(ct))
        {
            views.Add(await ViewAsync(provider, calibration, embedder, options.Value.DmMaxTokens, ct));
        }
        return TypedResults.Ok(views);
    }

    /// <summary>
    /// The smallest usable context for <paramref name="model"/> as the narration model of provider <paramref name="providerId"/>, by that model's
    /// calibration there; by the seeds for a new provider or a model never measured (the form asks again as the admin types another model).
    /// </summary>
    private static async Task<Ok<DmContextInfo>> DmContext(long? providerId, string? model, TokenCalibrationStore calibration,
        IOptions<GhostQuillOptions> options, CancellationToken ct)
    {
        var calibrations = providerId is { } id && !string.IsNullOrWhiteSpace(model) ? await calibration.ListAsync(id, ct) : [];
        return TypedResults.Ok(new DmContextInfo(Minimum(options.Value.DmMaxTokens, calibrations, model?.Trim() ?? ""), options.Value.DmMaxTokens));
    }

    /// <summary>The provider with its usable minimum context and its calibrations.</summary>
    private static async Task<ProviderView> ViewAsync(Provider p, TokenCalibrationStore calibration, MemoryEmbedder embedder, int dmMaxTokens,
        CancellationToken ct)
    {
        var calibrations = await calibration.ListAsync(p.Id, ct);
        // A failure of the provider's settings before its last save is no longer its own.
        var failure = p.EmbeddingModel is not null && embedder.FailureOf(p.Id) is { } newest && newest.Version == p.EmbeddingVersion ? newest : null;
        return new ProviderView(p.Id, p.Name, p.BaseUrl, p.HasApiKey, p.NarrationModel, p.UtilityModel, p.ContextSize, p.MaxParallel, p.UtilityContextSize,
            Minimum(dmMaxTokens, calibrations, p.NarrationModel), dmMaxTokens, calibrations, p.EmbeddingBaseUrl, p.HasEmbeddingApiKey, p.EmbeddingModel,
            p.EmbeddingDimension, p.EmbeddingPrefix, failure?.Code, failure?.At);
    }

    /// <summary>
    /// The smallest context with a usable DM prompt in both adventure languages (<see cref="DmPrompts.MinimumContext"/>), by <paramref name="model"/>'s
    /// calibration among <paramref name="calibrations"/> (as <see cref="TokenCalibrationStore.CharsPerTokenAsync"/> uses it), or the seeds.
    /// </summary>
    private static int Minimum(int dmMaxTokens, List<CalibrationView> calibrations, string model) =>
        Languages.Supported.Max(language => DmPrompts.MinimumContext(language, dmMaxTokens,
            calibrations.Find(c => c.Model == model && c.Language == language) is { } found
                ? TokenEstimates.Effective(language, found.PromptCharsPerToken, found.Overflows)
                : null));



    private static async Task<Results<Created<ProviderView>, BadRequest<ApiError>>> Create(
        ProviderInput input, ProviderStore store, LlmJobQueue queue, TokenCalibrationStore calibration, IOptions<GhostQuillOptions> options,
        MemoryEmbedder embedder, CancellationToken ct)
    {
        if (Invalid(input) is { } invalid)
        {
            return TypedResults.BadRequest(invalid);
        }
        var provider = await store.CreateAsync(input, ct);
        queue.SetMaxParallel(provider.Id, provider.MaxParallel);
        embedder.Kick(provider.Id);
        return TypedResults.Created($"/api/admin/providers/{provider.Id}", await ViewAsync(provider, calibration, embedder, options.Value.DmMaxTokens, ct));
    }

    private static async Task<Results<Ok<ProviderView>, BadRequest<ApiError>, NotFound<ApiError>>> Update(
        long id, ProviderInput input, ProviderStore store, LlmJobQueue queue, TokenCalibrationStore calibration, IOptions<GhostQuillOptions> options,
        MemoryEmbedder embedder, CancellationToken ct)
    {
        if (Invalid(input) is { } invalid)
        {
            return TypedResults.BadRequest(invalid);
        }
        if (await store.UpdateAsync(id, input, ct) is not ({ } provider, var keyForgotten, var embeddingKeyForgotten))
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        queue.SetMaxParallel(provider.Id, provider.MaxParallel);
        // Its memories may now be embedded (an endpoint added or fixed, a model or scheme changed): at once, without waiting out a back-off.
        embedder.Kick(provider.Id);
        return TypedResults.Ok(await ViewAsync(provider, calibration, embedder, options.Value.DmMaxTokens, ct) with
        {
            ApiKeyForgotten = keyForgotten,
            EmbeddingKeyForgotten = embeddingKeyForgotten,
        });
    }

    /// <summary>Why a provider cannot be saved: <c>invalid_provider</c>, or <c>invalid_embeddings</c> for its embeddings endpoint (#24); null if it can.</summary>
    private static ApiError? Invalid(ProviderInput input) =>
        !ProviderStore.IsValid(input) ? new ApiError(ErrorCodes.InvalidProvider)
        : !ProviderStore.IsValidEmbeddings(input) ? new ApiError(ErrorCodes.InvalidEmbeddings)
        : null;

    /// <summary>Deletes a provider and ends the calls still waiting for it (#90); a running one finishes.</summary>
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
        long id, string? prompt, ProviderStore store, LlmGateway llm, IOptions<GhostQuillOptions> options, CancellationToken ct)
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
        if (target is null || await store.GetAsync(id, ct) is not { } provider)
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        // The cap of a DM call, no more: a model that refuses it, or thinks past it, fails here rather than when an adventure starts (#82).
        var cap = DmPrompts.ReplyReserve(provider.ContextSize, options.Value.DmMaxTokens);
        ChatMessage[] messages = [new("user", string.IsNullOrWhiteSpace(prompt) ? DefaultTestPrompt : prompt)];
        // An admin is waiting for the answer, so the test runs with the priority of a DM turn.
        return TypedResults.ServerSentEvents(Relay(
            llm.StreamChatAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.ProviderTest), messages, cap),
            target.Endpoint.Model, ct));
    }

    /// <summary>
    /// Asks the provider's utility model for a small JSON object through the JSON chat's fallback chain (spec §7: the utility model must
    /// answer in JSON), with the Archivist's token cap, and says which mode worked. Errors come back as codes in the body, like the stream test's. The prompt is in the
    /// admin's UI language, as there is no adventure.
    /// </summary>
    private static async Task<Results<Ok<JsonTestResponse>, NotFound<ApiError>>> TestJson(long id, HttpContext http, ProviderStore store,
        UserStore users, LlmGateway llm, CancellationToken ct)
    {
        var admin = AccountService.UserId(http.User) is { } userId ? await users.FindByIdAsync(userId, ct) : null;
        var language = Languages.IsSupported(admin?.UiLanguage) ? admin!.UiLanguage : "en";
        LlmTarget? target;
        try
        {
            target = await store.GetUtilityTargetAsync(id, ct);
        }
        catch (CryptographicException)
        {
            return TypedResults.Ok(new JsonTestResponse(string.Empty, Error: "api_key_unreadable"));
        }
        if (target is null || await store.GetAsync(id, ct) is not { } provider)
        {
            return TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
        }
        var requested = target.Endpoint.Model;
        try
        {
            var result = await llm.ChatJsonAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.ProviderTest), language,
                JsonTestMessages(language), JsonTestSchema, AppJsonContext.Default.JsonTestReply,
                ArchivistPrompts.MaxTokens(provider.UtilityContext), ct: ct);
            return TypedResults.Ok(new JsonTestResponse(requested, result.Mode, result.Retried, result.Model,
                result.Model is { } answered && !LlmModels.Same(requested, answered), result.Value));
        }
        catch (LlmException ex)
        {
            return TypedResults.Ok(new JsonTestResponse(requested, Error: ex.Code, Message: ex.Message));
        }
        catch (HttpRequestException ex)
        {
            return TypedResults.Ok(new JsonTestResponse(requested, Error: LlmErrors.ConnectionFailed, Message: ex.Message));
        }
    }

    /// <summary>What the embeddings test embeds, as a memory is embedded (with the scheme's document prefix).</summary>
    internal const string EmbeddingTestText = "The lighthouse keeper hid the silver key under the third step.";

    /// <summary>
    /// Embeds a short text on the provider's embeddings endpoint (#24), as an interactive LLM job of purpose <c>embedding</c> (an admin is waiting),
    /// and reports the dimension, the answering model and the latency; a wrong dimension or another model is reported as its error code, as
    /// memories would never be embedded so. Errors come back as codes in the body, like the other tests'.
    /// </summary>
    private static async Task<Results<Ok<EmbeddingTestResponse>, NotFound<ApiError>>> TestEmbeddings(long id, ProviderStore store, LlmGateway llm,
        TimeProvider clock, IOptions<GhostQuillOptions> options, CancellationToken ct)
    {
        EmbeddingTarget? target;
        try
        {
            target = await store.GetEmbeddingTargetAsync(id, ct);
        }
        catch (CryptographicException)
        {
            return TypedResults.Ok(new EmbeddingTestResponse(null, null, Error: EmbeddingErrors.ApiKeyUnreadable));
        }
        if (target is null)
        {
            return await store.GetAsync(id, ct) is null
                ? TypedResults.NotFound(new ApiError(ErrorCodes.NotFound))
                : TypedResults.Ok(new EmbeddingTestResponse(null, null, Error: EmbeddingErrors.NotConfigured));
        }
        var (requested, configured) = (target.Endpoint.Model, target.Dimension);
        var started = clock.GetTimestamp();
        var outcome = await llm.TryEmbedAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.Embedding),
            [EmbeddingPrefixes.Document(target.Prefix) + EmbeddingTestText], options.Value.EmbeddingCallTimeout, ct);
        if (outcome.Result is not { } result)
        {
            return TypedResults.Ok(new EmbeddingTestResponse(requested, configured, Error: outcome.Code, Message: outcome.Message));
        }
        var latency = (long)clock.GetElapsedTime(started).TotalMilliseconds;
        return TypedResults.Ok(new EmbeddingTestResponse(requested, configured, result.Dimension, result.Model,
            result.Problem == EmbeddingErrors.ModelSubstituted, latency, result.Problem));
    }

    private static async IAsyncEnumerable<SseItem<StreamEvent>> Single(StreamEvent error)
    {
        await Task.CompletedTask;
        yield return new SseItem<StreamEvent>(error, "error");
    }

    /// <summary>
    /// Relays a streamed completion to the browser: its text, its usage, and a warning event when the model that answered is not
    /// <paramref name="requestedModel"/>. A reasoning model's thinking is not relayed; one that spent the whole cap on it, so no text came, ends as
    /// <c>empty_reply_cut_off</c>, as a DM turn would.
    /// </summary>
    internal static async IAsyncEnumerable<SseItem<StreamEvent>> Relay(
        IAsyncEnumerable<LlmStreamEvent> stream, string requestedModel, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var events = stream.GetAsyncEnumerator(ct);
        var (text, cutOff) = (false, false);
        while (true)
        {
            SseItem<StreamEvent> next;
            try
            {
                if (!await events.MoveNextAsync())
                {
                    break;
                }
                text |= events.Current is LlmTextDelta { Text: var piece } && !string.IsNullOrWhiteSpace(piece);
                cutOff |= events.Current is LlmFinish { Reason: "length" };
                if (events.Current is LlmFinish or LlmReasoningDelta
                    || (events.Current is LlmModel same && LlmModels.Same(requestedModel, same.Model)))
                {
                    continue;
                }
                next = events.Current switch
                {
                    LlmTextDelta d => new SseItem<StreamEvent>(new StreamEvent(Text: d.Text), "delta"),
                    LlmUsage u => new SseItem<StreamEvent>(new StreamEvent(Usage: u.Usage), "usage"),
                    LlmModel m => new SseItem<StreamEvent>(new StreamEvent(Model: m.Model, RequestedModel: requestedModel), "model"),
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
        yield return cutOff && !text
            ? new SseItem<StreamEvent>(new StreamEvent(Error: LlmErrors.EmptyReplyCutOff), "error")
            : new SseItem<StreamEvent>(new StreamEvent(), "done");
    }
}
