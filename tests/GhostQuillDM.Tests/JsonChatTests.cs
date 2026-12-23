using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record Verdict(string Mood, int Roll, List<string> Tags);

public sealed record JsonTestRow(string RequestedModel, string? Mode, bool Retried, string? AnsweringModel, bool ModelSubstituted,
    JsonElement? Reply, string? Error, string? Message);

/// <summary>
/// JSON-schema chat with its fallback chain (#16, ADR-0002, ADR-0020), at the gateway the Archivist will call: json_schema, then
/// json_object, then no response_format with a tolerant parse, then one retry with the validation error; the working mode is remembered
/// per provider and model.
/// </summary>
public sealed class JsonChatTests : IAsyncDisposable
{
    private static readonly JsonSchema Schema = JsonSchema.Object(
        ("mood", JsonSchema.Enum("How the scene feels.", "calm", "grim")),
        ("roll", JsonSchema.Integer("A die roll.", 1, 10)),
        ("tags", JsonSchema.Array(JsonSchema.String(), maxItems: 2)));

    private static readonly JsonTypeInfo<Verdict> VerdictInfo = (JsonTypeInfo<Verdict>)JsonSerializerOptions.Web.GetTypeInfo(typeof(Verdict));

    private static readonly ChatMessage[] Messages =
    [
        new("system", "You judge scenes. mood: calm or grim. roll: 1 to 10. tags: at most two words."),
        new("user", "The bridge collapses."),
    ];

    private const string Valid = """{"mood":"grim","roll":4,"tags":["bridge"]}""";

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

    private async Task<FakeLlmServer> Server(Func<HttpContext, Task> script)
    {
        _llm = await FakeLlmServer.StartAsync(script);
        var (admin, _) = await _app.Admin();
        _admin = admin;
        var created = await admin.PostAsJsonAsync("/api/admin/providers", new { name = "fake", baseUrl = _llm.BaseUrl, narrationModel = "fake-7b", utilityModel = "fake-utility" });
        _providerId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        return _llm;
    }

    private Task<JsonChatResult<Verdict>> Chat(string model = "fake-utility", string language = "en", CancellationToken ct = default) =>
        _app.Services.GetRequiredService<LlmGateway>().ChatJsonAsync(new LlmTarget(_providerId, new LlmEndpoint(_llm!.BaseUrl, null, model), "fake"),
            LlmJobPriority.Background, new LlmCallInfo("archivist"), language, Messages, Schema, VerdictInfo, ct: ct);

    private static Func<HttpContext, Task> ByMode(Func<HttpContext, Task>? jsonSchema, Func<HttpContext, Task>? jsonObject, Func<HttpContext, Task> prompt) =>
        context => ResponseFormatOf(BodyOf(context)) switch
        {
            "json_schema" => (jsonSchema ?? RejectResponseFormat())(context),
            "json_object" => (jsonObject ?? RejectResponseFormat())(context),
            _ => prompt(context),
        };

    [Fact]
    public async Task The_first_mode_is_a_strict_json_schema_and_the_prompt_carries_the_schema_too()
    {
        var llm = await Server(Completion(Valid));

        var result = await Chat();

        Assert.Equal(("grim", 4, "json_schema", false), (result.Value.Mood, result.Value.Roll, result.Mode, result.Retried));
        Assert.Equal(["bridge"], result.Value.Tags);
        var body = Assert.Single(llm.Requests).Body;
        Assert.False(body.GetProperty("stream").GetBoolean());
        var format = body.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("json_schema").GetProperty("strict").GetBoolean());
        var schema = format.GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(["mood", "roll", "tags"], schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(10, schema.GetProperty("properties").GetProperty("roll").GetProperty("maximum").GetInt32());
        var system = body.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.StartsWith("You judge scenes.", system);
        Assert.Contains(Schema.ToJson(), system);
    }

    [Fact]
    public async Task A_server_that_rejects_json_schema_gets_json_object_and_later_chats_start_there()
    {
        var llm = await Server(ByMode(jsonSchema: null, jsonObject: Completion(Valid), prompt: Completion("never")));

        var first = await Chat();
        var second = await Chat();

        Assert.Equal(("json_object", "json_object"), (first.Mode, second.Mode));
        Assert.Equal(["json_schema", "json_object", "json_object"], llm.Requests.Select(r => ResponseFormatOf(r.Body)));
        // Each mode is remembered per model: another model of the same provider starts at the top again.
        await Chat("other-model");
        Assert.Equal("json_schema", ResponseFormatOf(llm.Requests[3].Body));
    }

    [Fact]
    public async Task Lm_studio_rejects_json_object_too_so_the_reply_comes_without_response_format_and_is_read_through_its_fence()
    {
        var llm = await Server(ByMode(jsonSchema: null, jsonObject: null, prompt: Completion($"Here you go:\n```json\n{Valid}\n```\nEnjoy!")));

        var result = await Chat();
        await Chat();

        Assert.Equal(("prompt", false), (result.Mode, result.Retried));
        Assert.Equal(("grim", 4), (result.Value.Mood, result.Value.Roll));
        Assert.Equal(["json_schema", "json_object", null, null], llm.Requests.Select(r => ResponseFormatOf(r.Body)));
        Assert.Contains(Schema.ToJson(), llm.Requests[2].Body.GetProperty("messages")[0].GetProperty("content").GetString());
        // The rejections are logged as such, not as failed calls.
        var calls = await _admin!.WaitForCallsAsync(null, 4);
        Assert.Equal([("json_schema", "json_mode_unsupported"), ("json_object", "json_mode_unsupported"), ("prompt", "ok"), ("prompt", "ok")],
            calls.Select(c => (c.JsonMode!, c.Outcome)));
        Assert.All(calls, c => Assert.Equal(("archivist", "fake-utility"), (c.Purpose, c.RequestedModel)));
    }

    [Fact]
    public async Task A_reply_that_breaks_the_schema_gets_one_retry_that_names_the_error()
    {
        var llm = await Server(Sequence(Completion("""{"mood":"green","roll":4,"tags":[]}"""), Completion(Valid)));

        var result = await Chat();

        Assert.True(result.Retried);
        Assert.Equal("grim", result.Value.Mood);
        var retry = llm.Requests[1].Body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal(("assistant", """{"mood":"green","roll":4,"tags":[]}"""), (retry[^2].GetProperty("role").GetString(), retry[^2].GetProperty("content").GetString()));
        Assert.Equal("user", retry[^1].GetProperty("role").GetString());
        Assert.Contains("$.mood: \"green\" is not one of \"calm\", \"grim\".", retry[^1].GetProperty("content").GetString());
        Assert.Equal("json_schema", ResponseFormatOf(llm.Requests[1].Body));
        var calls = await _admin!.WaitForCallsAsync(null, 2);
        Assert.Equal([(false, "invalid_json_reply"), (true, "ok")], calls.Select(c => (c.Retry, c.Outcome)));
    }

    [Fact]
    public async Task A_reply_that_breaks_the_schema_again_on_the_retry_fails_as_invalid_json_reply()
    {
        var llm = await Server(Sequence(Completion("not json at all"), Completion("""{"mood":"calm","roll":42,"tags":[]}""")));

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal(LlmErrors.InvalidJsonReply, failure.Code);
        Assert.Contains("$.roll: 42 is above the maximum 10.", failure.Message);
        Assert.Equal(2, llm.Requests.Count);
    }

    [Fact]
    public async Task A_reasoning_model_that_spends_its_budget_thinking_fails_as_cut_off_without_a_retry()
    {
        var llm = await Server(Completion("", finish: "length", reasoning: "Hmm, let me think about the bridge..."));

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal(LlmErrors.EmptyReplyCutOff, failure.Code);
        Assert.Single(llm.Requests);
        var call = Assert.Single(await _admin!.WaitForCallsAsync(null, 1));
        Assert.Equal("empty_reply_cut_off", call.Outcome);
        Assert.Equal("Hmm, let me think about the bridge...", (await _admin!.CallOk(call.Id)).Reasoning);
    }

    [Fact]
    public async Task Json_cut_off_by_the_token_cap_fails_without_a_retry()
    {
        var llm = await Server(Completion("""{"mood":"grim","ro""", finish: "length"));

        Assert.Equal(LlmErrors.ReplyCutOff, (await Assert.ThrowsAsync<LlmException>(() => Chat())).Code);
        Assert.Single(llm.Requests);
    }

    [Fact]
    public async Task Other_errors_fail_the_chat_with_their_code_for_the_caller_to_judge()
    {
        await Server(Failing("http_500"));

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal((LlmErrors.HttpError, 500), (failure.Code, failure.Status));
        Assert.Equal("http_error", Assert.Single(await _admin!.WaitForCallsAsync(null, 1)).Outcome);
    }

    [Fact]
    public async Task An_http_200_whose_body_is_only_an_error_is_an_error()
    {
        // LM Studio answers a wrong path with HTTP 200 and a bare error string.
        await Server(HttpError(200, """{"error":"Unexpected endpoint or method. (POST /v1/chat/completion)"}"""));

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal((LlmErrors.ProviderError, "Unexpected endpoint or method. (POST /v1/chat/completion)"), (failure.Code, failure.Message));
    }

    [Fact]
    public async Task Without_usage_the_json_chats_tokens_are_estimated()
    {
        await Server(Completion(Valid, usage: false));

        await Chat();

        var call = Assert.Single(await _admin!.WaitForCallsAsync(null, 1));
        Assert.True(call.UsageEstimated);
        Assert.True(call.PromptTokens > 0 && call.CompletionTokens > 0);
    }

    [Fact]
    public async Task The_admins_structured_output_test_runs_the_chain_on_the_utility_model_and_says_which_mode_worked()
    {
        var reply = """{"greeting":"Welcome, travellers!","mood":"eager","roll":17}""";
        var llm = await Server(ByMode(jsonSchema: null, jsonObject: null, prompt: Completion($"```json\n{reply}\n```", model: "ibm/other")));

        var response = await _admin!.PostAsync($"/api/admin/providers/{_providerId}/test-json", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<JsonTestRow>())!;
        Assert.Equal(("fake-utility", "prompt", false, "ibm/other", true, null), (result.RequestedModel, result.Mode, result.Retried, result.AnsweringModel,
            result.ModelSubstituted, result.Error));
        Assert.Equal(17, result.Reply!.Value.GetProperty("roll").GetInt32());
        Assert.All(llm.Requests, r => Assert.Equal("fake-utility", r.Body.GetProperty("model").GetString()));
        Assert.All(await _admin.WaitForCallsAsync(null, 3), c => Assert.Equal("provider_test", c.Purpose));
    }

    [Fact]
    public async Task The_structured_output_test_reports_a_failure_by_its_code()
    {
        await Server(Completion("", finish: "length"));

        var result = (await (await _admin!.PostAsync($"/api/admin/providers/{_providerId}/test-json", null)).Content.ReadFromJsonAsync<JsonTestRow>())!;

        Assert.Equal(("empty_reply_cut_off", null), (result.Error, result.Mode));
        Assert.Equal(HttpStatusCode.Forbidden, (await (await _app.ActiveUser(_admin, "mira")).Client.PostAsync($"/api/admin/providers/{_providerId}/test-json", null)).StatusCode);
    }

    private const string OpenAiSchemaError =
        """{"error":{"message":"Invalid schema for response_format 'reply': In context=('properties', 'roll'), 'minimum' is not permitted.","type":"invalid_request_error","param":"response_format","code":null}}""";

    [Fact]
    public async Task A_schema_the_server_refuses_fails_as_invalid_schema_and_is_not_remembered_as_an_unsupported_mode()
    {
        var llm = await Server(HttpError(400, OpenAiSchemaError));

        var first = await Assert.ThrowsAsync<LlmException>(() => Chat());
        await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal((LlmErrors.InvalidSchema, 400), (first.Code, first.Status));
        // Each chat tries once more without the schema's bounds (#86, SchemaBoundsTests), and no mode is stepped down.
        Assert.Equal(["json_schema", "json_schema", "json_schema", "json_schema"], llm.Requests.Select(r => ResponseFormatOf(r.Body)));
        Assert.Equal(["schema_bounds_unsupported", "invalid_schema", "schema_bounds_unsupported", "invalid_schema"],
            (await _admin!.WaitForCallsAsync(null, 4)).Select(c => c.Outcome));
    }

    [Theory]
    [InlineData(400, """{"error":{"message":"bad request"}}""")]
    [InlineData(422, """{"detail":[{"loc":["body","messages"],"msg":"field required"}]}""")]
    [InlineData(400, """{"error":{"message":"Unknown parameter: 'response_format.json_schema.strictness'."}}""")]
    public async Task A_400_or_422_that_does_not_reject_the_format_type_neither_steps_down_nor_is_remembered(int status, string body)
    {
        var llm = await Server(HttpError(status, body));

        var failure = await Assert.ThrowsAsync<LlmException>(() => Chat());
        await Assert.ThrowsAsync<LlmException>(() => Chat());

        Assert.Equal((LlmErrors.HttpError, status), (failure.Code, failure.Status));
        Assert.Equal(["json_schema", "json_schema"], llm.Requests.Select(r => ResponseFormatOf(r.Body)));
    }

    [Theory]
    [InlineData(400, """{"error":{"message":"`json_schema` response format is not supported by this model","type":"invalid_request_error"}}""")]
    [InlineData(422, """{"detail":"response_format type 'json_schema' is not supported"}""")]
    [InlineData(400, """{"error":{"message":"Invalid parameter: 'response_format' of type 'json_schema' is not supported with this model.","type":"invalid_request_error"}}""")]
    [InlineData(400, """{"error":{"message":"response_format type must be one of \"text\" or \"json_object\", but got: json_schema"}}""")]
    public async Task A_server_that_rejects_the_format_type_in_its_own_words_gets_the_next_mode(int status, string rejection)
    {
        var llm = await Server(ByMode(jsonSchema: HttpError(status, rejection), jsonObject: Completion(Valid), prompt: Completion("never")));

        var result = await Chat();

        Assert.Equal("json_object", result.Mode);
        Assert.Equal(["json_schema", "json_object"], llm.Requests.Select(r => ResponseFormatOf(r.Body)));
    }

    [Fact]
    public async Task Changing_the_providers_utility_model_or_base_url_starts_the_chain_at_the_top_again()
    {
        var reply = """{"greeting":"Hi","mood":"calm","roll":3}""";
        var llm = await Server(ByMode(jsonSchema: null, jsonObject: Completion(reply), prompt: Completion("never")));
        async Task<string?> Test() =>
            (await (await _admin!.PostAsync($"/api/admin/providers/{_providerId}/test-json", null)).Content.ReadFromJsonAsync<JsonTestRow>())!.Mode;
        Task Save(string baseUrl, string model) => _admin!.PutAsJsonAsync($"/api/admin/providers/{_providerId}",
            new { name = "fake", baseUrl, narrationModel = "fake-7b", utilityModel = model });

        Assert.Equal("json_object", await Test());
        Assert.Equal("json_object", await Test());
        await Save(llm.BaseUrl, "fake-utility-2");
        Assert.Equal("json_object", await Test());
        await Save(llm.BaseUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal), "fake-utility-2");
        Assert.Equal("json_object", await Test());

        Assert.Equal(["json_schema", "json_object", "json_object", "json_schema", "json_object", "json_schema", "json_object"],
            llm.Requests.Select(r => ResponseFormatOf(r.Body)));
    }

    [Fact]
    public async Task A_cancelled_json_chat_is_logged_as_cancelled()
    {
        var arrived = new TaskCompletionSource();
        await Server(async context =>
        {
            arrived.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { });
        });
        using var cancel = new CancellationTokenSource();

        var chat = Chat(ct: cancel.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chat);
        Assert.Equal("cancelled", Assert.Single(await _admin!.WaitForCallsAsync(null, 1)).Outcome);
    }

    [Fact]
    public async Task A_german_chat_gets_the_json_instruction_and_the_retry_in_german()
    {
        var llm = await Server(Sequence(Completion("""{"mood":"heiter","roll":4,"tags":[]}"""), Completion(Valid)));

        await Chat(language: "de");

        var retry = llm.Requests[1].Body.GetProperty("messages").EnumerateArray().ToList();
        Assert.Contains("Antworte nur mit einem einzigen JSON-Objekt", retry[0].GetProperty("content").GetString());
        Assert.Contains(Schema.ToJson(), retry[0].GetProperty("content").GetString());
        Assert.StartsWith("Deine Antwort passte nicht zum JSON-Schema: $.mood:", retry[^1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task A_whole_number_written_with_a_fraction_counts_as_an_integer()
    {
        var llm = await Server(Completion("""{"mood":"calm","roll":4.0,"tags":[]}"""));

        var result = await Chat();

        Assert.Equal((4, false), (result.Value.Roll, result.Retried));
        Assert.Single(llm.Requests);
    }

    [Fact]
    public async Task A_json_chat_without_its_own_time_cap_ends_at_the_servers_call_timeout()
    {
        using var app = new TestApp(settings: new Dictionary<string, string> { ["GhostQuill:LlmCallTimeout"] = "00:00:02" });
        await using var llm = await FakeLlmServer.StartAsync(async context =>
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { }));
        var gateway = app.Services.GetRequiredService<LlmGateway>();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var failure = await Assert.ThrowsAsync<LlmException>(() => gateway.ChatJsonAsync(new LlmTarget(1, new LlmEndpoint(llm.BaseUrl, null, "m"), "fake"),
            LlmJobPriority.Background, new LlmCallInfo("archivist"), "en", Messages, Schema, VerdictInfo));

        Assert.Equal(LlmErrors.Timeout, failure.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"The chat took {watch.Elapsed}.");
    }

    [Fact]
    public async Task A_reply_that_stalls_after_its_headers_times_out_at_the_idle_timeout()
    {
        using var app = new TestApp(settings: new Dictionary<string, string> { ["GhostQuill:LlmIdleTimeout"] = "00:00:01" });
        await using var llm = await FakeLlmServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"choices":[{"index":0,"message":{"role":"assistant","content":"{\"mood""");
            await context.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { });
        });
        var gateway = app.Services.GetRequiredService<LlmGateway>();

        var failure = await Assert.ThrowsAsync<LlmException>(() => gateway.ChatJsonAsync(new LlmTarget(1, new LlmEndpoint(llm.BaseUrl, null, "m"), "fake"),
            LlmJobPriority.Background, new LlmCallInfo("archivist"), "en", Messages, Schema, VerdictInfo));

        Assert.Equal((LlmErrors.Timeout, true), (failure.Code, failure.Stalled));
    }
}
