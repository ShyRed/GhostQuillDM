using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace GhostQuillDM.Tests;

/// <summary>
/// Admin tooling (#30): one settings screen for the server-wide settings, the all-adventures list with its last activity, and at least one
/// active admin kept however admins change each other at once.
/// </summary>
public sealed class AdminToolingTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private sealed record Settings(bool RegistrationOpen, int MaxPlayersCeiling, int ActionMaxLength, int CallLogRetentionDays, int ChapterFallbackRounds);

    [Fact]
    public async Task The_settings_hold_every_server_wide_setting_with_its_default()
    {
        var (admin, _) = await _app.Admin();

        var settings = await admin.GetFromJsonAsync<Settings>("/api/admin/settings");

        Assert.Equal(new Settings(true, 6, 20_000, 30, 10), settings);
    }

    [Fact]
    public async Task Saving_the_settings_changes_every_given_setting_at_once_and_keeps_the_others()
    {
        var (admin, _) = await _app.Admin();

        var saved = await admin.PutAsJsonAsync("/api/admin/settings",
            new { maxPlayersCeiling = 8, actionMaxLength = 5_000, callLogRetentionDays = 7, chapterFallbackRounds = 25 });

        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(new Settings(true, 8, 5_000, 7, 25), await saved.Content.ReadFromJsonAsync<Settings>());
        (await admin.PutAsJsonAsync("/api/admin/settings", new { registrationOpen = false })).EnsureSuccessStatusCode();
        Assert.Equal(new Settings(false, 8, 5_000, 7, 25), await admin.GetFromJsonAsync<Settings>("/api/admin/settings"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(101)]
    public async Task Chapter_fallback_rounds_outside_2_to_100_are_refused(int rounds)
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = rounds });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_chapter_fallback_rounds", await response.ErrorCode());
        Assert.Equal(10, (await admin.GetFromJsonAsync<Settings>("/api/admin/settings"))!.ChapterFallbackRounds);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(100)]
    public async Task Chapter_fallback_rounds_at_the_bounds_are_saved(int rounds)
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = rounds });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(rounds, (await response.Content.ReadFromJsonAsync<Settings>())!.ChapterFallbackRounds);
    }

    [Fact]
    public async Task One_invalid_setting_refuses_the_whole_save()
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 8, chapterFallbackRounds = 0 });

        Assert.Equal("invalid_chapter_fallback_rounds", await response.ErrorCode());
        Assert.Equal(6, (await admin.GetFromJsonAsync<Settings>("/api/admin/settings"))!.MaxPlayersCeiling);
    }

    [Fact]
    public async Task Only_admins_read_or_save_the_settings()
    {
        var (admin, _) = await _app.Admin();
        var (player, _) = await _app.ActiveUser(admin, "mira");
        var anonymous = _app.Browser();

        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/admin/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await player.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = 20 })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/admin/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = 20 })).StatusCode);
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Put, "/api/admin/settings") { Content = JsonContent.Create(new { chapterFallbackRounds = 20 }) };
        crossOrigin.Headers.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.SendAsync(crossOrigin)).StatusCode);
        Assert.Equal(10, (await admin.GetFromJsonAsync<Settings>("/api/admin/settings"))!.ChapterFallbackRounds);
    }

    private sealed record AdminRow(long Id, string Title, string HostName, string State, int PlayerCount, DateTimeOffset CreatedAt,
        DateTimeOffset LastActivityAt, int FailedJobs);

    [Fact]
    public async Task The_adventure_list_shows_each_adventures_last_activity_most_recent_first()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var start = clock.GetUtcNow();
        using var app = new TestApp(services: s => s.AddSingleton<TimeProvider>(clock));
        var (admin, _) = await app.Admin();
        var (alice, _) = await app.ActiveUser(admin, "alice");
        var older = await alice.CreateAdventureOk("Older");
        clock.Advance(TimeSpan.FromHours(1));
        var newer = await alice.CreateAdventureOk("Newer");
        clock.Advance(TimeSpan.FromHours(1));

        var before = (await admin.GetFromJsonAsync<List<AdminRow>>("/api/admin/adventures"))!;
        // An OOC message is a stored feed event: the older adventure was active last.
        (await alice.PostAsJsonAsync($"/api/adventures/{older.Id}/ooc", new { text = "Anyone there?" })).EnsureSuccessStatusCode();
        var after = (await admin.GetFromJsonAsync<List<AdminRow>>("/api/admin/adventures"))!;

        // Without a feed event, an adventure's last activity is its creation.
        Assert.Equal([(newer.Id, start.AddHours(1)), (older.Id, start)], before.Select(a => (a.Id, a.LastActivityAt)));
        Assert.Equal([(older.Id, start.AddHours(2)), (newer.Id, start.AddHours(1))], after.Select(a => (a.Id, a.LastActivityAt)));
        Assert.Equal([("alice", "setup", 0, start, 0)], after.Where(a => a.Id == older.Id).Select(a => (a.HostName, a.State, a.PlayerCount, a.CreatedAt, a.FailedJobs)));
    }

    [Fact]
    public async Task The_adventure_list_reads_each_adventures_feed_and_given_up_jobs_through_an_index()
    {
        await _app.Admin();
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + GhostQuillDM.Adventures.AdventureStore.AdminListSql;
        var plan = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                plan.Add(reader.GetString(3));
            }
        }

        // One full scan of the adventures is expected; their jobs and feed events must never be scanned per adventure.
        Assert.DoesNotContain(plan, p => p.StartsWith("SCAN j", StringComparison.Ordinal) || p.StartsWith("SCAN f", StringComparison.Ordinal));
        Assert.Contains(plan, p => p.Contains("turn_final_jobs_open", StringComparison.Ordinal));
        Assert.Contains(plan, p => p.Contains("feed_events_adventure", StringComparison.Ordinal));
    }

    /// <summary>What one admin does to the other: demote, lock or delete them.</summary>
    private static Task<HttpResponseMessage> Remove(HttpClient admin, long other, string how) => how switch
    {
        "demote" => admin.PostAsJsonAsync($"/api/admin/users/{other}/admin", new { isAdmin = false }),
        "lock" => admin.PostAsync($"/api/admin/users/{other}/lock", null),
        _ => admin.DeleteAsync($"/api/admin/users/{other}"),
    };

    [Theory]
    [InlineData("demote", "demote")]
    [InlineData("lock", "lock")]
    [InlineData("delete", "delete")]
    [InlineData("demote", "lock")]
    [InlineData("lock", "delete")]
    public async Task Two_admins_removing_each_other_at_the_same_time_always_leave_one_active_admin(string first, string second)
    {
        var (survivor, survivorMe) = await _app.Admin();
        for (var i = 0; i < 12; i++)
        {
            // The survivor and a newly promoted user are the server's only active admins; each removes the other at the same moment.
            var (other, otherMe) = await _app.ActiveUser(survivor, $"admin{i}");
            (await survivor.PostAsJsonAsync($"/api/admin/users/{otherMe.Id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();

            var responses = await Task.WhenAll(Remove(survivor, otherMe.Id, first), Remove(other, survivorMe.Id, second));

            var admins = (await AnyAdminUsers(survivor, other))!.Where(u => u.IsAdmin && u.Status == "active").ToList();
            Assert.Single(admins);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.NoContent);
            if (admins[0].Id != survivorMe.Id)
            {
                (survivor, survivorMe) = (other, otherMe);
            }
        }
    }

    [Theory]
    [InlineData("demote", "demote")]
    [InlineData("lock", "lock")]
    [InlineData("delete", "delete")]
    [InlineData("demote", "lock")]
    [InlineData("lock", "delete")]
    public async Task A_removal_whose_request_was_let_in_before_the_other_admin_was_removed_is_still_refused(string first, string second)
    {
        // The deterministic interleaving of the test above: both requests passed their admin check while both were admins, then the first
        // removal committed before the second ran. The store decides on what is committed when it writes, not on what the request saw.
        var (admin, me) = await _app.Admin();
        var (_, other) = await _app.ActiveUser(admin, "mira");
        (await admin.PostAsJsonAsync($"/api/admin/users/{other.Id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();
        var users = _app.Services.GetRequiredService<GhostQuillDM.Accounts.UserStore>();
        Task<GhostQuillDM.Accounts.UserStore.ChangeResult> Remove(long id, string how) => how switch
        {
            "demote" => users.SetAdminAsync(id, false),
            "lock" => users.LockAsync(id),
            _ => users.DeleteAsync(id),
        };

        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.Done, await Remove(other.Id, first));
        Assert.Equal(GhostQuillDM.Accounts.UserStore.ChangeResult.LastAdmin, await Remove(me.Id, second));
        var remaining = (await users.ListAsync()).Where(u => u.IsAdmin && u.Status == GhostQuillDM.Accounts.UserStatus.Active).Select(u => u.Id);
        Assert.Equal([me.Id], remaining);
    }

    /// <summary>The user list as whichever of the two clients is still an admin sees it.</summary>
    private static async Task<List<UserRow>?> AnyAdminUsers(params HttpClient[] clients)
    {
        foreach (var client in clients)
        {
            var response = await client.GetAsync("/api/admin/users");
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return await response.Content.ReadFromJsonAsync<List<UserRow>>();
            }
        }
        return null;
    }
}
