using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record HostUsageRow(long Calls, long PromptTokens, long CompletionTokens, long ReasoningTokens, long EstimatedCalls, long TotalTokens);
public sealed record AdminAdventureUsageRow(long Id, string Title, HostUsageRow Usage);
public sealed record ProviderUsageRow(long ProviderId, string ProviderName, string NameStatus, HostUsageRow Usage);
public sealed record InspectorTotalsRow(HostUsageRow Usage);
public sealed record ProviderUsageReportRow(int RetentionDays, DateTimeOffset Since, List<ProviderUsageRow> Providers);

/// <summary>
/// The usage display (#29, spec §7): the host sees their adventure's token totals (never the calls themselves); admins see the totals of
/// every adventure, of every provider over the call log's retention, and of each call in the inspector, and they agree.
/// </summary>
public sealed class UsageTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private TestApp _app;

    public UsageTests() => _app = new TestApp(dataDirectory: _directory);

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

    private async Task<Table> Started(Func<HttpContext, Task> script)
    {
        var table = await Table.CreateAsync(_app, script);
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static async Task<HostUsageRow> UsageOk(HttpClient host, long adventureId)
    {
        var response = await host.GetAsync($"/api/adventures/{adventureId}/usage");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HostUsageRow>())!;
    }

    [Fact]
    public async Task The_host_sees_the_token_totals_of_their_adventure()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        var usage = await UsageOk(table.Alice, table.Id);

        // Two calls at the fake server's 100 prompt and 20 completion tokens each.
        Assert.Equal(new HostUsageRow(2, 200, 40, 0, 0, 240), usage);
    }

    [Fact]
    public async Task An_adventure_without_calls_has_zero_totals()
    {
        var table = await Table.CreateAsync(_app, Reply("unused"));
        _tables.Add(table);

        Assert.Equal(new HostUsageRow(0, 0, 0, 0, 0, 0), await UsageOk(table.Alice, table.Id));
    }

    [Fact]
    public async Task The_hosts_totals_say_how_many_calls_have_estimated_tokens()
    {
        var bible = Stream(Delta(new string('b', 300)), Finish(), "[DONE]");
        var table = await Started(Sequence(bible, Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        var usage = await UsageOk(table.Alice, table.Id);

        Assert.Equal((2, 1), (usage.Calls, usage.EstimatedCalls));
        Assert.Equal(20 + 100, usage.CompletionTokens); // the opening's reported 20, the bible's 300 characters at three per token
    }

    [Fact]
    public async Task Only_the_host_sees_the_usage_players_get_403_and_everyone_else_404()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        var (outsider, _) = await _app.ActiveUser(table.Admin, "carol");
        var url = $"/api/adventures/{table.Id}/usage";

        var player = await table.Bob.GetAsync(url);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(url)).StatusCode);
        // An admin who takes no part in the adventure reads its totals in the admin list, not here.
        Assert.Equal(HttpStatusCode.NotFound, (await table.Admin.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.GetAsync("/api/adventures/9999/usage")).StatusCode);
    }

    [Fact]
    public async Task The_hosts_totals_outlive_the_call_logs_pruning()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        Execute(_app, "UPDATE call_log SET at = strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00', 'now', '-40 days')");
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { callLogRetentionDays = 30 })).StatusCode);
        await PlayEvents.WaitUntilAsync(() => _app.Count("call_log") == 0, "the old entries pruned");

        Assert.Equal(new HostUsageRow(2, 200, 40, 0, 0, 240), await UsageOk(table.Alice, table.Id));
    }

    [Fact]
    public async Task Admins_see_the_totals_of_every_adventure_in_the_adventure_list()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);
        var idle = await table.Alice.CreateAdventureOk("Quiet Shores");

        var list = (await table.Admin.GetFromJsonAsync<List<AdminAdventureUsageRow>>("/api/admin/adventures"))!;

        Assert.Equal(new HostUsageRow(2, 200, 40, 0, 0, 240), list.Single(a => a.Id == table.Id).Usage);
        Assert.Equal(new HostUsageRow(0, 0, 0, 0, 0, 0), list.Single(a => a.Id == idle.Id).Usage);
    }

    private static async Task<ProviderUsageReportRow> ProviderUsageOk(HttpClient admin)
    {
        var response = await admin.GetAsync("/api/admin/usage");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProviderUsageReportRow>())!;
    }

    private static async Task<long> CreateProvider(HttpClient admin, string baseUrl, string name)
    {
        var created = await admin.PostAsJsonAsync("/api/admin/providers", new { name, baseUrl, narrationModel = "fake-7b" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    private static async Task TestProvider(HttpClient admin, long provider) =>
        await (await admin.GetAsync($"/api/admin/providers/{provider}/test-stream?prompt=Hello")).ReadEvents();

    [Fact]
    public async Task Admins_see_the_totals_per_provider_over_the_retention_with_its_provider_tests()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await using var spare = await FakeLlmServer.StartAsync(Stream(Delta("Hi"), Finish(), Usage(7, 3), "[DONE]"));
        var spareId = await CreateProvider(table.Admin, spare.BaseUrl, "Spare box");
        await TestProvider(table.Admin, spareId);
        await TestProvider(table.Admin, spareId);
        await table.Admin.WaitForCallsAsync(table.Id, 2);
        await table.Admin.WaitForCallsAsync(null, 2);

        var report = await ProviderUsageOk(table.Admin);

        Assert.Equal(30, report.RetentionDays);
        Assert.InRange(report.Since, DateTimeOffset.UtcNow.AddDays(-30).AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(-30).AddMinutes(5));
        Assert.Equal(
            [new ProviderUsageRow(table.ProviderId, "fake", "current", new HostUsageRow(2, 200, 40, 0, 0, 240)),
                new ProviderUsageRow(spareId, "Spare box", "current", new HostUsageRow(2, 14, 6, 0, 0, 20))],
            report.Providers);
    }

    [Fact]
    public async Task Per_provider_totals_count_only_the_calls_within_the_retention_while_the_adventures_totals_keep_them()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        // The oldest call is past the retention but not yet pruned: the pruner runs hourly.
        Execute(_app, "UPDATE call_log SET at = strftime('%Y-%m-%dT%H:%M:%S.0000000+00:00', 'now', '-31 days') WHERE id = (SELECT MIN(id) FROM call_log)");

        var provider = Assert.Single((await ProviderUsageOk(table.Admin)).Providers);
        Assert.Equal(new HostUsageRow(1, 100, 20, 0, 0, 120), provider.Usage);
        Assert.Equal(new HostUsageRow(2, 200, 40, 0, 0, 240), await UsageOk(table.Alice, table.Id));
    }

    [Fact]
    public async Task A_renamed_providers_rows_sit_together_with_its_current_name_first_and_its_earlier_name_marked()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var first = await CreateProvider(admin, llm.BaseUrl, "Zeta box");
        var second = await CreateProvider(admin, llm.BaseUrl, "Beta box");
        await TestProvider(admin, first);
        await TestProvider(admin, second);
        var renamed = await admin.PutAsJsonAsync($"/api/admin/providers/{first}", new { name = "Alpha box", baseUrl = llm.BaseUrl, narrationModel = "fake-7b" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        await TestProvider(admin, first);
        await admin.WaitForCallsAsync(null, 3);

        var report = await ProviderUsageOk(admin);

        // By provider id, so a renamed provider's rows stay together, its current name first.
        Assert.Equal(
            [(first, "Alpha box", "current", 1L), (first, "Zeta box", "earlier", 1L), (second, "Beta box", "current", 1L)],
            report.Providers.Select(p => (p.ProviderId, p.ProviderName, p.NameStatus, p.Usage.Calls)));
    }

    [Fact]
    public async Task A_deleted_providers_calls_keep_its_name_and_are_marked_as_deleted_or_earlier_when_its_id_is_reused()
    {
        await using var llm = await FakeLlmServer.StartAsync(Reply("Hi"));
        var (admin, _) = await _app.Admin();
        var gone = await CreateProvider(admin, llm.BaseUrl, "Gone box");
        var old = await CreateProvider(admin, llm.BaseUrl, "Old box");
        await TestProvider(admin, gone);
        await TestProvider(admin, old);
        await admin.WaitForCallsAsync(null, 2);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/providers/{old}")).StatusCode);
        // After a restart: a running server never hands out the id of a provider deleted since it started (#90).
        _app.Dispose();
        _app = new TestApp(dataDirectory: _directory);
        admin = _app.Browser();
        (await admin.Login("admin")).EnsureSuccessStatusCode();
        var reused = await CreateProvider(admin, llm.BaseUrl, "New box");
        await TestProvider(admin, reused);
        // Deleted after the new provider took the highest id, so no provider gets this one again.
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/providers/{gone}")).StatusCode);
        await admin.WaitForCallsAsync(null, 3);

        var report = await ProviderUsageOk(admin);

        Assert.Equal(old, reused); // SQLite hands out the highest id again; that is the case this test guards.
        Assert.Equal(
            [(gone, "Gone box", "deleted"), (old, "New box", "current"), (old, "Old box", "earlier")],
            report.Providers.Select(p => (p.ProviderId, p.ProviderName, p.NameStatus)));
    }

    [Fact]
    public async Task Deleting_an_adventure_takes_its_calls_out_of_the_per_provider_totals()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);
        Assert.Equal(2, Assert.Single((await ProviderUsageOk(table.Admin)).Providers).Usage.Calls);

        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);

        // Its call log entries go with it (ADR-0020), and the per-provider totals are summed from them.
        Assert.Empty((await ProviderUsageOk(table.Admin)).Providers);
    }

    [Fact]
    public async Task Reasoning_tokens_add_up_in_the_adventures_and_the_providers_totals()
    {
        var bible = Stream(Delta("Bible."), Finish(), UsageWithReasoning(80, 40, 30), "[DONE]");
        var table = await Started(Sequence(bible, Reply("Opening.")));
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        var expected = new HostUsageRow(2, 180, 60, 30, 0, 240);
        Assert.Equal(expected, await UsageOk(table.Alice, table.Id));
        Assert.Equal(expected, Assert.Single((await ProviderUsageOk(table.Admin)).Providers).Usage);
    }

    [Fact]
    public async Task The_per_provider_totals_are_read_from_an_index_without_the_stored_prompts()
    {
        await _app.Admin(); // the server has started and migrated its database

        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + CallLogStore.ProviderUsageSql;
        command.Parameters.AddWithValue("$since", "2026-01-01T00:00:00.0000000+00:00");
        using var reader = command.ExecuteReader();
        var plan = new List<string>();
        while (reader.Read())
        {
            plan.Add(reader.GetString(3));
        }

        Assert.Contains(plan, step => step.Contains("USING COVERING INDEX call_log_usage_by_time", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_admins_see_the_totals_per_provider()
    {
        var table = await Started(Sequence(Reply("Bible."), Reply("Opening.")));

        Assert.Equal(HttpStatusCode.Forbidden, (await table.Alice.GetAsync("/api/admin/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync("/api/admin/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync("/api/admin/usage")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Alice.GetAsync("/api/admin/adventures")).StatusCode);
    }

    [Fact]
    public async Task The_totals_agree_with_the_tokens_of_the_calls_in_the_inspector()
    {
        // An estimated bible, an opening with reasoning tokens, a failed DM turn without tokens and its automatic retry, and the opening's
        // Archivist call (#17) once the action made it final.
        var bible = Stream(Delta(new string('b', 300)), Finish(), "[DONE]");
        var opening = Stream(Delta("Opening."), Finish(), UsageWithReasoning(90, 50, 25), "[DONE]");
        var table = await Started(Sequence(bible, opening, Failing("http_500"), Reply("Round one.")));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        var calls = await table.Admin.WaitForCallsAsync(table.Id, 5);
        var details = new List<CallDetailRow>();
        foreach (var call in calls)
        {
            details.Add(await table.Admin.CallOk(call.Id));
        }

        var fromCalls = new HostUsageRow(
            calls.Count,
            details.Sum(d => (long)(d.Call.PromptTokens ?? 0)),
            details.Sum(d => (long)(d.Call.CompletionTokens ?? 0)),
            details.Sum(d => (long)(d.Call.ReasoningTokens ?? 0)),
            details.Count(d => d.Call.UsageEstimated),
            details.Sum(d => (long)(d.Call.PromptTokens ?? 0) + (d.Call.CompletionTokens ?? 0)));
        var list = (await table.Admin.GetFromJsonAsync<List<AdminAdventureUsageRow>>("/api/admin/adventures"))!;

        Assert.Equal((5, 1, 25), (fromCalls.Calls, fromCalls.EstimatedCalls, fromCalls.ReasoningTokens)); // one failed without tokens, one estimated
        Assert.Equal(fromCalls, await UsageOk(table.Alice, table.Id));
        Assert.Equal(fromCalls, list.Single(a => a.Id == table.Id).Usage);
        Assert.Equal(fromCalls, Assert.Single((await ProviderUsageOk(table.Admin)).Providers).Usage);
        Assert.Equal(fromCalls, (await table.Admin.GetFromJsonAsync<InspectorTotalsRow>($"/api/admin/adventures/{table.Id}/calls"))!.Usage);
    }

    private static void Execute(TestApp app, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
