using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The call log (#16, spec §7, ADR-0020): every LLM call is stored with its prompt, reply, tokens and timing, per adventure and purpose,
/// written in the background; admins read it in a per-adventure inspector; entries are pruned after the admin's retention.
/// </summary>
public sealed class CallLogTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private TestApp _app;

    public CallLogTests() => _app = new TestApp(dataDirectory: _directory);

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    private async Task<Table> Started(Func<HttpContext, Task> script, string? utilityModel = null, bool hostPlays = false)
    {
        var table = await Table.CreateAsync(_app, script, utilityModel: utilityModel);
        _tables.Add(table);
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    [Fact]
    public async Task The_bible_and_the_opening_are_logged_with_prompt_reply_tokens_and_timing()
    {
        var table = await Started(Sequence(Reply("SECRET-", "BIBLE"), Reply("The tide ", "turns.")));

        var calls = await table.Admin.WaitForCallsAsync(table.Id, 2);

        Assert.Equal(["bible", "opening"], calls.Select(c => c.Purpose));
        var opening = calls[1];
        Assert.Equal(("ok", "fake-7b", "fake", table.ProviderId), (opening.Outcome, opening.RequestedModel, opening.ProviderName, opening.ProviderId));
        Assert.Equal((0, 1, false), (opening.Round, opening.Attempt, opening.Retry));
        Assert.Equal((100, 20, false), (opening.PromptTokens, opening.CompletionTokens, opening.UsageEstimated));
        Assert.True(opening.LatencyMs >= 0);
        Assert.NotNull(opening.FirstTokenMs);
        Assert.Null(opening.JsonMode);

        var detail = await table.Admin.CallOk(opening.Id);
        Assert.Equal("The tide turns.", detail.Response);
        Assert.Equal("stop", detail.FinishReason);
        Assert.Equal(table.Id, detail.AdventureId);
        var sent = table.Messages(1);
        Assert.Equal(sent, detail.Messages.Select(m => (m.Role, m.Content)));
        Assert.Contains("SECRET-BIBLE", detail.Messages[0].Content);
        Assert.Equal(2048, detail.MaxTokens);
        Assert.Equal("SECRET-BIBLE", (await table.Admin.CallOk(calls[0].Id)).Response);
    }

    [Fact]
    public async Task Round_turns_regenerations_and_automatic_retries_are_logged_with_their_round_and_attempt()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening."), Failing("http_500"), Reply("Round one."), Reply("Again.")));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);

        // The opening's Archivist call (#17) is logged too; this test looks at the DM's.
        var calls = (await table.Admin.WaitForCallsAsync(table.Id, 6)).Where(c => c.Purpose != "archivist").ToList();

        Assert.Equal(
            [("dm_turn", 1, 1, false, "http_error"), ("dm_turn", 1, 2, true, "ok"), ("regeneration", 1, 3, false, "ok")],
            calls.Skip(2).Select(c => (c.Purpose, c.Round!.Value, c.Attempt!.Value, c.Retry, c.Outcome)));
        var failed = await table.Admin.CallOk(calls[2].Id);
        Assert.Equal((500, "HTTP 500: model not loaded"), (failed.HttpStatus, failed.Error));
        // A call that never reached the model used no tokens.
        Assert.Equal((null, null, false), (failed.Call.PromptTokens, failed.Call.CompletionTokens, failed.Call.UsageEstimated));
    }

    [Fact]
    public async Task Condensing_an_action_is_logged_on_the_utility_model()
    {
        var dm = Sequence(Reply("Bible."), Reply("Opening."), Reply("Fine."));
        var table = await Started(Route(Table.IsCondensing, Reply("MIRA-CONDENSED"), dm), utilityModel: "fake-utility", hostPlays: true);
        var limit = (await table.Round(table.Bob)).ActionReadLimit!.Value;

        await table.ActOk(table.Bob, 1, "Mira " + new string('x', limit + 500));
        await table.WaitForCondensedAsync(table.Bob);

        // The opening's Archivist call (#17), started by the same action, may come before or after it.
        var condense = (await table.Admin.WaitForCallsAsync(table.Id, 4)).Single(c => c.Purpose == "condense");
        Assert.Equal(("condense", "fake-utility", "ok", false), (condense.Purpose, condense.RequestedModel, condense.Outcome, condense.Retry));
        Assert.Equal("MIRA-CONDENSED", (await table.Admin.CallOk(condense.Id)).Response);
    }

    [Fact]
    public async Task Without_usage_from_the_server_the_tokens_are_estimated_and_marked_so()
    {
        var bible = Stream(Delta(new string('b', 300)), Finish(), "[DONE]");
        var table = await Started(Sequence(bible, Reply("Opening.")));

        var call = (await table.Admin.WaitForCallsAsync(table.Id, 2))[0];

        Assert.True(call.UsageEstimated);
        Assert.Equal(100, call.CompletionTokens); // 300 characters at about three per token.
        Assert.True(call.PromptTokens > 0);
    }

    [Fact]
    public async Task A_reasoning_models_thinking_and_its_reasoning_tokens_are_logged_apart_from_its_reply()
    {
        var bible = Stream(Reasoning("Let me think "), Reasoning("about secrets."), Delta("SECRET-BIBLE"), Finish(), UsageWithReasoning(80, 40, 30), "[DONE]");
        var table = await Started(Sequence(bible, Reply("Opening.")));

        var call = (await table.Admin.WaitForCallsAsync(table.Id, 2))[0];
        var detail = await table.Admin.CallOk(call.Id);

        Assert.Equal(("SECRET-BIBLE", "Let me think about secrets."), (detail.Response, detail.Reasoning));
        Assert.Equal((80, 40, 30, false), (call.PromptTokens, call.CompletionTokens, call.ReasoningTokens, call.UsageEstimated));
    }

    [Fact]
    public async Task The_adventures_token_totals_add_up_its_calls_and_outlive_pruning()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        Age(table.App, days: 40);
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { callLogRetentionDays = 30 })).StatusCode);
        await PlayEvents.WaitUntilAsync(() => _app.Count("call_log") == 0, "the old entries pruned after the retention was saved");
        var page = await table.Admin.CallsOk(table.Id);

        Assert.Empty(page.Calls);
        Assert.Equal(new UsageRow(2, 200, 40, 0, 0), page.Usage);
    }

    [Fact]
    public async Task A_provider_test_is_logged_without_an_adventure_with_the_model_that_really_answered()
    {
        await using var llm = await FakeLlmServer.StartAsync(Stream(DeltaFrom("ibm/granite-4.1-8b", "Hi"), Finish(), "[DONE]"));
        var (admin, _) = await _app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);

        await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream?prompt=Hello")).ReadEvents();

        var call = Assert.Single(await admin.WaitForCallsAsync(null, 1));
        Assert.Equal(("provider_test", "fake-7b", "ibm/granite-4.1-8b", true), (call.Purpose, call.RequestedModel, call.AnsweringModel, call.ModelSubstituted));
        var detail = await admin.CallOk(call.Id);
        Assert.Null(detail.AdventureId);
        Assert.Null(detail.AdventureTitle);
        Assert.Equal([new MessageRow("user", "Hello")], detail.Messages);
    }

    [Fact]
    public async Task Only_admins_may_read_the_call_log_and_the_host_is_not_one()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        var call = (await table.Admin.WaitForCallsAsync(table.Id, 1))[0];

        foreach (var url in new[] { $"/api/admin/adventures/{table.Id}/calls", "/api/admin/calls", $"/api/admin/calls/{call.Id}" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await table.Alice.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync(url)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await table.Admin.GetAsync("/api/admin/adventures/9999/calls")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Admin.GetAsync("/api/admin/calls/9999")).StatusCode);
    }

    [Fact]
    public async Task Deleting_an_adventure_deletes_its_call_log()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        var call = (await table.Admin.WaitForCallsAsync(table.Id, 2))[0];

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/adventures/{table.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await table.Admin.GetAsync($"/api/admin/calls/{call.Id}")).StatusCode);
        Assert.Equal(0, _app.Count("call_log"));
        Assert.Equal(0, _app.Count("adventure_usage"));
    }

    [Fact]
    public async Task The_inspector_pages_through_the_calls_newest_first()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);
        for (var i = 0; i < 52; i++)
        {
            await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
        }
        await admin.WaitForCallsAsync(null, 50);
        await PlayEvents.WaitUntilAsync(() => _app.Count("call_log") == 52, "every call in the log");

        var first = await admin.CallsOk();
        var second = await admin.CallsOk(before: first.Next);

        Assert.Equal(50, first.Calls.Count);
        Assert.Equal(first.Calls.Select(c => c.Id).OrderDescending(), first.Calls.Select(c => c.Id));
        Assert.Equal(2, second.Calls.Count);
        Assert.Null(second.Next);
        Assert.True(second.Calls[0].Id < first.Calls[^1].Id);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(366)]
    public async Task The_retention_must_be_between_1_and_365_days(int days)
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PutAsJsonAsync("/api/admin/settings", new { callLogRetentionDays = days });

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_call_log_retention"), (response.StatusCode, await response.ErrorCode()));
    }

    [Fact]
    public async Task The_retention_defaults_to_30_days_and_an_admin_can_change_it()
    {
        var (admin, _) = await _app.Admin();

        Assert.Equal(30, (await admin.CallsOk()).RetentionDays);
        var saved = await admin.PutAsJsonAsync("/api/admin/settings", new { callLogRetentionDays = 7 });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(7, (await admin.CallsOk()).RetentionDays);
        Assert.Contains("\"callLogRetentionDays\":7", await admin.GetStringAsync("/api/admin/settings"));
    }

    [Fact]
    public async Task Entries_older_than_the_retention_are_pruned_at_startup()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);
        Age(_app, days: 31, onlyFirst: true);

        _app.Dispose();
        _app = new TestApp(dataDirectory: _directory);
        var admin = _app.Browser();
        Assert.Equal(HttpStatusCode.OK, (await admin.Login("admin")).StatusCode);

        await PlayEvents.WaitUntilAsync(() => _app.Count("call_log") == 1, "the old entry pruned");
        Assert.Equal("opening", Assert.Single((await admin.CallsOk(table.Id)).Calls).Purpose);
    }

    [Fact]
    public async Task Entries_older_than_the_retention_are_pruned_by_the_background_timer()
    {
        _app.Dispose();
        _app = new TestApp(dataDirectory: Path.Join(_directory, "timer"),
            settings: new Dictionary<string, string> { ["GhostQuill:CallLogPruneInterval"] = "00:00:00.200" });
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        Age(_app, days: 31, onlyFirst: true);

        await PlayEvents.WaitUntilAsync(() => _app.Count("call_log") == 1, "the old entry pruned");
    }

    [Fact]
    public async Task A_failed_log_write_never_fails_the_call_and_later_entries_are_written_again()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);
        Execute(_app, "CREATE TRIGGER refuse_call_log BEFORE INSERT ON call_log BEGIN SELECT RAISE(ABORT, 'no'); END;");

        var events = await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();

        Assert.Equal(["delta", "usage", "done"], events.Select(e => e.Type));
        // Wait until the writer has tried (and failed) to write the entry before the trigger goes.
        var inbox = _app.Services.GetRequiredService<CallLog>();
        await PlayEvents.WaitUntilAsync(() => inbox.QueuedBytes == 0, "the failed write");
        Execute(_app, "DROP TRIGGER refuse_call_log;");
        await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
        Assert.Single(await admin.WaitForCallsAsync(null, 1));
    }

    [Fact]
    public async Task A_slow_log_write_never_delays_the_call()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);

        // Another writer holds the database's write lock, so the log write has to wait for it.
        await using (var blocker = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            await blocker.OpenAsync();
            await using var transaction = blocker.BeginTransaction(deferred: false);
            var watch = Stopwatch.StartNew();
            var events = await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
            Assert.Equal(["delta", "usage", "done"], events.Select(e => e.Type));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"The call took {watch.Elapsed}.");
            await Task.Delay(300);
            Assert.Equal(0, _app.Count("call_log"));
            await transaction.CommitAsync();
        }

        Assert.Single(await admin.WaitForCallsAsync(null, 1));
    }

    [Fact]
    public async Task An_entry_keeps_the_name_its_provider_had_even_when_a_new_provider_gets_its_id()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var old = await CreateProvider(admin, llm.BaseUrl, "Old box");
        await (await admin.GetAsync($"/api/admin/providers/{old}/test-stream")).ReadEvents();
        await admin.WaitForCallsAsync(null, 1);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/providers/{old}")).StatusCode);
        // After a restart: a running server never hands out the id of a provider deleted since it started (#90).
        _app.Dispose();
        _app = new TestApp(dataDirectory: _directory);
        admin = _app.Browser();
        (await admin.Login("admin")).EnsureSuccessStatusCode();
        var reused = await CreateProvider(admin, llm.BaseUrl, "New box");

        Assert.Equal(old, reused); // SQLite hands out the id again; that is the case this test guards.
        var call = Assert.Single((await admin.CallsOk()).Calls);
        Assert.Equal(("Old box", old), (call.ProviderName, call.ProviderId));
    }

    [Fact]
    public async Task Entries_beyond_the_inboxs_byte_cap_are_dropped_while_the_call_goes_on()
    {
        using var app = new TestApp(dataDirectory: Path.Join(_directory, "cap"),
            settings: new Dictionary<string, string> { ["GhostQuill:CallLogQueueBytes"] = "1200" });
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);

        // The database is locked, so the first entry waits in the writer; each entry is about 600 bytes, so the next ones do not fit.
        await using (var blocker = new SqliteConnection($"Data Source={app.DatabasePath}"))
        {
            await blocker.OpenAsync();
            await using var transaction = blocker.BeginTransaction(deferred: false);
            for (var i = 0; i < 3; i++)
            {
                var events = await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
                Assert.Equal("done", events[^1].Type);
            }
            await transaction.CommitAsync();
        }

        await admin.WaitForCallsAsync(null, 1);
        await Task.Delay(300);
        Assert.Equal(1, app.Count("call_log"));
    }

    [Fact]
    public async Task Entries_still_waiting_when_the_server_stops_are_written_before_it_ends()
    {
        var directory = Path.Join(_directory, "stop");
        var app = new TestApp(dataDirectory: directory);
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await app.Admin();
        var provider = await CreateProvider(admin, llm.BaseUrl);
        var database = app.DatabasePath;

        await using (var blocker = new SqliteConnection($"Data Source={database}"))
        {
            await blocker.OpenAsync();
            await using var transaction = blocker.BeginTransaction(deferred: false);
            await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
            await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream")).ReadEvents();
            var stopping = Task.Run(app.Dispose);
            await Task.Delay(500);
            await transaction.CommitAsync();
            await stopping.WaitAsync(TimeSpan.FromSeconds(30));
        }

        await using var check = new SqliteConnection($"Data Source={database}");
        await check.OpenAsync();
        await using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM call_log";
        Assert.Equal(2L, await count.ExecuteScalarAsync());
    }

    private static async Task<long> CreateProvider(HttpClient admin, string baseUrl, string name = "fake")
    {
        var created = await admin.PostAsJsonAsync("/api/admin/providers", new { name, baseUrl, narrationModel = "fake-7b" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    /// <summary>Moves call log entries back in time (all, or only the oldest), as no API can.</summary>
    private static void Age(TestApp app, int days, bool onlyFirst = false) => Execute(app,
        $"UPDATE call_log SET at = strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00', 'now', '-{days} days')"
        + (onlyFirst ? " WHERE id = (SELECT MIN(id) FROM call_log)" : string.Empty));

    private static void Execute(TestApp app, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
