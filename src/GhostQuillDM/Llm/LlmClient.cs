using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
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

/// <summary>The error codes of <see cref="LlmClient"/> and <see cref="LlmGateway"/>.</summary>
public static class LlmErrors
{
    /// <summary>The provider answered with an HTTP error status (<see cref="LlmException.Status"/>).</summary>
    public const string HttpError = "http_error";

    /// <summary>The provider reported an error inside its stream (llama.cpp does so inside an HTTP 200).</summary>
    public const string ProviderError = "provider_error";

    /// <summary>The reply was not an event stream, or held an unreadable event.</summary>
    public const string MalformedStream = "malformed_stream";

    /// <summary>The stream broke or ended before the reply was complete.</summary>
    public const string ConnectionLost = "connection_lost";

    /// <summary>The provider cannot be reached at all.</summary>
    public const string ConnectionFailed = "connection_failed";

    /// <summary>The provider stalled (<see cref="LlmException.Stalled"/>), took too long to answer, or the call ran past its time cap.</summary>
    public const string Timeout = "timeout";
}

/// <summary>The provider failed: bad HTTP status, an error inside the stream, or unreadable data.</summary>
public sealed class LlmException(string code, string message, int? status = null) : Exception(message)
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

    /// <summary>A <c>timeout</c> because the stream went silent for the idle timeout, rather than a call past its time cap.</summary>
    public bool Stalled { get; init; }
}

/// <summary>
/// Thin client for OpenAI-compatible servers (ADR-0007). Handles the quirks of local servers:
/// errors inside an HTTP 200 event stream (llama.cpp), replies that are not streams at all,
/// connections that break mid-reply, and replies that stall.
/// </summary>
public sealed class LlmClient(HttpClient http, TimeSpan idleTimeout, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const int MaxErrorBodyChars = 500;

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        // Covers the wait for response headers only; slow local models may process a long prompt first.
        // Silence after the headers is caught by the idle timeout.
        Timeout = TimeSpan.FromMinutes(10),
    };

    public async IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(
        LlmEndpoint endpoint,
        IReadOnlyList<ChatMessage> messages,
        int? maxTokens = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var body = new ChatCompletionRequest(endpoint.Model, messages, Stream: true, StreamOptions: new StreamOptions(IncludeUsage: true),
            MaxTokens: maxTokens);
        // Buffered body with Content-Length: some local servers do not accept chunked request bodies.
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, OpenAiJsonContext.Default.ChatCompletionRequest));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsUrl(endpoint.BaseUrl)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        }

        using var response = await SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var (message, providerCode) = await DescribeErrorAsync(response, ct);
            throw new LlmException(LlmErrors.HttpError, message, (int)response.StatusCode)
            {
                RetryAfter = RetryAfterOf(response),
                ProviderCode = providerCode,
            };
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

            var chunk = ParseChunk(data);
            if (chunk.Error is { } error)
            {
                throw new LlmException(LlmErrors.ProviderError, error.Message ?? "The provider reported an error.");
            }
            foreach (var choice in chunk.Choices ?? [])
            {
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
            throw new LlmException(LlmErrors.ConnectionLost, "The provider's stream ended before the reply was complete.");
        }
    }

    /// <summary>Joins the admin-entered base URL (e.g. http://localhost:11434/v1) with the endpoint path.</summary>
    internal static Uri ChatCompletionsUrl(string baseUrl) => new(baseUrl.TrimEnd('/') + "/chat/completions");

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new LlmException(LlmErrors.Timeout, "The provider did not start answering in time.");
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
            throw new LlmException(LlmErrors.Timeout, $"The provider sent nothing for {idleTimeout.TotalSeconds:0} seconds.") { Stalled = true };
        }
        catch (IOException ex)
        {
            // HttpIOException and socket errors: the provider crashed or the connection broke mid-reply.
            throw new LlmException(LlmErrors.ConnectionLost, $"The connection to the provider broke: {ex.Message}");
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

    private static async Task<string> SnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        return text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text;
    }

    /// <summary>The error's message for the exception, and the provider's own error code (or type) if its body is an OpenAI-style error.</summary>
    private static async Task<(string Message, string? ProviderCode)> DescribeErrorAsync(HttpResponseMessage response, CancellationToken ct)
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
        var message = error?.Message ?? (text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text);
        var code = error?.Code is { ValueKind: JsonValueKind.String } named ? named.GetString() : null;
        return ($"HTTP {(int)response.StatusCode}: {message}", code ?? error?.Type);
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
