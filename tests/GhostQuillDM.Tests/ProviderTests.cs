using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GhostQuillDM.Tests;

public sealed class ProviderTests : IDisposable
{
    private const string SecretKey = "sk-test-very-secret-key";
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static object Input(string baseUrl, string? apiKey = SecretKey, bool clearApiKey = false, int maxParallel = 2) => new
    {
        name = "Local",
        baseUrl,
        apiKey,
        clearApiKey,
        narrationModel = "qwen3:8b",
        utilityModel = default(string),
        contextSize = 16384,
        maxParallel,
    };

    private static async Task<ProviderRow> Create(HttpClient admin, string baseUrl, string? apiKey = SecretKey, int maxParallel = 2)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/providers", Input(baseUrl, apiKey, maxParallel: maxParallel));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProviderRow>())!;
    }

    private string? StoredKey(long id)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT api_key_protected FROM providers WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public async Task Api_keys_are_encrypted_at_rest_and_never_returned()
    {
        var (admin, _) = await _app.Admin();

        var provider = await Create(admin, "http://localhost:11434/v1");

        Assert.True(provider.HasApiKey);
        var stored = StoredKey(provider.Id);
        Assert.NotNull(stored);
        Assert.DoesNotContain(SecretKey, stored);
        var listing = await admin.GetStringAsync("/api/admin/providers");
        Assert.DoesNotContain(SecretKey, listing);
    }

    [Fact]
    public async Task Updating_without_a_key_keeps_it_on_the_same_server_and_clearing_removes_it()
    {
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, "http://localhost:11434/v1");
        var original = StoredKey(provider.Id);

        var saved = await Save(admin, provider.Id, Input("http://LOCALHOST:11434/api/v2", apiKey: null));
        Assert.Equal((true, false), (saved.HasApiKey, saved.ApiKeyForgotten));
        Assert.Equal(original, StoredKey(provider.Id));

        var cleared = await Save(admin, provider.Id, Input("http://localhost:11434/v1", apiKey: null, clearApiKey: true));
        Assert.Equal((false, false), (cleared.HasApiKey, cleared.ApiKeyForgotten));
        Assert.Null(StoredKey(provider.Id));
    }

    private sealed record SavedRow(bool HasApiKey, bool ApiKeyForgotten, bool EmbeddingKeyForgotten);

    private static async Task<SavedRow> Save(HttpClient admin, long id, object input)
    {
        var response = await admin.PutAsJsonAsync($"/api/admin/providers/{id}", input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SavedRow>())!;
    }

    [Fact]
    public async Task The_key_goes_only_to_the_server_it_was_entered_for()
    {
        await using var first = await FakeLlmServer.StartAsync(FakeLlmServer.Reply("Hi"));
        await using var second = await FakeLlmServer.StartAsync(FakeLlmServer.Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, first.BaseUrl);

        // Moved to another server (here another port) without a new key: the stored one is removed, and the save says so.
        var moved = await Save(admin, provider.Id, Input(second.BaseUrl, apiKey: null));
        Assert.Equal((false, true, false), (moved.HasApiKey, moved.ApiKeyForgotten, moved.EmbeddingKeyForgotten));
        Assert.Null(StoredKey(provider.Id));
        await TestStreams(admin, provider.Id, count: 1);
        Assert.Null(Assert.Single(second.Requests).Authorization);

        // Moved with a new key: that one is kept, and goes to the new server. With no key stored, a move has nothing to remove.
        Assert.False((await Save(admin, provider.Id, Input(first.BaseUrl, apiKey: null))).ApiKeyForgotten);
        var withKey = await Save(admin, provider.Id, Input(second.BaseUrl, apiKey: "sk-new"));
        Assert.Equal((true, false), (withKey.HasApiKey, withKey.ApiKeyForgotten));
        await TestStreams(admin, provider.Id, count: 1);
        Assert.Equal("Bearer sk-new", second.Requests[^1].Authorization);
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://example.com/v1")]
    public async Task Invalid_providers_are_rejected(string baseUrl)
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PostAsJsonAsync("/api/admin/providers", Input(baseUrl));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_provider", await response.ErrorCode());
    }

    [Fact]
    public async Task Only_admins_manage_providers()
    {
        await _app.Admin();
        var player = _app.Browser();
        await player.RegisterOk("mira");

        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/admin/providers")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync("/api/admin/providers")).StatusCode);
    }

    [Fact]
    public async Task Test_stream_relays_tokens_and_usage_from_the_provider()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(
            FakeLlmServer.Delta("Willkommen, "), FakeLlmServer.Delta("Reisende!"), FakeLlmServer.Usage(12, 4), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream?prompt=Hallo")).ReadEvents();

        Assert.Equal(["delta", "delta", "usage", "done"], events.Select(e => e.Type));
        Assert.Equal("Willkommen, Reisende!", string.Concat(events.Where(e => e.Type == "delta").Select(e => JsonDocument.Parse(e.Data).RootElement.GetProperty("text").GetString())));
        Assert.Equal(12, JsonDocument.Parse(events[2].Data).RootElement.GetProperty("usage").GetProperty("promptTokens").GetInt32());

        var request = Assert.Single(llm.Requests);
        Assert.Equal($"Bearer {SecretKey}", request.Authorization);
        Assert.Equal("qwen3:8b", request.Body.GetProperty("model").GetString());
        Assert.True(request.Body.GetProperty("stream").GetBoolean());
        Assert.True(request.Body.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.Equal("Hallo", request.Body.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Test_streams_wait_for_a_free_slot_of_the_providers_job_queue()
    {
        var probe = new ConcurrencyProbe(fullAt: 1);
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.StreamCounted(probe, FakeLlmServer.Delta("Hi"), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl, maxParallel: 1);

        var runs = await TestStreams(admin, provider.Id, count: 2);

        Assert.All(runs, events => Assert.Equal(["delta", "done"], events.Select(e => e.Type)));
        Assert.Equal(2, llm.Requests.Count);
        Assert.Equal(1, probe.Peak);
    }

    [Fact]
    public async Task Saving_a_provider_applies_its_new_max_parallel_at_once()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(FakeLlmServer.Delta("Hi"), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl, maxParallel: 1);
        await TestStreams(admin, provider.Id, count: 1); // The queue now knows the provider with max parallel 1.

        (await admin.PutAsJsonAsync($"/api/admin/providers/{provider.Id}", Input(llm.BaseUrl, maxParallel: 2))).EnsureSuccessStatusCode();
        var probe = new ConcurrencyProbe(fullAt: 2);
        llm.Script = FakeLlmServer.StreamCounted(probe, FakeLlmServer.Delta("Hi"), "[DONE]");
        await TestStreams(admin, provider.Id, count: 2);

        Assert.Equal(2, probe.Peak);
    }

    [Fact]
    public async Task A_job_that_read_its_provider_before_the_delete_runs_neither_there_nor_on_the_next_provider()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(FakeLlmServer.Delta("Hi"), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var deleted = await Create(admin, llm.BaseUrl, maxParallel: 1);
        (await admin.DeleteAsync($"/api/admin/providers/{deleted.Id}")).EnsureSuccessStatusCode();
        var queue = _app.Services.GetRequiredService<LlmJobQueue>();
        Task Late() => queue.RunAsync(new LlmJob(deleted.Id, LlmJobPriority.Background), _ => Task.FromResult(0));
        Assert.Equal("no_provider", (await Assert.ThrowsAsync<LlmException>(Late)).Code);

        // Also once there is a next provider, which has an id and slots of its own.
        var created = await Create(admin, llm.BaseUrl, maxParallel: 2);
        Assert.NotEqual(deleted.Id, created.Id);
        Assert.Equal("no_provider", (await Assert.ThrowsAsync<LlmException>(Late)).Code);
        var probe = new ConcurrencyProbe(fullAt: 2);
        llm.Script = FakeLlmServer.StreamCounted(probe, FakeLlmServer.Delta("Hi"), "[DONE]");
        await TestStreams(admin, created.Id, count: 2);

        Assert.Equal(2, probe.Peak);
    }

    private static Task<List<SseEvent>[]> TestStreams(HttpClient admin, long providerId, int count) =>
        Task.WhenAll(Enumerable.Range(0, count).Select(async _ =>
            await (await admin.GetAsync($"/api/admin/providers/{providerId}/test-stream")).ReadEvents()));

    [Fact]
    public async Task Requests_carry_a_content_length_because_some_local_servers_reject_chunked_bodies()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream("[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        var request = Assert.Single(llm.Requests);
        Assert.True(request.ContentLength > 0);
        Assert.Null(request.TransferEncoding);
    }

    [Fact]
    public async Task An_error_inside_a_200_stream_is_reported_as_a_provider_error()
    {
        // llama.cpp reports some failures as an error object inside an otherwise successful event stream.
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(
            FakeLlmServer.Delta("Partial "), FakeLlmServer.StreamError("context size exceeded")));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "error"], events.Select(e => e.Type));
        var error = JsonDocument.Parse(events[1].Data).RootElement;
        Assert.Equal("provider_error", error.GetProperty("error").GetString());
        Assert.Equal("context size exceeded", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task An_http_error_is_reported_with_the_providers_message()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.HttpError(404, """{"error":{"message":"model 'qwen3:8b' not found","type":"not_found"}}"""));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        var error = JsonDocument.Parse(Assert.Single(events).Data).RootElement;
        Assert.Equal("http_error", error.GetProperty("error").GetString());
        Assert.Equal("HTTP 404: model 'qwen3:8b' not found", error.GetProperty("message").GetString());
    }

    private async Task<JsonElement> SingleError(HttpClient admin, long providerId, string query = "")
    {
        var events = await (await admin.GetAsync($"/api/admin/providers/{providerId}/test-stream{query}")).ReadEvents();
        Assert.Equal("error", events[^1].Type);
        return JsonDocument.Parse(events[^1].Data).RootElement;
    }

    [Fact]
    public async Task A_connection_dropped_mid_reply_is_reported_as_connection_lost()
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.StreamThenDrop(delivered.Task, FakeLlmServer.Delta("Once upon ")));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        using var response = await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream", HttpCompletionOption.ResponseHeadersRead);
        var events = await response.ReadEvents(onEvent: _ => delivered.TrySetResult());

        Assert.Equal(["delta", "error"], events.Select(e => e.Type));
        Assert.Equal("connection_lost", JsonDocument.Parse(events[1].Data).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_stream_that_ends_without_finishing_is_reported_as_connection_lost()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(FakeLlmServer.Delta("Once upon ")));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        Assert.Equal("connection_lost", (await SingleError(admin, provider.Id)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_finish_reason_without_done_marker_counts_as_complete()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(FakeLlmServer.Delta("Hi"), FakeLlmServer.Finish()));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "done"], events.Select(e => e.Type));
    }

    [Fact]
    public async Task A_reply_that_is_not_an_event_stream_is_reported_as_malformed()
    {
        // A server that ignores "stream": true and answers with a single JSON document.
        await using var llm = await FakeLlmServer.StartAsync(async context =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"choices":[{"index":0,"message":{"role":"assistant","content":"Hi"}}]}""");
        });
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var error = await SingleError(admin, provider.Id);

        Assert.Equal("malformed_stream", error.GetProperty("error").GetString());
        Assert.StartsWith("Expected an event stream but got application/json", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_stalled_stream_times_out()
    {
        using var app = new TestApp(settings: new Dictionary<string, string> { ["GhostQuill:LlmIdleTimeout"] = "00:00:01" });
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.StreamThenStall(FakeLlmServer.Delta("Once ")));
        var (admin, _) = await app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var started = DateTime.UtcNow;
        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "error"], events.Select(e => e.Type));
        Assert.Equal("timeout", JsonDocument.Parse(events[1].Data).RootElement.GetProperty("error").GetString());
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task An_api_key_that_cannot_be_decrypted_is_reported_clearly()
    {
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, "http://127.0.0.1:9/v1");
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE providers SET api_key_protected = 'CfDJ8-not-a-valid-payload'";
            command.ExecuteNonQuery();
        }

        Assert.Equal("api_key_unreadable", (await SingleError(admin, provider.Id)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Overlong_test_prompts_are_refused()
    {
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, "http://127.0.0.1:9/v1");

        var error = await SingleError(admin, provider.Id, "?prompt=" + new string('x', 2001));

        Assert.Equal("prompt_too_long", error.GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_unreachable_provider_is_reported_as_connection_failed()
    {
        var (admin, _) = await _app.Admin();
        // Port 9 (discard) on loopback: nothing listens there in test environments.
        var provider = await Create(admin, "http://127.0.0.1:9/v1");

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal("connection_failed", JsonDocument.Parse(Assert.Single(events).Data).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task An_error_sent_as_a_bare_string_is_reported_with_its_message()
    {
        // LM Studio sends some errors as {"error": "..."} rather than an error object.
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.HttpError(400, """{"error":"'messages' field is required"}"""));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var error = await SingleError(admin, provider.Id);

        Assert.Equal(("http_error", "HTTP 400: 'messages' field is required"), (error.GetProperty("error").GetString(), error.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task A_context_overflow_is_recognised_even_nested_in_a_string()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.HttpError(400,
            """{"error":"Engine protocol predict request returned 400: {\"error\":{\"code\":400,\"message\":\"request (141424 tokens) exceeds the available context size (131072 tokens), try increasing it\",\"type\":\"exceed_context_size_error\",\"n_prompt_tokens\":141424,\"n_ctx\":131072}}"}"""));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        Assert.Equal("context_overflow", (await SingleError(admin, provider.Id)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_streamed_context_overflow_error_event_without_done_is_recognised()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.RawStream(FakeLlmServer.ContextOverflowEvent));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal("context_overflow", JsonDocument.Parse(Assert.Single(events).Data).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_named_error_event_that_ends_the_stream_without_done_is_a_provider_error()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.RawStream(
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Once \"}}]}\n\nevent: error\ndata: {\"error\":{\"message\":\"model crashed\"}}\n\n"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "error"], events.Select(e => e.Type));
        var error = JsonDocument.Parse(events[1].Data).RootElement;
        Assert.Equal(("provider_error", "model crashed"), (error.GetProperty("error").GetString(), error.GetProperty("message").GetString()));
    }

    [Fact]
    public async Task The_test_warns_when_another_model_answered_than_the_one_configured()
    {
        // LM Studio answers an unknown model id with the only model it has loaded; only the response's model field shows it.
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(
            FakeLlmServer.DeltaFrom("ibm/granite-4.1-8b", "Hi"), FakeLlmServer.DeltaFrom("ibm/granite-4.1-8b", "!"), FakeLlmServer.Finish(), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["model", "delta", "delta", "done"], events.Select(e => e.Type));
        var warning = JsonDocument.Parse(events[0].Data).RootElement;
        Assert.Equal(("ibm/granite-4.1-8b", "qwen3:8b"), (warning.GetProperty("model").GetString(), warning.GetProperty("requestedModel").GetString()));
    }

    [Theory]
    [InlineData("qwen3:8b")]
    [InlineData("QWEN3:8B")]
    [InlineData("library/qwen3:8b")]
    public async Task The_same_model_under_its_full_name_gives_no_warning(string answered)
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(FakeLlmServer.DeltaFrom(answered, "Hi"), FakeLlmServer.Finish(), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "done"], events.Select(e => e.Type));
    }

    [Fact]
    public async Task A_reasoning_models_thinking_is_not_relayed_as_reply_text()
    {
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Stream(
            FakeLlmServer.Reasoning("Let me think."), FakeLlmServer.Delta("Hello!"), FakeLlmServer.Finish(), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await Create(admin, llm.BaseUrl);

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "done"], events.Select(e => e.Type));
        Assert.Equal("Hello!", JsonDocument.Parse(events[0].Data).RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_localhost_provider_connects_over_ipv4_at_once_although_the_server_listens_on_127_0_0_1_only()
    {
        // On Windows, localhost tries ::1 first, and the refused connect costs about 2 s before the IPv4 fallback (research §6).
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var warm = await Create(admin, llm.BaseUrl);
        await (await admin.GetAsync($"/api/admin/providers/{warm.Id}/test-stream")).ReadEvents();
        var provider = await Create(admin, llm.BaseUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "usage", "done"], events.Select(e => e.Type));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"The call took {watch.Elapsed}.");
    }

    /// <summary>A fake LLM on ::1 only, or null where this machine has no IPv6 loopback (then the IPv6 cases have nothing to test).</summary>
    private static async Task<FakeLlmServer?> OnIpv6Loopback(Func<HttpContext, Task> script)
    {
        try
        {
            return await FakeLlmServer.StartAsync(script, "http://[::1]:0");
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Fake LLMs on ::1 and 127.0.0.1 with the same port, or null where this machine has no IPv6 loopback. The port is free on ::1 when the OS
    /// picks it, but may be taken on 127.0.0.1 by another process: then both are tried again with a fresh port, at most ten times.
    /// </summary>
    private static async Task<(FakeLlmServer Ipv6, FakeLlmServer Ipv4)?> OnBothLoopbacks(Func<HttpContext, Task> script)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await OnIpv6Loopback(script) is not { } ipv6)
            {
                return null;
            }
            try
            {
                return (ipv6, await FakeLlmServer.StartAsync(script, $"http://127.0.0.1:{new Uri(ipv6.BaseUrl).Port}"));
            }
            catch (IOException)
            {
                // The port is in use on 127.0.0.1: give it back on ::1 and try another.
                await ipv6.DisposeAsync();
                if (attempt == 10)
                {
                    throw;
                }
            }
        }
    }

    private async Task AssertQuickLocalhostCall(HttpClient admin, int port)
    {
        var provider = await Create(admin, $"http://localhost:{port}/v1");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "usage", "done"], events.Select(e => e.Type));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.5), $"The call took {watch.Elapsed}.");
    }

    [Fact]
    public async Task A_localhost_provider_listening_on_ipv6_only_connects_at_once_too()
    {
        var (admin, _) = await _app.Admin();
        // The port is free on ::1 when the OS picks it, but another test may listen on 127.0.0.1 with the same port, and the client tries that
        // first: only a call the fake on ::1 answered counts; otherwise it is tried again with a fresh port, at most ten times.
        for (var attempt = 1; ; attempt++)
        {
            await using var llm = await OnIpv6Loopback(FakeLlmServer.Reply("Hi"));
            if (llm is null)
            {
                return;
            }
            await (await admin.GetAsync($"/api/admin/providers/{(await Create(admin, llm.BaseUrl)).Id}/test-stream")).ReadEvents(); // Warm-up.
            var before = llm.Requests.Count;
            var provider = await Create(admin, $"http://localhost:{new Uri(llm.BaseUrl).Port}/v1");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var events = await (await admin.GetAsync($"/api/admin/providers/{provider.Id}/test-stream")).ReadEvents();
            var elapsed = watch.Elapsed;
            if (llm.Requests.Count == before && attempt < 10)
            {
                continue;
            }
            Assert.Equal(before + 1, llm.Requests.Count);
            Assert.Equal(["delta", "usage", "done"], events.Select(e => e.Type));
            Assert.True(elapsed < TimeSpan.FromSeconds(1.5), $"The call took {elapsed}.");
            return;
        }
    }

    [Fact]
    public async Task A_localhost_provider_listening_on_both_loopback_addresses_connects_at_once()
    {
        if (await OnBothLoopbacks(FakeLlmServer.Reply("Hi")) is not { } servers)
        {
            return;
        }
        await using var ipv6 = servers.Ipv6;
        await using var ipv4 = servers.Ipv4;
        var port = new Uri(ipv6.BaseUrl).Port;
        var (admin, _) = await _app.Admin();
        await (await admin.GetAsync($"/api/admin/providers/{(await Create(admin, ipv4.BaseUrl)).Id}/test-stream")).ReadEvents(); // Warm-up.

        await AssertQuickLocalhostCall(admin, port);
        Assert.Single(ipv4.Requests.Skip(1).Concat(ipv6.Requests));
    }

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST", true)]
    [InlineData("localhost.", true)]
    [InlineData("lmstudio.localhost", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("mylocalhost", false)]
    [InlineData("localhost.example.com", false)]
    public void Loopback_names_are_localhost_and_its_subdomains(string host, bool loopback) =>
        Assert.Equal(loopback, LoopbackFirst.IsLoopbackName(host));
}
