using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Jint;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// Servers that enforce a JSON schema but refuse its number bounds (#86, ADR-0020; measured with Anthropic's OpenAI-compatible API): the JSON chat
/// is repeated once, still as a strict <c>json_schema</c>, without <c>minimum</c>, <c>maximum</c> and <c>maxItems</c>. The prompt and the check keep them.
/// </summary>
public sealed class SchemaBoundsTests : IAsyncDisposable
{
    private static readonly JsonSchema Schema = JsonSchema.Object(
        ("mood", JsonSchema.Enum("How the scene feels.", "calm", "grim")),
        ("roll", JsonSchema.Integer("A die roll.", 1, 10)),
        ("tags", JsonSchema.Array(JsonSchema.String(), maxItems: 2)));

    /// <summary><see cref="Schema"/> as a server that refuses the bounds gets it.</summary>
    private const string Unbounded =
        """{"type":"object","properties":{"mood":{"type":"string","description":"How the scene feels.","enum":["calm","grim"]},"roll":{"type":"integer","description":"A die roll."},"tags":{"type":"array","items":{"type":"string"}}},"required":["mood","roll","tags"],"additionalProperties":false}""";

    private static readonly JsonTypeInfo<Verdict> VerdictInfo = (JsonTypeInfo<Verdict>)JsonSerializerOptions.Web.GetTypeInfo(typeof(Verdict));

    private const string Valid = """{"mood":"grim","roll":4,"tags":["bridge"]}""";
    private const string OutOfBounds = """{"mood":"grim","roll":42,"tags":["bridge"]}""";

    private const string IntegerRefusal = "response_format.json_schema.schema: For 'integer' type, properties maximum, minimum are not supported";

    private readonly TestApp _app = new();
    private FakeLlmServer? _llm;
    private HttpClient? _admin;
    private long _providerId;

    public async ValueTask DisposeAsync()
    {
        if (_llm is not null)
        {
            await _llm.DisposeAsync();
        }
        _app.Dispose();
    }

    private async Task<FakeLlmServer> Server(Func<HttpContext, Task> script, int maxParallel = 4)
    {
        _llm = await FakeLlmServer.StartAsync(script);
        (_admin, _) = await _app.Admin();
        var created = await _admin.PostAsJsonAsync("/api/admin/providers", new { name = "fake", baseUrl = _llm.BaseUrl, narrationModel = "fake-7b", maxParallel });
        _providerId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        return _llm;
    }

    private LlmGateway Gateway => _app.Services.GetRequiredService<LlmGateway>();

    private LlmTarget Target(string model) => new(_providerId, new LlmEndpoint(_llm!.BaseUrl, null, model), "fake");

    private Task<JsonChatResult<Verdict>> Chat(string model = "fake-7b", JsonSchema? schema = null) =>
        Gateway.ChatJsonAsync(Target(model), LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Archivist), "en", [new("user", "The bridge collapses.")],
            schema ?? Schema, VerdictInfo, maxTokens: 500);

    /// <summary>What a request asked for: the cap's parameter if it is not <c>max_tokens</c>, the mode, and whether the schema had bounds.</summary>
    private static string Asked(CapturedRequest request)
    {
        var mode = ResponseFormatOf(request.Body) ?? "prompt";
        return (TokenCapOf(request.Body) == "max_completion_tokens" ? "new cap, " : "")
            + (mode == "json_schema" ? BoundsRefusalOf(request.Body) is null ? "unbounded" : "bounded" : mode);
    }

    private static IEnumerable<string> Asked(FakeLlmServer llm) => llm.Requests.Select(Asked);

    private async Task<IEnumerable<string>> Outcomes(int count) => (await _admin!.WaitForCallsAsync(null, count)).Select(c => c.Outcome);

    [Fact]
    public async Task A_refused_schema_is_sent_once_more_without_its_bounds_and_later_chats_send_it_so_at_once()
    {
        var llm = await Server(LikeAnthropic(Completion(Valid)));

        var first = await Chat();
        var second = await Chat();

        Assert.Equal(("json_schema", false, "json_schema", 4), (first.Mode, first.Retried, second.Mode, first.Value.Roll));
        Assert.Equal(["bounded", "unbounded", "unbounded"], Asked(llm));
        // Still strict, with the enum, every property required and no others; only the three bounds are gone.
        var format = llm.Requests[1].Body.GetProperty("response_format").GetProperty("json_schema");
        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.Equal(Unbounded, format.GetProperty("schema").GetRawText());
        // The rest of the request is the same: the schema in the system message keeps its bounds.
        var messages = llm.Requests[0].Body.GetProperty("messages").GetRawText();
        Assert.All(llm.Requests, r => Assert.Equal(messages, r.Body.GetProperty("messages").GetRawText()));
        Assert.Contains(Schema.ToJson(), llm.Requests[1].Body.GetProperty("messages")[0].GetProperty("content").GetString());
        // What the admin sees of the refused try: an outcome of its own, the server's words and no tokens.
        var calls = await _admin!.WaitForCallsAsync(null, 3);
        Assert.Equal([("json_schema", false, "schema_bounds_unsupported"), ("json_schema", false, "ok"), ("json_schema", false, "ok")],
            calls.Select(c => (c.JsonMode!, c.Retry, c.Outcome)));
        var refused = await _admin!.CallOk(calls[0].Id);
        Assert.Equal((400, $"HTTP 400: {IntegerRefusal}", null, null), (refused.HttpStatus, refused.Error, refused.Call.PromptTokens, refused.Call.CompletionTokens));
        // Remembered per model: another one is sent the bounds again.
        await Chat("other-model");
        Assert.Equal("bounded", Asked(llm.Requests[3]));
    }

    [Fact]
    public async Task A_reply_out_of_bounds_gets_the_usual_retry_also_without_them()
    {
        var llm = await Server(LikeAnthropic(Sequence(Completion(OutOfBounds), Completion(Valid))));

        var result = await Chat();

        Assert.Equal((true, 4), (result.Retried, result.Value.Roll));
        Assert.Equal(["bounded", "unbounded", "unbounded"], Asked(llm));
        Assert.Contains("$.roll: 42 is above the maximum 10.", llm.Requests[2].Body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        Assert.Equal(["schema_bounds_unsupported", "invalid_json_reply", "ok"], await Outcomes(3));
    }

    [Theory]
    [InlineData(400, """{"error":{"code":"invalid_request_error","message":"response_format.json_schema.schema: For 'integer' type, property 'minimum' is not supported","type":"invalid_request_error","param":null}}""")]
    [InlineData(400, """{"error":{"code":"invalid_request_error","message":"response_format.json_schema.schema: For 'array' type, property 'maxItems' is not supported","type":"invalid_request_error","param":null}}""")]
    [InlineData(400, """{"error":{"message":"Invalid schema for response_format 'reply': In context=('properties', 'roll'), 'minimum' is not permitted.","type":"invalid_request_error","param":"response_format","code":null}}""")]
    [InlineData(422, """{"detail":"The JSON schema has a keyword this server does not know."}""")]
    public async Task Any_refusal_of_the_schema_is_a_reason_whatever_server_and_words(int status, string refusal)
    {
        var llm = await Server(Route(body => BoundsRefusalOf(body) is not null, HttpError(status, refusal), Completion(Valid)));

        Assert.Equal("json_schema", (await Chat()).Mode);

        Assert.Equal(["bounded", "unbounded"], Asked(llm));
    }

    [Fact]
    public async Task A_schema_refused_without_bounds_too_fails_as_invalid_schema_steps_down_nothing_and_nothing_is_remembered()
    {
        var llm = await Server(Route(body => ResponseFormatOf(body) == "json_schema",
            context => HttpError(400, AnthropicError(BoundsRefusalOf(BodyOf(context)) ?? "response_format.json_schema.schema: No."))(context), Completion(Valid)));

        var first = await Assert.ThrowsAsync<LlmException>(() => Chat());
        await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal((LlmErrors.InvalidSchema, 400, "HTTP 400: response_format.json_schema.schema: No."), (first.Code, first.Status, first.Message));
        Assert.Equal(["bounded", "unbounded", "bounded", "unbounded"], Asked(llm));
        Assert.Equal(["schema_bounds_unsupported", "invalid_schema", "schema_bounds_unsupported", "invalid_schema"], await Outcomes(4));
    }

    [Fact]
    public async Task A_schema_that_has_no_bounds_is_not_repeated()
    {
        var llm = await Server(HttpError(400, AnthropicError("response_format.json_schema.schema: No.")));
        var schema = JsonSchema.Object(("mood", JsonSchema.Enum(null, "calm", "grim")), ("roll", JsonSchema.Integer()), ("tags", JsonSchema.Array(JsonSchema.String())));

        Assert.Equal(LlmErrors.InvalidSchema, (await Assert.ThrowsAsync<LlmException>(() => Chat(schema: schema))).Code);

        Assert.Single(llm.Requests);
        Assert.Equal(["invalid_schema"], await Outcomes(1));
    }

    [Theory]
    [InlineData("""{"error":{"message":"bad request"}}""")]
    [InlineData("""{"error":{"message":"Unknown parameter: 'response_format.json_schema.strictness'."}}""")]
    public async Task An_http_400_about_something_else_is_left_as_it_is(string body)
    {
        var llm = await Server(HttpError(400, body));

        Assert.Equal(LlmErrors.HttpError, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Code);

        Assert.Equal(["bounded"], Asked(llm));
    }

    /// <summary>A server that checks a request in this order and refuses the first thing it does not take: <c>max_tokens</c>, the bounds, <c>json_schema</c>.</summary>
    private static Func<HttpContext, Task> Refusing(string order)
    {
        var script = Completion(Valid);
        foreach (var check in order.Split(' ').Reverse())
        {
            script = check switch
            {
                "cap" => RefusingMaxTokens(script),
                "bounds" => Route(body => BoundsRefusalOf(body) is not null, HttpError(400, AnthropicError(IntegerRefusal)), script),
                _ => Route(body => ResponseFormatOf(body) == "json_schema", RejectResponseFormat(), script),
            };
        }
        return script;
    }

    [Theory]
    [InlineData("cap bounds", "bounded; new cap, bounded; new cap, unbounded", "new cap, unbounded")]
    [InlineData("bounds cap", "bounded; unbounded; new cap, unbounded", "new cap, unbounded")]
    [InlineData("cap bounds mode", "bounded; new cap, bounded; new cap, unbounded; new cap, json_object", "new cap, json_object")]
    [InlineData("bounds cap mode", "bounded; unbounded; new cap, unbounded; new cap, json_object", "new cap, json_object")]
    [InlineData("bounds mode cap", "bounded; unbounded; json_object; new cap, json_object", "new cap, json_object")]
    [InlineData("mode bounds cap", "bounded; json_object; new cap, json_object", "new cap, json_object")]
    public async Task The_bounds_the_token_caps_parameter_and_the_mode_are_found_in_any_order(string order, string asked, string later)
    {
        var llm = await Server(Refusing(order));

        await Chat();
        await Chat();

        Assert.Equal([.. asked.Split("; "), later], Asked(llm));
        // Each refusal under its own name, whatever came before it.
        string[] expected = [.. order.Split(' ').Where(c => c != "bounds" || !order.StartsWith("mode", StringComparison.Ordinal)).Select(c => c switch
        {
            "cap" => "token_cap_unsupported",
            "bounds" => "schema_bounds_unsupported",
            _ => "json_mode_unsupported",
        }), "ok", "ok"];
        Assert.Equal(expected, await Outcomes(expected.Length));
    }

    [Fact]
    public async Task A_repeated_call_that_fails_otherwise_remembers_nothing_and_an_unusable_reply_does()
    {
        var llm = await Server(LikeAnthropic(Sequence(Failing("http_500"), Completion("""{"mood":"grim","ro""", finish: "length"), Completion(Valid))));

        Assert.Equal(500, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Status);
        // Answered, though of no use: the server took the schema.
        Assert.Equal(LlmErrors.ReplyCutOff, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Code);
        await Chat();

        Assert.Equal(["bounded", "unbounded", "bounded", "unbounded", "unbounded"], Asked(llm));
    }

    [Fact]
    public async Task A_schema_refused_after_it_was_remembered_without_bounds_fails_at_once_and_stays_so()
    {
        // Another server behind the same address, e.g. a proxy whose model was switched. It would refuse the bounds' schema too: that one asks for more.
        var llm = await Server(LikeAnthropic(Completion(Valid)));
        await Chat();
        llm.Script = HttpError(400, AnthropicError("response_format.json_schema.schema: No."));

        Assert.Equal(LlmErrors.InvalidSchema, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Code);
        llm.Script = Completion(Valid);
        await Chat();

        Assert.Equal(["bounded", "unbounded", "unbounded", "unbounded"], Asked(llm));
    }

    [Fact]
    public async Task Bounds_refused_only_on_the_retry_are_dropped_there()
    {
        // Two servers behind one address: the first call's took the bounds.
        var llm = await Server(Sequence(Completion(OutOfBounds), LikeAnthropic(Completion(Valid))));

        Assert.True((await Chat()).Retried);
        await Chat();

        Assert.Equal(["bounded", "bounded", "unbounded", "unbounded"], Asked(llm));
        Assert.Equal([(false, "invalid_json_reply"), (true, "schema_bounds_unsupported"), (true, "ok"), (false, "ok")],
            (await _admin!.WaitForCallsAsync(null, 4)).Select(c => (c.Retry, c.Outcome)));
    }

    [Fact]
    public async Task Bounds_refused_on_the_retry_and_again_without_them_fail_as_invalid_schema_and_nothing_is_remembered()
    {
        var refuse = HttpError(400, AnthropicError("response_format.json_schema.schema: No."));
        var llm = await Server(Sequence(Completion(OutOfBounds), refuse, refuse, Completion(Valid)));

        Assert.Equal(LlmErrors.InvalidSchema, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Code);
        await Chat();

        Assert.Equal(["bounded", "bounded", "unbounded", "bounded"], Asked(llm));
        Assert.Equal([(false, "invalid_json_reply"), (true, "schema_bounds_unsupported"), (true, "invalid_schema"), (false, "ok")],
            (await _admin!.WaitForCallsAsync(null, 4)).Select(c => (c.Retry, c.Outcome)));
    }

    [Fact]
    public async Task Chats_refused_at_the_same_time_are_each_repeated_once()
    {
        var bothIn = new TaskCompletionSource();
        var waiting = 0;
        var refuse = HttpError(400, AnthropicError(IntegerRefusal));
        var llm = await Server(Route(body => BoundsRefusalOf(body) is not null, async context =>
        {
            if (Interlocked.Increment(ref waiting) == 2)
            {
                bothIn.TrySetResult();
            }
            await bothIn.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await refuse(context);
        }, Completion(Valid)));

        await Task.WhenAll(Chat(), Chat());
        await Chat();

        Assert.Equal(["bounded", "bounded", "unbounded", "unbounded", "unbounded"], Asked(llm));
    }

    [Fact]
    public async Task The_wait_in_the_queue_counts_for_the_refused_call_only()
    {
        var release = new TaskCompletionSource();
        var busy = new TaskCompletionSource();
        await Server(Route(body => body.GetProperty("model").GetString() == "slow", async context =>
        {
            busy.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Completion(Valid)(context);
        }, LikeAnthropic(Completion(Valid))), maxParallel: 1);

        var slow = Chat("slow");
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = Chat();
        await Task.Delay(200);
        release.SetResult();
        await Task.WhenAll(slow, queued);

        var calls = (await _admin!.WaitForCallsAsync(null, 3)).Where(c => c.RequestedModel == "fake-7b").ToList();
        Assert.Equal(["schema_bounds_unsupported", "ok"], calls.Select(c => c.Outcome));
        Assert.InRange((await _admin!.CallOk(calls[0].Id)).QueuedMs, 100, 60_000);
        Assert.Equal(0, (await _admin!.CallOk(calls[1].Id)).QueuedMs);
    }

    [Fact]
    public async Task The_providers_structured_output_test_passes()
    {
        var llm = await Server(LikeAnthropic(Completion("""{"greeting":"Hi","mood":"calm","roll":3}""")));

        var response = await _admin!.PostAsync($"/api/admin/providers/{_providerId}/test-json", null);

        var result = (await response.Content.ReadFromJsonAsync<JsonTestRow>())!;
        Assert.Equal((null, "json_schema", false), (result.Error, result.Mode, result.Retried));
        Assert.Equal(["bounded", "unbounded"], Asked(llm));
    }

    [Fact]
    public async Task The_archivist_remembers_rounds_and_still_drops_what_is_out_of_bounds()
    {
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The tide turns."), Reply("Round one."), Reply("Round two.")));
        table.Llm.Archivist = LikeAnthropic(Completion(Json(new
        {
            round_summary = "The tide turned.",
            summary_importance = 4,
            facts = new object[]
            {
                new { text = "The bell drowned.", importance = 5, visibility = "public", entities = new[] { "bell" } },
                new { text = "Too important.", importance = 11, visibility = "public", entities = Array.Empty<string>() },
            },
            thread_changes = Array.Empty<object>(), new_cards = Array.Empty<object>(), card_updates = Array.Empty<object>(),
            card_notes = Array.Empty<object>(), retired_cards = Array.Empty<object>(), scene_ended = false,
        })));

        await table.StartOk();
        await table.WaitForOpeningAsync();
        await table.ActOk(table.Bob, 1, "Mira looks.");
        await table.WaitForPhaseAsync(2, "players");
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        await table.ActOk(table.Bob, 2, "Mira listens.");
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 1);

        // Round 0's pass finds it out, round 1's starts there. Neither needed the retry: the server drops the importance of 11 itself.
        Assert.Equal(["bounded", "unbounded", "unbounded"], table.Llm.ArchivistRequests.Select(Asked));
        Assert.Equal([1, 1], memory.Rounds.Select(r => r.Dropped));
        Assert.Equal(["The bell drowned.", "The bell drowned."], memory.Memories.Where(m => m.Kind == "fact").Select(m => m.Text));
        var sent = SentSchemaOf(table.Llm.ArchivistRequests[1].Body).GetRawText();
        Assert.Contains("\"enum\":[\"public\",\"dm_only\"]", sent);
        Assert.Contains("\"enum\":[\"open\",\"update\",\"resolve\"]", sent);
        Assert.All(["\"minimum\"", "\"maximum\"", "\"maxItems\""], bound => Assert.DoesNotContain(bound, sent));
        var system = table.Llm.ArchivistRequests[1].Body.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.All(["\"minimum\":1", "\"maximum\":10", "\"maxItems\":12"], bound => Assert.Contains(bound, system));
    }

    [Theory]
    [InlineData("en", "schema bounds not supported")]
    [InlineData("de", "Grenzen im JSON-Schema nicht unterstützt")]
    public void The_call_log_shows_the_refused_try_in_the_ui_language_and_not_as_a_failure(string language, string text)
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        engine.Execute(BrowserModules.FakeDom);
        engine.SetValue("dictionary", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", $"{language}.json")));
        engine.SetValue("lang", language);
        engine.SetValue("page",
            """
            {"adventureId":null,"retentionDays":30,"next":null,"calls":[{"id":1,"at":"2026-12-23T10:00:00Z","purpose":"archivist","requestedModel":"m",
            "jsonMode":"json_schema","latencyMs":5,"outcome":"schema_bounds_unsupported"}]}
            """);
        engine.Execute(
            """
            globalThis.Intl = {
              NumberFormat: class { format(n) { return String(n); } },
              DateTimeFormat: class { format(d) { return d.toISOString(); } },
            };
            globalThis.document.documentElement = {};
            Object.getPrototypeOf(document.createElement('x')).addEventListener = () => {};
            globalThis.fetch = async (url) => ({
              status: 200, ok: true, headers: { get: () => 'application/json' },
              json: async () => JSON.parse(url.startsWith('i18n/') ? dictionary : page),
            });
            """);
        engine.Modules.Add("harness",
            """
            import { setLanguage } from './js/i18n.js';
            import { callLogView } from './js/views/calls.js';
            export const shown = setLanguage(lang).then(async () => (await callLogView({}, null)).html());
            """);

        var html = engine.Modules.Import("harness").Get("shown").UnwrapIfPromise().AsString();

        Assert.Contains($"<span class=\"badge badge-pending\">{text}</span>", html);
    }
}
