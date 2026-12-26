using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record CapturedRequest(string? Authorization, long? ContentLength, string? TransferEncoding, JsonElement Body)
{
    /// <summary>When the request arrived.</summary>
    public DateTime At { get; } = DateTime.UtcNow;
}

/// <summary>
/// A scripted OpenAI-compatible server on a real port, so the app's HTTP client is exercised for real.
/// Scripts reproduce the behaviour of local servers, including errors inside an HTTP 200 stream (llama.cpp).
/// </summary>
public sealed class FakeLlmServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private FakeLlmServer(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    /// <summary>Base URL as an admin would enter it (with the /v1 version path).</summary>
    public string BaseUrl { get; }

    private readonly Lock _requestsLock = new();
    private readonly List<CapturedRequest> _requests = [];

    /// <summary>The requests received so far (a snapshot; requests may arrive concurrently).</summary>
    public IReadOnlyList<CapturedRequest> Requests
    {
        get
        {
            lock (_requestsLock)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>How the server answers the next requests; a test may switch it between steps.</summary>
    public Func<HttpContext, Task> Script { get; set; } = _ => Task.CompletedTask;

    /// <summary>Starts the server on <paramref name="url"/> (default: a free port on 127.0.0.1; <c>http://[::1]:0</c> for IPv6 only).</summary>
    public static async Task<FakeLlmServer> StartAsync(Func<HttpContext, Task> script, string url = "http://127.0.0.1:0")
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(url);
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeLlmServer? server = null;
        app.MapPost("/v1/chat/completions", async context =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            server!.Record(body, new CapturedRequest(
                context.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null,
                context.Request.ContentLength,
                context.Request.Headers.TransferEncoding.ToString() is { Length: > 0 } te ? te : null,
                body));
            context.Items[BodyKey] = body;
            if (IsArchivist(body))
            {
                await server.Archivist(context);
                return;
            }
            if (IsChapter(body))
            {
                await server.Chapter(context);
                return;
            }
            if (IsSynopsis(body))
            {
                await server.Synopsis(context);
                return;
            }
            await server.Script(context);
        });
        app.MapPost("/v1/embeddings", async context =>
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            lock (server!._requestsLock)
            {
                server._embeddingRequests.Add(new CapturedRequest(
                    context.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null, context.Request.ContentLength, null, body));
            }
            context.Items[BodyKey] = body;
            await server.Embeddings(context);
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server = new FakeLlmServer(app, address + "/v1") { Script = script };
        return server;
    }

    private void Record(JsonElement body, CapturedRequest request)
    {
        lock (_requestsLock)
        {
            (IsArchivist(body) ? _archivistRequests : IsChapter(body) ? _chapterRequests : IsSynopsis(body) ? _synopsisRequests : _requests).Add(request);
        }
    }

    private readonly List<CapturedRequest> _archivistRequests = [];
    private readonly List<CapturedRequest> _chapterRequests = [];
    private readonly List<CapturedRequest> _synopsisRequests = [];

    /// <summary>The chapter summaries' requests so far (#21), kept apart from <see cref="Requests"/> like the Archivist's.</summary>
    public IReadOnlyList<CapturedRequest> ChapterRequests
    {
        get
        {
            lock (_requestsLock)
            {
                return [.. _chapterRequests];
            }
        }
    }

    /// <summary>The synopsis's requests so far (#21), kept apart from <see cref="Requests"/>.</summary>
    public IReadOnlyList<CapturedRequest> SynopsisRequests
    {
        get
        {
            lock (_requestsLock)
            {
                return [.. _synopsisRequests];
            }
        }
    }

    /// <summary>How the server answers a chapter summary's requests; by default with <see cref="QuietChapter"/>.</summary>
    public Func<HttpContext, Task> Chapter { get; set; } = Completion(QuietChapter);

    /// <summary>How the server answers the synopsis's requests; by default with <see cref="QuietSynopsis"/>.</summary>
    public Func<HttpContext, Task> Synopsis { get; set; } = Completion(QuietSynopsis);

    /// <summary>A valid chapter summary.</summary>
    public const string QuietChapter = """{"chapter_summary":"A quiet chapter passed."}""";

    /// <summary>A valid synopsis.</summary>
    public const string QuietSynopsis = """{"story_synopsis":"The story so far, in brief."}""";

    /// <summary>Whether a request asks for a chapter summary (#21): its schema, in the system message in every JSON mode, names the field.</summary>
    public static bool IsChapter(JsonElement body) => SystemOf(body).Contains("\"chapter_summary\"", StringComparison.Ordinal);

    /// <summary>Whether a request asks for the synopsis (#21).</summary>
    public static bool IsSynopsis(JsonElement body) => SystemOf(body).Contains("\"story_synopsis\"", StringComparison.Ordinal);

    private static string SystemOf(JsonElement body) =>
        body.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0 ? messages[0].GetProperty("content").GetString() ?? "" : "";

    /// <summary>
    /// The Archivist's requests so far (#17), kept apart from <see cref="Requests"/>: every final turn starts one in the background, and the
    /// tests of other calls should see only theirs.
    /// </summary>
    public IReadOnlyList<CapturedRequest> ArchivistRequests
    {
        get
        {
            lock (_requestsLock)
            {
                return [.. _archivistRequests];
            }
        }
    }

    private readonly List<CapturedRequest> _embeddingRequests = [];

    /// <summary>The requests to <c>/v1/embeddings</c> so far (#24), kept apart from <see cref="Requests"/>.</summary>
    public IReadOnlyList<CapturedRequest> EmbeddingRequests
    {
        get
        {
            lock (_requestsLock)
            {
                return [.. _embeddingRequests];
            }
        }
    }

    /// <summary>The inputs of the embedding requests so far, each request's in order.</summary>
    public IReadOnlyList<IReadOnlyList<string>> EmbeddingInputs =>
        [.. EmbeddingRequests.Select(r => r.Body.GetProperty("input").EnumerateArray().Select(i => i.GetString()!).ToList())];

    /// <summary>How the server answers <c>/v1/embeddings</c>; by default with <see cref="Embed"/>'s vectors of 768 dimensions.</summary>
    public Func<HttpContext, Task> Embeddings { get; set; } = Embed();

    /// <summary>
    /// Answers an embeddings request as LM Studio does (docs/research/local-llm-servers.md §3): a vector per input, in order, from
    /// <see cref="Vector"/>, the requested model named (or <paramref name="model"/>), and usage 0. <paramref name="holdUntil"/> holds the answer
    /// back until it completes, the client gives the request up, or 60 s have passed, so nothing hangs.
    /// </summary>
    public static Func<HttpContext, Task> Embed(int dimension = 768, string? model = null, Task? holdUntil = null) => async context =>
    {
        var body = BodyOf(context);
        if (holdUntil is not null)
        {
            await Task.WhenAny(holdUntil, Task.Delay(TimeSpan.FromSeconds(60), context.RequestAborted)).ContinueWith(_ => { });
        }
        var inputs = body.GetProperty("input").EnumerateArray().Select(i => i.GetString() ?? "").ToList();
        var reply = new
        {
            @object = "list",
            data = inputs.Select((text, index) => new { @object = "embedding", embedding = Vector(text, dimension), index }).ToArray(),
            model = model ?? body.GetProperty("model").GetString(),
            usage = new { prompt_tokens = 0, total_tokens = 0 },
        };
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(reply));
    };

    /// <summary>
    /// A deterministic stand-in for an embedding: the text's words (lower case, without a <c>search_document:</c> / <c>search_query:</c> prefix)
    /// hashed into the dimensions, L2-normalised, so texts sharing words have a high cosine and others a low one. A word of
    /// <see cref="Synonyms"/> counts as the word it stands for, so a test can make two texts alike for the vectors without a word the full-text
    /// search would find in both: "wyrm" means "dragon" to it, as to an embedding model.
    /// </summary>
    public static float[] Vector(string text, int dimension = 768)
    {
        var vector = new float[dimension];
        var plain = System.Text.RegularExpressions.Regex.Replace(text, "^(search_document|search_query): ", "");
        var concepts = System.Text.RegularExpressions.Regex.Matches(plain.ToLowerInvariant(), @"[\p{L}\p{N}-]+")
            .Select(m => Synonyms.GetValueOrDefault(m.Value, m.Value));
        foreach (var concept in concepts)
        {
            var hash = 2166136261u;
            foreach (var c in concept)
            {
                hash = (hash ^ c) * 16777619u;
            }
            vector[hash % (uint)dimension] += 1;
        }
        vector[0] += 0.01f;
        var length = (float)Math.Sqrt(vector.Sum(v => v * v));
        return [.. vector.Select(v => v / length)];
    }

    /// <summary>The words <see cref="Vector"/> reads as others (as the fake-llm.py of the smoke test does).</summary>
    public static readonly IReadOnlyDictionary<string, string> Synonyms = new Dictionary<string, string>
    {
        ["wyrm"] = "dragon",
        ["lindwurm"] = "drache",
        ["hoard"] = "treasure",
    };

    /// <summary>How the server answers the Archivist's requests; by default with <see cref="QuietRound"/>, a valid result.</summary>
    public Func<HttpContext, Task> Archivist { get; set; } = Completion(QuietRound);

    /// <summary>A valid Archivist result with a summary and nothing else.</summary>
    public const string QuietRound =
        """{"round_summary":"A quiet round.","summary_importance":2,"facts":[],"thread_changes":[],"new_cards":[],"card_updates":[],"card_notes":[],"retired_cards":[],"scene_ended":false}""";

    /// <summary>Whether a request is the Archivist's: its schema, in the system message in every JSON mode, asks for a round summary.</summary>
    public static bool IsArchivist(JsonElement body) =>
        body.TryGetProperty("messages", out var messages) && messages.GetArrayLength() > 0
        && (messages[0].GetProperty("content").GetString() ?? "").Contains("\"round_summary\"", StringComparison.Ordinal);

    /// <summary>
    /// Streams the events in order. A <see cref="Task"/> among them is a gate: the stream waits for it (at most 10 s, so nothing
    /// hangs) before sending the next event, so a test can look at what arrived so far.
    /// </summary>
    public static Func<HttpContext, Task> Stream(params object[] events) => async context =>
    {
        context.Response.ContentType = "text/event-stream";
        await context.Response.Body.FlushAsync();
        foreach (var item in events)
        {
            if (item is Task gate)
            {
                await Task.WhenAny(gate, Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted));
                continue;
            }
            var data = item as string ?? JsonSerializer.Serialize(item);
            await context.Response.WriteAsync($"data: {data}\n\n");
            await context.Response.Body.FlushAsync();
        }
    };

    private const string BodyKey = "fake-llm-body";

    /// <summary>The request's JSON body (read before the script runs).</summary>
    public static JsonElement BodyOf(HttpContext context) => (JsonElement)context.Items[BodyKey]!;

    /// <summary>Answers requests whose body matches <paramref name="match"/> with <paramref name="then"/>, all others with <paramref name="otherwise"/>.</summary>
    public static Func<HttpContext, Task> Route(Func<JsonElement, bool> match, Func<HttpContext, Task> then, Func<HttpContext, Task> otherwise) =>
        context => match(BodyOf(context)) ? then(context) : otherwise(context);

    /// <summary>Answers the first request with the first script, the second with the second, and so on; later ones get the last.</summary>
    public static Func<HttpContext, Task> Sequence(params Func<HttpContext, Task>[] scripts)
    {
        var next = -1;
        return context => scripts[Math.Min(Interlocked.Increment(ref next), scripts.Length - 1)](context);
    }

    /// <summary>Runs <paramref name="script"/>, completing <paramref name="aborted"/> if the client gives up the request (it was cancelled).</summary>
    public static Func<HttpContext, Task> NoticeAbort(TaskCompletionSource aborted, Func<HttpContext, Task> script) => context =>
    {
        context.RequestAborted.Register(() => aborted.TrySetResult());
        return script(context);
    };

    /// <summary>Streams a piece of text every <paramref name="interval"/> for <paramref name="total"/>, then finishes: a busy, slow call.</summary>
    public static Func<HttpContext, Task> Trickle(TimeSpan total, TimeSpan interval) => async context =>
    {
        context.Response.ContentType = "text/event-stream";
        var until = DateTime.UtcNow + total;
        while (DateTime.UtcNow < until)
        {
            await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(Delta("more "))}\n\n", context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await Task.Delay(interval, context.RequestAborted);
        }
        await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(Finish())}\n\ndata: [DONE]\n\n", context.RequestAborted);
    };

    /// <summary>
    /// Streams a piece of text every <paramref name="interval"/> for up to 30 s: a model that never stops. <paramref name="pause"/>, if given, is how
    /// long it is silent once, after its first piece.
    /// </summary>
    public static Func<HttpContext, Task> Endless(TimeSpan interval, TimeSpan pause = default) => async context =>
    {
        context.Response.ContentType = "text/event-stream";
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        if (pause > TimeSpan.Zero)
        {
            await Stream(Delta("more "))(context);
            await Task.Delay(pause, context.RequestAborted).ContinueWith(_ => { });
        }
        while (DateTime.UtcNow < until && !context.RequestAborted.IsCancellationRequested)
        {
            await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(Delta("more "))}\n\n", context.RequestAborted).ContinueWith(_ => { });
            await context.Response.Body.FlushAsync(context.RequestAborted).ContinueWith(_ => { });
            await Task.Delay(interval, context.RequestAborted).ContinueWith(_ => { });
        }
    };

    /// <summary>A complete streamed reply with the given text pieces.</summary>
    public static Func<HttpContext, Task> Reply(params string[] pieces) =>
        Stream([.. pieces.Select(Delta), Finish(), Usage(100, 20), "[DONE]"]);

    /// <summary>
    /// Counts the request with <paramref name="probe"/> and holds it until the probe is full (the expected number of
    /// requests are in at once) plus a short grace period in which any request too many would show up, then sends the events.
    /// The count drops before the reply, so the client cannot start its next call while this one still counts.
    /// </summary>
    public static Func<HttpContext, Task> StreamCounted(ConcurrencyProbe probe, params object[] events) => async context =>
    {
        using (probe.Enter())
        {
            await Task.WhenAny(probe.Full, Task.Delay(TimeSpan.FromSeconds(10)));
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        await Stream(events)(context);
    };

    /// <summary>
    /// Sends the events, then drops the connection without finishing the reply (a crashed provider).
    /// The drop waits for <paramref name="drop"/>: aborting discards whatever Kestrel has not yet handed to the socket,
    /// so a test completes it once the client has seen the events (or after a safety timeout, so nothing hangs).
    /// </summary>
    public static Func<HttpContext, Task> StreamThenDrop(Task drop, params object[] events) => async context =>
    {
        await Stream(events)(context);
        await Task.WhenAny(drop, Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted));
        context.Abort();
    };

    /// <summary>Sends the events, then goes silent without closing the connection (a hung provider).</summary>
    public static Func<HttpContext, Task> StreamThenStall(params object[] events) => async context =>
    {
        await Stream(events)(context);
        await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { });
    };

    public static object Finish(string reason = "stop") =>
        new { choices = new[] { new { index = 0, delta = new { content = default(string) }, finish_reason = reason } } };

    public static object Delta(string text) => new { choices = new[] { new { index = 0, delta = new { content = text } } } };

    public static object Usage(int prompt, int completion) =>
        new { choices = Array.Empty<object>(), usage = new { prompt_tokens = prompt, completion_tokens = completion, total_tokens = prompt + completion } };

    public static object StreamError(string message) => new { error = new { code = 500, message, type = "server_error" } };

    /// <summary>A delta of a reasoning model's thinking (<c>reasoning_content</c>), sent before its reply.</summary>
    public static object Reasoning(string text) => new { choices = new[] { new { index = 0, delta = new { reasoning_content = text } } } };

    /// <summary>A delta naming the model that answered, as servers put it into every chunk.</summary>
    public static object DeltaFrom(string model, string text) => new { model, choices = new[] { new { index = 0, delta = new { content = text } } } };

    /// <summary>Usage with reasoning tokens counted apart (<c>completion_tokens_details.reasoning_tokens</c>).</summary>
    public static object UsageWithReasoning(int prompt, int completion, int reasoning) => new
    {
        choices = Array.Empty<object>(),
        usage = new { prompt_tokens = prompt, completion_tokens = completion, total_tokens = prompt + completion, completion_tokens_details = new { reasoning_tokens = reasoning } },
    };

    /// <summary>Sends <paramref name="text"/> as the whole event stream, as it is (e.g. named <c>event: error</c> blocks).</summary>
    public static Func<HttpContext, Task> RawStream(string text) => async context =>
    {
        context.Response.ContentType = "text/event-stream";
        await context.Response.WriteAsync(text);
    };

    /// <summary>
    /// A non-streamed completion (HTTP 200 JSON) with <paramref name="content"/>, as a JSON chat gets it. <paramref name="usage"/> false
    /// leaves the usage out; <paramref name="reasoning"/> is a reasoning model's thinking.
    /// </summary>
    public static Func<HttpContext, Task> Completion(string content, string finish = "stop", string model = "fake-7b", bool usage = true,
        string? reasoning = null) => async context =>
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = "chatcmpl-1",
            ["object"] = "chat.completion",
            ["model"] = model,
            ["choices"] = new[] { new { index = 0, message = new { role = "assistant", content, reasoning_content = reasoning }, finish_reason = finish } },
        };
        if (usage)
        {
            body["usage"] = new { prompt_tokens = 50, completion_tokens = 10, total_tokens = 60 };
        }
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(body));
    };

    /// <summary>The <c>response_format.type</c> of a request, or null without one.</summary>
    public static string? ResponseFormatOf(JsonElement body) =>
        body.TryGetProperty("response_format", out var format) ? format.GetProperty("type").GetString() : null;

    /// <summary>LM Studio's answer to a <c>response_format</c> type it does not support (it takes only json_schema and text).</summary>
    public static Func<HttpContext, Task> RejectResponseFormat() =>
        HttpError(400, """{"error":"'response_format.type' must be 'json_schema' or 'text'"}""");

    /// <summary>Which parameters cap a request's reply (<c>max_tokens</c>, <c>max_completion_tokens</c>), comma-separated; null without a cap.</summary>
    public static string? TokenCapOf(JsonElement body) =>
        string.Join(",", new[] { "max_tokens", "max_completion_tokens" }.Where(p => body.TryGetProperty(p, out _))) is { Length: > 0 } sent ? sent : null;

    /// <summary>How OpenAI is reported to refuse a parameter its model does not take (#82); <paramref name="use"/> is the one it names instead.</summary>
    public static Func<HttpContext, Task> RejectParameter(string parameter, string use) => HttpError(400,
        $$$"""{"error":{"message":"Unsupported parameter: '{{{parameter}}}' is not supported with this model. Use '{{{use}}}' instead.","type":"invalid_request_error","param":"{{{parameter}}}","code":"unsupported_parameter"}}""");

    /// <summary>A model that refuses <c>max_tokens</c>, as OpenAI's o-series and GPT-5 are reported to (#82), and answers every other request with <paramref name="script"/>.</summary>
    public static Func<HttpContext, Task> RefusingMaxTokens(Func<HttpContext, Task> script) =>
        Route(body => body.TryGetProperty("max_tokens", out _), RejectParameter("max_tokens", "max_completion_tokens"), script);

    /// <summary>A model that refuses both parameters, whichever a request has.</summary>
    public static Func<HttpContext, Task> RefusingEveryCap(Func<HttpContext, Task> script) =>
        RefusingMaxTokens(Route(body => TokenCapOf(body) is not null, RejectParameter("max_completion_tokens", "max_tokens"), script));

    /// <summary>
    /// Anthropic's OpenAI-compatible API as measured on 2026-12-23 (#86): it enforces a <c>json_schema</c>, but refuses one with an integer's
    /// <c>minimum</c> or <c>maximum</c> or an array's <c>maxItems</c>, naming only the first kind it meets, and takes no <c>json_object</c>. Every other
    /// request gets <paramref name="script"/>.
    /// </summary>
    public static Func<HttpContext, Task> LikeAnthropic(Func<HttpContext, Task> script) => context =>
        (ResponseFormatOf(BodyOf(context)) == "json_object" ? "response_format.type: Input should be 'json_schema'" : BoundsRefusalOf(BodyOf(context))) is { } refusal
            ? HttpError(400, AnthropicError(refusal))(context)
            : script(context);

    /// <summary>Anthropic's error body around <paramref name="message"/>.</summary>
    public static string AnthropicError(string message) =>
        $$$"""{"error":{"code":"invalid_request_error","message":"{{{message}}}","type":"invalid_request_error","param":null}}""";

    /// <summary>What Anthropic says to the bounds of a request's <c>response_format</c> schema; null when it has none (or there is no schema).</summary>
    public static string? BoundsRefusalOf(JsonElement body)
    {
        if (ResponseFormatOf(body) != "json_schema")
        {
            return null;
        }
        var schemas = SchemasIn(SentSchemaOf(body)).ToList();
        var integer = schemas.Where(s => s.GetProperty("type").GetString() == "integer")
            .Select(s => new[] { "maximum", "minimum" }.Where(k => s.TryGetProperty(k, out _)).ToList()).FirstOrDefault(k => k.Count > 0);
        return integer is { Count: 2 } ? "response_format.json_schema.schema: For 'integer' type, properties maximum, minimum are not supported"
            : integer is { Count: 1 } ? $"response_format.json_schema.schema: For 'integer' type, property '{integer[0]}' is not supported"
            : schemas.Exists(s => s.TryGetProperty("maxItems", out _)) ? "response_format.json_schema.schema: For 'array' type, property 'maxItems' is not supported"
            : null;
    }

    /// <summary>The schema in a request's <c>response_format</c>.</summary>
    public static JsonElement SentSchemaOf(JsonElement body) => body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");

    /// <summary>A schema and every schema in it: its properties' and its items'.</summary>
    private static IEnumerable<JsonElement> SchemasIn(JsonElement schema) =>
        new[] { schema }
            .Concat(schema.TryGetProperty("properties", out var properties) ? properties.EnumerateObject().SelectMany(p => SchemasIn(p.Value)) : [])
            .Concat(schema.TryGetProperty("items", out var items) ? SchemasIn(items) : []);

    /// <summary>
    /// A model that thinks for <paramref name="tokens"/> tokens before it writes, hidden as OpenAI hides it (only the usage tells): a request whose
    /// cap leaves nothing after that gets an empty reply that ends with <c>length</c>, every other one <paramref name="script"/>.
    /// </summary>
    public static Func<HttpContext, Task> Thinking(int tokens, Func<HttpContext, Task> script) => async context =>
    {
        var body = BodyOf(context);
        if (TokenCapOf(body) is not { } parameter || (body.GetProperty(parameter).GetInt32() is var cap && cap > tokens))
        {
            await script(context);
            return;
        }
        if (body.GetProperty("stream").GetBoolean())
        {
            await Stream(Finish("length"), UsageWithReasoning(100, cap, cap), "[DONE]")(context);
            return;
        }
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            model = "fake-7b",
            choices = new[] { new { index = 0, message = new { role = "assistant", content = "" }, finish_reason = "length" } },
            usage = new { prompt_tokens = 100, completion_tokens = cap, total_tokens = 100 + cap, completion_tokens_details = new { reasoning_tokens = cap } },
        }));
    };

    /// <summary>Drops the connection before any response (a provider that crashes as the request arrives): <c>connection_failed</c>.</summary>
    public static Func<HttpContext, Task> Refuse() => context =>
    {
        context.Abort();
        return Task.CompletedTask;
    };

    /// <summary>
    /// The ways a provider fails, each scripted, with the error code LlmClient (or the DM's work) reports for it and whether the DM
    /// retries it by itself (#11): transient failures are, deterministic ones (HTTP 4xx other than 429) are not.
    /// </summary>
    public static Func<HttpContext, Task> Failing(string how) => how switch
    {
        "http_500" => HttpError(500, """{"error":{"message":"model not loaded"}}"""),
        "http_503" => HttpError(503, "Service Unavailable"),
        "http_429" => HttpError(429, """{"error":{"message":"slow down"}}"""),
        "http_429_quota" => HttpError(429, """{"error":{"message":"You exceeded your current quota.","type":"insufficient_quota","code":"insufficient_quota"}}"""),
        "http_408" => HttpError(408, "Request Timeout"),
        "http_400" => HttpError(400, """{"error":{"message":"bad request"}}"""),
        "http_401" => HttpError(401, """{"error":{"message":"invalid api key"}}"""),
        "http_404" => HttpError(404, """{"error":{"message":"no such model"}}"""),
        "error_in_200_stream" => Stream(Delta("Partial "), StreamError("context size exceeded")),
        "refused" => Refuse(),
        "cut_off" => Stream(Delta("Partial ")),
        // The drop waits per request (a gate made with the script would long be over), so the text reaches the client before it.
        "dropped_mid_stream" => context => StreamThenDrop(Task.Delay(TimeSpan.FromMilliseconds(200)), Delta("Partial "))(context),
        "not_a_stream" => HttpError(200, """{"choices":[]}"""),
        "unreadable_event" => Stream(Delta("Partial "), "{not json"),
        "stalls" => StreamThenStall(Delta("Partial ")),
        "empty" => Stream(Finish(), "[DONE]"),
        // A reasoning model that spent its whole token cap thinking: no text, cut off by max_tokens.
        "empty_cut_off" => Stream(Finish("length"), "[DONE]"),
        // Busy past the whole-call cap (needs a cap of a few seconds). It pauses once for longer than the idle timeout of "stalls", as any
        // provider may on a loaded machine (#138): with IdleTimeoutFor only the cap can end it.
        "past_the_call_cap" => Endless(TimeSpan.FromMilliseconds(200), pause: TimeSpan.FromSeconds(1.5)),
        // LM Studio's streamed context overflow: an HTTP 200 stream with one named error event and no [DONE].
        "context_overflow_in_stream" => RawStream(ContextOverflowEvent),
        _ => throw new ArgumentOutOfRangeException(nameof(how)),
    };

    /// <summary>
    /// The <c>GhostQuill:LlmIdleTimeout</c> for a test of <see cref="Failing"/>: a second for <c>stalls</c>, which it is to end, and out of the way for
    /// every other failure. A fake provider on a loaded machine may well pause for a second, and a pause that ends the call is a transient failure
    /// (#138): the DM would try again and the test see another failure than the one it asked for.
    /// </summary>
    public static string IdleTimeoutFor(string how) => how == "stalls" ? "00:00:01" : "00:01:00";

    /// <summary>Every transient failure the DM retries once by itself, with its error code (needs <see cref="IdleTimeoutFor"/>).</summary>
    public static TheoryData<string, string> TransientFailures() => new()
    {
        { "http_500", "http_error" },
        { "http_503", "http_error" },
        { "http_429", "http_error" },
        { "http_408", "http_error" },
        { "error_in_200_stream", "provider_error" },
        { "refused", "connection_failed" },
        { "cut_off", "connection_lost" },
        { "dropped_mid_stream", "connection_lost" },
        { "not_a_stream", "malformed_stream" },
        { "unreadable_event", "malformed_stream" },
        { "stalls", "timeout" },
        { "empty", "empty_reply" },
    };

    /// <summary>
    /// Failures that would fail the same way again, so the DM does not retry them (<c>past_the_call_cap</c> needs a call cap of a few
    /// seconds and <see cref="IdleTimeoutFor"/>): a retry would only double the wait.
    /// </summary>
    public static TheoryData<string, string> DeterministicFailures() => new()
    {
        { "http_400", "http_error" },
        { "http_401", "http_error" },
        { "http_404", "http_error" },
        { "http_429_quota", "http_error" },
        { "empty_cut_off", "empty_reply_cut_off" },
        { "past_the_call_cap", "timeout" },
        { "context_overflow_in_stream", "context_overflow" },
    };

    /// <summary>LM Studio's streamed context overflow, verbatim but for the numbers (docs/research/local-llm-servers.md, A5).</summary>
    public const string ContextOverflowEvent =
        "event: error\n"
        + """data: {"error":{"message":"Engine protocol predict request returned 400: {\"error\":{\"code\":400,\"message\":\"request (141415 tokens) exceeds the available context size (131072 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":141415,\"n_ctx\":131072}}"},"message":"Engine protocol predict request returned 400"}"""
        + "\n\n";

    public static Func<HttpContext, Task> HttpError(int status, string body, string? retryAfter = null) => async context =>
    {
        context.Response.StatusCode = status;
        if (retryAfter is not null)
        {
            context.Response.Headers.RetryAfter = retryAfter;
        }
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(body);
    };

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
