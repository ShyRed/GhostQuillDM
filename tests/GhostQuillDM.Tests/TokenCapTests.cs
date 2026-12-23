using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Models that refuse <c>max_tokens</c> (#82, ADR-0020; reported of OpenAI's o-series and GPT-5): the call is repeated once with
/// <c>max_completion_tokens</c>, streamed or JSON, and the parameter that works is remembered per provider, base URL and model.
/// </summary>
public sealed class TokenCapTests : IAsyncDisposable
{
    private const string Old = "max_tokens";
    private const string New = "max_completion_tokens";

    private static readonly JsonSchema Schema = JsonSchema.Object(
        ("mood", JsonSchema.Enum("How the scene feels.", "calm", "grim")),
        ("roll", JsonSchema.Integer("A die roll.", 1, 10)),
        ("tags", JsonSchema.Array(JsonSchema.String(), maxItems: 2)));

    private static readonly JsonTypeInfo<Verdict> VerdictInfo = (JsonTypeInfo<Verdict>)JsonSerializerOptions.Web.GetTypeInfo(typeof(Verdict));

    private const string Valid = """{"mood":"grim","roll":4,"tags":["bridge"]}""";
    private const string Greeting = """{"greeting":"Hi","mood":"calm","roll":3}""";

    private TestApp _app = new();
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

    /// <summary>Another app with <paramref name="dmMaxTokens"/> as <c>GhostQuill:DmMaxTokens</c>.</summary>
    private void WithDmMaxTokens(int dmMaxTokens)
    {
        _app.Dispose();
        _app = new TestApp(settings: new Dictionary<string, string> { ["GhostQuill:DmMaxTokens"] = $"{dmMaxTokens}" });
    }

    private async Task<FakeLlmServer> Server(Func<HttpContext, Task> script)
    {
        _llm = await FakeLlmServer.StartAsync(script);
        (_admin, _) = await _app.Admin();
        var created = await _admin.PostAsJsonAsync("/api/admin/providers", Provider(_llm.BaseUrl));
        _providerId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        return _llm;
    }

    private static object Provider(string baseUrl, string model = "fake-7b", int contextSize = 16384, int? utilityContextSize = null) =>
        new { name = "fake", baseUrl, narrationModel = model, contextSize, utilityContextSize, maxParallel = 4 };

    private async Task Save(object provider) =>
        (await _admin!.PutAsJsonAsync($"/api/admin/providers/{_providerId}", provider)).EnsureSuccessStatusCode();

    private LlmGateway Gateway => _app.Services.GetRequiredService<LlmGateway>();

    private LlmTarget Target(string model) => new(_providerId, new LlmEndpoint(_llm!.BaseUrl, null, model), "fake");

    private async Task<string> Stream(string model = "fake-7b", int? maxTokens = 500, TimeSpan? timeout = null)
    {
        var text = new StringBuilder();
        await foreach (var item in Gateway.StreamChatAsync(Target(model), LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.DmTurn),
            [new("user", "Hello")], maxTokens, timeout))
        {
            text.Append((item as LlmTextDelta)?.Text);
        }
        return text.ToString();
    }

    private Task<JsonChatResult<Verdict>> Json(string model = "fake-7b") =>
        Gateway.ChatJsonAsync(Target(model), LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Archivist), "en", [new("user", "The bridge collapses.")],
            Schema, VerdictInfo, maxTokens: 500);

    private static IEnumerable<string?> Caps(FakeLlmServer llm) => llm.Requests.Select(r => TokenCapOf(r.Body));

    private static Func<HttpContext, Task> StreamOrJson(string json) =>
        Route(body => body.GetProperty("stream").GetBoolean(), Reply("Hi"), Completion(json));

    [Fact]
    public async Task An_adventure_starts_with_a_model_that_refuses_max_tokens()
    {
        await using var table = await Table.CreateAsync(_app, RefusingMaxTokens(Sequence(Reply("The bible."), Reply("The tide turns."))));
        table.Llm.Archivist = RefusingMaxTokens(Completion(QuietRound));

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("active", null), (settled.State, settled.StartFailure));
        // The bible's first try is refused and repeated as it was but for the parameter; the opening goes straight to the right one.
        Assert.Equal([Old, New, New], Caps(table.Llm));
        var (refused, repeated) = (table.Llm.Requests[0].Body, table.Llm.Requests[1].Body);
        Assert.Equal((2048, 2048), (refused.GetProperty(Old).GetInt32(), repeated.GetProperty(New).GetInt32()));
        Assert.Equal(refused.GetProperty("messages").GetRawText(), repeated.GetProperty("messages").GetRawText());
        // The first action makes the opening final, which starts its Archivist call.
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        // The refusal is no failed try of the DM's: nothing was retried by ADR-0018's rules.
        var calls = (await table.Admin.WaitForCallsAsync(table.Id, 5)).Where(c => c.Purpose != "archivist").ToList();
        Assert.Equal([("bible", false, "token_cap_unsupported"), ("bible", false, "ok"), ("opening", false, "ok"), ("dm_turn", false, "ok")],
            calls.Select(c => (c.Purpose, c.Retry, c.Outcome)));
        // What the admin sees of the refused try: the server's own words, and no tokens.
        var entry = await table.Admin.CallOk(calls[0].Id);
        Assert.Equal((400, 2048, null, null), (entry.HttpStatus, entry.MaxTokens, entry.Call.PromptTokens, entry.Call.CompletionTokens));
        Assert.Contains("Use 'max_completion_tokens' instead", entry.Error);
        // The Archivist's JSON chat on the same model knows it from the streamed calls.
        Assert.NotEmpty(table.Llm.ArchivistRequests);
        Assert.All(table.Llm.ArchivistRequests, r => Assert.Equal(New, TokenCapOf(r.Body)));
    }

    [Fact]
    public async Task A_json_chat_is_repeated_with_max_completion_tokens_in_the_same_mode_and_the_next_goes_straight_there()
    {
        var llm = await Server(RefusingMaxTokens(Completion(Valid)));

        var first = await Json();
        var second = await Json();

        Assert.Equal(("json_schema", false, "json_schema"), (first.Mode, first.Retried, second.Mode));
        Assert.Equal([(Old, "json_schema"), (New, "json_schema"), (New, "json_schema")], llm.Requests.Select(r => (TokenCapOf(r.Body), ResponseFormatOf(r.Body))));
        Assert.Equal(500, llm.Requests[1].Body.GetProperty(New).GetInt32());
        Assert.Equal([("json_schema", "token_cap_unsupported"), ("json_schema", "ok"), ("json_schema", "ok")],
            (await _admin!.WaitForCallsAsync(null, 3)).Select(c => (c.JsonMode!, c.Outcome)));
        // Remembered per model: another one starts with max_tokens again.
        await Json("other-model");
        Assert.Equal(Old, TokenCapOf(llm.Requests[3].Body));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_refused_max_tokens_and_a_refused_response_format_are_told_apart(bool capFirst)
    {
        var modes = Route(body => ResponseFormatOf(body) is not null, RejectResponseFormat(), capFirst ? Completion(Valid) : RefusingMaxTokens(Completion(Valid)));
        var llm = await Server(capFirst ? RefusingMaxTokens(modes) : modes);

        var first = await Json();
        await Json();

        Assert.Equal("prompt", first.Mode);
        (string?, string?)[] expected = capFirst
            ? [(Old, "json_schema"), (New, "json_schema"), (New, "json_object"), (New, null), (New, null)]
            : [(Old, "json_schema"), (Old, "json_object"), (Old, null), (New, null), (New, null)];
        Assert.Equal(expected, llm.Requests.Select(r => (TokenCapOf(r.Body), ResponseFormatOf(r.Body))));
    }

    [Fact]
    public async Task The_json_chats_retry_keeps_the_parameter_that_worked()
    {
        var llm = await Server(RefusingMaxTokens(Sequence(Completion("not json"), Completion(Valid))));

        Assert.True((await Json()).Retried);

        Assert.Equal([Old, New, New], Caps(llm));
    }

    [Theory]
    [InlineData(400, """{"error":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead."}""")]
    [InlineData(400, """{"error":{"message":"No.","type":"invalid_request_error","param":"max_tokens","code":"unsupported_parameter"}}""")]
    [InlineData(400, """{"error":{"message":"Unrecognized request argument supplied: max_tokens","type":"invalid_request_error","param":null,"code":null}}""")]
    [InlineData(422, """{"detail":"`max_tokens` is not supported, use `max_completion_tokens`"}""")]
    [InlineData(400, """{"error":{"message":"This model does not support max_tokens.","type":"invalid_request_error"}}""")]
    [InlineData(400, """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model.","param":"","code":""}}""")]
    [InlineData(400, """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model.","param":"None","code":"400"}}""")]
    [InlineData(400, """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model.","param":"null","code":null}}""")]
    public async Task A_refusal_is_recognised_by_its_fields_or_its_words(int status, string refusal)
    {
        var llm = await Server(Route(body => TokenCapOf(body) == Old, HttpError(status, refusal), Reply("Hi")));

        Assert.Equal("Hi", await Stream());

        Assert.Equal([Old, New], Caps(llm));
    }

    [Theory]
    [InlineData("""{"error":{"message":"bad request"}}""")]
    [InlineData("""{"error":{"message":"max_tokens is too large: 500. This model supports at most 400 completion tokens, whereas you provided 500.","type":"invalid_request_error","param":"max_tokens","code":"invalid_value"}}""")]
    [InlineData("""{"error":{"message":"'max_tokens' or 'max_completion_tokens' is too large: 500. This model's maximum length is 400 tokens and your request has 100 input tokens.","type":"BadRequestError","param":null,"code":400}}""")]
    [InlineData("""{"error":{"message":"max_tokens is not supported above 400 for this model."}}""")]
    [InlineData("""{"error":{"message":"This model does not support 'max_tokens' over 400."}}""")]
    [InlineData("""{"error":{"message":"Unsupported value: 'max_tokens' does not support 500 with this model.","type":"invalid_request_error","param":"max_tokens","code":"unsupported_value"}}""")]
    [InlineData("""{"error":{"message":"Unsupported parameter: 'stream_options' is not supported with this model.","type":"invalid_request_error","param":"stream_options","code":"unsupported_parameter"}}""")]
    [InlineData("""{"error":{"message":"max_tokens is not supported together with it.","type":"invalid_request_error","param":"response_format","code":null}}""")]
    public async Task Another_http_400_is_left_as_it_is(string body)
    {
        var llm = await Server(HttpError(400, body));

        var streamed = await Assert.ThrowsAsync<LlmException>(() => Stream());
        var json = await Assert.ThrowsAsync<LlmException>(() => Json());

        Assert.Equal((LlmErrors.HttpError, 400), (streamed.Code, streamed.Status));
        Assert.Equal((LlmErrors.HttpError, 400), (json.Code, json.Status));
        Assert.Equal([Old, Old], Caps(llm));
        Assert.All(await _admin!.WaitForCallsAsync(null, 2), c => Assert.Equal("http_error", c.Outcome));
    }

    [Fact]
    public async Task A_server_that_refuses_both_parameters_fails_after_the_second_and_nothing_is_remembered()
    {
        var llm = await Server(RefusingEveryCap(Reply("never")));

        var streamed = await Assert.ThrowsAsync<LlmException>(() => Stream());
        var json = await Assert.ThrowsAsync<LlmException>(() => Json());

        Assert.Equal((LlmErrors.HttpError, 400), (streamed.Code, streamed.Status));
        Assert.Contains("'max_completion_tokens' is not supported", streamed.Message);
        Assert.Equal(LlmErrors.HttpError, json.Code);
        Assert.Equal([Old, New, Old, New], Caps(llm));
        Assert.Equal(["token_cap_unsupported", "http_error", "token_cap_unsupported", "http_error"],
            (await _admin!.WaitForCallsAsync(null, 4)).Select(c => c.Outcome));
    }

    [Fact]
    public async Task A_call_without_a_cap_is_never_repeated()
    {
        var llm = await Server(RejectParameter(Old, New));

        await Assert.ThrowsAsync<LlmException>(() => Stream(maxTokens: null));

        Assert.Equal([null], Caps(llm));
    }

    [Fact]
    public async Task A_repeated_call_that_fails_otherwise_says_nothing_about_the_parameter()
    {
        var llm = await Server(RefusingMaxTokens(Sequence(Failing("http_500"), Reply("Hi"))));

        Assert.Equal(500, (await Assert.ThrowsAsync<LlmException>(() => Stream())).Status);
        Assert.Equal("Hi", await Stream());

        Assert.Equal([Old, New, Old, New], Caps(llm));
    }

    [Fact]
    public async Task A_remembered_parameter_that_is_refused_later_gives_way_to_the_other()
    {
        // Another server behind the same address, e.g. a proxy whose model was switched.
        var llm = await Server(RefusingMaxTokens(Reply("Hi")));
        await Stream();
        llm.Script = Route(body => TokenCapOf(body) == New, RejectParameter(New, Old), Reply("Hello"));

        Assert.Equal("Hello", await Stream());
        Assert.Equal("Hello", await Stream());

        Assert.Equal([Old, New, New, Old, Old], Caps(llm));
    }

    [Fact]
    public async Task Calls_refused_at_the_same_time_are_each_repeated()
    {
        var bothIn = new TaskCompletionSource();
        var waiting = 0;
        var refuse = RejectParameter(Old, New);
        var llm = await Server(Route(body => TokenCapOf(body) == Old, async context =>
        {
            if (Interlocked.Increment(ref waiting) == 2)
            {
                bothIn.TrySetResult();
            }
            await bothIn.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await refuse(context);
        }, StreamOrJson(Valid)));

        var (stream, json) = (Stream(), Json());

        Assert.Equal("Hi", await stream);
        Assert.Equal("grim", (await json).Value.Mood);
        await Stream();
        Assert.Equal([Old, Old, New, New, New], Caps(llm));
    }

    [Fact]
    public async Task The_call_timeout_covers_the_refused_try_too()
    {
        var refuse = RejectParameter(Old, New);
        await Server(Route(body => TokenCapOf(body) == Old, async context =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3), context.RequestAborted);
            await refuse(context);
        }, StreamThenStall(Delta("Hi"))));
        var clock = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<LlmException>(() => Stream(timeout: TimeSpan.FromSeconds(4)));

        Assert.Equal((LlmErrors.Timeout, LlmFailureKind.CallCap), (failure.Code, failure.Kind));
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6.5));
    }

    [Fact]
    public async Task A_request_holds_nothing_else_such_a_model_is_known_to_refuse()
    {
        // OpenAI's reasoning models refuse temperature, top_p, the penalties, logprobs and logit_bias too (Azure's documentation lists them).
        var llm = await Server(StreamOrJson(Valid));

        await Stream();
        await Json();

        Assert.Equal(["model", "messages", "stream", "stream_options", "max_tokens"], llm.Requests[0].Body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["model", "messages", "stream", "max_tokens", "response_format"], llm.Requests[1].Body.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task A_bible_whose_cap_is_spent_thinking_fails_the_start_with_a_clear_error_and_a_higher_limit_mends_it()
    {
        var script = RefusingMaxTokens(Thinking(5000, Sequence(Reply("The bible."), Reply("The tide turns."))));
        await using (var table = await Table.CreateAsync(_app, script))
        {
            await table.StartOk();
            var settled = await table.WaitForOpeningAsync();

            Assert.Equal(("setup", new StartFailureRow("bible", "empty_reply_cut_off")), (settled.State, settled.StartFailure));
            // Tried once more with a larger cap (#87), half of the context, in the parameter that is known by then; the thinking takes that too.
            Assert.Equal([Old, New, New], Caps(table.Llm));
            var calls = await table.Admin.WaitForCallsAsync(table.Id, 3);
            foreach (var (row, cap) in new[] { (calls[1], 2048), (calls[2], 4096) })
            {
                var call = await table.Admin.CallOk(row.Id);
                Assert.Equal(("length", cap, cap), (call.FinishReason, call.MaxTokens, call.Call.ReasoningTokens));
            }
        }

        // A quarter of the context is the most a DM call asks for, so the context has to be big enough too.
        WithDmMaxTokens(6000);
        await using (var table = await Table.CreateAsync(_app, script))
        {
            (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", Provider(table.Llm.BaseUrl, contextSize: 32768))).EnsureSuccessStatusCode();
            await table.StartOk();

            Assert.Equal("active", (await table.WaitForOpeningAsync()).State);
        }
    }

    [Fact]
    public async Task A_json_chat_whose_cap_is_spent_thinking_fails_as_cut_off_and_the_parameter_is_remembered()
    {
        var llm = await Server(RefusingMaxTokens(Thinking(500, Completion(Valid))));

        Assert.Equal(LlmErrors.EmptyReplyCutOff, (await Assert.ThrowsAsync<LlmException>(() => Json())).Code);
        Assert.Equal(LlmErrors.EmptyReplyCutOff, (await Assert.ThrowsAsync<LlmException>(() => Json())).Code);

        Assert.Equal([Old, New, New], Caps(llm));
        var calls = await _admin!.WaitForCallsAsync(null, 3);
        Assert.Equal([("token_cap_unsupported", null), ("empty_reply_cut_off", 500), ("empty_reply_cut_off", 500)], calls.Select(c => (c.Outcome, c.ReasoningTokens)));
    }

    private async Task<List<SseEvent>> TestStream() =>
        await (await _admin!.GetAsync($"/api/admin/providers/{_providerId}/test-stream?prompt=Hallo")).ReadEvents();

    private async Task<JsonTestRow> TestJson() =>
        (await (await _admin!.PostAsync($"/api/admin/providers/{_providerId}/test-json", null)).Content.ReadFromJsonAsync<JsonTestRow>())!;

    [Fact]
    public async Task The_provider_tests_meet_the_refusal_as_real_calls_do_and_changed_settings_start_over()
    {
        var llm = await Server(RefusingMaxTokens(StreamOrJson(Greeting)));

        Assert.Equal(["delta", "usage", "done"], (await TestStream()).Select(e => e.Type));
        var json = await TestJson();
        Assert.Equal((null, "json_schema"), (json.Error, json.Mode));
        Assert.Equal([Old, New, New], Caps(llm));

        await Save(Provider(llm.BaseUrl, "fake-8b"));
        await TestStream();
        Assert.Equal([Old, New], Caps(llm).Skip(3));
        await Save(Provider(llm.BaseUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal), "fake-8b"));
        await TestStream();
        Assert.Equal([Old, New], Caps(llm).Skip(5));
    }

    [Fact]
    public async Task The_provider_tests_show_the_error_of_a_server_that_refuses_both_parameters()
    {
        await Server(RefusingEveryCap(StreamOrJson(Greeting)));

        var error = Assert.Single(await TestStream());
        var json = await TestJson();

        Assert.Equal("error", error.Type);
        Assert.Contains("http_error", error.Data);
        Assert.Contains("max_completion_tokens", error.Data);
        Assert.Equal("http_error", json.Error);
    }

    [Theory]
    [InlineData(16384, null, 2048, 4000)]
    [InlineData(4096, null, 1024, 2048)]
    [InlineData(65536, 4096, 2048, 2048)]
    public async Task The_stream_test_asks_for_what_a_dm_call_gets_and_the_json_test_for_what_the_archivist_gets(int context, int? utilityContext, int streamed, int json)
    {
        var llm = await Server(StreamOrJson(Greeting));
        await Save(Provider(llm.BaseUrl, "fake-7b", context, utilityContext));

        await TestStream();
        await TestJson();

        Assert.Equal([streamed, json], llm.Requests.Select(r => r.Body.GetProperty(Old).GetInt32()));
    }

    [Fact]
    public async Task The_stream_test_follows_the_dms_configured_limit()
    {
        WithDmMaxTokens(9000);
        var llm = await Server(StreamOrJson(Greeting));
        await Save(Provider(llm.BaseUrl, contextSize: 65536));

        await TestStream();

        Assert.Equal(9000, Assert.Single(llm.Requests).Body.GetProperty(Old).GetInt32());
    }

    [Fact]
    public async Task The_stream_test_fails_for_a_model_that_would_think_past_a_dm_calls_cap()
    {
        // Less than the 4,000 tokens the JSON test asks for, more than the 2,048 of the opening: the start would fail the same way.
        await Server(Thinking(3000, Reply("never")));

        var events = await TestStream();

        Assert.Equal(["usage", "error"], events.Select(e => e.Type));
        Assert.Contains("empty_reply_cut_off", events[1].Data);
        // The call itself ran to its end: its tokens are on record.
        var call = Assert.Single(await _admin!.WaitForCallsAsync(null, 1));
        Assert.Equal(("ok", 2048), (call.Outcome, call.CompletionTokens));
    }
}
