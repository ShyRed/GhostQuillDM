using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Turn deadlines (#12, docs/spec.md §5): an optional time per player phase, set by the host, after which the DM turn starts as if the
/// host had forced it, provided anyone has acted. Driven by a fake clock: the server's timers fire only when the test moves it (the same
/// clock times LLM calls, so a test never moves it past the 10-minute call timeout while a call is under way).
/// </summary>
public sealed class TurnDeadlineTests : IDisposable
{
    private const string Opening = "The tide turns.";
    private const string RoundOneDone =
        "SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1 AND d.status = 'done'";
    private const string RoundOneAttempts = "SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1";
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    /// <summary>
    /// Without the Archivist (#17): these tests count the adventure's queued commands exactly, and a final turn's Archivist pass records its
    /// result with a command of its own.
    /// </summary>
    public TurnDeadlineTests() => _app = new TestApp(services: s =>
    {
        s.AddSingleton<TimeProvider>(_clock);
        TestApp.WithoutArchivist(s);
    });

    public void Dispose()
    {
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    private TurnDeadlines Deadlines => _app.Services.GetRequiredService<TurnDeadlines>();

    private AdventureCommandQueue Queue => _app.Services.GetRequiredService<AdventureCommandQueue>();

    /// <summary>A table where alice plays Corin and bob plays Mira, started and in round 1's player phase.</summary>
    private async Task<Table> PlayingAsync(params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply(Opening), .. turns]));
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private Task<Table> PlayingAsync(params string[] turns) => PlayingAsync([.. turns.Select(t => Reply(t))]);

    private static async Task<DmTurnStartedRow> RevealAsync(Table table, int round = 1)
    {
        await using var stream = await table.Stream(table.Bob);
        while (true)
        {
            var (started, _) = await stream.UntilAsync("dm_turn_started");
            var reveal = started.Data<DmTurnStartedRow>();
            if (reveal.Round == round)
            {
                return reveal;
            }
        }
    }

    /// <summary>A function of the fake LLM that answers <paramref name="text"/> once <paramref name="release"/> completes.</summary>
    private static Func<HttpContext, Task> Held(TaskCompletionSource release, string text) => Held(release, Reply(text));

    /// <summary>A function of the fake LLM that runs <paramref name="script"/> once <paramref name="release"/> completes.</summary>
    private static Func<HttpContext, Task> Held(TaskCompletionSource release, Func<HttpContext, Task> script) => async context =>
    {
        await release.Task;
        await script(context);
    };

    /// <summary>Holds the adventure's command queue until the returned source is completed.</summary>
    private TaskCompletionSource Hold(long adventureId)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Queue.RunAsync(adventureId, () => gate.Task);
        return gate;
    }

    private Task QueuedAsync(long adventureId, int commands) =>
        PlayEvents.WaitUntilAsync(() => Queue.PendingCount(adventureId) == commands, $"{commands} queued commands");

    private static async Task<TurnDeadlineRow> DeadlineAsync(Table table) => (await table.Round(table.Bob)).Deadline!;

    [Fact]
    public async Task When_the_deadline_passes_the_DM_turn_starts_and_whoever_did_not_act_holds_back()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");

        _clock.Advance(TimeSpan.FromMinutes(59));
        var waiting = await table.Round(table.Bob);
        Assert.Equal("players", waiting.Phase);
        Assert.Equal((60_000L, "running"), (waiting.Deadline!.RemainingMs, waiting.Deadline.State));
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(1), waiting.Deadline.At);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await table.WaitForPhaseAsync(2, "players");

        var reveal = await RevealAsync(table);
        Assert.True(reveal.Forced);
        Assert.True(reveal.Deadline);
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Mira", HoldingBack: false, Text: "Mira climbs the tower." });
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Corin", HoldingBack: true });
        Assert.Equal("Round one.", table.TurnText(1));
        // The next phase has a deadline of its own, counted from when it opened.
        Assert.Equal(3_600_000, (await table.Round()).Deadline!.RemainingMs);
        // The turn is stored (and the phase opened) before its timer is set: wait for it, within bounds.
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the next phase's deadline timer");
    }

    [Fact]
    public async Task A_deadline_that_passes_with_nobody_acting_starts_no_turn_tells_the_host_once_and_the_first_action_starts_it()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));

        _clock.Advance(TimeSpan.FromHours(1));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 1,
            "the host being told");
        var waiting = await table.Round(table.Bob);
        Assert.Equal((1, "players"), (waiting.Round, waiting.Phase));
        Assert.Equal((0L, "waiting"), (waiting.Deadline!.RemainingMs, waiting.Deadline.State));
        Assert.False(Deadlines.IsScheduled(table.Id));
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));

        // An unattended adventure stays where it is, also across days, pauses and the next start of the server.
        _clock.Advance(TimeSpan.FromDays(3));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        await Deadlines.ResumeAsync();
        Assert.False(Deadlines.IsScheduled(table.Id));
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'"));

        await table.ActOk(table.Bob, 1, "Mira wakes up.");

        await table.WaitForPhaseAsync(2, "players");
        var reveal = await RevealAsync(table);
        Assert.True(reveal.Deadline);
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Mira", HoldingBack: false });
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Corin", HoldingBack: true });
        await using var stream = await table.Stream(table.Alice);
        var (passed, _) = await stream.UntilAsync("turn_deadline_passed");
        Assert.Equal(1, passed.Data<TurnDeadlinePassedRow>().Round);
    }

    [Fact]
    public async Task The_host_can_still_start_the_turn_after_a_deadline_found_nobody_acting()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        _clock.Advance(TimeSpan.FromHours(2));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 1,
            "the host being told");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);

        await table.WaitForPhaseAsync(2, "players");
        Assert.All((await RevealAsync(table)).Actions, a => Assert.True(a.HoldingBack));
    }

    [Fact]
    public async Task A_submit_queued_before_the_deadline_makes_it_into_the_round()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        var gate = Hold(table.Id);
        var submit = table.Act(table.Alice, 1, "Corin keeps watch.");
        await QueuedAsync(table.Id, 2);

        _clock.Advance(TimeSpan.FromHours(1));
        await QueuedAsync(table.Id, 3);
        gate.SetResult();

        Assert.Equal(HttpStatusCode.OK, (await submit).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        var reveal = await RevealAsync(table);
        Assert.True(reveal.Deadline);
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Corin", HoldingBack: false, Text: "Corin keeps watch." });
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Mira", HoldingBack: true });
    }

    [Fact]
    public async Task A_submit_queued_after_the_deadline_is_refused_with_dm_turn_started_and_its_character_holds_back()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        var gate = Hold(table.Id);
        _clock.Advance(TimeSpan.FromHours(1));
        await QueuedAsync(table.Id, 2);
        var submit = table.Act(table.Alice, 1, "Corin keeps watch.");
        await QueuedAsync(table.Id, 3);
        gate.SetResult();

        var refused = await submit;
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("dm_turn_started", await refused.ErrorCode());
        var reveal = await RevealAsync(table);
        Assert.Contains(reveal.Actions, a => a is { CharacterName: "Corin", HoldingBack: true });
    }

    [Fact]
    public async Task A_deadline_shortened_mid_phase_past_its_time_starts_the_turn_at_once()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(24));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal("players", (await table.Round()).Phase);

        await table.SetDeadlineOk(TimeSpan.FromHours(1));

        await table.WaitForPhaseAsync(2, "players");
        Assert.True((await RevealAsync(table)).Deadline);
    }

    [Fact]
    public async Task A_deadline_lengthened_mid_phase_counts_from_the_start_of_the_phase()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromMinutes(30));
        await table.SetDeadlineOk(TimeSpan.FromHours(2));
        Assert.Equal(TimeSpan.FromMinutes(90).TotalMilliseconds, (await DeadlineAsync(table)).RemainingMs);

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("players", (await table.Round()).Phase);

        _clock.Advance(TimeSpan.FromMinutes(59));
        await table.WaitForPhaseAsync(2, "players");
    }

    [Fact]
    public async Task A_cleared_deadline_never_starts_the_turn_and_clearing_needs_an_explicit_null()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        var malformed = await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/turn-deadline", new { });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(3600, (await table.Alice.GetFromJsonAsync<DeadlineAdventureRow>($"/api/adventures/{table.Id}"))!.TurnDeadlineSeconds);

        await table.SetDeadlineOk(null);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(2));
        var round = await table.Round();
        Assert.Equal((1, "players"), (round.Round, round.Phase));
        Assert.Null(round.Deadline);
        Assert.Null((await table.Alice.GetFromJsonAsync<DeadlineAdventureRow>($"/api/adventures/{table.Id}"))!.TurnDeadlineSeconds);
    }

    [Fact]
    public async Task Pausing_stops_the_clock_and_resuming_gives_the_phase_the_time_it_had_left_over_several_pauses()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(3));
        var paused = await table.Round(table.Bob);
        Assert.Equal((1, "players"), (paused.Round, paused.Phase));
        Assert.Equal((TimeSpan.FromMinutes(40).TotalMilliseconds, "paused"), (paused.Deadline!.RemainingMs, paused.Deadline.State));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal((TimeSpan.FromMinutes(40).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        // Two more pauses: each gives the time back.
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        _clock.Advance(TimeSpan.FromMinutes(45));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal(TimeSpan.FromMinutes(20).TotalMilliseconds, (await DeadlineAsync(table)).RemainingMs);

        _clock.Advance(TimeSpan.FromMinutes(19));
        Assert.Equal("players", (await table.Round()).Phase);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await table.WaitForPhaseAsync(2, "players");
    }

    [Fact]
    public async Task A_phase_that_opens_during_a_pause_gets_its_whole_deadline_from_the_resume()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(Held(release, "Round one."));
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(1, "writing");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        release.SetResult();
        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) is not null, "round one's DM turn");

        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(TimeSpan.FromHours(1).TotalMilliseconds, (await DeadlineAsync(table)).RemainingMs);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal(TimeSpan.FromHours(1).TotalMilliseconds, (await DeadlineAsync(table)).RemainingMs);
    }

    [Fact]
    public async Task A_regeneration_stops_the_clock_and_the_phase_gets_back_the_time_it_took()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(Held(release, "A new opening."), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromMinutes(5));
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        Assert.False(Deadlines.IsScheduled(table.Id));

        // Past the deadline, though not past the regeneration's call timeout (10 minutes on the same clock).
        _clock.Advance(TimeSpan.FromMinutes(6));
        var regenerating = await table.Round(table.Bob);
        Assert.Equal((1, "regenerating"), (regenerating.Round, regenerating.Phase));
        Assert.Equal((TimeSpan.FromMinutes(3).TotalMilliseconds, "regenerating"), (regenerating.Deadline!.RemainingMs, regenerating.Deadline.State));
        release.SetResult();

        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "A new opening.", "the new opening");
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the deadline running again");
        Assert.Equal((TimeSpan.FromMinutes(3).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        await table.ActOk(table.Bob, 1, "Mira reads the new opening.");
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("players", (await table.Round()).Phase);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await table.WaitForPhaseAsync(2, "players");
        Assert.True((await RevealAsync(table)).Deadline);
    }

    [Fact]
    public async Task A_regeneration_overlapping_a_pause_and_retried_meanwhile_counts_every_moment_once()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(Held(first, HttpError(500, "{\"error\":\"down\"}")), Held(retry, "A new opening."), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        // Each call stays within the 10-minute call timeout of the same clock.
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        _clock.Advance(TimeSpan.FromMinutes(3));
        // The first attempt fails while Paused; its automatic retry begins now, still Paused.
        first.SetResult();
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE kind = 'regenerated'") == 2, "the automatic retry");
        Assert.Equal((TimeSpan.FromMinutes(25).TotalMilliseconds, "paused"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal((TimeSpan.FromMinutes(25).TotalMilliseconds, "regenerating"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        _clock.Advance(TimeSpan.FromMinutes(1));
        retry.SetResult();

        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "A new opening.", "the new opening");
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the deadline running again");
        Assert.Equal((TimeSpan.FromMinutes(25).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
    }

    [Fact]
    public async Task A_regeneration_that_ends_during_a_pause_counts_the_pause_once()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(Held(release, "A new opening."), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        _clock.Advance(TimeSpan.FromMinutes(3));
        release.SetResult();
        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "A new opening.", "the new opening");
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal((TimeSpan.FromMinutes(25).TotalMilliseconds, "paused"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);

        Assert.Equal((TimeSpan.FromMinutes(25).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
    }

    [Fact]
    public async Task A_deadline_lengthened_after_it_found_nobody_acting_runs_again_and_tells_everyone_again_when_it_passes()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        _clock.Advance(TimeSpan.FromHours(2));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 1,
            "the first notice");

        await table.SetDeadlineOk(TimeSpan.FromHours(3));

        Assert.True(Deadlines.IsScheduled(table.Id));
        Assert.Equal((TimeSpan.FromHours(1).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        _clock.Advance(TimeSpan.FromHours(1));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 2,
            "the second notice");
        Assert.Equal("waiting", (await DeadlineAsync(table)).State);
        Assert.False(Deadlines.IsScheduled(table.Id));
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));
    }

    [Fact]
    public async Task The_first_action_after_a_passed_deadline_that_completes_the_round_still_starts_the_turn_as_its_deadlines()
    {
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        _clock.Advance(TimeSpan.FromHours(1));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE type = 'turn_deadline_passed'") == 1,
            "the notice");

        // Mira is the only character: her action completes the round.
        await table.ActOk(table.Bob, 1, "Mira wakes up.");

        var reveal = await RevealAsync(table);
        Assert.True(reveal.Deadline);
        Assert.False(reveal.Forced);
    }

    [Fact]
    public async Task A_failed_regeneration_gives_the_time_back_and_sets_the_timer_again()
    {
        await using var table = await PlayingAsync(HttpError(400, "{\"error\":\"bad request\"}"), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromMinutes(30));
        _clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);

        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE kind = 'regenerated' AND status = 'failed'") == 1,
            "the failed regeneration");
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the deadline running again");
        Assert.Equal((TimeSpan.FromMinutes(20).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromMinutes(20));
        await table.WaitForPhaseAsync(2, "players");
    }

    [Fact]
    public async Task A_regeneration_that_cannot_be_handed_over_sets_the_timer_again()
    {
        await using var table = await PlayingAsync("unused", "Round one.");
        await table.SetDeadlineOk(TimeSpan.FromMinutes(30));
        // An adventure row the server cannot read makes the hand-over to the DM throw after the regeneration's command committed.
        var created = _app.Text("SELECT created_at FROM adventures WHERE id = $id", table.Id);
        Execute($"UPDATE adventures SET created_at = 'not a time' WHERE id = {table.Id}");

        // The test server hands the server's exception to the client; a real one answers 500.
        await Assert.ThrowsAsync<FormatException>(() => table.Regenerate(0));

        Execute($"UPDATE adventures SET created_at = '{created}' WHERE id = {table.Id}");
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE kind = 'regenerated' AND status = 'failed' AND error = 'server_error'"));
        Assert.True(Deadlines.IsScheduled(table.Id));
        Assert.Equal((TimeSpan.FromMinutes(30).TotalMilliseconds, "running"), ((await DeadlineAsync(table)).RemainingMs, (await DeadlineAsync(table)).State));
    }

    [Fact]
    public async Task A_deadline_started_turn_that_fails_is_retried_by_the_host_and_the_next_phase_gets_its_deadline()
    {
        await using var table = await PlayingAsync(HttpError(400, "{\"error\":\"bad request\"}"), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromHours(1));
        await table.WaitForPhaseAsync(1, "failed");
        Assert.False(Deadlines.IsScheduled(table.Id));

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);

        await table.WaitForPhaseAsync(2, "players");
        // The turn is stored (and the phase opened) before its timer is set: wait for it, within bounds.
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the next phase's deadline timer");
        Assert.Equal(3_600_000, (await DeadlineAsync(table)).RemainingMs);
    }

    [Fact]
    public async Task A_deadline_started_turn_written_on_the_automatic_retry_gives_the_next_phase_its_deadline()
    {
        await using var table = await PlayingAsync(HttpError(500, "{\"error\":\"down\"}"), Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");

        _clock.Advance(TimeSpan.FromHours(1));

        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE auto_retry = 1 AND status = 'done'"));
        // The turn is stored (and the phase opened) before its timer is set: wait for it, within bounds.
        await PlayEvents.WaitUntilAsync(() => Deadlines.IsScheduled(table.Id), "the next phase's deadline timer");
        Assert.Equal(3_600_000, (await DeadlineAsync(table)).RemainingMs);
    }

    [Fact]
    public async Task Finishing_cancels_the_deadline()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        Assert.True(Deadlines.IsScheduled(table.Id));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(2));
        var round = await table.Round();
        Assert.Equal((1, "finished"), (round.Round, round.Phase));
        Assert.Null(round.Deadline);
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));
        var refused = await table.SetDeadline(TimeSpan.FromHours(1));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), (refused.StatusCode, await refused.ErrorCode()));
    }

    [Fact]
    public async Task Finishing_a_paused_adventure_leaves_no_deadline()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM adventures WHERE paused_at IS NOT NULL"));
        Assert.Equal(0, Deadlines.Count);
        Assert.Equal(0, await Deadlines.ResumeAsync());
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.Null((await table.Round()).Deadline);
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));
    }

    [Fact]
    public async Task Deleting_the_adventure_cancels_the_deadline()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        Assert.True(Deadlines.IsScheduled(table.Id));

        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);

        Assert.False(Deadlines.IsScheduled(table.Id));
        Assert.Equal(0, Deadlines.Count);
    }

    [Fact]
    public async Task Once_the_server_begins_to_stop_no_deadline_starts_a_turn()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        // Resolved before the stop: the host disposes its services once it has stopped.
        var deadlines = Deadlines;
        var lifetime = _app.Services.GetRequiredService<IHostApplicationLifetime>();
        Assert.True(deadlines.IsScheduled(table.Id));

        lifetime.StopApplication();

        Assert.Equal(0, deadlines.Count);
        await deadlines.ScheduleAsync(table.Id);
        Assert.Equal(0, deadlines.Count);
        _clock.Advance(TimeSpan.FromHours(2));
        await Task.Delay(100);
        Assert.Equal(0, _app.Scalar(RoundOneAttempts, table.Id));
    }

    [Fact]
    public async Task Only_the_host_sets_the_deadline_in_Setup_Active_or_Paused_within_five_minutes_and_fourteen_days()
    {
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var outsider = (await _app.ActiveUser(table.Admin, "carol")).Client;

        var player = await table.SetDeadline(TimeSpan.FromHours(1), table.Bob);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.NotFound, (await table.SetDeadline(TimeSpan.FromHours(1), outsider)).StatusCode);
        foreach (var wrong in new[] { TimeSpan.FromMinutes(4), TimeSpan.FromDays(14) + TimeSpan.FromSeconds(1), TimeSpan.Zero })
        {
            var refused = await table.SetDeadline(wrong);
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_turn_deadline"), (refused.StatusCode, await refused.ErrorCode()));
        }

        // In Setup: everyone sees it; round 1's phase counts from when the opening opened it.
        await table.SetDeadlineOk(TimeSpan.FromMinutes(5));
        await table.SetDeadlineOk(TimeSpan.FromDays(14));
        await table.SetDeadlineOk(TimeSpan.FromHours(6));
        Assert.Equal(21_600, (await table.Bob.GetFromJsonAsync<DeadlineAdventureRow>($"/api/adventures/{table.Id}"))!.TurnDeadlineSeconds);
        // Alice plays too, so Mira's action alone does not start the turn.
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        Assert.Equal(21_600_000, (await DeadlineAsync(table)).RemainingMs);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        _clock.Advance(TimeSpan.FromHours(1));
        await table.WaitForPhaseAsync(2, "players");

        // Everyone learns of each change in the feed.
        await using var stream = await table.Stream(table.Bob);
        var (changed, _) = await stream.UntilAsync("turn_deadline");
        Assert.Equal(300, changed.Data<TurnDeadlineEventRow>().Seconds);
    }

    [Fact]
    public async Task A_deadline_that_passed_while_the_server_was_down_starts_the_turn_at_startup()
    {
        await using var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var id = await PhaseWithDeadlineBeforeAStop(llm, TimeSpan.FromHours(1));

        var later = new FakeTimeProvider(_clock.GetUtcNow() + TimeSpan.FromHours(3));
        using var after = new TestApp(dataDirectory: _directory, services: s => s.AddSingleton<TimeProvider>(later));
        var bob = await SignedIn(after, "bob");

        await PlayEvents.WaitUntilAsync(() => after.Scalar(RoundOneDone, id) == 1, "round one's DM turn");
        var round = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
        Assert.Equal((2, "players"), (round.Round, round.Phase));
    }

    [Fact]
    public async Task A_deadline_still_ahead_at_a_restart_keeps_its_time_and_starts_the_turn_when_it_passes()
    {
        await using var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var id = await PhaseWithDeadlineBeforeAStop(llm, TimeSpan.FromHours(1));

        var later = new FakeTimeProvider(_clock.GetUtcNow() + TimeSpan.FromMinutes(30));
        using var after = new TestApp(dataDirectory: _directory, services: s => s.AddSingleton<TimeProvider>(later));
        var bob = await SignedIn(after, "bob");
        var round = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
        Assert.Equal((1, "players", 1_800_000L), (round.Round, round.Phase, round.Deadline!.RemainingMs));
        Assert.True(after.Services.GetRequiredService<TurnDeadlines>().IsScheduled(id));

        later.Advance(TimeSpan.FromMinutes(30));
        await PlayEvents.WaitUntilAsync(() => after.Scalar(RoundOneDone, id) == 1, "round one's DM turn");
    }

    [Fact]
    public async Task A_paused_adventure_keeps_its_time_left_across_a_restart_and_gets_it_back_when_resumed()
    {
        await using var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var id = await PhaseWithDeadlineBeforeAStop(llm, TimeSpan.FromHours(1), async table =>
        {
            _clock.Advance(TimeSpan.FromMinutes(20));
            Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        });

        var later = new FakeTimeProvider(_clock.GetUtcNow() + TimeSpan.FromHours(5));
        using var after = new TestApp(dataDirectory: _directory, services: s => s.AddSingleton<TimeProvider>(later));
        var alice = await SignedIn(after, "alice");
        var paused = (await alice.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!.Deadline!;
        Assert.Equal((2_400_000L, "paused"), (paused.RemainingMs, paused.State));
        Assert.False(after.Services.GetRequiredService<TurnDeadlines>().IsScheduled(id));

        Assert.Equal(HttpStatusCode.OK, (await alice.PostAsync($"/api/adventures/{id}/resume", null)).StatusCode);
        var resumed = (await alice.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!.Deadline!;
        Assert.Equal((2_400_000L, "running"), (resumed.RemainingMs, resumed.State));
        later.Advance(TimeSpan.FromMinutes(40));
        await PlayEvents.WaitUntilAsync(() => after.Scalar(RoundOneDone, id) == 1, "round one's DM turn");
    }

    [Fact]
    public async Task Migration_0013_stops_the_clock_of_adventures_paused_before_it()
    {
        Directory.CreateDirectory(_directory);
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            foreach (var (number, resource) in Migrator.Scripts().Where(s => s.Number <= 12))
            {
                using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
                using var reader = new StreamReader(stream);
                Run(connection, reader.ReadToEnd());
                Run(connection, $"PRAGMA user_version = {number};");
            }
            Run(connection, """
                INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
                VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
                INSERT INTO adventures (id, host_id, title, language, max_players, invite_code, created_at, state)
                VALUES (1, 1, 'Paused', 'en', 4, 'CODE0001', '2026-12-01T00:00:00Z', 'paused'),
                       (2, 1, 'Active', 'en', 4, 'CODE0002', '2026-12-01T00:00:00Z', 'active');
                INSERT INTO rounds (adventure_id, number, created_at) VALUES (1, 1, '2026-12-01T00:00:00Z'), (2, 1, '2026-12-01T00:00:00Z');
                """);
        }

        using var app = new TestApp(dataDirectory: _directory);
        (await app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        // Migrated through 0013 and every later script.
        Assert.Equal(Migrator.Scripts().Max(s => s.Number), app.Scalar("PRAGMA user_version"));
        Assert.Equal(1, app.Scalar("SELECT COUNT(*) FROM adventures WHERE paused_at IS NOT NULL AND id = 1"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM adventures WHERE paused_at IS NOT NULL AND id = 2"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM adventures WHERE turn_deadline_seconds IS NOT NULL"));
        Assert.Equal(0, app.Scalar("SELECT COUNT(*) FROM rounds WHERE paused_ms <> 0 OR deadline_passed_at IS NOT NULL"));

        static void Run(SqliteConnection connection, string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Starts an adventure whose round 1 has a turn deadline of <paramref name="deadline"/> and an action by Mira, runs <paramref name="then"/>,
    /// then stops the server.
    /// </summary>
    private async Task<long> PhaseWithDeadlineBeforeAStop(FakeLlmServer llm, TimeSpan deadline, Func<Table, Task>? then = null)
    {
        using var before = new TestApp(dataDirectory: _directory, services: s => s.AddSingleton<TimeProvider>(_clock));
        await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.SetDeadlineOk(deadline);
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        if (then is not null)
        {
            await then(table);
        }
        return table.Id;
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task<HttpClient> SignedIn(TestApp app, string username)
    {
        var client = app.Browser();
        (await client.Login(username)).EnsureSuccessStatusCode();
        return client;
    }
}

public sealed record TurnDeadlineRow(DateTimeOffset At, long RemainingMs, string State);
public sealed record DeadlineAdventureRow(long Id, string State, long? TurnDeadlineSeconds);
public sealed record TurnDeadlineEventRow(long? Seconds, DateTimeOffset At);
public sealed record TurnDeadlinePassedRow(long RoundId, int Round, DateTimeOffset At);

public static class DeadlineApi
{
    public static Task<HttpResponseMessage> SetDeadline(this Table table, TimeSpan? deadline, HttpClient? who = null) =>
        (who ?? table.Alice).PutAsJsonAsync($"/api/adventures/{table.Id}/turn-deadline",
            new { seconds = deadline is { } d ? (long?)d.TotalSeconds : null });

    public static async Task SetDeadlineOk(this Table table, TimeSpan? deadline)
    {
        var response = await table.SetDeadline(deadline);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
