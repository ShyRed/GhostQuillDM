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

    private Task<JsonChatResult<Verdict>> Chat(string model = "fake-utility") =>
        _app.Services.GetRequiredService<LlmGateway>().ChatJsonAsync(new LlmTarget(_providerId, new LlmEndpoint(_llm!.BaseUrl, null, model)),
            LlmJobPriority.Background, new LlmCallInfo("archivist"), Messages, Schema, VerdictInfo);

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
}
