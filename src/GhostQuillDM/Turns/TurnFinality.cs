using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// A round's DM turn that has become final (ADR-0017): attempt <see cref="Attempt"/> (<see cref="DmTurnId"/>) of round
/// <see cref="Round"/>, how it came about (<see cref="Kind"/>, <see cref="AttemptKinds"/>) and its text, which no one can change any
/// more.
/// </summary>
public sealed record TurnFinal(long AdventureId, long RoundId, int Round, long DmTurnId, int Attempt, string Kind, string Text, DateTimeOffset At);

/// <summary>What a hook made of its job: done, started background work that records the result later, or failed with an error code.</summary>
public enum TurnFinalOutcome { Done, Started, Failed }

/// <summary>The result of <see cref="ITurnFinalHook.RunAsync"/>; <see cref="Error"/> is an error code (never player or provider text).</summary>
public readonly record struct TurnFinalResult(TurnFinalOutcome Outcome, string? Error = null)
{
    /// <summary>The hook's effect is done; its database work, done in the job's transaction, commits with the job's mark.</summary>
    public static TurnFinalResult Done => new(TurnFinalOutcome.Done);

    /// <summary>
    /// The hook started background work (an LLM call); the job stays open until that work calls <see cref="TurnFinality.CompleteAsync"/>
    /// or <see cref="TurnFinality.FailAsync"/>. Nothing done in the job's transaction is kept in this case except the mark.
    /// </summary>
    public static TurnFinalResult Started => new(TurnFinalOutcome.Started);

    /// <summary>The hook failed: its transaction is rolled back and the job is tried again later.</summary>
    public static TurnFinalResult Failed(string error) => new(TurnFinalOutcome.Failed, error);
}

/// <summary>
/// One run of a hook's job, as the dispatcher hands it over: the job's id (for <see cref="TurnFinality.CompleteAsync"/>), which try
/// this is, and the open transaction in which the job will be marked, for the hook's own database work.
/// </summary>
public sealed record TurnFinalJob(long JobId, int Attempt, SqliteConnection Connection, SqliteTransaction Transaction);

/// <summary>
/// Something that happens when a round's DM turn becomes final: later tickets apply its mechanical tags (#13) and run the Archivist
/// (#17). Register one as a singleton <see cref="ITurnFinalHook"/>; the contract is ADR-0017's:
/// <list type="bullet">
/// <item>Each final round gets one job per hook, keyed by (round, <see cref="Name"/>): <see cref="Name"/> must never change.</item>
/// <item>Jobs of one adventure run per hook strictly in round order, each as a command of the adventure, right after the command
/// that made the turn final (before it hands the next DM turn over) or later, after a retry or a restart.</item>
/// <item>Database work: do it with <see cref="TurnFinalJob.Connection"/> and <see cref="TurnFinalJob.Transaction"/> and return
/// <see cref="TurnFinalResult.Done"/>; it commits with the job's mark, so it happens exactly once. Do not commit it yourself.</item>
/// <item>Slow work (an LLM call): start it with <see cref="AdventureCommandQueue.StartBackground"/> and return
/// <see cref="TurnFinalResult.Started"/>; that work records its result with <see cref="TurnFinality.CompleteAsync"/> (its database work
/// then commits with the mark) or <see cref="TurnFinality.FailAsync"/>. A server stop meanwhile runs the job again at the next start.</item>
/// <item>A failure (a <see cref="TurnFinalResult.Failed"/> result or an exception) rolls the job's transaction back and is retried
/// with backoff, then left failed for admins. It never fails the user's request and never stops the adventure or the server.</item>
/// <item>A hook runs inside a command: it must not run another command; keep it short.</item>
/// </list>
/// </summary>
public interface ITurnFinalHook
{
    /// <summary>The hook's stable name, stored with its jobs.</summary>
    string Name { get; }

    Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct);
}

/// <summary>The names of the registered <see cref="ITurnFinalHook"/>s: each final round gets one job per name (ADR-0017).</summary>
public sealed class TurnFinalHooks(IEnumerable<ITurnFinalHook> hooks)
{
    public IReadOnlyList<string> Names { get; } = [.. hooks.Select(h => h.Name).Distinct(StringComparer.Ordinal)];
}

/// <summary>
/// The dispatcher of the "turn final" outbox (<c>turn_final_jobs</c>, ADR-0017). The command that makes a turn final adds the jobs in
/// its transaction (<see cref="TurnStore.CloseEditWindowAsync"/>); this class runs them, retries failures with backoff and resumes
/// after a restart.
/// </summary>
public sealed class TurnFinality(
    IEnumerable<ITurnFinalHook> hooks,
    Db db,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<TurnFinality> logger)
{
    private readonly Dictionary<string, ITurnFinalHook> _hooks = hooks.ToDictionary(h => h.Name, StringComparer.Ordinal);

    /// <summary>
    /// Part of a command of the adventure (after the commit that made a turn final, or a scheduled retry): runs every job of the adventure
    /// that is due and whose hook has finished its earlier rounds, one after another, then schedules the earliest retry. Hook failures are
    /// recorded, never thrown.
    /// </summary>
    public async Task RunDueAsync(long adventureId, CancellationToken ct = default)
    {
        while (await NextAsync(adventureId, ct) is { } job)
        {
            await RunAsync(job, ct);
        }
        if (await NextRetryAsync(adventureId, ct) is { } at)
        {
            Kick(adventureId, at - clock.GetUtcNow());
        }
    }

    /// <summary>
    /// Records the result of a job whose hook started background work (<see cref="TurnFinalResult.Started"/>): runs
    /// <paramref name="work"/> (the hook's database work) and marks the job done in one transaction, as a command of the adventure, then
    /// runs the adventure's jobs that waited for it. Call it from that background work, never from a command. False when the job is no
    /// longer waiting (e.g. the adventure was deleted).
    /// </summary>
    public async Task<bool> CompleteAsync(long jobId, Func<SqliteConnection, SqliteTransaction, Task>? work = null, CancellationToken ct = default)
    {
        if (await AdventureOfAsync(jobId, ct) is not { } adventureId)
        {
            return false;
        }
        return await queue.RunAsync(adventureId, async () =>
        {
            bool completed;
            await using (var connection = await db.OpenAsync(ct))
            await using (var transaction = connection.BeginTransaction(deferred: false))
            {
                completed = await MarkAsync(connection, transaction, jobId, "running", "done", ct);
                if (completed)
                {
                    if (work is not null)
                    {
                        await work(connection, transaction);
                    }
                    await transaction.CommitAsync(ct);
                }
            }
            await RunDueAsync(adventureId, ct);
            return completed;
        }, ct);
    }

    /// <summary>
    /// Records that the background work of a started job failed with <paramref name="error"/> (an error code): the job is tried again
    /// with backoff, or given up after the last attempt. Call it from that background work, never from a command.
    /// </summary>
    public async Task FailAsync(long jobId, string error, CancellationToken ct = default)
    {
        if (await AdventureOfAsync(jobId, ct) is not { } adventureId)
        {
            return;
        }
        await queue.RunAsync(adventureId, async () =>
        {
            await RecordFailureAsync(jobId, "running", error, ct);
            await RunDueAsync(adventureId, ct);
        }, ct);
    }

    /// <summary>
    /// At startup, before requests are served: jobs whose background work died with the last process run again, and every adventure
    /// with open jobs gets a dispatcher pass in the background. Runs no hook itself, so no hook can stop the server from starting.
    /// Returns how many adventures have open jobs.
    /// </summary>
    public async Task<int> ResumeAsync(CancellationToken ct = default)
    {
        var adventures = new List<long>();
        await using (var connection = await db.OpenAsync(ct))
        {
            await using (var reset = connection.Command("UPDATE turn_final_jobs SET state = 'pending' WHERE state = 'running'"))
            {
                await reset.ExecuteNonQueryAsync(ct);
            }
            await using var find = connection.Command("SELECT DISTINCT adventure_id FROM turn_final_jobs WHERE state = 'pending' ORDER BY adventure_id");
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                adventures.Add(reader.GetInt64(0));
            }
        }
        foreach (var adventureId in adventures)
        {
            Kick(adventureId, TimeSpan.Zero);
        }
        return adventures.Count;
    }

    /// <summary>A dispatcher pass for the adventure as a new command, after <paramref name="delay"/>; cancelled when the server stops.</summary>
    private void Kick(long adventureId, TimeSpan delay)
    {
        var stopping = lifetime.ApplicationStopping;
        var pass = queue.StartBackground(async () =>
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, clock, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            if (!stopping.IsCancellationRequested)
            {
                await queue.RunAsync(adventureId, () => RunDueAsync(adventureId, stopping), stopping);
            }
        });
        _ = pass.ContinueWith(t => logger.LogError("A turn final pass for adventure {Adventure} failed: {Error}", adventureId,
                t.Exception?.InnerException?.GetType().Name),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>A job ready to run.</summary>
    private sealed record Due(long JobId, long AdventureId, long RoundId, string Hook, int Attempts);

    /// <summary>
    /// The adventure's next job to run: pending, due, of a registered hook, and with every earlier round of the same hook done (round
    /// order per hook). Jobs of hooks no longer registered wait.
    /// </summary>
    private async Task<Due?> NextAsync(long adventureId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT j.id, j.round_id, j.hook, j.attempts FROM turn_final_jobs j
            WHERE j.adventure_id = $id AND j.state = 'pending' AND (j.next_attempt_at IS NULL OR j.next_attempt_at <= $now)
              AND NOT EXISTS (SELECT 1 FROM turn_final_jobs e
                              WHERE e.adventure_id = j.adventure_id AND e.hook = j.hook AND e.round < j.round AND e.state <> 'done')
            ORDER BY j.round, j.id
            """).With("$id", adventureId).With("$now", AdventureStore.Timestamp(clock.GetUtcNow()));
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var hook = reader.GetString(2);
            if (_hooks.ContainsKey(hook))
            {
                return new Due(reader.GetInt64(0), adventureId, reader.GetInt64(1), hook, reader.GetInt32(3));
            }
        }
        return null;
    }

    /// <summary>When the adventure's earliest waiting retry is due, if any.</summary>
    private async Task<DateTimeOffset?> NextRetryAsync(long adventureId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            "SELECT MIN(next_attempt_at) FROM turn_final_jobs WHERE adventure_id = $id AND state = 'pending' AND next_attempt_at IS NOT NULL")
            .With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) is string at ? AdventureStore.ParseTime(at) : null;
    }

    /// <summary>
    /// Runs one job: the hook's work and the job's mark in one transaction. A failure, returned or thrown, rolls that transaction back and
    /// is recorded with backoff; the exception's type is logged, never its message, which may quote player or provider text.
    /// </summary>
    private async Task RunAsync(Due due, CancellationToken ct)
    {
        string error;
        await using (var connection = await db.OpenAsync(ct))
        await using (var transaction = connection.BeginTransaction(deferred: false))
        {
            if (await FinalOfAsync(connection, transaction, due, ct) is not { } final)
            {
                return;
            }
            var run = InvokeAsync(_hooks[due.Hook], final, new TurnFinalJob(due.JobId, due.Attempts + 1, connection, transaction), ct);
            // Waits for the run without throwing its failure: it is recorded below.
            await Task.WhenAny(run);
            if (run.IsCompletedSuccessfully && run.Result.Outcome is TurnFinalOutcome.Done or TurnFinalOutcome.Started)
            {
                var state = run.Result.Outcome == TurnFinalOutcome.Done ? "done" : "running";
                await MarkAsync(connection, transaction, due.JobId, "pending", state, ct);
                await transaction.CommitAsync(ct);
                return;
            }
            if (run.IsCompletedSuccessfully)
            {
                error = run.Result.Error ?? TurnErrors.ServerError;
            }
            else
            {
                error = TurnErrors.HookFailed;
                logger.LogError("Turn final hook {Hook} threw {Exception} for round {Round} of adventure {Adventure}.", due.Hook,
                    run.Exception?.InnerException?.GetType().Name ?? "OperationCanceledException", final.Round, due.AdventureId);
            }
        }
        await RecordFailureAsync(due.JobId, "pending", error, ct);
    }

    /// <summary>The hook's run as a task, so a hook that throws before it returns one fails like one whose task fails.</summary>
    private static async Task<TurnFinalResult> InvokeAsync(ITurnFinalHook hook, TurnFinal final, TurnFinalJob job, CancellationToken ct) =>
        await hook.RunAsync(final, job, ct);

    /// <summary>The final turn a job belongs to, read in its transaction; null if the job is no longer there.</summary>
    private static async Task<TurnFinal?> FinalOfAsync(SqliteConnection connection, SqliteTransaction transaction, Due due, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT r.number, d.id, d.attempt, d.kind, d.text, r.final_at
            FROM turn_final_jobs j JOIN rounds r ON r.id = j.round_id JOIN dm_turns d ON d.id = r.final_dm_turn_id
            WHERE j.id = $job
            """, transaction).With("$job", due.JobId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new TurnFinal(due.AdventureId, due.RoundId, reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4), AdventureStore.ParseTime(reader.GetString(5)))
            : null;
    }

    /// <summary>Moves a job from state <paramref name="from"/> to <paramref name="to"/>, counting the attempt; false if it was not in it.</summary>
    private async Task<bool> MarkAsync(SqliteConnection connection, SqliteTransaction transaction, long jobId, string from, string to,
        CancellationToken ct)
    {
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = $to, attempts = attempts + CASE WHEN $from = 'pending' THEN 1 ELSE 0 END,
                last_error = NULL, next_attempt_at = NULL, finished_at = CASE WHEN $to = 'done' THEN $now END
            WHERE id = $id AND state = $from
            """, transaction).With("$id", jobId).With("$from", from).With("$to", to).With("$now", AdventureStore.Timestamp(clock.GetUtcNow()));
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Records a failed try of a job in state <paramref name="from"/>: retried after the backoff (the delay doubling with each try), or
    /// failed for good after <c>GhostQuill:TurnFinalMaxAttempts</c>, which is logged as an error with the code.
    /// </summary>
    private async Task RecordFailureAsync(long jobId, string from, string error, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT attempts, hook, round, adventure_id FROM turn_final_jobs WHERE id = $id AND state = $from")
            .With("$id", jobId).With("$from", from);
        int attempts;
        string hook;
        int round;
        long adventureId;
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return;
            }
            // A started job counted its try when it started.
            attempts = reader.GetInt32(0) + (from == "pending" ? 1 : 0);
            hook = reader.GetString(1);
            round = reader.GetInt32(2);
            adventureId = reader.GetInt64(3);
        }
        var now = clock.GetUtcNow();
        var givenUp = attempts >= Math.Max(1, options.Value.TurnFinalMaxAttempts);
        var delay = options.Value.TurnFinalRetryDelay * Math.Pow(2, Math.Min(attempts - 1, 16));
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = $state, attempts = $attempts, last_error = $error, next_attempt_at = $next,
                finished_at = CASE WHEN $state = 'failed' THEN $now END
            WHERE id = $id AND state = $from
            """)
            .With("$id", jobId).With("$from", from).With("$state", givenUp ? "failed" : "pending").With("$attempts", attempts)
            .With("$error", error).With("$next", givenUp ? null : AdventureStore.Timestamp(now + delay)).With("$now", AdventureStore.Timestamp(now));
        await update.ExecuteNonQueryAsync(ct);
        if (givenUp)
        {
            logger.LogError("Turn final hook {Hook} gave up on round {Round} of adventure {Adventure} after {Attempts} tries: {Error}", hook, round,
                adventureId, attempts, error);
        }
        else
        {
            logger.LogWarning("Turn final hook {Hook} failed on round {Round} of adventure {Adventure} (try {Attempts}): {Error}", hook, round,
                adventureId, attempts, error);
        }
    }

    private async Task<long?> AdventureOfAsync(long jobId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT adventure_id FROM turn_final_jobs WHERE id = $id").With("$id", jobId);
        return await find.ExecuteScalarAsync(ct) as long?;
    }
}
