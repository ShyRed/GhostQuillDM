using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The "turn final" outbox (ADR-0017): the transaction that makes a turn final adds one job per hook; a dispatcher runs them per hook in
/// round order, retries failures with backoff and resumes after a restart. A hook never fails the user's request, never holds back the
/// adventure or the next turn, and never stops the server from starting.
/// </summary>
public sealed class TurnFinalJobTests : IDisposable
{
    private const string Opening = "The tide turns.";
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    /// <summary>The app on this test's data directory with <paramref name="hook"/>, retrying failed jobs quickly.</summary>
    private TestApp App(RecordingFinalHook hook, int maxAttempts = 50) => new(dataDirectory: _directory, services: s => s.AddSingleton<ITurnFinalHook>(hook),
        settings: new Dictionary<string, string>
        {
            ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.020",
            ["GhostQuill:TurnFinalMaxAttempts"] = maxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
        });

    /// <summary>A started adventure in round 1's player phase (bob plays Mira alone); its DM writes the bible, the opening, then <paramref name="turns"/>.</summary>
    private static async Task<Table> Playing(TestApp app, params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(app, Sequence([Reply("SECRET-BIBLE"), Reply(Opening), .. turns]));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static string? JobState(TestApp app, int round) =>
        app.Text($"SELECT state FROM turn_final_jobs WHERE round = {round}");

    private static Task WaitForJob(TestApp app, int round, string state) =>
        PlayEvents.WaitUntilAsync(() => JobState(app, round) == state, $"round {round}'s job to be {state}");

    [Fact]
    public async Task A_hook_that_throws_is_retried_until_it_succeeds_and_the_action_that_made_the_turn_final_still_succeeds()
    {
        var hook = new RecordingFinalHook { Script = (_, _, call) => call < 2 ? throw new InvalidOperationException("hook boom") : Task.FromResult(TurnFinalResult.Done) };
        using var app = App(hook);
        await using var table = await Playing(app, Reply("Round one."));

        // Bob acts alone: the action makes the opening final and starts round 1's DM turn.
        var acted = await table.Act(table.Bob, 1, "Mira climbs the tower.");

        Assert.Equal(HttpStatusCode.OK, acted.StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        await WaitForJob(app, 0, "done");
        Assert.Equal(3, hook.Calls.Count);
        Assert.Equal(3, app.Scalar("SELECT attempts FROM turn_final_jobs WHERE round = 0"));
        Assert.Null(app.Text("SELECT last_error FROM turn_final_jobs WHERE round = 0"));
    }

    [Fact]
    public async Task A_hook_runs_its_rounds_in_order_so_a_later_round_waits_while_an_earlier_one_keeps_failing()
    {
        var ready = false;
        var hook = new RecordingFinalHook
        {
            Script = (turn, _, _) => Task.FromResult(turn.Round == 0 && !Volatile.Read(ref ready) ? TurnFinalResult.Failed("not_ready") : TurnFinalResult.Done),
        };
        using var app = App(hook, maxAttempts: 1000);
        await using var table = await Playing(app, Reply("Round one."), Reply("Round two."));
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira jumps.");
        await table.WaitForPhaseAsync(3, "players");

        // Round 1 is final, but its job waits for round 0's; the round 0 job keeps failing with its code.
        await PlayEvents.WaitUntilAsync(() => hook.Calls.Count >= 5, "round 0's retries");
        Assert.DoesNotContain(hook.Calls, c => c.Round == 1);
        Assert.Equal(("pending", "pending", "not_ready"), (JobState(app, 0), JobState(app, 1), app.Text("SELECT last_error FROM turn_final_jobs WHERE round = 0")));

        Volatile.Write(ref ready, true);
        await WaitForJob(app, 1, "done");
        Assert.Equal([0, 1], hook.Finals.Select(f => f.Round));
    }

    [Fact]
    public async Task Database_work_of_a_hook_commits_with_its_job_exactly_once_even_after_a_failed_try_and_a_restart()
    {
        // Like #13's mechanics: the hook takes a hit point off Mira in the job's transaction. Its first try throws after the change.
        static async Task<TurnFinalResult> Hit(TurnFinalJob job, bool fail)
        {
            await using var command = job.Connection.CreateCommand();
            command.Transaction = job.Transaction;
            command.CommandText = "UPDATE characters SET hp = hp - 1 WHERE name = 'Mira'";
            await command.ExecuteNonQueryAsync();
            return fail ? throw new InvalidOperationException("after the change") : TurnFinalResult.Done;
        }
        var hook = new RecordingFinalHook { Script = (_, job, call) => Hit(job, fail: call == 0) };
        long id;
        using (var app = App(hook))
        {
            await using var table = await Playing(app, Reply("Round one."));
            id = table.Id;
            await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
            await WaitForJob(app, 0, "done");
            Assert.Equal(9, app.Scalar("SELECT hp FROM characters WHERE name = 'Mira'"));
        }

        var again = new RecordingFinalHook { Script = (_, job, _) => Hit(job, fail: false) };
        using var restarted = App(again);
        (await restarted.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(200);
        Assert.Empty(again.Calls);
        Assert.Equal(9, restarted.Scalar("SELECT hp FROM characters WHERE adventure_id = $id AND name = 'Mira'", id));
    }

    [Fact]
    public async Task A_hook_still_failing_at_a_restart_never_stops_the_server_and_is_given_up_after_its_last_try_without_holding_back_play()
    {
        var failing = new RecordingFinalHook { Script = (_, _, _) => throw new InvalidOperationException("always") };
        long id;
        using (var before = App(failing, maxAttempts: 1000))
        {
            await using var table = await Playing(before, Reply("Round one."), Reply("Round two."));
            id = table.Id;
            await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
            await table.WaitForPhaseAsync(2, "players");
            await PlayEvents.WaitUntilAsync(() => failing.Calls.Count >= 2, "a retry");
        }

        var still = new RecordingFinalHook { Script = (_, _, _) => throw new InvalidOperationException("still") };
        using var after = App(still, maxAttempts: 4);
        (await after.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await WaitForJob(after, 0, "failed");
        Assert.Equal("hook_failed", after.Text("SELECT last_error FROM turn_final_jobs WHERE round = 0"));
        Assert.True(after.Scalar("SELECT attempts FROM turn_final_jobs WHERE round = 0") >= 4);

        // Play goes on: the next action is taken, makes round 1 final and starts round 2's turn; round 1's job waits behind round 0's.
        var bob = after.Browser();
        (await bob.Login("bob")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await bob.PutAsJsonAsync($"/api/adventures/{id}/action", new { round = 2, text = "Mira jumps." })).StatusCode);
        Assert.Equal("pending", JobState(after, 1));
    }

    [Fact]
    public async Task A_hook_with_background_work_keeps_its_job_open_without_holding_back_the_adventure_until_the_work_records_its_result()
    {
        // Like #17's Archivist: the hook starts background work and returns; the work records its result later.
        long started = 0;
        var hook = new RecordingFinalHook
        {
            Script = (turn, job, _) =>
            {
                if (turn.Round == 0)
                {
                    Interlocked.Exchange(ref started, job.JobId);
                    return Task.FromResult(TurnFinalResult.Started);
                }
                return Task.FromResult(TurnFinalResult.Done);
            },
        };
        using var app = App(hook);
        await using var table = await Playing(app, Reply("Round one."), Reply("Round two."));

        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal("running", JobState(app, 0));
        // The adventure goes on meanwhile: OOC chat, the next action and the next turn; round 1's job waits for round 0's.
        Assert.Equal(HttpStatusCode.Created, (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "Still here." })).StatusCode);
        await table.ActOk(table.Bob, 2, "Mira jumps.");
        await table.WaitForPhaseAsync(3, "players");
        Assert.Equal("pending", JobState(app, 1));

        var finality = app.Services.GetRequiredService<TurnFinality>();
        Assert.True(await finality.CompleteAsync(Interlocked.Read(ref started), async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE characters SET notes = 'remembered' WHERE name = 'Mira'";
            await command.ExecuteNonQueryAsync();
        }));

        Assert.Equal("done", JobState(app, 0));
        await WaitForJob(app, 1, "done");
        Assert.Equal("remembered", app.Text("SELECT notes FROM characters WHERE name = 'Mira'"));
        Assert.False(await finality.CompleteAsync(Interlocked.Read(ref started)));
    }

    [Fact]
    public async Task Background_work_cut_short_by_a_restart_runs_again_at_the_next_start()
    {
        var first = new RecordingFinalHook { Script = (_, _, _) => Task.FromResult(TurnFinalResult.Started) };
        using (var before = App(first))
        {
            await using var table = await Playing(before, Reply("Round one."));
            await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
            await WaitForJob(before, 0, "running");
        }

        var second = new RecordingFinalHook();
        using var after = App(second);
        (await after.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await WaitForJob(after, 0, "done");
        Assert.Equal(0, Assert.Single(second.Finals).Round);
    }
}
