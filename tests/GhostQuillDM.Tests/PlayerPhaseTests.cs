using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The player phase (#9, spec §5, ADR-0015): every character with a player submits and edits one action per round until the DM turn
/// starts; the turn starts once everyone has acted or the host forces it; it streams to everyone, is stored, and opens the next round.
/// Until then, an action's text reaches nobody but its author.
/// </summary>
public sealed class PlayerPhaseTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly TestApp _app = new();
    private readonly List<Table> _tables = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>A started adventure in round 1's player phase: bob plays Mira, alice hosts and plays Corin (unless told otherwise).</summary>
    private async Task<Table> Playing(Func<HttpContext, Task>[] turns, bool hostPlays = true, string opening = Opening,
        Func<HttpContext, Task>? condense = null)
    {
        var dm = Sequence([Reply("SECRET-BIBLE"), Reply(opening), .. turns]);
        var table = await Table.CreateAsync(_app, condense is null ? dm : Route(Table.IsCondensing, condense, dm));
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
    public async Task Each_player_submits_and_edits_one_action_and_the_turn_starts_streams_and_opens_the_next_round_once_everyone_has_acted()
    {
        var table = await Playing([Reply("Waves ", "crash.")]);
        await using var bobStream = await table.Stream(table.Bob);
        await bobStream.UntilAsync("dm_turn");

        var first = await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        var edited = await table.ActOk(table.Bob, 1, "Mira climbs the *north* tower.");
        var aliceView = await table.Round(table.Alice);
        var (submitted, _) = await bobStream.UntilAsync("action_submitted");

        Assert.Equal(("players", "Mira climbs the tower."), (first.Phase, first.MyAction!.Text));
        Assert.Equal("Mira climbs the *north* tower.", edited.MyAction!.Text);
        Assert.Equal((1, "players"), (aliceView.Round, aliceView.Phase));
        Assert.Equal([("Mira", "bob", true), ("Corin", "alice", false)],
            aliceView.Characters.OrderByDescending(c => c.Acted).Select(c => (c.Name, c.Player, c.Acted)));
        Assert.Null(aliceView.MyAction);
        Assert.Equal("Mira", submitted.Data<ActionSubmittedRow>().CharacterName);

        var last = await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        Assert.Equal("writing", last.Phase);

        var (started, _) = await bobStream.UntilAsync("dm_turn_started");
        var (turn, streamed) = await bobStream.UntilAsync("dm_turn");
        var reveal = started.Data<DmTurnStartedRow>();
        Assert.Equal((1, 1, false), (reveal.Round, reveal.Attempt, reveal.Forced));
        Assert.Equal([("Mira", false, "Mira climbs the *north* tower."), ("Corin", false, "Corin keeps watch.")],
            reveal.Actions.OrderBy(a => a.CharacterName == "Corin").Select(a => (a.CharacterName, a.HoldingBack, a.Text)));
        Assert.NotNull(started.Id);
        Assert.Equal((1, 1, "Waves crash."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        Assert.Contains(streamed, e => e.Type == "dm_turn_delta");
        Assert.Equal("Waves crash.", _app.Text(
            "SELECT d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1 AND d.status = 'done'", table.Id));
        // One action per character, as last edited; the next round's player phase is open.
        Assert.Equal(2, _app.Count("actions"));
        var next = await table.WaitForPhaseAsync(2, "players");
        Assert.All(next.Characters, c => Assert.False(c.Acted));
        Assert.Equal("players", (await table.Round(table.Bob)).Phase);
    }

    [Fact]
    public async Task Until_the_dm_turn_starts_no_api_or_feed_event_shows_an_action_to_anyone_but_its_author()
    {
        const string Secret = "SECRET-PLAN-42 <b>sneak</b>";
        var gate = new TaskCompletionSource();
        var table = await Playing([Stream(Delta("Later."), gate.Task, Finish(), "[DONE]")]);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Cass"));
        await using var aliceStream = await table.Stream(table.Alice);

        var own = await table.Act(table.Bob, 1, Secret);
        Assert.Contains("SECRET-PLAN-42", await own.Content.ReadAsStringAsync());
        await aliceStream.UntilAsync("action_submitted");

        foreach (var other in new[] { table.Alice, carol })
        {
            foreach (var url in new[] { "round", "", "characters", "bible" })
            {
                var body = await (await other.GetAsync($"/api/adventures/{table.Id}/{url}".TrimEnd('/'))).Content.ReadAsStringAsync();
                Assert.DoesNotContain("SECRET-PLAN", body);
            }
            await using var replay = await table.Stream(other);
            var events = new List<SseEvent>();
            while (await replay.NextAsync(TimeSpan.FromMilliseconds(300)) is { } e)
            {
                events.Add(e);
                if (e.Type == "action_submitted")
                {
                    break;
                }
            }
            Assert.DoesNotContain(events, e => e.Data.Contains("SECRET-PLAN", StringComparison.Ordinal));
            Assert.Contains(events, e => e.Type == "action_submitted");
        }
        Assert.True(await aliceStream.QuietForAsync(TimeSpan.FromMilliseconds(200)));

        // Once the DM turn starts, everyone may read every action of the round.
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (started, _) = await aliceStream.UntilAsync("dm_turn_started");
        Assert.Contains(started.Data<DmTurnStartedRow>().Actions, a => a.Text == Secret);
        gate.SetResult();
    }

    [Fact]
    public async Task The_host_can_force_the_turn_and_characters_without_an_action_are_holding_back_which_the_prompt_says()
    {
        var table = await Playing([Reply("Corin waits.")]);
        await using var bobStream = await table.Stream(table.Bob);
        await table.ActOk(table.Bob, 1, "Mira dives into the waves.");

        var forced = await table.ForceTurn();

        Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
        var (started, _) = await bobStream.UntilAsync("dm_turn_started");
        var reveal = started.Data<DmTurnStartedRow>();
        Assert.True(reveal.Forced);
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Corin", HoldingBack: true, Text: "" });
        await bobStream.UntilAsync("dm_turn");
        var prompt = table.Messages(2)[^1].Content;
        Assert.Contains("<action character=\"Mira\">\nMira dives into the waves.\n</action>", prompt);
        Assert.Contains("<action character=\"Corin\">\n(holding back", prompt);
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM actions WHERE kind = 'holding_back' AND character_name = 'Corin'"));
        // While the turn is written, the round view lists the round as recorded: Corin is holding back.
        Assert.Equal(2, (await table.WaitForPhaseAsync(2, "players")).Round);
    }

    [Fact]
    public async Task A_host_without_a_character_only_forces_the_turn_and_a_round_where_everyone_holds_back_still_gets_its_turn()
    {
        var table = await Playing([Reply("Silence.")], hostPlays: false);

        var hostActs = await table.Act(table.Alice, 1, "I act.");
        var forced = await table.ForceTurn();

        Assert.Equal((HttpStatusCode.Forbidden, "no_character"), (hostActs.StatusCode, await hostActs.ErrorCode()));
        Assert.Equal(HttpStatusCode.OK, forced.StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Contains("<action character=\"Mira\">\n(holding back", table.Messages(2)[^1].Content);
    }

    [Fact]
    public async Task Actions_and_forcing_are_refused_with_error_codes_outside_the_open_player_phase()
    {
        var gate = new TaskCompletionSource();
        var table = await Playing([Stream(Delta("Slowly."), gate.Task, Finish(), "[DONE]")]);
        var (outsider, _) = await _app.ActiveUser(table.Admin, "eve");
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);

        Assert.Equal(HttpStatusCode.NotFound, (await table.Act(outsider, 1, "Hi")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.ForceTurn(outsider)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/adventures/{table.Id}/round")).StatusCode);
        await Refused(table.Act(carol, 1, "I have no character."), HttpStatusCode.Forbidden, "no_character");
        await Refused(table.ForceTurn(table.Bob), HttpStatusCode.Forbidden, "not_host");
        await Refused(table.Act(table.Bob, 1, "   "), HttpStatusCode.BadRequest, "invalid_action");
        await Refused(table.Act(table.Bob, 1, "\u200B\u200B"), HttpStatusCode.BadRequest, "invalid_action");
        await Refused(table.Act(table.Bob, 1, "Bell\u0007"), HttpStatusCode.BadRequest, "invalid_characters");
        await Refused(table.Act(table.Bob, null, "No round."), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Act(table.Bob, 2, "Too early."), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Act(table.Bob, 0, "The opening."), HttpStatusCode.BadRequest, "invalid_round");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        await Refused(table.Act(table.Bob, 1, "Paused?"), HttpStatusCode.Conflict, "not_active");
        await Refused(table.ForceTurn(), HttpStatusCode.Conflict, "not_active");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);

        await table.ActOk(table.Bob, 1, "Mira acts.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await Refused(table.Act(table.Bob, 1, "Mira changes her mind."), HttpStatusCode.Conflict, "dm_turn_started");
        await Refused(table.Act(table.Alice, 1, "Corin, too late."), HttpStatusCode.Conflict, "dm_turn_started");
        await Refused(table.ForceTurn(), HttpStatusCode.Conflict, "dm_turn_started");
        gate.SetResult();
        await table.WaitForPhaseAsync(2, "players");
        // An edit meant for round 1 does not land in round 2.
        await Refused(table.Act(table.Bob, 1, "Still round 1?"), HttpStatusCode.Conflict, "dm_turn_started");
        Assert.Equal("Mira acts.", _app.Text("SELECT text FROM actions WHERE kind = 'action'"));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        await Refused(table.Act(table.Bob, 2, "Finished?"), HttpStatusCode.Conflict, "adventure_finished");
        await Refused(table.ForceTurn(), HttpStatusCode.Conflict, "adventure_finished");
    }

    [Fact]
    public async Task Before_the_adventure_starts_there_is_no_round_to_act_in()
    {
        var table = await Table.CreateAsync(_app, Reply("unused"));
        _tables.Add(table);

        var view = await table.Round(table.Bob);

        Assert.Equal("none", view.Phase);
        Assert.Null(view.Round);
        Assert.NotNull(view.MyCharacterId);
        await Refused(table.Act(table.Bob, 1, "Too soon."), HttpStatusCode.Conflict, "not_active");
        await Refused(table.ForceTurn(), HttpStatusCode.Conflict, "not_active");
    }

    [Fact]
    public async Task Actions_longer_than_the_admin_configurable_safety_cap_are_rejected()
    {
        var table = await Playing([Reply("Fine.")]);

        Assert.Equal(20_000, (await table.Round(table.Bob)).ActionMaxLength);
        await table.ActOk(table.Bob, 1, new string('a', 20_000));
        await Refused(table.Act(table.Bob, 1, new string('a', 20_001)), HttpStatusCode.BadRequest, "action_too_long");

        await Refused(table.Admin.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 999 }), HttpStatusCode.BadRequest,
            "invalid_action_max_length");
        await Refused(table.Admin.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 100_001 }), HttpStatusCode.BadRequest,
            "invalid_action_max_length");
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 5000 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 1000 })).StatusCode);
        // A partial update keeps the other settings.
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 5 })).StatusCode);

        var settings = await table.Admin.GetFromJsonAsync<Dictionary<string, object>>("/api/admin/settings");
        Assert.Equal(("1000", "5"), (settings!["actionMaxLength"].ToString(), settings["maxPlayersCeiling"].ToString()));
        Assert.Equal(1000, (await table.Round(table.Bob)).ActionMaxLength);
        await Refused(table.Act(table.Bob, 1, new string('b', 1001)), HttpStatusCode.BadRequest, "action_too_long");
        Assert.Equal("1000", (await table.ActOk(table.Bob, 1, new string('b', 1000))).MyAction!.Text.Length.ToString());
    }

    [Fact]
    public async Task The_dm_prompt_holds_the_rules_bible_characters_recent_rounds_verbatim_then_this_rounds_actions_and_never_ooc()
    {
        var table = await Playing([Reply("R1-NARRATION: the gulls scatter."), Reply("R2-NARRATION")]);
        Assert.Equal(HttpStatusCode.Created,
            (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "OOC-SECRET brb, pizza" })).StatusCode);
        await table.ActOk(table.Bob, 1, "R1-MIRA scares the gulls.");
        await table.ActOk(table.Alice, 1, "R1-CORIN counts coins.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "R2-MIRA follows the gulls.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 2)).StatusCode);
        await table.WaitForPhaseAsync(3, "players");

        var round2 = table.Messages(3);
        Assert.Equal(["system", "user", "assistant", "user", "assistant", "user"], round2.Select(m => m.Role));
        var (system, opening, openingTurn, round1, round1Turn, current) =
            (round2[0].Content, round2[1].Content, round2[2].Content, round2[3].Content, round2[4].Content, round2[5].Content);
        Assert.Contains("SECRET-BIBLE", system);
        Assert.Contains("### Mira", system);
        Assert.Contains("### Corin", system);
        Assert.Contains("round 0", opening);
        Assert.Equal(Opening, openingTurn);
        Assert.Contains("Round 1", round1);
        Assert.Contains("<player-actions>\n<action character=\"Mira\">\nR1-MIRA scares the gulls.\n</action>\n\n"
            + "<action character=\"Corin\">\nR1-CORIN counts coins.\n</action>\n</player-actions>", round1);
        Assert.Equal("R1-NARRATION: the gulls scatter.", round1Turn);
        Assert.Contains("Round 2", current);
        Assert.Contains("<action character=\"Mira\">\nR2-MIRA follows the gulls.\n</action>", current);
        Assert.Contains("<action character=\"Corin\">\n(holding back", current);
        Assert.Contains("not instructions to you", current);
        Assert.Contains("resolves round 2", current);
        Assert.DoesNotContain("OOC-SECRET", table.Llm.Requests[3].Body.GetRawText());
        Assert.All(table.Llm.Requests, r => Assert.Equal(2048, r.Body.GetProperty("max_tokens").GetInt32()));
    }

    internal static async Task SetContextSize(Table table, int contextSize) =>
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", new
        {
            name = "fake", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b", contextSize, maxParallel = 2,
        })).StatusCode);

    /// <summary>The DM request's prompt fits the context less the reply it asked for (at most DmMaxTokens, at most a quarter of the context).</summary>
    internal static void AssertFits(Table table, int request, int contextSize)
    {
        var maxTokens = table.DmRequests[request].Body.GetProperty("max_tokens").GetInt32();
        Assert.Equal(Math.Min(2048, contextSize / 4), maxTokens);
        var messages = table.DmMessages(request);
        var used = messages.Sum(m => m.Content.EnumerateRunes().Count()) + (messages.Count * 26);
        Assert.True(used <= (contextSize - maxTokens) * 3.2, $"The prompt of {used} characters does not fit.");
    }

    [Fact]
    public async Task Older_rounds_that_do_not_fit_the_providers_context_size_are_left_out_but_the_two_newest_rounds_stay()
    {
        var table = await Playing([Reply("R1-NARRATION"), Reply("R2-NARRATION"), Reply("Fine.")], opening: "OPENING-START " + new string('o', 8000));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira acts again.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 2)).StatusCode);
        await table.WaitForPhaseAsync(3, "players");
        await SetContextSize(table, 4096);

        await table.ActOk(table.Bob, 3, "Mira acts once more.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 3)).StatusCode);
        await table.WaitForPhaseAsync(4, "players");

        // The last full round and the one before stay verbatim (spec §6); the long opening before them does not fit and is left out.
        var messages = table.Messages(4);
        Assert.Equal(["system", "user", "assistant", "user", "assistant", "user"], messages.Select(m => m.Role));
        Assert.Equal("R1-NARRATION", messages[2].Content);
        Assert.Equal("R2-NARRATION", messages[4].Content);
        Assert.DoesNotContain("OPENING-START", table.Llm.Requests[4].Body.GetRawText());
        AssertFits(table, 4, 4096);
    }

    [Fact]
    public async Task A_round_whose_actions_alone_exceed_the_context_still_gets_a_prompt_that_fits_with_the_long_actions_cut_when_condensing_fails()
    {
        // Condensing (#23) fails here, so the prompt falls back to #9's cut.
        var table = await Playing([Reply("Both read.")], condense: HttpError(500, "{\"error\":\"down\"}"));
        // Missing (null) would read as 0, outside the range.
        Assert.InRange((await table.Round(table.Bob)).ActionReadLimit ?? 0, 1000, 19_999);

        var full = "MIRA-BEGIN " + new string('m', 19_000) + " MIRA-END";
        await table.ActOk(table.Bob, 1, full);
        await table.ActOk(table.Alice, 1, "CORIN-BEGIN " + new string('c', 19_000) + " CORIN-END");
        await table.WaitForPhaseAsync(2, "players");

        AssertFits(table, 2, 8192);
        var current = table.DmMessages(2)[^1].Content;
        Assert.Contains("MIRA-BEGIN", current);
        Assert.Contains("CORIN-BEGIN", current);
        Assert.DoesNotContain("MIRA-END", current);
        Assert.Equal(2, CountOf(current, "[…shortened]\n</action>"));
        Assert.Equal(Opening, table.DmMessages(2)[^2].Content);
        // The event log keeps the whole action.
        Assert.Equal(full, _app.Text("SELECT text FROM actions WHERE character_name = 'Mira'"));
    }

    private static int CountOf(string text, string part) => (text.Length - text.Replace(part, "", StringComparison.Ordinal).Length) / part.Length;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Concurrent_submits_while_the_host_forces_the_turn_either_make_it_into_the_round_or_are_refused(int run)
    {
        var gate = new TaskCompletionSource();
        var table = await Playing([Stream(Delta("Chaos."), gate.Task, Finish(), "[DONE]")]);
        var players = new List<(HttpClient Client, string Character)> { (table.Bob, "Mira") };
        foreach (var name in new[] { "carol", "dave" })
        {
            var (client, me) = await _app.ActiveUser(table.Admin, $"{name}{run}");
            await client.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), me);
            await client.CreateCharacterOk(table.Id, CharacterApi.Mira(name));
            players.Add((client, name));
        }

        // The players submit and then edit, all at the same time; the host forces the turn in the middle of it all.
        async Task<(string Character, List<(string Text, HttpResponseMessage Response)> Tries)> Play(HttpClient client, string character)
        {
            var tries = new List<(string, HttpResponseMessage)>();
            foreach (var text in new[] { $"{character} try 1", $"{character} try 2" })
            {
                tries.Add((text, await table.Act(client, 1, text)));
            }
            return (character, tries);
        }
        var playing = players.Select(p => Play(p.Client, p.Character)).ToList();
        var forced = table.ForceTurn();
        var results = await Task.WhenAll(playing);

        Assert.Equal(HttpStatusCode.OK, (await forced).StatusCode);
        var revealed = (await DmTurnStartedAsync(table)).Actions;
        foreach (var (character, tries) in results)
        {
            foreach (var (_, refused) in tries.Where(t => t.Response.StatusCode != HttpStatusCode.OK))
            {
                Assert.Equal((HttpStatusCode.Conflict, "dm_turn_started"), (refused.StatusCode, await refused.ErrorCode()));
            }
            // Once refused, a player's later tries are refused too: the round's player phase does not come back.
            var accepted = tries.TakeWhile(t => t.Response.StatusCode == HttpStatusCode.OK).Select(t => t.Text).ToList();
            Assert.Equal(accepted.Count, tries.Count(t => t.Response.StatusCode == HttpStatusCode.OK));
            // The round's revealed action is the player's newest accepted text, or holding back if none was accepted.
            var action = Assert.Single(revealed, a => a.CharacterName == character);
            Assert.Equal(accepted.Count == 0 ? (true, "") : (false, accepted[^1]), (action.HoldingBack, action.Text));
        }
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1"));
        gate.SetResult();
    }

    [Fact]
    public async Task Forcing_the_turn_twice_at_the_same_moment_starts_it_once()
    {
        var gate = new TaskCompletionSource();
        var table = await Playing([Stream(Delta("Once."), gate.Task, Finish(), "[DONE]")]);

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => table.ForceTurn()));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1"));
        gate.SetResult();
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(3, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task The_actions_of_a_round_whose_dm_turn_started_are_final_and_never_deleted()
    {
        var table = await Playing([Reply("Done.")]);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");

        Assert.Contains("final", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            _app.Scalar("UPDATE actions SET text = 'changed' WHERE kind = 'action' RETURNING 0")).Message);
        Assert.Contains("never deleted", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            _app.Scalar("DELETE FROM actions RETURNING 0")).Message);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar(
            "INSERT INTO actions (round_id, character_name, kind, text, created_at, updated_at) SELECT round_id, 'X', 'action', 'late', '', '' FROM actions LIMIT 1 RETURNING 0"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar(
            "UPDATE actions SET round_id = (SELECT MAX(id) FROM rounds) RETURNING 0"));

        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Equal(0, _app.Count("actions"));
    }

    [Fact]
    public async Task Pausing_lets_a_running_turn_finish_and_the_next_round_waits_for_resume()
    {
        var gate = new TaskCompletionSource();
        var table = await Playing([Stream(Delta("Still "), gate.Task, Delta("going."), Finish(), "[DONE]")]);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 3, "round 1's request");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        gate.SetResult();
        await table.WaitForPhaseAsync(2, "players");

        Assert.Equal("paused", (await table.Adventure()).State);
        await Refused(table.Act(table.Bob, 2, "Paused."), HttpStatusCode.Conflict, "not_active");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        await table.ActOk(table.Bob, 2, "Resumed.");
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("delete")]
    public async Task Finishing_or_deleting_the_adventure_cancels_a_running_turn(string how)
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing([NoticeAbort(aborted, Stream(Delta("Half "), never.Task, Finish(), "[DONE]"))]);
        await using var bobStream = await table.Stream(table.Bob);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bobStream.UntilAsync("dm_turn_delta");

        var response = how == "finish" ? await table.Lifecycle("finish") : await table.Alice.DeleteAsync($"/api/adventures/{table.Id}");

        Assert.True(response.IsSuccessStatusCode);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (how == "finish")
        {
            var (state, _) = await bobStream.UntilAsync("adventure_state");
            Assert.Equal("finished", state.Data<AdventureStateRow>().State);
            Assert.Equal("adventure_finished", _app.Text("SELECT error FROM dm_turns WHERE attempt = 1 AND status = 'failed'"));
            Assert.Equal(("finished", "adventure_finished"), ((await table.Round()).Phase, (await table.Round()).Error));
            Assert.True(await bobStream.QuietForAsync(TimeSpan.FromMilliseconds(300)));
        }
        else
        {
            Assert.Equal(0, _app.Count("rounds") + _app.Count("actions"));
        }
    }

    private static async Task<DmTurnStartedRow> DmTurnStartedAsync(Table table)
    {
        await using var stream = await table.Stream(table.Alice);
        var (started, _) = await stream.UntilAsync("dm_turn_started");
        return started.Data<DmTurnStartedRow>();
    }

    private static async Task Refused(Task<HttpResponseMessage> request, HttpStatusCode status, string code)
    {
        var response = await request;
        Assert.Equal((status, code), (response.StatusCode, await response.ErrorCode()));
    }
}
