using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace GhostQuillDM.Llm;

/// <summary>Where and how to call one model of a provider.</summary>
public sealed record LlmEndpoint(string BaseUrl, string? ApiKey, string Model);

/// <summary>Something that came out of a streamed completion.</summary>
public abstract record LlmStreamEvent;
public sealed record LlmTextDelta(string Text) : LlmStreamEvent;
public sealed record LlmUsage(TokenUsage Usage) : LlmStreamEvent;

/// <summary>Why the model stopped, e.g. <c>stop</c>, or <c>length</c> when the reply hit <c>max_tokens</c>.</summary>
public sealed record LlmFinish(string Reason) : LlmStreamEvent;

/// <summary>A piece of a reasoning model's thinking (<c>reasoning_content</c>), sent before its reply; never part of the reply.</summary>
public sealed record LlmReasoningDelta(string Text) : LlmStreamEvent;

/// <summary>
/// The model that answered, as the server names it (once, from the first chunk that says). It can differ from the requested one: LM
/// Studio answers an unknown model id with the only model it has loaded.
/// </summary>
public sealed record LlmModel(string Model) : LlmStreamEvent;

/// <summary>A non-streamed reply: its text, a reasoning model's thinking, why it stopped, its usage and the model that answered.</summary>
public sealed record LlmCompletion(string Content, string? Reasoning, string? FinishReason, TokenUsage? Usage, string? Model);

/// <summary>The error codes of <see cref="LlmClient"/> and <see cref="LlmGateway"/>.</summary>
public static class LlmErrors
{
    /// <summary>The provider answered with an HTTP error status (<see cref="LlmException.Status"/>).</summary>
    public const string HttpError = "http_error";

    /// <summary>The provider reported an error inside its stream (llama.cpp does so inside an HTTP 200).</summary>
    public const string ProviderError = "provider_error";

    /// <summary>The reply was not an event stream, or held an unreadable event (or, not streamed, was no readable completion).</summary>
    public const string MalformedStream = "malformed_stream";

    /// <summary>
    /// The prompt did not fit the context the server has loaded (llama.cpp's <c>exceed_context_size_error</c>, also when LM Studio nests
    /// it in a string or sends it inside an HTTP 200 stream). Not retried: the same prompt fails the same way.
    /// </summary>
    public const string ContextOverflow = "context_overflow";

    /// <summary>The reply had no text because it reached its token cap first (a reasoning model that spent it thinking).</summary>
    public const string EmptyReplyCutOff = "empty_reply_cut_off";

    /// <summary>A JSON reply was cut off by its token cap before it was complete.</summary>
    public const string ReplyCutOff = "reply_cut_off";

    /// <summary>A JSON reply did not match its schema, also after the one retry that told the model what was wrong.</summary>
    public const string InvalidJsonReply = "invalid_json_reply";

    /// <summary>
    /// The server refused the JSON chat's schema itself (HTTP 400 or 422 about the schema, e.g. a keyword its strict mode does not take),
    /// not the <c>response_format</c> type: a failed call, which stepping down a mode would only hide.
    /// </summary>
    public const string InvalidSchema = "invalid_schema";

    /// <summary>The stream broke or ended before the reply was complete.</summary>
    public const string ConnectionLost = "connection_lost";

    /// <summary>The provider cannot be reached at all.</summary>
    public const string ConnectionFailed = "connection_failed";

    /// <summary>The provider stalled (<see cref="LlmException.Stalled"/>), took too long to answer, or the call ran past its time cap.</summary>
    public const string Timeout = "timeout";

    /// <summary>
    /// The provider was deleted while the call waited in its queue, or before it got there (<see cref="LlmJobQueue.RemoveProvider"/>, #90): it was never
    /// made. The code of an adventure without a provider, as that is what its caller is left with.
    /// </summary>
    public const string NoProvider = "no_provider";
}

/// <summary>
/// Why a call failed where no exception of .NET's says it: which wait a <c>timeout</c> ran out of, each with a clock of its own, or a stream that
/// ended early. The server log and the call log name it (#65, <see cref="LlmFailures.KindOf"/>).
/// </summary>
public enum LlmFailureKind
{
    /// <summary>No connection to the provider within the client's connect timeout (TLS included).</summary>
    Connect,

    /// <summary>The request was sent, or was still being sent, but no response headers came within the client's headers timeout.</summary>
    Headers,

    /// <summary>A reply under way went silent for the idle timeout.</summary>
    Idle,

    /// <summary>The whole call ran past its caller's cap, whatever it was doing then.</summary>
    CallCap,

    /// <summary>The wait in the provider's queue took the whole cap: the call was never made.</summary>
    QueueWait,

    /// <summary>A <c>connection_lost</c> without an error: the provider closed the stream normally before the reply was complete.</summary>
    EndedEarly,
}

/// <summary>
/// The provider failed: bad HTTP status, an error inside the stream, unreadable data, a connection that broke mid-reply (then
/// <paramref name="inner"/> is what broke it), or a timeout.
/// </summary>
public sealed class LlmException(string code, string message, int? status = null, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    /// <summary>The HTTP status of an <c>http_error</c>, otherwise null.</summary>
    public int? Status { get; } = status;

    /// <summary>
    /// How long an <c>http_error</c> asked the caller to wait (its <c>Retry-After</c> header, in seconds or as a date), if it said so in a form
    /// that parses; null otherwise, and the caller falls back to its own wait (<c>GhostQuill:LlmRetryDelay</c>).
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>The provider's own error code (or type) from an <c>http_error</c>'s body, e.g. <c>insufficient_quota</c>; never shown or logged.</summary>
    public string? ProviderCode { get; init; }

    /// <summary>The request parameter an <c>http_error</c>'s body blames (<c>param</c>), e.g. <c>max_tokens</c>; never shown or logged.</summary>
    public string? ProviderParameter { get; init; }

    /// <summary>What a <c>timeout</c> waited for in vain, or that the stream ended early; null for every other failure.</summary>
    public LlmFailureKind? Kind { get; init; }

    /// <summary>A <c>timeout</c> because the stream went silent for the idle timeout, rather than a call past its time cap.</summary>
    public bool Stalled => Kind == LlmFailureKind.Idle;

    public static LlmException TimedOut(LlmFailureKind kind, string message) => new(LlmErrors.Timeout, message) { Kind = kind };
}

/// <summary>
/// Thin client for OpenAI-compatible servers (ADR-0007). Handles the quirks of local servers:
/// errors inside an HTTP 200 event stream (llama.cpp) or in an HTTP 200 JSON body (LM Studio), errors sent as a bare string,
/// replies that are not streams at all, connections that break mid-reply, and replies that stall.
/// <para>
/// <paramref name="http"/> has no timeout of its own (<see cref="CreateHttpClient"/>): the client times the wait for the response headers itself
/// (<paramref name="headersTimeout"/>, default <see cref="DefaultHeadersTimeout"/>), so a timeout the handler reports is its connect timeout.
/// </para>
/// </summary>
public sealed class LlmClient(HttpClient http, TimeSpan idleTimeout, TimeProvider? clock = null, TimeSpan? headersTimeout = null)
{
    /// <summary>
    /// Covers the wait for the response headers only, connecting included; slow local models may process a long prompt first. Silence after the
    /// headers is caught by the idle timeout.
    /// </summary>
    internal static readonly TimeSpan DefaultHeadersTimeout = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const int MaxErrorBodyChars = 500;

    /// <summary>How llama.cpp names a prompt too long for the loaded context; LM Studio nests it inside a string.</summary>
    private const string ContextOverflowMarker = "exceed_context_size_error";

    /// <summary>
    /// The app's HTTP client for LLM calls. Every call opens a connection of its own (#78): .NET would keep the connection of an HTTP/1.0 answer for the
    /// next call, although the server closes it (dotnet/runtime#139164), and a call sent into it before the close arrives fails as
    /// <c>connection_failed (ResponseEnded)</c>; .NET does not send a request with a body again. An HTTP/1.1 server closing an idle connection can hit
    /// a call the same way. A <c>Connection: close</c> request header would not help, as .NET pools the connection all the same. Connecting costs little
    /// next to a model's answer.
    /// </summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectCallback = LoopbackFirst.ConnectAsync,
    })
    {
        // The connect timeout above is the handler's; LlmClient times the other waits (the headers, a silent reply) itself.
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public async IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(
        LlmEndpoint endpoint,
        IReadOnlyList<ChatMessage> messages,
        TokenCap cap = default,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var body = new ChatCompletionRequest(endpoint.Model, messages, Stream: true, StreamOptions: new StreamOptions(IncludeUsage: true),
            MaxTokens: MaxTokens(cap), MaxCompletionTokens: MaxCompletionTokens(cap));
        using var request = Request(endpoint, body, "text/event-stream");
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await HttpErrorAsync(response, ct);
        }
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            // E.g. a server that ignores "stream": true and answers with one JSON document.
            throw new LlmException(LlmErrors.MalformedStream,
                $"Expected an event stream but got {mediaType ?? "no content type"}: {await SnippetAsync(response, ct)}");
        }

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(idleTimeout);
        await using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
        await using var events = SseParser.Create(stream).EnumerateAsync(idle.Token).GetAsyncEnumerator(idle.Token);

        var finished = false;
        var modelSeen = false;
        while (await NextAsync(events, idle, ct))
        {
            idle.CancelAfter(idleTimeout);
            var data = events.Current.Data;
            if (data == "[DONE]")
            {
                yield break;
            }
            if (string.IsNullOrWhiteSpace(data))
            {
                continue;
            }

            // The event name is not looked at: LM Studio sends its errors as "event: error" with the error in the data.
            var chunk = ParseChunk(data);
            if (chunk.Error is { } error)
            {
                throw ProviderError(error);
            }
            if (!modelSeen && !string.IsNullOrEmpty(chunk.Model))
            {
                modelSeen = true;
                yield return new LlmModel(chunk.Model);
            }
            foreach (var choice in chunk.Choices ?? [])
            {
                if (!string.IsNullOrEmpty(choice.Delta?.ReasoningContent))
                {
                    yield return new LlmReasoningDelta(choice.Delta.ReasoningContent);
                }
                if (!string.IsNullOrEmpty(choice.Delta?.Content))
                {
                    yield return new LlmTextDelta(choice.Delta.Content);
                }
                if (choice.FinishReason is { } reason)
                {
                    finished = true;
                    yield return new LlmFinish(reason);
                }
            }
            if (chunk.Usage is { } usage)
            {
                yield return new LlmUsage(usage);
            }
        }

        // The connection closed cleanly but neither [DONE] nor a finish reason arrived: the reply is cut off.
        if (!finished)
        {
            throw new LlmException(LlmErrors.ConnectionLost, "The provider's stream ended before the reply was complete.")
            {
                Kind = LlmFailureKind.EndedEarly,
            };
        }
    }

    /// <summary>
    /// One chat completion, not streamed (for JSON replies, which are of no use until complete). <paramref name="responseFormat"/>, if given,
    /// asks for JSON (<c>json_schema</c> or <c>json_object</c>). An HTTP 200 whose body is only an error is an error too.
    /// </summary>
    public async Task<LlmCompletion> ChatAsync(LlmEndpoint endpoint, IReadOnlyList<ChatMessage> messages, TokenCap cap = default,
        ResponseFormat? responseFormat = null, CancellationToken ct = default)
    {
        var body = new ChatCompletionRequest(endpoint.Model, messages, Stream: false, MaxTokens: MaxTokens(cap), ResponseFormat: responseFormat,
            MaxCompletionTokens: MaxCompletionTokens(cap));
        using var request = Request(endpoint, body, "application/json");
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await HttpErrorAsync(response, ct);
        }
        var text = await ReadBodyAsync(response, ct);
        ChatCompletionResponse? completion;
        try
        {
            completion = JsonSerializer.Deserialize(text, OpenAiJsonContext.Default.ChatCompletionResponse);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrors.MalformedStream, $"Unreadable reply from the provider: {ex.Message}");
        }
        if (completion is null)
        {
            throw new LlmException(LlmErrors.MalformedStream, "Empty reply from the provider.");
        }
        if (completion.Error is { } error)
        {
            throw ProviderError(error);
        }
        var choice = completion.Choices?.FirstOrDefault();
        return new LlmCompletion(choice?.Message?.Content ?? string.Empty, choice?.Message?.ReasoningContent, choice?.FinishReason,
            completion.Usage, completion.Model);
    }

    /// <summary>
    /// The vectors of <paramref name="inputs"/> (#24): one <c>/embeddings</c> request with the inputs as a list, read as floats (or base64).
    /// The vectors come back in input order, by each one's <c>index</c>; a reply with another number of vectors, or indices that do not match
    /// the inputs, is <c>malformed_stream</c>. Their dimension and the model that answered are the caller's to check.
    /// </summary>
    public async Task<LlmEmbeddings> EmbedAsync(LlmEndpoint endpoint, IReadOnlyList<string> inputs, CancellationToken ct = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new EmbeddingRequest(endpoint.Model, inputs), EmbeddingJsonContext.Default.EmbeddingRequest);
        using var request = Request(endpoint, body, EmbeddingsUrl(endpoint.BaseUrl), "application/json");
        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await HttpErrorAsync(response, ct);
        }
        var text = await ReadBodyAsync(response, ct);
        EmbeddingResponse? reply;
        try
        {
            reply = JsonSerializer.Deserialize(text, EmbeddingJsonContext.Default.EmbeddingResponse);
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrors.MalformedStream, $"Unreadable embeddings from the provider: {ex.Message}");
        }
        if (reply is null)
        {
            throw new LlmException(LlmErrors.MalformedStream, "Empty reply from the provider.");
        }
        if (reply.Error is { } error)
        {
            throw ProviderError(error);
        }
        var data = reply.Data ?? [];
        var ordered = data.OrderBy(d => d.Index).ToList();
        if (ordered.Count != inputs.Count || ordered.Where((d, i) => d.Index != i || d.Embedding is null).Any())
        {
            throw new LlmException(LlmErrors.MalformedStream, $"The provider sent {data.Count} vectors for {inputs.Count} inputs.");
        }
        return new LlmEmbeddings([.. ordered.Select(d => d.Embedding!)], reply.Model, reply.Usage);
    }

    private static int? MaxTokens(TokenCap cap) => cap.Parameter == TokenCapParameter.MaxTokens ? cap.Tokens : null;

    private static int? MaxCompletionTokens(TokenCap cap) => cap.Parameter == TokenCapParameter.MaxCompletionTokens ? cap.Tokens : null;

    /// <summary>Joins the admin-entered base URL (e.g. http://127.0.0.1:11434/v1) with the endpoint path.</summary>
    internal static Uri ChatCompletionsUrl(string baseUrl) => new(baseUrl.TrimEnd('/') + "/chat/completions");

    /// <summary>The embeddings endpoint under a base URL.</summary>
    internal static Uri EmbeddingsUrl(string baseUrl) => new(baseUrl.TrimEnd('/') + "/embeddings");

    private static HttpRequestMessage Request(LlmEndpoint endpoint, ChatCompletionRequest body, string accept) =>
        Request(endpoint, JsonSerializer.SerializeToUtf8Bytes(body, OpenAiJsonContext.Default.ChatCompletionRequest), ChatCompletionsUrl(endpoint.BaseUrl), accept);

    private static HttpRequestMessage Request(LlmEndpoint endpoint, byte[] body, Uri url, string accept)
    {
        // Buffered body with Content-Length: some local servers do not accept chunked request bodies.
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        }
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headers.CancelAfter(headersTimeout ?? DefaultHeadersTimeout);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headers.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Neither the caller nor the headers timeout: the only other clock is the handler's connect timeout.
            throw headers.IsCancellationRequested
                ? LlmException.TimedOut(LlmFailureKind.Headers, "The provider did not start answering in time.")
                : LlmException.TimedOut(LlmFailureKind.Connect, "The connection to the provider was not made in time.");
        }
    }

    private async ValueTask<bool> NextAsync(IAsyncEnumerator<SseItem<string>> events, CancellationTokenSource idle, CancellationToken ct)
    {
        try
        {
            return await events.MoveNextAsync();
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw LlmException.TimedOut(LlmFailureKind.Idle, $"The provider sent nothing for {idleTimeout.TotalSeconds:0} seconds.");
        }
        catch (IOException ex)
        {
            // HttpIOException and socket errors: the provider crashed or the connection broke mid-reply.
            throw new LlmException(LlmErrors.ConnectionLost, $"The connection to the provider broke: {ex.Message}", inner: ex);
        }
    }

    private static ChatCompletionChunk ParseChunk(string data)
    {
        try
        {
            return JsonSerializer.Deserialize(data, OpenAiJsonContext.Default.ChatCompletionChunk)
                ?? throw new LlmException(LlmErrors.MalformedStream, "Empty event in the provider's stream.");
        }
        catch (JsonException ex)
        {
            throw new LlmException(LlmErrors.MalformedStream, $"Unreadable event in the provider's stream: {ex.Message}");
        }
    }

    /// <summary>
    /// The whole body of a non-streamed reply, read with the idle timeout: a server that sends its headers and then goes silent fails
    /// as a stalled <c>timeout</c> rather than holding the provider's slot.
    /// </summary>
    private async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(idleTimeout);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(idle.Token);
            using var body = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, idle.Token)) > 0)
            {
                body.Write(buffer, 0, read);
                idle.CancelAfter(idleTimeout);
            }
            return Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length);
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw LlmException.TimedOut(LlmFailureKind.Idle, $"The provider sent nothing for {idleTimeout.TotalSeconds:0} seconds.");
        }
        catch (IOException ex)
        {
            throw new LlmException(LlmErrors.ConnectionLost, $"The connection to the provider broke: {ex.Message}", inner: ex);
        }
    }

    /// <summary>An error the provider reported in a successful response (an HTTP 200 body or event).</summary>
    private static LlmException ProviderError(WireError error) => new(
        IsContextOverflow(error.Message, error.Type) ? LlmErrors.ContextOverflow : LlmErrors.ProviderError,
        error.Message ?? "The provider reported an error.");

    /// <summary>
    /// Whether an error's message or type names a context overflow. Only those fields are looked at, never the rest of the body, so a
    /// server that echoes the request cannot turn a player's text into this error.
    /// </summary>
    private static bool IsContextOverflow(string? message, string? type) =>
        (message?.Contains(ContextOverflowMarker, StringComparison.Ordinal) ?? false)
        || string.Equals(type, ContextOverflowMarker, StringComparison.Ordinal);

    private static async Task<string> SnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        return text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text;
    }

    /// <summary>
    /// The exception for an HTTP error status: <c>http_error</c> with the error's message, the provider's own error code (or type) if its
    /// body says, and its <c>Retry-After</c>; <c>context_overflow</c> when the body names a context overflow, however deeply nested.
    /// </summary>
    private async Task<LlmException> HttpErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        WireError? error = null;
        try
        {
            error = JsonSerializer.Deserialize(text, OpenAiJsonContext.Default.WireErrorEnvelope)?.Error;
        }
        catch (JsonException)
        {
            // Not JSON (or not an error object); fall back to the raw text.
        }
        var detail = error?.Message ?? (text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text);
        var message = $"HTTP {(int)response.StatusCode}: {detail}";
        if (IsContextOverflow(detail, error?.Type))
        {
            return new LlmException(LlmErrors.ContextOverflow, message, (int)response.StatusCode);
        }
        var code = error?.Code is { ValueKind: JsonValueKind.String } named ? named.GetString() : null;
        return new LlmException(LlmErrors.HttpError, message, (int)response.StatusCode)
        {
            RetryAfter = RetryAfterOf(response),
            ProviderCode = code ?? error?.Type,
            ProviderParameter = error?.Param,
        };
    }

    /// <summary>
    /// How long the response's <c>Retry-After</c> header asks to wait (seconds, or a date), never less than nothing; null without the header
    /// or when it does not parse (the caller then uses its own wait).
    /// </summary>
    private TimeSpan? RetryAfterOf(HttpResponseMessage response) => response.Headers.RetryAfter switch
    {
        { Delta: { } delta } => delta < TimeSpan.Zero ? TimeSpan.Zero : delta,
        { Date: { } date } => date - _clock.GetUtcNow() is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
        _ => null,
    };
}
