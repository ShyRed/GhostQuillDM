using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Turn deadlines (#12, docs/spec.md §5): an optional time per player phase, set by the host, after which the DM turn starts as if the
/// host had forced it. Driven by a fake clock: the server's timers fire only when the test moves it.
/// </summary>
public sealed class TurnDeadlineTests : IDisposable
{
    private const string Opening = "The tide turns.";
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    public TurnDeadlineTests() => _app = new TestApp(services: s => s.AddSingleton<TimeProvider>(_clock));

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

    private static async Task<DmTurnStartedRow> RevealAsync(Table table)
    {
        await using var stream = await table.Stream(table.Bob);
        var (started, _) = await stream.UntilAsync("dm_turn_started");
        return started.Data<DmTurnStartedRow>();
    }

    /// <summary>Holds the adventure's command queue until the returned source is completed.</summary>
    private TaskCompletionSource Hold(long adventureId)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Queue.RunAsync(adventureId, () => gate.Task);
        return gate;
    }

    private Task QueuedAsync(long adventureId, int commands) =>
        PlayEvents.WaitUntilAsync(() => Queue.PendingCount(adventureId) == commands, $"{commands} queued commands");

    [Fact]
    public async Task When_the_deadline_passes_the_DM_turn_starts_and_whoever_did_not_act_holds_back()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");

        _clock.Advance(TimeSpan.FromMinutes(59));
        var waiting = await table.Round(table.Bob);
        Assert.Equal("players", waiting.Phase);
        Assert.Equal((60_000L, false), (waiting.Deadline!.RemainingMs, waiting.Deadline.Paused));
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
        Assert.True(Deadlines.IsScheduled(table.Id));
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
        _clock.Advance(TimeSpan.FromMinutes(30));
        await table.SetDeadlineOk(TimeSpan.FromHours(2));
        Assert.Equal(TimeSpan.FromMinutes(90).TotalMilliseconds, (await table.Round()).Deadline!.RemainingMs);

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("players", (await table.Round()).Phase);

        _clock.Advance(TimeSpan.FromMinutes(59));
        await table.WaitForPhaseAsync(2, "players");
    }

    [Fact]
    public async Task A_cleared_deadline_never_starts_the_turn()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.SetDeadlineOk(null);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(2));
        var round = await table.Round();
        Assert.Equal((1, "players"), (round.Round, round.Phase));
        Assert.Null(round.Deadline);
        Assert.Null((await table.Alice.GetFromJsonAsync<DeadlineAdventureRow>($"/api/adventures/{table.Id}"))!.TurnDeadlineSeconds);
    }

    [Fact]
    public async Task Pausing_stops_the_clock_and_resuming_gives_the_phase_the_time_it_had_left()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        _clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(3));
        var paused = await table.Round(table.Bob);
        Assert.Equal((1, "players"), (paused.Round, paused.Phase));
        Assert.Equal((TimeSpan.FromMinutes(40).TotalMilliseconds, true), (paused.Deadline!.RemainingMs, paused.Deadline.Paused));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        var resumed = (await table.Round(table.Bob)).Deadline!;
        Assert.Equal((TimeSpan.FromMinutes(40).TotalMilliseconds, false), (resumed.RemainingMs, resumed.Paused));
        _clock.Advance(TimeSpan.FromMinutes(39));
        Assert.Equal("players", (await table.Round()).Phase);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await table.WaitForPhaseAsync(2, "players");
    }

    [Fact]
    public async Task A_phase_that_opens_during_a_pause_gets_its_whole_deadline_from_the_resume()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(async context =>
        {
            await release.Task;
            await Reply("Round one.")(context);
        });
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(1, "writing");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        release.SetResult();
        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) is not null, "round one's DM turn");

        _clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal(TimeSpan.FromHours(1).TotalMilliseconds, (await table.Round()).Deadline!.RemainingMs);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal(TimeSpan.FromHours(1).TotalMilliseconds, (await table.Round()).Deadline!.RemainingMs);
    }

    [Fact]
    public async Task A_deadline_that_passes_while_the_turn_before_is_regenerated_starts_the_turn_once_the_new_version_is_written()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var table = await PlayingAsync(async context =>
        {
            await release.Task;
            await Reply("A new opening.")(context);
        }, Reply("Round one."));
        await table.SetDeadlineOk(TimeSpan.FromMinutes(5));
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        Assert.False(Deadlines.IsScheduled(table.Id));

        // Past the deadline, though not past the regeneration's call timeout (10 minutes on the same clock).
        _clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal((1, "regenerating"), ((await table.Round()).Round, (await table.Round()).Phase));
        release.SetResult();

        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal("A new opening.", table.TurnText(0));
        Assert.True((await RevealAsync(table)).Deadline);
    }

    [Fact]
    public async Task Finishing_cancels_the_deadline()
    {
        await using var table = await PlayingAsync("Round one.");
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        Assert.True(Deadlines.IsScheduled(table.Id));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.False(Deadlines.IsScheduled(table.Id));
        _clock.Advance(TimeSpan.FromHours(2));
        var round = await table.Round();
        Assert.Equal((1, "finished"), (round.Round, round.Phase));
        Assert.Null(round.Deadline);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1", table.Id));
        var refused = await table.SetDeadline(TimeSpan.FromHours(1));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), (refused.StatusCode, await refused.ErrorCode()));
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
    public async Task Only_the_host_sets_the_deadline_in_Setup_Active_or_Paused_within_five_minutes_and_fourteen_days()
    {
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply(Opening), Reply("Round one.")));
        var outsider = (await _app.ActiveUser(table.Admin, "carol")).Client;

        var player = await table.SetDeadline(TimeSpan.FromHours(1), table.Bob);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.NotFound, (await table.SetDeadline(TimeSpan.FromHours(1), outsider)).StatusCode);
        foreach (var wrong in new[] { TimeSpan.FromMinutes(4), TimeSpan.FromDays(14) + TimeSpan.FromSeconds(1) })
        {
            var refused = await table.SetDeadline(wrong);
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_turn_deadline"), (refused.StatusCode, await refused.ErrorCode()));
        }

        // In Setup: everyone sees it; round 1's phase counts from when the opening opened it.
        await table.SetDeadlineOk(TimeSpan.FromMinutes(5));
        await table.SetDeadlineOk(TimeSpan.FromDays(14));
        await table.SetDeadlineOk(TimeSpan.FromHours(6));
        Assert.Equal(21_600, (await table.Bob.GetFromJsonAsync<DeadlineAdventureRow>($"/api/adventures/{table.Id}"))!.TurnDeadlineSeconds);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        Assert.Equal(21_600_000, (await table.Round(table.Bob)).Deadline!.RemainingMs);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        await table.SetDeadlineOk(TimeSpan.FromHours(1));
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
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

        await PlayEvents.WaitUntilAsync(() => after.Scalar(
            "SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1 AND d.status = 'done'", id) == 1,
            "round one's DM turn");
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
        await PlayEvents.WaitUntilAsync(() => after.Scalar(
            "SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 1 AND d.status = 'done'", id) == 1,
            "round one's DM turn");
    }

    /// <summary>Starts an adventure whose round 1 has a turn deadline of <paramref name="deadline"/>, then stops the server.</summary>
    private async Task<long> PhaseWithDeadlineBeforeAStop(FakeLlmServer llm, TimeSpan deadline)
    {
        using var before = new TestApp(dataDirectory: _directory, services: s => s.AddSingleton<TimeProvider>(_clock));
        await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.SetDeadlineOk(deadline);
        return table.Id;
    }

    private static async Task<HttpClient> SignedIn(TestApp app, string username)
    {
        var client = app.Browser();
        (await client.Login(username)).EnsureSuccessStatusCode();
        return client;
    }
}

public sealed record TurnDeadlineRow(DateTimeOffset At, long RemainingMs, bool Paused);
public sealed record DeadlineAdventureRow(long Id, string State, long? TurnDeadlineSeconds);
public sealed record TurnDeadlineEventRow(long? Seconds, DateTimeOffset At);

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
