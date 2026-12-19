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

/// <summary>The provider failed: bad HTTP status, an error inside the stream, or unreadable data.</summary>
public sealed class LlmException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Thin client for OpenAI-compatible servers (ADR-0007). Handles the quirks of local servers,
/// such as llama.cpp reporting errors inside an HTTP 200 event stream.
/// </summary>
public sealed class LlmClient(HttpClient http)
{
    private const int MaxErrorBodyChars = 500;

    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        // Slow local models can take minutes for one narration.
        Timeout = TimeSpan.FromMinutes(10),
    };

    public async IAsyncEnumerable<LlmStreamEvent> StreamChatAsync(
        LlmEndpoint endpoint,
        IReadOnlyList<ChatMessage> messages,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var body = new ChatCompletionRequest(endpoint.Model, messages, Stream: true, StreamOptions: new StreamOptions(IncludeUsage: true));
        // Buffered body with Content-Length: some local servers do not accept chunked request bodies.
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, OpenAiJsonContext.Default.ChatCompletionRequest));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, ChatCompletionsUrl(endpoint.BaseUrl)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(endpoint.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.ApiKey);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new LlmException("http_error", await DescribeErrorAsync(response, ct));
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await foreach (var item in SseParser.Create(stream).EnumerateAsync(ct))
        {
            if (item.Data == "[DONE]")
            {
                yield break;
            }
            if (string.IsNullOrWhiteSpace(item.Data))
            {
                continue;
            }

            var chunk = ParseChunk(item.Data);
            if (chunk.Error is { } error)
            {
                throw new LlmException("provider_error", error.Message ?? "The provider reported an error.");
            }
            foreach (var choice in chunk.Choices ?? [])
            {
                if (!string.IsNullOrEmpty(choice.Delta?.Content))
                {
                    yield return new LlmTextDelta(choice.Delta.Content);
                }
            }
            if (chunk.Usage is { } usage)
            {
                yield return new LlmUsage(usage);
            }
        }
    }

    /// <summary>Joins the admin-entered base URL (e.g. http://localhost:11434/v1) with the endpoint path.</summary>
    internal static Uri ChatCompletionsUrl(string baseUrl) => new(baseUrl.TrimEnd('/') + "/chat/completions");

    private static ChatCompletionChunk ParseChunk(string data)
    {
        try
        {
            return JsonSerializer.Deserialize(data, OpenAiJsonContext.Default.ChatCompletionChunk)
                ?? throw new LlmException("malformed_stream", "Empty event in the provider's stream.");
        }
        catch (JsonException ex)
        {
            throw new LlmException("malformed_stream", $"Unreadable event in the provider's stream: {ex.Message}");
        }
    }

    private static async Task<string> DescribeErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        string? message = null;
        try
        {
            message = JsonSerializer.Deserialize(text, OpenAiJsonContext.Default.WireErrorEnvelope)?.Error?.Message;
        }
        catch (JsonException)
        {
            // Not JSON; fall back to the raw text.
        }
        message ??= text.Length > MaxErrorBodyChars ? text[..MaxErrorBodyChars] : text;
        return $"HTTP {(int)response.StatusCode}: {message}";
    }
}
