using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using GhostQuillDM.Turns;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Llm;

/// <summary>The value of a JSON chat, the mode it was read in (<see cref="JsonModes"/>), whether it took the retry, and the model that answered.</summary>
public sealed record JsonChatResult<T>(T Value, string Mode, bool Retried, string? Model);

/// <summary>The modes of the JSON chat's fallback chain (ADR-0002, ADR-0020), strongest first, as the call log names them.</summary>
public static class JsonModes
{
    /// <summary><c>response_format: json_schema</c> (strict): the server enforces the schema by grammar.</summary>
    public const string JsonSchema = "json_schema";

    /// <summary><c>response_format: json_object</c>: the server makes the reply JSON; the schema is only in the prompt.</summary>
    public const string JsonObject = "json_object";

    /// <summary>No <c>response_format</c>: the schema is only in the prompt, and the reply is read tolerantly (fences, outermost <c>{…}</c>).</summary>
    public const string Prompt = "prompt";

    /// <summary>The mode to step down to when the server rejects <paramref name="mode"/> (never asked of the last, which sends no format).</summary>
    internal static string Next(string mode) => mode == JsonSchema ? JsonObject : Prompt;
}

/// <summary>
/// How the rest of the app calls a model: every call waits its turn in the provider's job queue, runs through the client, and leaves an
/// entry in the call log (<see cref="CallLog"/>, written in the background). Why a call could not connect, lost its connection or timed out goes
/// to the server log here too (<see cref="Record"/>), once for every path; callers log the other failures, and what follows from any of them
/// (<see cref="LlmFailures.LoggedByGateway"/>).
/// </summary>
public sealed partial class LlmGateway(LlmClient client, LlmJobQueue queue, CallLog log, TimeProvider clock, IOptions<GhostQuillOptions> options,
    ILogger<LlmGateway> logger)
{
    /// <summary>
    /// The JSON mode that works per provider, base URL and model, once a server rejected a stronger one; kept in memory only, so after a
    /// restart the first JSON chat finds it again (the rejection is an HTTP 400 before any work, so it costs no tokens).
    /// </summary>
    private readonly ConcurrentDictionary<(long ProviderId, string BaseUrl, string Model), string> _jsonModes = new();

    /// <summary>
    /// The parameter that caps a reply per provider, base URL and model, once a server refused the other one and took this (#82); kept in memory
    /// only, like <see cref="_jsonModes"/>. Streamed calls and JSON chats share it.
    /// </summary>
    private readonly ConcurrentDictionary<(long ProviderId, string BaseUrl, string Model), TokenCapParameter> _capParameters = new();

    /// <summary>
    /// The providers, base URLs and models whose server refused a schema with number bounds and answered the same call without them (#86): later
    /// <c>json_schema</c> calls go without at once. Kept in memory only, like <see cref="_jsonModes"/>, and never taken back during a run: a server that
    /// refuses a schema without bounds would refuse it with them too.
    /// </summary>
    private readonly ConcurrentDictionary<(long ProviderId, string BaseUrl, string Model), bool> _withoutNumberBounds = new();

    private static (long ProviderId, string BaseUrl, string Model) KeyOf(LlmTarget target) =>
        (target.ProviderId, target.Endpoint.BaseUrl, target.Endpoint.Model);

    /// <summary>The cap in the parameter known to work for the target, <c>max_tokens</c> until one is refused.</summary>
    private TokenCap CapFor(LlmTarget target, int? maxTokens) =>
        new(maxTokens, _capParameters.GetValueOrDefault(KeyOf(target), TokenCapParameter.MaxTokens));

    /// <summary>After a call the server answered: if it had been refused the other parameter first, this one is the one to start with from now on.</summary>
    private void RememberCap(LlmTarget target, TokenCap cap)
    {
        if (cap.Repeated)
        {
            _capParameters[KeyOf(target)] = cap.Parameter;
        }
    }

    /// <summary>After a JSON chat's call the server answered: if its schema went without the bounds it has, later ones do from the start.</summary>
    private void RememberBounds(LlmTarget target, string mode, JsonSchemas schema)
    {
        if (mode == JsonModes.JsonSchema && schema.BoundsDropped)
        {
            _withoutNumberBounds[KeyOf(target)] = true;
        }
    }

    /// <summary>
    /// Queues a chat completion as an LLM job and streams the reply once it runs. The job holds its provider slot until the
    /// stream ends or is disposed, so consume it with <c>await foreach</c>.
    /// <list type="bullet">
    /// <item><paramref name="call"/> says what the call is for and which adventure it belongs to; the call log records it.</item>
    /// <item><paramref name="maxTokens"/>, if given, caps the reply's length, reasoning included. A server that refuses the parameter it is sent
    /// in gets the call once more with the other one (<see cref="TokenCap"/>, ADR-0020), as a call log entry of its own; the one that works is
    /// remembered per provider and model.</item>
    /// <item><paramref name="callTimeout"/>, if given, caps how long the call may run once it has left the queue, such a repeat included; past it, the call
    /// fails with the code <c>timeout</c>. The wait in the queue does not count: it depends on other callers, and only cancelling
    /// <paramref name="ct"/> ends it.</item>
    /// </list>
    /// Besides text, usage and the finish reason, the stream carries the model that answered (<see cref="LlmModel"/>) and a reasoning
    /// model's thinking (<see cref="LlmReasoningDelta"/>); callers ignore what they do not need.
    /// </summary>
    public async IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(LlmTarget target, LlmJobPriority priority, LlmCallInfo call,
        IReadOnlyList<ChatMessage> messages, int? maxTokens = null, TimeSpan? callTimeout = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var enqueued = clock.GetTimestamp();
        await foreach (var item in queue.StreamAsync(new LlmJob(target.ProviderId, priority, call.AdventureId),
            token => RecordedAsync(target, call, messages, maxTokens, callTimeout, clock.GetElapsedTime(enqueued), token), ct))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Streams the call and records it in the call log when it ends, however it ends; a call whose cap's parameter is refused is recorded as such and
    /// repeated once with the other one, in the same job. The refusal is an HTTP error, so nothing of the first try has been passed on.
    /// </summary>
    private async IAsyncEnumerable<LlmStreamEvent> RecordedAsync(LlmTarget target, LlmCallInfo call, IReadOnlyList<ChatMessage> messages,
        int? maxTokens, TimeSpan? callTimeout, TimeSpan queued, [EnumeratorCancellation] CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        var cap = CapFor(target, maxTokens);
        while (true)
        {
            var refused = false;
            var record = new CallRecorder(clock, target, call, messages, maxTokens, jsonMode: null, queued);
            try
            {
                var stream = callTimeout is { } limit
                    ? TimedAsync(target.Endpoint, messages, cap, limit, limit - clock.GetElapsedTime(started), ct)
                    : client.StreamChatAsync(target.Endpoint, messages, cap, ct);
                await using var events = stream.GetAsyncEnumerator(ct);
                while (true)
                {
                    try
                    {
                        if (!await events.MoveNextAsync())
                        {
                            break;
                        }
                    }
                    catch (LlmException ex) when (cap.IsRefusedBy(ex))
                    {
                        record.Fail(ex, CallOutcomes.TokenCapUnsupported);
                        refused = true;
                        break;
                    }
                    catch (LlmException ex)
                    {
                        record.Fail(ex);
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        record.Fail(ex);
                        throw;
                    }
                    record.Observe(events.Current);
                    yield return events.Current;
                }
                if (!refused)
                {
                    record.End(CallOutcomes.Ok);
                    RememberCap(target, cap);
                }
            }
            finally
            {
                // A caller that stopped listening, or a cancellation, leaves the outcome "cancelled".
                Record(record, call, target.ProviderId);
            }
            if (!refused)
            {
                yield break;
            }
            cap = cap.InOtherParameter();
            queued = TimeSpan.Zero;
        }
    }

    /// <summary>
    /// Adds the ended call to the call log and, if its connection failed or a wait ran out, says why in the server log: names of enums only, as the
    /// exception's message and the provider's text may hold remote or story text (#65). A call the app gave up ends as a cancellation, never as a
    /// failure, so it is not logged.
    /// </summary>
    private void Record(CallRecorder record, LlmCallInfo call, long providerId)
    {
        var entry = record.Finish();
        log.Add(entry);
        if (record.Failure is { } failure && LlmFailures.LoggedByGateway(failure))
        {
            logger.LogWarning("The LLM call {Purpose} failed: {Code} ({Kind}). Adventure {Adventure}, round {Round}, provider {Provider}.",
                call.Purpose, entry.Outcome, LlmFailures.KindOf(failure), (object?)call.AdventureId ?? "none", (object?)call.Round ?? "none", providerId);
        }
    }

    /// <summary>Streams the call, whose cap of <paramref name="limit"/> has <paramref name="left"/> to run (all of it, but for a repeated call).</summary>
    private async IAsyncEnumerable<LlmStreamEvent> TimedAsync(LlmEndpoint endpoint, IReadOnlyList<ChatMessage> messages, TokenCap cap,
        TimeSpan limit, TimeSpan left, [EnumeratorCancellation] CancellationToken ct)
    {
        using var timer = new CancellationTokenSource(left > TimeSpan.Zero ? left : TimeSpan.Zero, clock);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        await using var events = client.StreamChatAsync(endpoint, messages, cap, call.Token).GetAsyncEnumerator(call.Token);
        while (true)
        {
            try
            {
                if (!await events.MoveNextAsync())
                {
                    yield break;
                }
            }
            catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw TimedOut(limit);
            }
            yield return events.Current;
        }
    }

    /// <summary>
    /// A chat whose reply is one JSON object matching <paramref name="schema"/>, read as <typeparamref name="T"/> (ADR-0020). It runs as one
    /// LLM job, not streamed, through the fallback chain:
    /// <list type="number">
    /// <item><c>json_schema</c> (strict); if the server rejects that <c>response_format</c> with HTTP 400, <c>json_object</c>; if that is
    /// rejected too (LM Studio), no <c>response_format</c>. The working mode is remembered per provider and model, so later chats skip
    /// what the server rejects; a rejection is not a failed call.</item>
    /// <item>Every mode puts the schema into the system message (llama.cpp does not add it to the prompt), with an instruction in
    /// <paramref name="language"/> (the adventure language; prompt templates <c>json-instruction</c> and <c>json-retry</c>), and reads the
    /// reply tolerantly: a <c>```json</c> fence is stripped and the outermost <c>{…}</c> taken.</item>
    /// <item>A server that refuses the parameter <paramref name="maxTokens"/> is sent in gets the same call once more with the other one, in the
    /// same mode, as a streamed call does (<see cref="TokenCap"/>); neither refusal is taken for the other.</item>
    /// <item>A 400 or 422 about the schema itself (not the format's type) steps down no mode. If the schema has number bounds
    /// (<see cref="JsonSchema.HasNumberBounds"/>), the call is repeated, at most once per chat, with <c>response_format</c>'s schema without them, as
    /// Anthropic's API needs it (#86); once that is answered, it is remembered per provider and model. The prompt and the check keep the bounds, so a
    /// reply out of bounds gets the retry below. A schema refused without bounds fails as <c>invalid_schema</c>, and nothing is remembered.</item>
    /// <item>A reply that does not match the schema (checked by <see cref="JsonSchema.Validate"/>) gets one retry that tells the model what
    /// was wrong; if that fails too, <c>invalid_json_reply</c>.</item>
    /// </list>
    /// A reply cut off by <paramref name="maxTokens"/> fails at once, without the retry: with no text (a reasoning model that spent its
    /// budget thinking) as <c>empty_reply_cut_off</c>, with unfinished JSON as <c>reply_cut_off</c>. Failures are
    /// <see cref="LlmException"/>s (or <see cref="HttpRequestException"/> for a provider that cannot be reached); whether to try again
    /// is the caller's choice (<see cref="LlmFailures"/>). The messages should describe each field in words; the schema alone says little.
    /// Every HTTP call is its own call log entry, marked with its mode and, for the retry, <see cref="LlmCallInfo.Retry"/>. Each call
    /// ends as <c>timeout</c> after <paramref name="callTimeout"/> (default <c>GhostQuill:LlmCallTimeout</c>), and a reply that stalls
    /// after its headers after the idle timeout, so a JSON chat can never hold its provider's slot for ever.
    /// <paramref name="validation"/>, if given, is what the reply is checked against instead of <paramref name="schema"/> (which the server, as far
    /// as it takes the bounds, and the prompt still get), e.g. <see cref="JsonSchema.WithoutBounds"/> for a caller that drops out-of-bounds values one by one.
    /// </summary>
    public async Task<JsonChatResult<T>> ChatJsonAsync<T>(LlmTarget target, LlmJobPriority priority, LlmCallInfo call, string language,
        IReadOnlyList<ChatMessage> messages, JsonSchema schema, JsonTypeInfo<T> typeInfo, int? maxTokens = null, TimeSpan? callTimeout = null,
        CancellationToken ct = default, JsonSchema? validation = null)
    {
        var enqueued = clock.GetTimestamp();
        var limit = callTimeout ?? options.Value.LlmCallTimeout;
        var schemas = new JsonSchemas(schema, schema, validation ?? schema);
        return await queue.RunAsync(new LlmJob(target.ProviderId, priority, call.AdventureId),
            token => JsonChainAsync(target, call, language, messages, schemas, typeInfo, maxTokens, limit, clock.GetElapsedTime(enqueued), token), ct);
    }

    /// <summary>
    /// The vectors of <paramref name="inputs"/> from the provider's embeddings endpoint (#24, ADR-0029), as one LLM job in the provider's
    /// embeddings lane (<see cref="LlmJob.Embeddings"/>), capped at <paramref name="callTimeout"/> once it has left the queue (then <c>timeout</c>).
    /// The call log records it with purpose <c>embedding</c>, the inputs as its messages (role <c>input</c>) and no reply text; its usage is what
    /// the server reports (LM Studio: always 0), or an estimate when it reports none.
    /// The vectors come back L2-normalised. Each must have the target's dimension, and the model that answered must be the one asked for
    /// (<see cref="LlmModels.Same"/>; LM Studio answers an unknown id with the loaded embedding model): otherwise the call ends with
    /// <see cref="EmbeddingResult.Problem"/>'s code (<c>embedding_dimension_mismatch</c>, <c>embedding_model_substituted</c>) in the call log,
    /// and the caller must not use the vectors. A vector that cannot be normalised (not finite, all zeros) fails as <c>malformed_stream</c>.
    /// Failures are <see cref="LlmException"/>s, or <see cref="HttpRequestException"/> for a server that cannot be reached.
    /// </summary>
    /// <remarks>
    /// <paramref name="capIncludesQueue"/>: the cap counts from the enqueue instead, the wait in the queue included (a DM turn's query). A call still
    /// queued at the cap leaves the queue and is recorded as a <c>timeout</c> that was never made (<see cref="LlmFailureKind.QueueWait"/>).
    /// </remarks>
    public async Task<EmbeddingResult> EmbedAsync(EmbeddingTarget target, LlmJobPriority priority, LlmCallInfo call, IReadOnlyList<string> inputs,
        TimeSpan callTimeout, CancellationToken ct = default, bool capIncludesQueue = false)
    {
        var enqueued = clock.GetTimestamp();
        var started = false;
        using var queueCap = new CancellationTokenSource(capIncludesQueue ? callTimeout : Timeout.InfiniteTimeSpan, clock);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, queueCap.Token);
        try
        {
            return await queue.RunAsync(new LlmJob(target.ProviderId, priority, AdventureId: null, Embeddings: true), _ =>
            {
                // From here on the call's own timer ends it, not the queue's.
                started = true;
                var queued = clock.GetElapsedTime(enqueued);
                return RecordedEmbedAsync(target, call, inputs, capIncludesQueue ? callTimeout - queued : callTimeout, callTimeout, queued, ct);
            }, waiting.Token);
        }
        catch (OperationCanceledException) when (!started && queueCap.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return await RecordedEmbedAsync(target, call, inputs, TimeSpan.Zero, callTimeout, clock.GetElapsedTime(enqueued), ct);
        }
    }

    /// <summary>
    /// <see cref="EmbedAsync"/>, with every failure as its code rather than an exception (cancellation of <paramref name="ct"/> excepted): the one
    /// mapping the embedder, the DM turn's query and the provider test share.
    /// </summary>
    public async Task<EmbeddingOutcome> TryEmbedAsync(EmbeddingTarget target, LlmJobPriority priority, LlmCallInfo call, IReadOnlyList<string> inputs,
        TimeSpan callTimeout, CancellationToken ct = default, bool capIncludesQueue = false)
    {
        try
        {
            var result = await EmbedAsync(target, priority, call, inputs, callTimeout, ct, capIncludesQueue);
            return new EmbeddingOutcome(result, result.Problem);
        }
        catch (LlmException ex)
        {
            return new EmbeddingOutcome(null, ex.Code, ex.Message, ex.Status);
        }
        catch (HttpRequestException ex)
        {
            return new EmbeddingOutcome(null, LlmErrors.ConnectionFailed, ex.Message);
        }
    }

    /// <summary>What makes the vectors unusable (a code of <see cref="EmbeddingErrors"/> and a message), or nothing.</summary>
    private static (string? Code, string? Message) EmbeddingProblem(EmbeddingTarget target, EmbeddingResult result)
    {
        if (result.Vectors.FirstOrDefault(v => v.Length != target.Dimension) is { } wrong)
        {
            return (EmbeddingErrors.DimensionMismatch, $"The server answered with vectors of {wrong.Length} dimensions, not {target.Dimension}.");
        }
        if (result.Model is { Length: > 0 } answered && !LlmModels.Same(target.Endpoint.Model, answered))
        {
            return (EmbeddingErrors.ModelSubstituted, $"The server answered with the model {answered}, not {target.Endpoint.Model}.");
        }
        return (null, null);
    }

    /// <summary>One embeddings call, recorded; <paramref name="left"/> is what is left of its cap of <paramref name="cap"/>.</summary>
    private async Task<EmbeddingResult> RecordedEmbedAsync(EmbeddingTarget target, LlmCallInfo call, IReadOnlyList<string> inputs, TimeSpan left,
        TimeSpan cap, TimeSpan queued, CancellationToken ct)
    {
        var record = new CallRecorder(clock, new LlmTarget(target.ProviderId, target.Endpoint, target.ProviderName), call,
            [.. inputs.Select(i => new ChatMessage("input", i))], maxTokens: null, jsonMode: null, queued);
        try
        {
            if (left <= TimeSpan.Zero)
            {
                // The wait in the queue took the whole cap: the call is not made.
                var late = LlmException.TimedOut(LlmFailureKind.QueueWait,
                    $"The call waited in the queue for longer than its cap of {cap.TotalSeconds:0.#} seconds.");
                record.Fail(late);
                throw late;
            }
            LlmEmbeddings embeddings;
            using (var timer = new CancellationTokenSource(left, clock))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token))
            {
                try
                {
                    embeddings = await client.EmbedAsync(target.Endpoint, inputs, linked.Token);
                }
                catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    var failure = TimedOut(cap);
                    record.Fail(failure);
                    throw failure;
                }
                catch (LlmException ex)
                {
                    record.Fail(ex);
                    throw;
                }
                catch (HttpRequestException ex)
                {
                    record.Fail(ex);
                    throw;
                }
            }
            record.Complete(embeddings);
            var normalized = embeddings.Vectors.Select(Vectors.Normalized).ToList();
            if (normalized.Any(v => v is null))
            {
                var failure = new LlmException(LlmErrors.MalformedStream, "The provider sent a vector that is not finite or is all zeros.");
                record.Fail(failure);
                throw failure;
            }
            var result = new EmbeddingResult([.. normalized.Select(v => v!)], embeddings.Model, null);
            var (problem, message) = EmbeddingProblem(target, result);
            record.End(problem ?? CallOutcomes.Ok, message);
            return result with { Problem = problem };
        }
        finally
        {
            Record(record, call, target.ProviderId);
        }
    }

    /// <summary>The schema in the prompt, the one in <c>response_format</c> (the same, or without its number bounds), and the one a reply is checked against.</summary>
    private sealed record JsonSchemas(JsonSchema Prompted, JsonSchema Sent, JsonSchema Checked)
    {
        public bool BoundsDropped => Prompted.HasNumberBounds && !Sent.HasNumberBounds;

        public JsonSchemas WithoutNumberBounds() => this with { Sent = Sent.WithoutNumberBounds() };
    }

    private async Task<JsonChatResult<T>> JsonChainAsync<T>(LlmTarget target, LlmCallInfo call, string language, IReadOnlyList<ChatMessage> messages,
        JsonSchemas schema, JsonTypeInfo<T> typeInfo, int? maxTokens, TimeSpan callTimeout, TimeSpan queued, CancellationToken ct)
    {
        var key = KeyOf(target);
        var cap = CapFor(target, maxTokens);
        var mode = _jsonModes.GetValueOrDefault(key, JsonModes.JsonSchema);
        var prompt = WithSchema(messages, schema.Prompted, language);
        if (_withoutNumberBounds.ContainsKey(key))
        {
            schema = schema.WithoutNumberBounds();
        }
        JsonAttempt<T> first;
        while (true)
        {
            try
            {
                first = await JsonCallAsync(target, call, prompt, schema, typeInfo, cap, callTimeout, mode, queued, ct);
                break;
            }
            catch (LlmException ex) when (cap.IsRefusedBy(ex))
            {
                cap = cap.InOtherParameter();
                queued = TimeSpan.Zero;
            }
            catch (LlmException ex) when (RejectsMode(ex, mode))
            {
                mode = JsonModes.Next(mode);
                _jsonModes[key] = mode;
                queued = TimeSpan.Zero;
            }
            catch (LlmException ex) when (RefusesBounds(ex, mode, schema))
            {
                schema = schema.WithoutNumberBounds();
                queued = TimeSpan.Zero;
            }
        }
        RememberCap(target, cap);
        RememberBounds(target, mode, schema);
        if (first.Error is null)
        {
            return new JsonChatResult<T>(first.Value!, mode, Retried: false, first.Completion.Model);
        }
        ThrowIfCutOff(first);

        ChatMessage[] retry =
        [
            .. prompt,
            new("assistant", first.Completion.Content),
            new("user", PromptTemplates.Render(language, "json-retry", new Dictionary<string, string> { ["error"] = first.Error })),
        ];
        JsonAttempt<T> second;
        while (true)
        {
            try
            {
                second = await JsonCallAsync(target, call with { Retry = true }, retry, schema, typeInfo, cap with { Repeated = true }, callTimeout, mode,
                    TimeSpan.Zero, ct);
                break;
            }
            catch (LlmException ex) when (RefusesBounds(ex, mode, schema))
            {
                // The first call's server took them; this one's, behind the same address, does not.
                schema = schema.WithoutNumberBounds();
            }
        }
        RememberBounds(target, mode, schema);
        if (second.Error is null)
        {
            return new JsonChatResult<T>(second.Value!, mode, Retried: true, second.Completion.Model);
        }
        ThrowIfCutOff(second);
        throw new LlmException(LlmErrors.InvalidJsonReply, $"The reply did not match the JSON schema, also on the retry: {second.Error}");
    }

    /// <summary>One HTTP call of the JSON chat, its reply read and checked, recorded in the call log with the outcome of that check.</summary>
    private async Task<JsonAttempt<T>> JsonCallAsync<T>(LlmTarget target, LlmCallInfo call, IReadOnlyList<ChatMessage> messages, JsonSchemas schema,
        JsonTypeInfo<T> typeInfo, TokenCap cap, TimeSpan callTimeout, string mode, TimeSpan queued, CancellationToken ct)
    {
        var record = new CallRecorder(clock, target, call, messages, cap.Tokens, mode, queued);
        try
        {
            LlmCompletion completion;
            try
            {
                completion = await TimedChatAsync(target.Endpoint, messages, cap, FormatFor(mode, schema.Sent), callTimeout, ct);
            }
            catch (LlmException ex) when (cap.IsRefusedBy(ex))
            {
                record.Fail(ex, CallOutcomes.TokenCapUnsupported);
                throw;
            }
            catch (LlmException ex) when (RejectsMode(ex, mode))
            {
                record.Fail(ex, CallOutcomes.JsonModeUnsupported);
                throw;
            }
            catch (LlmException ex) when (RefusesBounds(ex, mode, schema))
            {
                record.Fail(ex, CallOutcomes.SchemaBoundsUnsupported);
                throw;
            }
            catch (LlmException ex) when (RejectsSchema(ex, mode))
            {
                var failure = new LlmException(LlmErrors.InvalidSchema, ex.Message, ex.Status);
                record.Fail(failure);
                throw failure;
            }
            catch (LlmException ex)
            {
                record.Fail(ex);
                throw;
            }
            catch (HttpRequestException ex)
            {
                record.Fail(ex);
                throw;
            }
            record.Complete(completion);
            var (value, error) = Read(completion.Content, schema.Checked, typeInfo);
            var attempt = new JsonAttempt<T>(completion, value, error);
            record.End(error is null ? CallOutcomes.Ok : attempt.CutOffCode ?? LlmErrors.InvalidJsonReply, error);
            return attempt;
        }
        finally
        {
            Record(record, call, target.ProviderId);
        }
    }

    /// <summary>A JSON chat call's reply, and what is wrong with it (null if nothing).</summary>
    private sealed record JsonAttempt<T>(LlmCompletion Completion, T? Value, string? Error)
    {
        /// <summary>The failure when the reply was cut off by its token cap: no retry would help.</summary>
        public string? CutOffCode => Completion.FinishReason != "length" ? null
            : string.IsNullOrWhiteSpace(Completion.Content) ? LlmErrors.EmptyReplyCutOff
            : LlmErrors.ReplyCutOff;
    }

    private static void ThrowIfCutOff<T>(JsonAttempt<T> attempt)
    {
        if (attempt.CutOffCode is { } code)
        {
            throw new LlmException(code, code == LlmErrors.EmptyReplyCutOff
                ? "The reply had no text: the model reached its token cap first."
                : "The reply was cut off by its token cap before the JSON was complete.");
        }
    }

    private async Task<LlmCompletion> TimedChatAsync(LlmEndpoint endpoint, IReadOnlyList<ChatMessage> messages, TokenCap cap, ResponseFormat? format,
        TimeSpan limit, CancellationToken ct)
    {
        using var timer = new CancellationTokenSource(limit, clock);
        using var call = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            return await client.ChatAsync(endpoint, messages, cap, format, call.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw TimedOut(limit);
        }
    }

    private static LlmException TimedOut(TimeSpan limit) =>
        LlmException.TimedOut(LlmFailureKind.CallCap, $"The call took longer than {limit.TotalMinutes:0.#} minutes.");

    private static ResponseFormat? FormatFor(string mode, JsonSchema schema) => mode switch
    {
        JsonModes.JsonSchema => new ResponseFormat("json_schema", new JsonSchemaFormat("reply", Strict: true, schema.ToElement())),
        JsonModes.JsonObject => new ResponseFormat("json_object"),
        _ => null,
    };

    /// <summary>
    /// Whether the server rejected the <c>response_format</c> type itself (an HTTP 400 or 422 saying so: LM Studio's
    /// <c>'response_format.type' must be 'json_schema' or 'text'</c>, llama.cpp's <c>response_format type must be one of …</c>, OpenAI's
    /// <c>'response_format' of type 'json_schema' is not supported</c>, Groq's <c>`json_schema` response format is not supported by this
    /// model</c>), so the chain steps down; never for the last mode, which sends none. A 400 that merely mentions the format, e.g. about the schema, is no reason to give up a stronger mode for good.
    /// </summary>
    private static bool RejectsMode(LlmException failure, string mode) =>
        mode != JsonModes.Prompt
        && failure is { Code: LlmErrors.HttpError, Status: 400 or 422 }
        && TypeRejection().IsMatch(failure.Message);

    /// <summary>
    /// Whether a <c>json_schema</c> call failed because the server refused the schema: an HTTP 400 or 422 that speaks of the schema
    /// itself ("Invalid schema", "JSON schema error"), not merely of the <c>json_schema</c> format by name.
    /// </summary>
    private static bool RejectsSchema(LlmException failure, string mode) =>
        mode == JsonModes.JsonSchema
        && failure is { Code: LlmErrors.HttpError, Status: 400 or 422 }
        && SchemaWord().IsMatch(failure.Message);

    /// <summary>
    /// Whether the call is worth repeating without the schema's number bounds (#86): the server refused the schema, and what it was sent has some.
    /// Which keyword it blames does not matter, as Anthropic names one kind at a time and others use their own words. False once they are dropped, so
    /// a chat does it at most once.
    /// </summary>
    private static bool RefusesBounds(LlmException failure, string mode, JsonSchemas schema) =>
        schema.Sent.HasNumberBounds && RejectsSchema(failure, mode) && !RejectsMode(failure, mode);

    /// <summary>A server's words for "this response_format type is not supported", the type in quotes or backticks or bare.</summary>
    [GeneratedRegex(
        @"response_format[._ ]type|unsupported response[_ ]format|[`'""]?(json_schema|json_object)[`'""]?( response[_ ]format)? (is )?(not supported|unsupported)",
        RegexOptions.IgnoreCase)]
    private static partial Regex TypeRejection();

    /// <summary>The word "schema" on its own, not as part of the format's name <c>json_schema</c>.</summary>
    [GeneratedRegex(@"(?<!json_)schema", RegexOptions.IgnoreCase)]
    private static partial Regex SchemaWord();

    /// <summary>
    /// The messages with the JSON instruction in <paramref name="language"/> and the schema added to the system message (a new one
    /// first if there is none).
    /// </summary>
    internal static IReadOnlyList<ChatMessage> WithSchema(IReadOnlyList<ChatMessage> messages, JsonSchema schema, string language)
    {
        var instruction = PromptTemplates.Render(language, "json-instruction", new Dictionary<string, string> { ["schema"] = schema.ToJson() });
        return messages.Count > 0 && messages[0].Role == "system"
            ? [new ChatMessage("system", $"{messages[0].Content}\n\n{instruction}"), .. messages.Skip(1)]
            : [new ChatMessage("system", instruction), .. messages];
    }

    /// <summary>Reads the reply tolerantly and checks it against the schema: the value, or what is wrong.</summary>
    internal static (T? Value, string? Error) Read<T>(string content, JsonSchema schema, JsonTypeInfo<T> typeInfo)
    {
        var json = Extract(content);
        if (json.Length == 0)
        {
            return (default, "The reply was empty.");
        }
        try
        {
            using var document = JsonDocument.Parse(json);
            if (schema.Validate(document.RootElement) is { } error)
            {
                return (default, error);
            }
            return JsonSerializer.Deserialize(schema.Normalize(document.RootElement), typeInfo) is { } value ? (value, null) : (default, "The reply was null.");
        }
        catch (JsonException ex)
        {
            return (default, $"The reply is not valid JSON ({ex.Message})");
        }
    }

    /// <summary>The JSON in a reply: without a Markdown fence, from the first <c>{</c> to the last <c>}</c> (models like to add words around it).</summary>
    internal static string Extract(string content)
    {
        var text = content.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var lineEnd = text.IndexOf('\n', StringComparison.Ordinal);
            text = lineEnd < 0 ? string.Empty : text[(lineEnd + 1)..];
            var fenceEnd = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fenceEnd >= 0)
            {
                text = text[..fenceEnd];
            }
        }
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : text.Trim();
    }
}
