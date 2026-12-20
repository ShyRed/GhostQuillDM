using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The edit window (#10, spec §5, ADR-0017): the host can regenerate or edit the latest DM turn until the first action of the next
/// round arrives; then the turn is final, and one "turn final" hook runs on the adventure's queue.
/// </summary>
public sealed class EditWindowTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly RecordingFinalHook _hook = new();
    private readonly List<Table> _tables = [];
    private readonly TestApp _app;

    public EditWindowTests() => _app = new TestApp(services: s => s.AddSingleton<ITurnFinalHook>(_hook));

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>
    /// A started adventure in round 1's player phase: bob plays Mira; alice hosts, and plays Corin only if <paramref name="hostPlays"/>.
    /// The DM answers with the bible, the opening and then <paramref name="turns"/>.
    /// </summary>
    private async Task<Table> Playing(Func<HttpContext, Task>[] turns, bool hostPlays = false)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply(Opening), .. turns]));
        _tables.Add(table);
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>Like <see cref="Playing"/>, with round 1's DM turn (the first of <paramref name="turns"/>) written and round 2 open.</summary>
    private async Task<Table> InRound2(Func<HttpContext, Task>[] turns)
    {
        var table = await Playing(turns);
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(2, "players");
        return table;
    }

    private static async Task<SseEvent> UntilAsync(FeedStream stream, string type, Func<SseEvent, bool> match)
    {
        while (true)
        {
            var (next, _) = await stream.UntilAsync(type);
            if (match(next))
            {
                return next;
            }
        }
    }

    private static async Task Refused(Task<HttpResponseMessage> request, HttpStatusCode status, string code)
    {
        var response = await request;
        Assert.Equal((status, code), (response.StatusCode, await response.ErrorCode()));
    }

    private long Attempts(Table table, int round) => _app.Scalar(
        $"SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = {round}", table.Id);

    [Fact]
    public async Task The_host_regenerates_the_latest_dm_turn_which_streams_to_everyone_as_a_new_attempt_and_the_old_one_stays_superseded()
    {
        var gate = new TaskCompletionSource();
        var table = await InRound2([Reply("First version."), Stream(Delta("Second "), gate.Task, Delta("version."), Finish(), "[DONE]")]);
        await using var bobStream = await table.Stream(table.Bob);
        var first = await UntilAsync(bobStream, "dm_turn", e => e.Data<DmTurnRow>().Round == 1);
        Assert.Equal(new EditWindowRow(1, 1, "generated"), (await table.Round(table.Bob)).EditWindow);

        var regenerated = await table.Regenerate(1);

        Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
        Assert.Equal((2, "regenerating"), ((await regenerated.Content.ReadFromJsonAsync<RoundRow>())!.Round, (await table.Round(table.Bob)).Phase));
        var (announced, _) = await bobStream.UntilAsync("dm_turn_regenerating");
        Assert.Equal((1, 2), (announced.Data<DmTurnRegeneratingRow>().Round, announced.Data<DmTurnRegeneratingRow>().Attempt));
        var live = await bobStream.NextAsync();
        Assert.Equal(("dm_turn_delta", 2, "Second "), (live!.Type, live.Data<DmTurnRow>().Attempt, live.Data<DmTurnRow>().Text));
        Assert.Null(live.Id);
        // While it is written, nothing may close or change the window.
        await Refused(table.Act(table.Bob, 2, "Too soon."), HttpStatusCode.Conflict, "dm_turn_regenerating");
        await Refused(table.ForceTurn(round: 2), HttpStatusCode.Conflict, "dm_turn_regenerating");
        await Refused(table.Regenerate(1), HttpStatusCode.Conflict, "dm_turn_regenerating");
        await Refused(table.EditTurn(1, "Mine."), HttpStatusCode.Conflict, "dm_turn_regenerating");

        gate.SetResult();
        var (turn, _) = await bobStream.UntilAsync("dm_turn");
        Assert.Equal(new DmTurnRow(first.Data<DmTurnRow>().RoundId, 1, 2, "Second version.", "regenerated"), turn.Data<DmTurnRow>());
        Assert.Equal("Second version.", table.TurnText(1));
        Assert.Equal("First version.", _app.Text("SELECT text FROM dm_turns WHERE attempt = 1 AND text LIKE 'First%'"));
        var view = await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(new EditWindowRow(1, 2, "regenerated"), view.EditWindow);
        // Same inputs: the regeneration's prompt is the first attempt's.
        Assert.Equal(table.DmMessages(2), table.DmMessages(3));
        // A browser that connects later replays both versions and ends with the regenerated one.
        await using var replay = await table.Stream(table.Alice);
        var last = await UntilAsync(replay, "dm_turn", e => e.Data<DmTurnRow>().Attempt == 2);
        Assert.Equal("Second version.", last.Data<DmTurnRow>().Text);
        Assert.DoesNotContain(_hook.Finals, f => f.Round == 1);
    }

    [Fact]
    public async Task A_failed_regeneration_keeps_the_previous_attempt_as_the_turn_tells_everyone_and_play_goes_on()
    {
        var table = await InRound2([Reply("Good version."), Stream(StreamError("model crashed"))]);
        await using var aliceStream = await table.Stream(table.Alice);
        await UntilAsync(aliceStream, "dm_turn", e => e.Data<DmTurnRow>().Round == 1);

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);

        // It fails again on its automatic retry (#11), attempt 3.
        var (failed, _) = await aliceStream.UntilAsync("dm_turn_failed");
        Assert.Equal((1, 3, "provider_error", true), (failed.Data<DmTurnFailedRow>().Round, failed.Data<DmTurnFailedRow>().Attempt,
            failed.Data<DmTurnFailedRow>().Error, failed.Data<DmTurnFailedRow>().Regeneration));
        var view = await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(new EditWindowRow(1, 1, "generated"), view.EditWindow);
        Assert.Equal("Good version.", table.TurnText(1));
        // The window is still open: the host may try again, and the first action still closes it with the good attempt.
        await table.ActOk(table.Bob, 2, "Mira goes on.");
        var final = Assert.Single(_hook.Finals, f => f.Round == 1);
        Assert.Equal((1, "Good version."), (final.Attempt, final.Text));
    }

    [Fact]
    public async Task The_opening_can_be_regenerated_from_the_opening_prompt_and_a_failed_regeneration_never_returns_to_setup()
    {
        var table = await Playing([Reply("Second opening."), Stream(StreamError("down"))]);

        Assert.Equal(new EditWindowRow(0, 1, "generated"), (await table.Round()).EditWindow);
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "Second opening.", "the regenerated opening");
        Assert.Equal(table.Messages(1), table.Messages(2));

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        // It fails, and so does its automatic retry (#11).
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'failed'") == 2, "the failed regeneration");
        var view = await table.WaitForPhaseAsync(1, "players");
        Assert.Equal(("active", new EditWindowRow(0, 2, "regenerated")), ((await table.Adventure()).State, view.EditWindow));
        Assert.Equal(2, _app.Scalar("SELECT COUNT(*) FROM rounds"));
    }

    [Fact]
    public async Task The_host_edits_the_latest_dm_turn_which_is_stored_verbatim_as_a_new_attempt_shown_to_everyone_and_read_by_later_turns()
    {
        const string Edited = "  The gulls *scatter*.\n\n> Not a sound.\n";
        var table = await InRound2([Reply("Original."), Reply("Next.")]);
        await using var bobStream = await table.Stream(table.Bob);
        await UntilAsync(bobStream, "dm_turn", e => e.Data<DmTurnRow>().Round == 1);
        var requests = table.Llm.Requests.Count;

        var edited = await table.EditTurn(1, Edited);

        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        var (turn, _) = await bobStream.UntilAsync("dm_turn");
        Assert.Equal((1, 2, Edited, "edited"), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text,
            turn.Data<DmTurnRow>().Kind));
        Assert.Equal(Edited, table.TurnText(1));
        Assert.Equal(requests, table.Llm.Requests.Count);
        Assert.Equal(new EditWindowRow(1, 2, "edited"), (await table.Round(table.Bob)).EditWindow);
        Assert.Equal("Original.", _app.Text("SELECT text FROM dm_turns WHERE text = 'Original.'"));

        await table.ActOk(table.Bob, 2, "Mira listens.");
        await table.WaitForPhaseAsync(3, "players");
        var prompt = table.DmMessages(3);
        Assert.Equal(("assistant", Edited), prompt[^2]);
    }

    [Fact]
    public async Task An_edit_made_from_an_older_version_is_refused_so_it_never_silently_undoes_a_regeneration()
    {
        var table = await InRound2([Reply("First version."), Reply("Second version.")]);
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) == "Second version.", "the regenerated turn");

        // The host's other tab still has attempt 1 open in its editor.
        await Refused(table.EditTurn(1, "Edited from the first version.", attempt: 1), HttpStatusCode.Conflict, "dm_turn_changed");
        await Refused(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/turn", new { round = 1, text = "No attempt named." }),
            HttpStatusCode.BadRequest, "invalid_attempt");
        Assert.Equal("Second version.", table.TurnText(1));

        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(1, "Edited from the second version.", attempt: 2)).StatusCode);
        Assert.Equal("Edited from the second version.", table.TurnText(1));
        await Refused(table.EditTurn(1, "Again from the second.", attempt: 2), HttpStatusCode.Conflict, "dm_turn_changed");
    }

    [Fact]
    public async Task Bidirectional_override_characters_are_removed_from_an_edited_turn_and_nothing_else_changes()
    {
        var table = await InRound2([Reply("Original.")]);

        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(1, "  The \u202Egate\u202C *opens*\u2066.\u2069\n")).StatusCode);

        Assert.Equal("  The gate *opens*.\n", table.TurnText(1));
    }

    [Fact]
    public async Task Editing_and_regenerating_are_refused_with_error_codes_outside_the_hosts_edit_window()
    {
        var table = await InRound2([Reply("Original.")]);
        var (outsider, _) = await _app.ActiveUser(table.Admin, "eve");

        Assert.Equal(HttpStatusCode.NotFound, (await table.EditTurn(1, "Mine.", outsider)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Regenerate(1, outsider)).StatusCode);
        await Refused(table.EditTurn(1, "Mine.", table.Bob), HttpStatusCode.Forbidden, "not_host");
        await Refused(table.Regenerate(1, table.Bob), HttpStatusCode.Forbidden, "not_host");
        await Refused(table.EditTurn(1, "  \u200B "), HttpStatusCode.BadRequest, "invalid_dm_turn");
        await Refused(table.EditTurn(1, null), HttpStatusCode.BadRequest, "invalid_dm_turn");
        await Refused(table.EditTurn(1, new string('a', 20_001)), HttpStatusCode.BadRequest, "dm_turn_too_long");
        await Refused(table.EditTurn(1, "Bell\u0007"), HttpStatusCode.BadRequest, "invalid_characters");
        await Refused(table.EditTurn(null, "No round."), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Regenerate(null), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.EditTurn(2, "Not written yet."), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Regenerate(2), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.EditTurn(0, "The opening is final."), HttpStatusCode.Conflict, "dm_turn_final");
        await Refused(table.Regenerate(0), HttpStatusCode.Conflict, "dm_turn_final");
        // The longest text is allowed, counted in code points.
        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(1, string.Concat(Enumerable.Repeat("😀", 20_000)))).StatusCode);

        // Paused: the host may still edit, but no DM call starts.
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        await Refused(table.Regenerate(1), HttpStatusCode.Conflict, "not_active");
        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(1, "Paused edit.")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        await Refused(table.EditTurn(1, "Finished."), HttpStatusCode.Conflict, "adventure_finished");
        await Refused(table.Regenerate(1), HttpStatusCode.Conflict, "adventure_finished");
    }

    [Fact]
    public async Task The_first_action_of_the_next_round_closes_the_window_the_turn_becomes_final_and_the_hook_runs_once()
    {
        var table = await Playing([Reply("Round one.")], hostPlays: true);
        await using var bobStream = await table.Stream(table.Bob);
        await UntilAsync(bobStream, "dm_turn", e => e.Data<DmTurnRow>().Round == 0);
        Assert.Equal(new EditWindowRow(0, 1, "generated"), (await table.Round()).EditWindow);
        Assert.Empty(_hook.Finals);

        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");

        var (final, _) = await bobStream.UntilAsync("dm_turn_final");
        Assert.Equal((0, 1), (final.Data<DmTurnFinalRow>().Round, final.Data<DmTurnFinalRow>().Attempt));
        var opening = Assert.Single(_hook.Finals);
        Assert.Equal((table.Id, 0, 1, Opening, "generated"), (opening.AdventureId, opening.Round, opening.Attempt, opening.Text, opening.Kind));
        Assert.Null((await table.Round()).EditWindow);
        await Refused(table.Regenerate(0), HttpStatusCode.Conflict, "dm_turn_final");
        await Refused(table.EditTurn(0, "Too late."), HttpStatusCode.Conflict, "dm_turn_final");
        Assert.Equal(1, Attempts(table, 0));
        // Later actions, edits of them and the DM turn they start add nothing.
        await table.ActOk(table.Bob, 1, "Mira climbs the north tower.");
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Single(_hook.Finals);
        Assert.Equal(new EditWindowRow(1, 1, "generated"), (await table.Round()).EditWindow);

        // The host's own first action closes round 1's window the same way.
        await table.ActOk(table.Alice, 2, "Corin draws his sword.");
        Assert.Equal([0, 1], _hook.Finals.Select(f => f.Round));
        Assert.Equal("Round one.", _hook.Finals[1].Text);
    }

    [Fact]
    public async Task A_turn_forced_with_everyone_holding_back_closes_the_window_too()
    {
        var table = await Playing([Reply("Silence.")]);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);

        Assert.Equal(0, Assert.Single(_hook.Finals).Round);
        await Refused(table.EditTurn(0, "Too late."), HttpStatusCode.Conflict, "dm_turn_final");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Single(_hook.Finals);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Concurrent_first_actions_make_the_turn_final_once_and_the_hook_runs_once(int run)
    {
        var table = await Playing([Reply("Unused.")], hostPlays: true);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, $"carol{run}");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Cass"));

        var responses = await Task.WhenAll(
            table.Act(table.Bob, 1, "Mira acts."), table.Act(carol, 1, "Cass acts."), table.Act(table.Bob, 1, "Mira acts again."));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        var final = Assert.Single(_hook.Finals);
        Assert.Equal((0, 1), (final.Round, final.Attempt));
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'dm_turn_final'"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Regenerating_and_the_first_action_at_the_same_moment_either_regenerate_or_close_the_window_never_both(int run)
    {
        var gate = new TaskCompletionSource();
        var table = await InRound2([Reply("First version."), Stream(Delta("Second."), gate.Task, Finish(), "[DONE]")]);

        var (regenerate, act) = (table.Regenerate(1), table.Act(table.Bob, 2, $"Mira acts {run}."));
        var (regenerated, acted) = (await regenerate, await act);

        if (regenerated.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal((HttpStatusCode.Conflict, "dm_turn_regenerating"), (acted.StatusCode, await acted.ErrorCode()));
            Assert.DoesNotContain(_hook.Finals, f => f.Round == 1);
            gate.SetResult();
            await PlayEvents.WaitUntilAsync(() => table.TurnText(1) == "Second.", "the regenerated turn");
        }
        else
        {
            Assert.Equal((HttpStatusCode.Conflict, "dm_turn_final"), (regenerated.StatusCode, await regenerated.ErrorCode()));
            Assert.Equal(HttpStatusCode.OK, acted.StatusCode);
            Assert.Equal(1, Assert.Single(_hook.Finals, f => f.Round == 1).Attempt);
            Assert.Equal(1, Attempts(table, 1));
            gate.SetResult();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Editing_and_the_first_action_at_the_same_moment_make_final_whichever_version_was_current(int run)
    {
        var table = await InRound2([Reply("First version.")]);

        var (edit, act) = (table.EditTurn(1, $"Edited {run}."), table.Act(table.Bob, 2, "Mira acts."));
        var (edited, acted) = (await edit, await act);

        Assert.Equal(HttpStatusCode.OK, acted.StatusCode);
        var final = Assert.Single(_hook.Finals, f => f.Round == 1);
        if (edited.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal((2, $"Edited {run}.", "edited"), (final.Attempt, final.Text, final.Kind));
        }
        else
        {
            Assert.Equal((HttpStatusCode.Conflict, "dm_turn_final"), (edited.StatusCode, await edited.ErrorCode()));
            Assert.Equal((1, "First version."), (final.Attempt, final.Text));
        }
        Assert.Equal(final.Text, table.TurnText(1));
    }

    [Fact]
    public async Task Regenerating_twice_at_the_same_moment_starts_one_regeneration()
    {
        var gate = new TaskCompletionSource();
        var table = await InRound2([Reply("First version."), Stream(Delta("Second."), gate.Task, Finish(), "[DONE]")]);

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => table.Regenerate(1)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            Assert.Equal((HttpStatusCode.Conflict, "dm_turn_regenerating"), (refused.StatusCode, await refused.ErrorCode()));
        }
        Assert.Equal(2, Attempts(table, 1));
        gate.SetResult();
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(4, table.Llm.Requests.Count);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Finishing_while_regenerating_cancels_the_regeneration_and_the_previous_attempt_becomes_final(int run)
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await InRound2([Reply("First version."), NoticeAbort(aborted, Stream(Delta("Half "), never.Task, Finish(), "[DONE]"))]);

        var (regenerate, finish) = (table.Regenerate(1), Task.Run(async () =>
        {
            await Task.Delay(run * 5);
            return await table.Lifecycle("finish");
        }));
        var (regenerated, finished) = (await regenerate, await finish);

        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        if (regenerated.StatusCode == HttpStatusCode.OK)
        {
            await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'") == 0, "the dropped regeneration");
            Assert.Equal("adventure_finished", _app.Text("SELECT error FROM dm_turns WHERE status = 'failed'"));
        }
        else
        {
            Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), (regenerated.StatusCode, await regenerated.ErrorCode()));
        }
        // Finishing makes the story's last turn final: the good attempt, once.
        var final = Assert.Single(_hook.Finals, f => f.Round == 1);
        Assert.Equal((1, "First version."), (final.Attempt, final.Text));
        Assert.Equal("First version.", table.TurnText(1));
        Assert.Equal("finished", (await table.Round()).Phase);
        // A dropped regeneration says so, so every browser settles back on the good version, also when it replays the feed.
        if (regenerated.StatusCode == HttpStatusCode.OK)
        {
            await using var replay = await table.Stream(table.Bob);
            var (failed, _) = await replay.UntilAsync("dm_turn_failed");
            Assert.Equal(("adventure_finished", true, 2), (failed.Data<DmTurnFailedRow>().Error, failed.Data<DmTurnFailedRow>().Regeneration,
                failed.Data<DmTurnFailedRow>().Attempt));
        }
        Assert.Null((await table.Round()).EditWindow);
    }

    [Fact]
    public async Task Pausing_lets_a_running_regeneration_finish()
    {
        var gate = new TaskCompletionSource();
        var table = await InRound2([Reply("First version."), Stream(Delta("Second."), gate.Task, Finish(), "[DONE]")]);
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        gate.SetResult();

        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) == "Second.", "the regenerated turn");
        Assert.Equal("paused", (await table.Adventure()).State);
        Assert.Equal(new EditWindowRow(1, 2, "regenerated"), (await table.Round()).EditWindow);
    }

    [Fact]
    public async Task Finishing_makes_the_last_turn_final_once()
    {
        var table = await InRound2([Reply("Last words.")]);
        await using var bobStream = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.Equal([0, 1], _hook.Finals.Select(f => f.Round));
        var final = await UntilAsync(bobStream, "dm_turn_final", e => e.Data<DmTurnFinalRow>().Round == 1);
        var (state, _) = await bobStream.UntilAsync("adventure_state");
        Assert.True(final.Id is not null && state.Data<AdventureStateRow>().State == "finished");
    }

    [Fact]
    public async Task Finishing_after_the_window_closed_makes_nothing_final_again()
    {
        // Round 2's turn stalls, so the finish drops it rather than racing it to a written (and then final) turn.
        var table = await InRound2([Reply("Words."), StreamThenStall(Delta("Still writing "))]);
        await table.ActOk(table.Bob, 2, "Mira acts.");
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 4, "round 2's request");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.Equal([0, 1], _hook.Finals.Select(f => f.Round));
    }

    [Fact]
    public async Task A_final_turn_stays_final_and_its_attempts_are_never_changed_or_added_to()
    {
        var table = await InRound2([Reply("Kept.")]);
        await table.ActOk(table.Bob, 2, "Mira acts.");

        Assert.Contains("final", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar(
            "UPDATE rounds SET final_dm_turn_id = NULL WHERE number = 1 RETURNING 0")).Message);
        Assert.Contains("final", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar(
            "INSERT INTO dm_turns (round_id, attempt, status, kind, text, created_at) SELECT id, 9, 'done', 'edited', 'x', '' FROM rounds WHERE number = 1 RETURNING 0")).Message);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("UPDATE dm_turns SET text = 'changed' RETURNING 0"));
    }
}
