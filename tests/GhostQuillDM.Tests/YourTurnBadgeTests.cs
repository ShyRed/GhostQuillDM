using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using GhostQuillDM.Data;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The adventure list's "your turn" and "needs you" badges (#28, docs/spec.md §8): computed by the server for each user's list in one query.
/// A player sees "your turn" while their character can act in an open player phase and has not acted; the host sees what needs them (a failed
/// DM turn waiting for Retry, join requests, a deadline that passed with nobody acting) and, unobtrusively, a DM turn still in its edit window.
/// Every item carries the newest finished DM turn, from which the browser tells that a turn was written. Without the Archivist (#17): the fake
/// LLM answers in a fixed order.
/// </summary>
public sealed class YourTurnBadgeTests : IDisposable
{
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly TestApp _app;

    public YourTurnBadgeTests() => _app = new TestApp(services: s =>
    {
        s.AddSingleton<TimeProvider>(_clock);
        TestApp.WithoutArchivist(s);
    });

    public void Dispose() => _app.Dispose();

    /// <summary>A started table in round 1's player phase; the host plays Corin if <paramref name="hostPlays"/>, bob plays Mira.</summary>
    private async Task<Table> PlayingAsync(bool hostPlays, params Func<Microsoft.AspNetCore.Http.HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply("The opening."), .. turns]));
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static async Task<AdventureListItem> ItemAsync(HttpClient who, long id) =>
        (await who.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single(a => a.Id == id);

    /// <summary>The user's list item as JSON text, to compare everything it says.</summary>
    private static async Task<string> RawItemAsync(HttpClient who, long id)
    {
        using var list = JsonDocument.Parse(await who.GetStringAsync("/api/adventures"));
        return list.RootElement.EnumerateArray().Single(a => a.GetProperty("id").GetInt64() == id).GetRawText();
    }

    private void Execute(string sql, long id)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task A_player_sees_your_turn_while_their_character_can_act_and_has_not_acted_and_learns_nothing_of_the_others()
    {
        await using var table = await PlayingAsync(hostPlays: true, Reply("Round one."));
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Brann"));

        Assert.True((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Assert.True((await ItemAsync(table.Alice, table.Id)).YourTurn);
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        Assert.False((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Assert.True((await ItemAsync(table.Alice, table.Id)).YourTurn);

        // Another player acting changes nothing in bob's item: no badge, no count, no hint of what was written.
        var before = await RawItemAsync(table.Bob, table.Id);
        await table.ActOk(carol, 1, "Brann keeps watch.");
        Assert.Equal(before, await RawItemAsync(table.Bob, table.Id));
        using (var item = JsonDocument.Parse(before))
        {
            Assert.False(item.RootElement.TryGetProperty("needs", out _));
            Assert.False(item.RootElement.TryGetProperty("editWindow", out _));
        }

        // The last action starts the DM turn; the next phase is everyone's turn again.
        await table.ActOk(table.Alice, 1, "Corin follows.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.True((await ItemAsync(table.Bob, table.Id)).YourTurn);
    }

    [Fact]
    public async Task A_host_without_a_character_has_no_turn_and_nothing_needs_them_in_a_running_round()
    {
        await using var table = await PlayingAsync(hostPlays: false);

        var host = await ItemAsync(table.Alice, table.Id);
        Assert.False(host.YourTurn);
        Assert.Equal([], host.Needs);
    }

    [Fact]
    public async Task A_Down_or_dead_character_has_no_turn()
    {
        await using var table = await PlayingAsync(hostPlays: true);

        Execute("UPDATE characters SET hp = 0 WHERE adventure_id = $id AND name = 'Mira'", table.Id);
        Assert.False((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Execute("UPDATE characters SET dead = 1 WHERE adventure_id = $id AND name = 'Mira'", table.Id);
        Assert.False((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Assert.True((await ItemAsync(table.Alice, table.Id)).YourTurn);
    }

    [Fact]
    public async Task Paused_and_finished_adventures_show_no_badge()
    {
        await using var table = await PlayingAsync(hostPlays: true);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        Assert.False((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.True((await ItemAsync(table.Bob, table.Id)).YourTurn);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        var host = await ItemAsync(table.Alice, table.Id);
        Assert.Equal((false, false, false), ((await ItemAsync(table.Bob, table.Id)).YourTurn, host.YourTurn, host.EditWindow ?? false));
        Assert.Equal([], host.Needs);
    }

    [Fact]
    public async Task A_failed_DM_turn_needs_the_host_to_retry_and_players_see_no_turn()
    {
        await using var table = await PlayingAsync(hostPlays: false, HttpError(400, "{\"error\":\"bad request\"}"), Reply("Round one."));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(1, "failed");

        Assert.Equal(["retry"], (await ItemAsync(table.Alice, table.Id)).Needs);
        var player = await ItemAsync(table.Bob, table.Id);
        Assert.False(player.YourTurn);
        Assert.Null(player.Needs);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal([], (await ItemAsync(table.Alice, table.Id)).Needs);
        Assert.True((await ItemAsync(table.Bob, table.Id)).YourTurn);
    }

    [Fact]
    public async Task Join_requests_need_the_host_and_only_the_host()
    {
        await using var table = await PlayingAsync(hostPlays: false);
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        var code = (await table.Alice.GetAdventure(table.Id)).InviteCode;
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();

        Assert.Equal(["join_requests"], (await ItemAsync(table.Alice, table.Id)).Needs);
        Assert.Null((await ItemAsync(table.Bob, table.Id)).Needs);
        // Someone who only asked to join learns nothing of the adventure's progress: no turn, no "your turn", nothing the host sees.
        using var requester = JsonDocument.Parse(await RawItemAsync(carol, table.Id));
        Assert.Equal("requested", requester.RootElement.GetProperty("role").GetString());
        Assert.All(new[] { "yourTurn", "turn", "needs", "editWindow", "joinRequestCount" },
            name => Assert.False(requester.RootElement.TryGetProperty(name, out _), name));
    }

    [Fact]
    public async Task While_the_opening_is_still_being_written_there_is_no_turn_and_nothing_to_edit()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), async context =>
        {
            await release.Task;
            await Reply("The opening.")(context);
        }));
        await table.StartOk();
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 2, "the opening's request");

        var host = await ItemAsync(table.Alice, table.Id);
        Assert.Equal(("active", false, null, false), (host.State, host.EditWindow, host.Turn, host.YourTurn));
        Assert.Equal([], host.Needs);

        release.SetResult();
        await table.WaitForPhaseAsync(1, "players");
        Assert.Equal((true, new TurnMarkerRow(0, 1)), ((await ItemAsync(table.Alice, table.Id)).EditWindow, (await ItemAsync(table.Alice, table.Id)).Turn));
    }

    /// <summary>
    /// The list as the browser's notifications read it (#28): bob's item while he has acted in round 1, then once the DM wrote round 1's turn,
    /// is exactly what the fixtures the browser's tests feed to notify.js hold (Fixtures/adventure-list-*.json), but for the ids and times.
    /// </summary>
    [Fact]
    public async Task The_lists_the_browser_tests_read_are_the_servers_own()
    {
        await using var table = await PlayingAsync(hostPlays: true, Reply("Round one."));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        var acted = await Normalized(table.Bob, table.Id);
        await table.ActOk(table.Alice, 1, "Corin follows.");
        await table.WaitForPhaseAsync(2, "players");
        var written = await Normalized(table.Bob, table.Id);

        Assert.True(JsonNode.DeepEquals(Fixture("adventure-list-acted.json"), acted), acted.ToJsonString());
        Assert.True(JsonNode.DeepEquals(Fixture("adventure-list-written.json"), written), written.ToJsonString());
    }

    private static JsonNode Fixture(string name)
    {
        var list = JsonNode.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Fixtures", name)))!.AsArray();
        foreach (var fields in list.Select(item => item!.AsObject()))
        {
            fields.Remove("createdAt");
        }
        return list;
    }

    /// <summary>The user's list with the adventure's id as 1 and without creation times, which differ per run.</summary>
    private static async Task<JsonNode> Normalized(HttpClient who, long id)
    {
        var list = JsonNode.Parse(await who.GetStringAsync("/api/adventures"))!.AsArray();
        foreach (var fields in list.Select(item => item!.AsObject()))
        {
            fields.Remove("createdAt");
            if (fields["id"]!.GetValue<long>() == id)
            {
                fields["id"] = 1;
            }
        }
        return list;
    }

    [Fact]
    public async Task A_deadline_that_passed_with_nobody_acting_needs_the_host_until_the_first_action()
    {
        await using var table = await PlayingAsync(hostPlays: false, Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        Assert.Equal([], (await ItemAsync(table.Alice, table.Id)).Needs);

        _clock.Advance(TimeSpan.FromHours(1));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 1,
            "the deadline to pass");

        Assert.Equal(["deadline_waiting"], (await ItemAsync(table.Alice, table.Id)).Needs);
        Assert.True((await ItemAsync(table.Bob, table.Id)).YourTurn);
        await table.ActOk(table.Bob, 1, "Mira wakes up.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal([], (await ItemAsync(table.Alice, table.Id)).Needs);
    }

    [Fact]
    public async Task The_host_alone_sees_a_DM_turn_in_its_edit_window_which_needs_nobody()
    {
        await using var table = await PlayingAsync(hostPlays: true, Reply("Round one."));

        var host = await ItemAsync(table.Alice, table.Id);
        Assert.Equal((true, 0), (host.EditWindow, host.Needs!.Count));
        Assert.Null((await ItemAsync(table.Bob, table.Id)).EditWindow);

        // The first action of the round makes the opening final.
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        Assert.False((await ItemAsync(table.Alice, table.Id)).EditWindow);
    }

    [Fact]
    public async Task Every_item_names_the_newest_DM_turn_written_by_the_DM_so_the_browser_sees_a_new_one()
    {
        await using var table = await PlayingAsync(hostPlays: false, Reply("The opening, again."), Reply("Round one."));
        Assert.Equal(new TurnMarkerRow(0, 1), (await ItemAsync(table.Bob, table.Id)).Turn);

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "The opening, again.", "the regenerated opening");
        Assert.Equal(new TurnMarkerRow(0, 2), (await ItemAsync(table.Bob, table.Id)).Turn);

        // The host's own edit is not the DM writing.
        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(0, "The host's opening.")).StatusCode);
        Assert.Equal(new TurnMarkerRow(0, 2), (await ItemAsync(table.Bob, table.Id)).Turn);

        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(new TurnMarkerRow(1, 1), (await ItemAsync(table.Alice, table.Id)).Turn);
    }

    [Fact]
    public async Task An_adventure_in_Setup_has_no_turn_and_no_badges()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var created = await alice.CreateAdventureOk();

        var item = await ItemAsync(alice, created.Id);
        Assert.Equal((false, null, false), (item.YourTurn, item.Turn, item.EditWindow));
        Assert.Equal([], item.Needs);
    }

    [Fact]
    public async Task The_whole_list_with_its_badges_is_one_query_that_finds_rounds_turns_actions_and_characters_by_index()
    {
        await using var table = await PlayingAsync(hostPlays: true);
        // A second adventure, so the list has more than one row to compute badges for.
        await table.Alice.CreateAdventureOk("A second tale");
        var store = _app.Services.GetRequiredService<GhostQuillDM.Adventures.AdventureStore>();

        System.Collections.Concurrent.ConcurrentQueue<string> statements;
        using (SqlTrace.Record(out statements))
        {
            Assert.Equal(2, (await store.ListForUserAsync(table.AliceMe.Id)).Count);
        }

        var sql = Assert.Single(statements);
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var explain = connection.CreateCommand();
        explain.CommandText = "EXPLAIN QUERY PLAN " + sql;
        explain.Parameters.AddWithValue("$user", table.AliceMe.Id);
        var plan = new List<string>();
        using (var reader = explain.ExecuteReader())
        {
            while (reader.Read())
            {
                plan.Add(reader.GetString(3));
            }
        }
        // Only the adventures themselves are walked (as the list always did); everything that grows with play is looked up by index.
        Assert.All(plan.Where(p => p.StartsWith("SCAN", StringComparison.Ordinal)), p => Assert.StartsWith("SCAN a ", p + " "));
        // The newest DM turn is found walking the rounds backwards by index, not sorted: the list's own order is the only sort.
        Assert.Single(plan, p => p.Contains("TEMP B-TREE", StringComparison.Ordinal));
        Assert.Contains(plan, p => p.Contains("SEARCH", StringComparison.Ordinal) && p.Contains("dm_turns", StringComparison.Ordinal));
    }
}
