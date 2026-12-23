using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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

    /// <summary>
    /// The app on this test's data directory with <paramref name="hook"/> as its only hook (the outbox is tested on its own, without #13's
    /// mechanics), retrying failed jobs quickly.
    /// </summary>
    private TestApp App(RecordingFinalHook hook, int maxAttempts = 50, string lease = "00:30:00", string retryDelay = "00:00:00.020") => new(
        dataDirectory: _directory,
        services: s =>
        {
            s.RemoveAll<ITurnFinalHook>();
            s.AddSingleton<ITurnFinalHook>(hook);
        },
        settings: new Dictionary<string, string>
        {
            ["GhostQuill:TurnFinalRetryDelay"] = retryDelay,
            ["GhostQuill:TurnFinalMaxAttempts"] = maxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["GhostQuill:TurnFinalLeaseTimeout"] = lease,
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
    public async Task A_job_without_a_provider_runs_once_and_is_left_alone_until_the_host_chooses_one()
    {
        var hook = new RecordingFinalHook
        {
            Script = (_, _, call) => Task.FromResult(call == 0 ? TurnFinalResult.Failed(TurnErrors.NoProvider) : TurnFinalResult.Done),
        };
        using var app = App(hook, maxAttempts: 1);
        await using var table = await Playing(app, Reply("Round one."));
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/providers/{table.ProviderId}")).StatusCode);
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await table.WaitForPhaseAsync(1, "failed");

        // Any number of passes later it has not run again, and none is due.
        var finality = app.Services.GetRequiredService<TurnFinality>();
        var commands = app.Services.GetRequiredService<GhostQuillDM.Adventures.AdventureCommandQueue>();
        for (var i = 0; i < 3; i++)
        {
            await commands.RunAsync(table.Id, () => finality.RunDueAsync(table.Id));
        }
        Assert.Single(hook.Calls);
        Assert.Equal(1, app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE state = 'pending' AND attempts = 0 AND next_attempt_at IS NULL"));

        var created = await table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "other", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b" });
        var other = (await created.Content.ReadFromJsonAsync<ProviderRow>())!;
        Assert.Equal(HttpStatusCode.OK,
            (await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = other.Id })).StatusCode);
        await WaitForJob(app, 0, "done");
        Assert.Equal(2, hook.Calls.Count);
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
        var started = new TaskCompletionSource<TurnFinalRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hook = new RecordingFinalHook
        {
            Script = (turn, job, _) =>
            {
                if (turn.Round == 0)
                {
                    started.TrySetResult(job.Run);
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
        var run = await started.Task;
        Assert.True(await finality.CompleteAsync(run, async (connection, transaction) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE characters SET notes = 'remembered' WHERE name = 'Mira'";
            await command.ExecuteNonQueryAsync();
        }));

        Assert.Equal("done", JobState(app, 0));
        await WaitForJob(app, 1, "done");
        Assert.Equal("remembered", app.Text("SELECT notes FROM characters WHERE name = 'Mira'"));
        Assert.False(await finality.CompleteAsync(run));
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

    [Fact]
    public async Task Jobs_of_a_hook_no_longer_registered_wait_without_keeping_the_dispatcher_busy()
    {
        var old = new RecordingFinalHook("old-hook") { Script = (_, _, _) => Task.FromResult(TurnFinalResult.Failed("not_yet")) };
        using (var before = App(old, maxAttempts: 1000))
        {
            await using var table = await Playing(before, Reply("Round one."));
            await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
            await PlayEvents.WaitUntilAsync(() => old.Calls.Count >= 2, "a retry of the old hook");
        }

        // The release renamed the hook: its job, with a retry due, waits; the dispatcher must not spin on it.
        var renamed = new RecordingFinalHook("new-hook");
        using var after = App(renamed);
        (await after.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
        await Task.Delay(1000);

        Assert.InRange(after.Services.GetRequiredService<TurnFinality>().PassCount, 0, 5);
        Assert.Equal(("pending", "old-hook"), (JobState(after, 0), after.Text("SELECT hook FROM turn_final_jobs WHERE round = 0")));
        Assert.Empty(renamed.Calls);
    }

    [Fact]
    public async Task A_late_report_of_an_earlier_run_is_ignored_once_a_later_run_holds_the_job()
    {
        var runs = new List<TurnFinalRun>();
        var hook = new RecordingFinalHook
        {
            Script = (_, job, _) =>
            {
                lock (runs)
                {
                    runs.Add(job.Run);
                }
                return Task.FromResult(TurnFinalResult.Started);
            },
        };
        using var app = App(hook);
        await using var table = await Playing(app, Reply("Round one."));
        var finality = app.Services.GetRequiredService<TurnFinality>();
        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");
        await WaitForJob(app, 0, "running");
        TurnFinalRun First() { lock (runs) { return runs[0]; } }

        // Run 1's work gives up (its own timeout); the job is retried, and run 2 starts its work.
        await finality.FailAsync(First(), "timeout");
        await PlayEvents.WaitUntilAsync(() => hook.Calls.Count == 2 && JobState(app, 0) == "running", "the second run");
        TurnFinalRun second;
        lock (runs)
        {
            second = runs[1];
        }

        // Run 1 answers late after all: neither its result nor its failure counts for run 2.
        Assert.False(await finality.CompleteAsync(First(), (connection, transaction) => SetNotes(connection, transaction, "from-run-1")));
        await finality.FailAsync(First(), "late");
        Assert.Equal(("running", 2L), (JobState(app, 0), app.Scalar("SELECT attempts FROM turn_final_jobs WHERE round = 0")));
        Assert.Equal("", app.Text("SELECT notes FROM characters WHERE name = 'Mira'"));

        Assert.True(await finality.CompleteAsync(second, (connection, transaction) => SetNotes(connection, transaction, "from-run-2")));
        Assert.Equal(("done", "from-run-2"), (JobState(app, 0), app.Text("SELECT notes FROM characters WHERE name = 'Mira'")));
    }

    [Fact]
    public async Task A_run_whose_background_work_never_reports_loses_its_job_after_the_lease_and_the_job_is_tried_again()
    {
        var hook = new RecordingFinalHook
        {
            Script = (_, _, call) => Task.FromResult(call == 0 ? TurnFinalResult.Started : TurnFinalResult.Done),
        };
        using var app = App(hook, lease: "00:00:00.200");
        await using var table = await Playing(app, Reply("Round one."));

        await table.ActOk(table.Bob, 1, "Mira climbs the tower.");

        await WaitForJob(app, 0, "done");
        Assert.Equal(2, hook.Calls.Count);
        Assert.False(await app.Services.GetRequiredService<TurnFinality>().CompleteAsync(new TurnFinalRun(
            app.Scalar("SELECT id FROM turn_final_jobs WHERE round = 0"), 1)));
    }

    [Fact]
    public async Task A_pass_runs_each_job_at_most_once_even_when_marking_it_changes_nothing()
    {
        // The hook moves its job on behind the dispatcher's back, so the dispatcher's mark finds no row to change and the job stays
        // pending and due. One pass must not run it again (it would spin inside the command); a capped count keeps a failing test finite.
        static async Task<TurnFinalResult> Meddle(TurnFinalJob job, int call)
        {
            if (call < 20)
            {
                await using var command = job.Connection.CreateCommand();
                command.Transaction = job.Transaction;
                command.CommandText = "UPDATE turn_final_jobs SET attempts = attempts + 1 WHERE id = $id";
                command.Parameters.AddWithValue("$id", job.Run.JobId);
                await command.ExecuteNonQueryAsync();
            }
            return TurnFinalResult.Done;
        }
        var hook = new RecordingFinalHook { Script = (_, job, call) => Meddle(job, call) };
        using var app = App(hook, retryDelay: "00:01:00");
        await using var table = await Playing(app, Reply("Round one."));

        Assert.Equal(HttpStatusCode.OK, (await table.Act(table.Bob, 1, "Mira climbs the tower.")).StatusCode);
        await table.WaitForPhaseAsync(2, "players");

        Assert.Single(hook.Calls);
        Assert.Equal("pending", JobState(app, 0));
        // Tried again in a later pass, after the retry delay (a minute here), not at once.
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Assert.Single(hook.Calls);
    }

    [Fact]
    public async Task A_job_that_failed_before_and_then_cannot_be_marked_waits_the_retry_delay_between_runs()
    {
        // The first run fails (so the job has a next try, soon in the past); later runs move the job on behind the dispatcher's back, so
        // their mark changes nothing. Each run must still wait the retry delay, never be rescheduled into the past.
        static async Task<TurnFinalResult> FailThenMeddle(TurnFinalJob job, int call)
        {
            if (call == 0)
            {
                return TurnFinalResult.Failed("not_yet");
            }
            await using var command = job.Connection.CreateCommand();
            command.Transaction = job.Transaction;
            command.CommandText = "UPDATE turn_final_jobs SET attempts = attempts + 1 WHERE id = $id";
            command.Parameters.AddWithValue("$id", job.Run.JobId);
            await command.ExecuteNonQueryAsync();
            return TurnFinalResult.Done;
        }
        var hook = new RecordingFinalHook { Script = (_, job, call) => FailThenMeddle(job, call) };
        using var app = App(hook, retryDelay: "00:00:00.250");
        await using var table = await Playing(app, Reply("Round one."));

        Assert.Equal(HttpStatusCode.OK, (await table.Act(table.Bob, 1, "Mira climbs the tower.")).StatusCode);
        await PlayEvents.WaitUntilAsync(() => hook.Calls.Count >= 2, "the job's first unmarked run");
        await Task.Delay(TimeSpan.FromSeconds(1));

        // One run per 250 ms at most (about five in this second), not one every few milliseconds.
        Assert.InRange(hook.Calls.Count, 2, 8);
    }

    [Fact]
    public void Two_hooks_with_the_same_name_stop_the_server_from_starting_with_a_message_that_says_so()
    {
        using var app = new TestApp(dataDirectory: _directory, services: s =>
        {
            s.AddSingleton<ITurnFinalHook>(new RecordingFinalHook("same"));
            s.AddSingleton<ITurnFinalHook>(new RecordingFinalHook("same"));
        });

        var error = Assert.ThrowsAny<Exception>(() => app.Browser());

        Assert.Contains("Two turn final hooks are named 'same'", error.ToString());
    }

    private static async Task SetNotes(SqliteConnection connection, SqliteTransaction transaction, string notes)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE characters SET notes = $notes WHERE name = 'Mira'";
        command.Parameters.AddWithValue("$notes", notes);
        await command.ExecuteNonQueryAsync();
    }
}
