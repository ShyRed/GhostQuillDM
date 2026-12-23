using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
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
    /// or <see cref="TurnFinality.FailAsync"/> with <see cref="TurnFinalJob.Run"/>. Nothing done in the job's transaction is kept in this
    /// case except the mark.
    /// </summary>
    public static TurnFinalResult Started => new(TurnFinalOutcome.Started);

    /// <summary>The hook failed: its transaction is rolled back and the job is tried again later.</summary>
    public static TurnFinalResult Failed(string error) => new(TurnFinalOutcome.Failed, error);
}

/// <summary>
/// One run of a job: the job and which try this is. Background work started by the run reports its result with it; a report of an
/// earlier run (one that timed out, or whose lease ran out) is ignored.
/// </summary>
public readonly record struct TurnFinalRun(long JobId, int Attempt);

/// <summary>
/// A turn final job that was given up (state <c>failed</c>), as admins see it (#30): its adventure, round and hook, its last error code, how
/// many tries it had and when it was given up, and whether its hook is registered (only then can it be retried; otherwise only skipped). It
/// holds back that hook's later rounds of the adventure until an admin retries or skips it.
/// </summary>
public sealed record GivenUpJob(long Id, long AdventureId, string AdventureTitle, int Round, string Hook, string? Error, int Attempts, DateTimeOffset FailedAt,
    bool HookRegistered);

/// <summary>
/// One run of a hook's job, as the dispatcher hands it over: the run (for <see cref="TurnFinality.CompleteAsync"/>) and the open
/// transaction in which the job will be marked, for the hook's own database work.
/// </summary>
public sealed record TurnFinalJob(TurnFinalRun Run, SqliteConnection Connection, SqliteTransaction Transaction)
{
    private readonly List<FeedEvent> _published = [];
    private readonly List<Func<Task>> _afterCommit = [];

    /// <summary>Which try of the job this run is, from 1.</summary>
    public int Attempt => Run.Attempt;

    /// <summary>
    /// A feed event the hook appended in <see cref="Transaction"/> (<see cref="FeedStore.AppendAsync"/>): the dispatcher publishes it once
    /// the job's mark has committed with it, and never if the run is rolled back (ADR-0013's append-then-publish rule).
    /// </summary>
    public void Publish(FeedEvent appended) => _published.Add(appended);

    /// <summary>
    /// Work to run once the job's mark has committed, at the end of the dispatcher pass (after every other job due in it), still inside the
    /// adventure's command (it must not run another command): e.g. starting the round's DM turn when the hook's changes mean nobody is waited
    /// for any more. Run on whichever pass the job succeeds, a retry or a restart's included; a failure is logged, never thrown.
    /// </summary>
    public void AfterCommit(Func<Task> work) => _afterCommit.Add(work);

    internal IReadOnlyList<FeedEvent> Published => _published;

    internal IReadOnlyList<Func<Task>> AfterCommitWork => _afterCommit;
}

/// <summary>
/// Something that happens when a round's DM turn becomes final: later tickets apply its mechanical tags (#13) and run the Archivist
/// (#17). Register one as a singleton <see cref="ITurnFinalHook"/>; the contract is ADR-0017's:
/// <list type="bullet">
/// <item>Each final round gets one job per hook, keyed by (round, <see cref="Name"/>): <see cref="Name"/> must be unique and never
/// change. Jobs of a hook no longer registered wait (and are logged at startup).</item>
/// <item>Jobs of one adventure run per hook strictly in round order, each as a command of the adventure, right after the command
/// that made the turn final (before it hands the next DM turn over) or later, after a retry or a restart.</item>
/// <item>Database work: do it with <see cref="TurnFinalJob.Connection"/> and <see cref="TurnFinalJob.Transaction"/> and return
/// <see cref="TurnFinalResult.Done"/>; it commits with the job's mark, so it happens exactly once. Do not commit it yourself. Feed events it
/// appends there go to <see cref="TurnFinalJob.Publish"/>, published after that commit.</item>
/// <item>Slow work (an LLM call): start it with <see cref="AdventureCommandQueue.StartBackground"/> and return
/// <see cref="TurnFinalResult.Started"/>. That work must always end in <see cref="TurnFinality.CompleteAsync"/> (its database work then
/// commits with the mark) or <see cref="TurnFinality.FailAsync"/>, with <see cref="TurnFinalJob.Run"/>, also when it is cancelled or
/// throws (use try/finally). Work that never reports loses its job after <c>GhostQuill:TurnFinalLeaseTimeout</c>: the job counts as
/// failed and is tried again, and the late report of the old run is ignored. A server stop meanwhile runs the job again at the next
/// start.</item>
/// <item>A failure (a <see cref="TurnFinalResult.Failed"/> result or an exception) rolls the job's transaction back and is retried
/// with backoff, then left failed for admins. It never fails the user's request and never stops the adventure or the server.</item>
/// <item>A hook runs inside a command: it must not run another command; keep it short.</item>
/// </list>
/// </summary>
public interface ITurnFinalHook
{
    /// <summary>The hook's stable, unique name, stored with its jobs.</summary>
    string Name { get; }

    /// <summary>
    /// The name of a hook this one runs after (#21, ADR-0027), or null: then a job of round <i>n</i> waits, besides this hook's earlier rounds,
    /// until that hook's jobs of the adventure up to round <i>n</i> are done or skipped (a given-up one holds it back too). The chapters wait for the
    /// Archivist so: a chapter closes only once its rounds are archived.
    /// </summary>
    string? After => null;

    Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct);
}

/// <summary>
/// The registered <see cref="ITurnFinalHook"/>s by name: each final round gets one job per name (ADR-0017). Two hooks with the same name
/// stop the server from starting, with a message that says so.
/// </summary>
public sealed class TurnFinalHooks
{
    public TurnFinalHooks(IEnumerable<ITurnFinalHook> hooks)
    {
        foreach (var hook in hooks)
        {
            if (!ByName.TryAdd(hook.Name, hook))
            {
                throw new InvalidOperationException($"Two turn final hooks are named '{hook.Name}'; each hook needs its own name (ADR-0017).");
            }
        }
        Names = [.. ByName.Keys];
    }

    public Dictionary<string, ITurnFinalHook> ByName { get; } = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Names { get; }
}

/// <summary>
/// The dispatcher of the "turn final" outbox (<c>turn_final_jobs</c>, ADR-0017). The command that makes a turn final adds the jobs in
/// its transaction (<see cref="TurnStore.CloseEditWindowAsync"/>); this class runs them, retries failures with backoff, takes back
/// running jobs whose lease ran out and resumes after a restart.
/// </summary>
public sealed class TurnFinality(
    TurnFinalHooks hooks,
    Db db,
    AdventureCommandQueue queue,
    FeedHub hub,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<TurnFinality> logger)
{
    /// <summary>
    /// Whether the job <c>j</c> of the adventure <c>a</c> waits for the host to choose a provider (#90): its last run ended with
    /// <see cref="TurnErrors.NoProvider"/>, the adventure still has none, and it is not finished (the host can no longer choose one then). Derived from
    /// the database each time, so it holds across a restart and ends by itself once a provider is chosen or the adventure is finished.
    /// </summary>
    internal const string WaitsForProvider =
        $"(j.state = 'pending' AND COALESCE(j.last_error, '') = '{TurnErrors.NoProvider}' AND a.provider_id IS NULL AND a.state <> 'finished')";

    /// <summary>The shortest wait before a scheduled pass, so a pass never follows the one before it at once.</summary>
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(10);

    private readonly Lock _lock = new();

    /// <summary>The one scheduled pass per adventure: when it runs, and how to call it off for an earlier one.</summary>
    private readonly Dictionary<long, (DateTimeOffset At, CancellationTokenSource Cancel)> _scheduled = [];

    private long _passes;

    /// <summary>How many dispatcher passes have run (for tests).</summary>
    internal long PassCount => Interlocked.Read(ref _passes);

    /// <summary>
    /// Part of a command of the adventure (after the commit that made a turn final, or a scheduled pass): takes back running jobs whose
    /// lease ran out, runs every job of the adventure that is due and whose hook has finished its earlier rounds, one after another and
    /// each at most once, then schedules a pass for the earliest such job still to come. Hook failures are recorded, never thrown.
    /// </summary>
    public async Task RunDueAsync(long adventureId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _passes);
        foreach (var expired in await ExpiredLeasesAsync(adventureId, ct))
        {
            _ = await RecordFailureAsync(expired, "running", TurnErrors.LeaseExpired, ct);
        }
        // A job is tried once per pass. If marking it changed nothing (something moved the job on meanwhile), it would stay pending and
        // due, with no next try or a past one: its next try is set to the retry delay from now, so neither this pass nor a later one can
        // spin on it.
        var tried = new HashSet<long>();
        var afterPass = new List<(Candidate Job, Func<Task> Work)>();
        while (await NextAsync(adventureId, tried, ct) is { } job)
        {
            tried.Add(job.Run.JobId);
            if (!await RunAsync(job, afterPass, ct))
            {
                await DeferAsync(job, ct);
            }
        }
        // Once every job due has run (a backlog applies all its rounds first), the committed jobs' after-commit work runs.
        await AfterCommitAsync(afterPass);
        if (await NextWakeAsync(adventureId, ct) is { } next)
        {
            Schedule(adventureId, next);
        }
    }

    /// <summary>
    /// Records the result of a run whose hook started background work (<see cref="TurnFinalResult.Started"/>): runs
    /// <paramref name="work"/> (the hook's database work) and marks the job done in one transaction, as a command of the adventure, then
    /// runs the adventure's jobs that waited for it. Call it from that background work, never from a command. False when the run no
    /// longer holds the job (a later run took it over, the adventure was deleted): then nothing is recorded.
    /// </summary>
    public async Task<bool> CompleteAsync(TurnFinalRun run, Func<SqliteConnection, SqliteTransaction, Task>? work = null, CancellationToken ct = default)
    {
        if (await AdventureOfAsync(run.JobId, ct) is not { } adventureId)
        {
            return false;
        }
        return await queue.RunAsync(adventureId, async () =>
        {
            bool completed;
            await using (var connection = await db.OpenAsync(ct))
            await using (var transaction = connection.BeginTransaction(deferred: false))
            {
                completed = await FinishRunAsync(connection, transaction, run, ct);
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
    /// The host chose a provider for the adventure: its jobs that waited for one (<see cref="WaitsForProvider"/>) run now, in a pass of their own, so
    /// the host's request never waits for a hook. Call it after the choice has committed.
    /// </summary>
    public void ProviderChosen(long adventureId) => Schedule(adventureId, clock.GetUtcNow());

    /// <summary>
    /// Records that the background work of a run failed with <paramref name="error"/> (an error code): the job is tried again with
    /// backoff, or given up after the last attempt; without a provider it waits for one instead
    /// (<see cref="WaitsForProvider"/>). Ignored when the run no longer holds the job. Call it from that background work, never from a command.
    /// </summary>
    public async Task FailAsync(TurnFinalRun run, string error, CancellationToken ct = default)
    {
        if (await AdventureOfAsync(run.JobId, ct) is not { } adventureId)
        {
            return;
        }
        await queue.RunAsync(adventureId, async () =>
        {
            _ = await RecordFailureAsync(run, "running", error, ct);
            await RunDueAsync(adventureId, ct);
        }, ct);
    }

    /// <summary>
    /// Records that the background work of a run was set aside, not failed (#17: a DM turn stopped the Archivist's pass after waiting for it):
    /// the job goes back to pending as it was before this run, with its try not counted and no backoff, so it can never be given up for it, and
    /// runs again at once (the hook decides when its work may go ahead). <paramref name="reason"/> is kept as the job's last error code. Ignored
    /// when the run no longer holds the job. The released run must not report anything after this. Call it from that background work, never
    /// from a command.
    /// </summary>
    public async Task ReleaseAsync(TurnFinalRun run, string reason, CancellationToken ct = default)
    {
        if (await AdventureOfAsync(run.JobId, ct) is not { } adventureId)
        {
            return;
        }
        await queue.RunAsync(adventureId, async () =>
        {
            await using (var connection = await db.OpenAsync(ct))
            {
                if (await SetAsideAsync(connection, run, "running", reason, ct))
                {
                    logger.LogInformation("Turn final job {Job} of adventure {Adventure} was set aside ({Reason}); its try does not count.", run.JobId,
                        adventureId, reason);
                }
            }
            await RunDueAsync(adventureId, ct);
        }, ct);
    }

    /// <summary>What an admin's retry or skip of a given-up job did.</summary>
    public enum AdminChange { Done, NotFound, NotFailed, HookNotRegistered }

    /// <summary>
    /// An admin's retry of a job that was given up (#30): back to pending without backoff, so it runs again at once, with a fresh budget of
    /// <c>GhostQuill:TurnFinalMaxAttempts</c> tries counted from where it is (<c>retry_base</c>). Its try counter keeps counting up, so a run stays
    /// identified by (job, try) and a late report of a run from before the retry can never match a new one (ADR-0017). That hook's later rounds of
    /// the adventure run after it as usual. Refused for a hook no longer registered (<see cref="AdminChange.HookNotRegistered"/>): the dispatcher
    /// would never run it, and it would wait out of the admins' sight; such a job can only be skipped. A command of the adventure.
    /// <see cref="AdminChange.NotFailed"/> when the job is not given up (any more).
    /// </summary>
    public Task<AdminChange> RetryAsync(long jobId, CancellationToken ct = default) => ChangeGivenUpAsync(jobId,
        """
        UPDATE turn_final_jobs SET state = 'pending', retry_base = attempts, next_attempt_at = NULL, running_since = NULL, finished_at = NULL
        WHERE id = $id AND state = 'failed'
        """, "retried", requireHook: true, ct);

    /// <summary>
    /// An admin's skip of a job that was given up (#30): marked skipped, settled for good like a done job, so that hook's later rounds of the
    /// adventure run without it. Its effect never happens: the mechanics never apply that round's tags; the Archivist leaves that round
    /// without memory until a rebuild queues it again. A command of the adventure. <see cref="AdminChange.NotFailed"/> when the job is not given
    /// up (any more).
    /// </summary>
    public Task<AdminChange> SkipAsync(long jobId, CancellationToken ct = default) => ChangeGivenUpAsync(jobId,
        """
        UPDATE turn_final_jobs SET state = 'skipped', next_attempt_at = NULL, running_since = NULL, finished_at = $now
        WHERE id = $id AND state = 'failed'
        """, "skipped", requireHook: false, ct);

    /// <summary>
    /// Runs <paramref name="sql"/> (which changes the job only while it is given up) as a command of its adventure, after checking, if
    /// <paramref name="requireHook"/>, that the job's hook is registered; then wakes the dispatcher.
    /// </summary>
    private async Task<AdminChange> ChangeGivenUpAsync(long jobId, string sql, string what, bool requireHook, CancellationToken ct)
    {
        if (await AdventureOfAsync(jobId, ct) is not { } adventureId)
        {
            return AdminChange.NotFound;
        }
        var change = await queue.RunAsync(adventureId, async () =>
        {
            await using var connection = await db.OpenAsync(ct);
            await using (var find = connection.Command("SELECT hook, state FROM turn_final_jobs WHERE id = $id").With("$id", jobId))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct))
                {
                    // Gone meanwhile: its adventure was deleted, or a rebuild replaced it.
                    return AdminChange.NotFound;
                }
                if (reader.GetString(1) != "failed")
                {
                    return AdminChange.NotFailed;
                }
                if (requireHook && !hooks.ByName.ContainsKey(reader.GetString(0)))
                {
                    return AdminChange.HookNotRegistered;
                }
            }
            await using var update = connection.Command(sql).With("$id", jobId).With("$now", AdventureStore.Timestamp(clock.GetUtcNow()));
            return await update.ExecuteNonQueryAsync(ct) > 0 ? AdminChange.Done : AdminChange.NotFailed;
        }, ct);
        if (change != AdminChange.Done)
        {
            return change;
        }
        logger.LogInformation("An admin {What} turn final job {Job} of adventure {Adventure}.", what, jobId, adventureId);
        // The job, or the later rounds it held back, may run now: in a pass of its own, so the admin's request never waits for a hook.
        Schedule(adventureId, clock.GetUtcNow());
        return AdminChange.Done;
    }

    /// <summary>Every job that was given up, server-wide, by adventure, hook and round, for admins (#30).</summary>
    public async Task<List<GivenUpJob>> GivenUpAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT j.id, j.adventure_id, a.title, j.round, j.hook, j.last_error, j.attempts, COALESCE(j.finished_at, j.created_at)
            FROM turn_final_jobs j JOIN adventures a ON a.id = j.adventure_id
            WHERE j.state = 'failed'
            ORDER BY j.adventure_id, j.hook, j.round
            """);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var jobs = new List<GivenUpJob>();
        while (await reader.ReadAsync(ct))
        {
            var hook = reader.GetString(4);
            jobs.Add(new GivenUpJob(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt32(3), hook,
                reader.GetNullableString(5), reader.GetInt32(6), AdventureStore.ParseTime(reader.GetString(7)), hooks.ByName.ContainsKey(hook)));
        }
        return jobs;
    }

    /// <summary>
    /// At startup, before requests are served: jobs whose background work died with the last process run again, jobs of hooks no
    /// longer registered are logged (they wait), and every adventure with open jobs gets a dispatcher pass in the background. Runs no
    /// hook itself, so no hook can stop the server from starting. Returns how many adventures have open jobs.
    /// </summary>
    public async Task<int> ResumeAsync(CancellationToken ct = default)
    {
        var adventures = new List<long>();
        var waiting = new List<(string Hook, long Jobs)>();
        await using (var connection = await db.OpenAsync(ct))
        {
            await using (var reset = connection.Command("UPDATE turn_final_jobs SET state = 'pending', running_since = NULL WHERE state = 'running'"))
            {
                await reset.ExecuteNonQueryAsync(ct);
            }
            await using (var find = connection.Command("SELECT DISTINCT adventure_id FROM turn_final_jobs WHERE state = 'pending' ORDER BY adventure_id"))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    adventures.Add(reader.GetInt64(0));
                }
            }
            await using (var find = connection.Command("SELECT hook, COUNT(*) FROM turn_final_jobs WHERE state = 'pending' GROUP BY hook ORDER BY hook"))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    waiting.Add((reader.GetString(0), reader.GetInt64(1)));
                }
            }
        }
        foreach (var (hook, jobs) in waiting.Where(w => !hooks.ByName.ContainsKey(w.Hook)))
        {
            logger.LogWarning("{Jobs} turn final job(s) of hook {Hook} wait: no hook of that name is registered.", jobs, hook);
        }
        foreach (var adventureId in adventures)
        {
            Schedule(adventureId, clock.GetUtcNow());
        }
        return adventures.Count;
    }

    /// <summary>
    /// Makes sure a dispatcher pass for the adventure runs as a new command at <paramref name="at"/> (at least a moment from now). There
    /// is at most one scheduled pass per adventure: an earlier one makes a later request unnecessary, a later one is called off for an
    /// earlier request. Cancelled when the server stops.
    /// </summary>
    private void Schedule(long adventureId, DateTimeOffset at)
    {
        var now = clock.GetUtcNow();
        if (at < now + MinimumWait)
        {
            at = now + MinimumWait;
        }
        CancellationTokenSource cancel;
        CancellationTokenSource? replaced = null;
        lock (_lock)
        {
            if (_scheduled.TryGetValue(adventureId, out var scheduled))
            {
                if (scheduled.At <= at)
                {
                    return;
                }
                replaced = scheduled.Cancel;
            }
            cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
            _scheduled[adventureId] = (at, cancel);
        }
        // Outside the lock: cancelling runs the replaced pass's continuation, which takes the lock too. It no longer owns the entry.
        try
        {
            replaced?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The replaced pass has just ended.
        }
        var pass = queue.StartBackground(async () =>
        {
            using (cancel)
            {
                await Task.Delay(at - now, clock, cancel.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                lock (_lock)
                {
                    if (_scheduled.TryGetValue(adventureId, out var current) && current.Cancel == cancel)
                    {
                        _scheduled.Remove(adventureId);
                    }
                }
                if (!cancel.IsCancellationRequested)
                {
                    var stopping = lifetime.ApplicationStopping;
                    await queue.RunAsync(adventureId, () => RunDueAsync(adventureId, stopping), stopping);
                }
            }
        });
        _ = pass.ContinueWith(t => logger.LogError("A turn final pass for adventure {Adventure} failed: {Error}", adventureId,
                t.Exception?.InnerException?.GetType().Name),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>A job ready to run, or waiting for its time: its next run, and when that is due (null: now).</summary>
    private sealed record Candidate(TurnFinalRun Run, long AdventureId, long RoundId, string Hook, DateTimeOffset? DueAt);

    /// <summary>
    /// The adventure's pending jobs that may run once due: of a registered hook, with every earlier round of the same hook done or skipped by
    /// an admin (round order per hook), and, for a hook that runs after another (<see cref="ITurnFinalHook.After"/>), with that hook's jobs up to
    /// the same round done or skipped; in round order. Jobs of hooks no longer registered, jobs held back, and jobs that wait for a provider
    /// (<see cref="WaitsForProvider"/>) are not candidates.
    /// </summary>
    private async Task<List<Candidate>> CandidatesAsync(long adventureId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        // Each hook's oldest round still open (neither done nor skipped), for the hooks that run after another.
        var oldestOpen = new Dictionary<string, int>(StringComparer.Ordinal);
        await using (var open = connection.Command(
            "SELECT hook, MIN(round) FROM turn_final_jobs WHERE adventure_id = $id AND state NOT IN ('done', 'skipped') GROUP BY hook")
            .With("$id", adventureId))
        await using (var rows = await open.ExecuteReaderAsync(ct))
        {
            while (await rows.ReadAsync(ct))
            {
                oldestOpen[rows.GetString(0)] = rows.GetInt32(1);
            }
        }
        await using var find = connection.Command(
            $"""
            SELECT j.id, j.attempts, j.round_id, j.hook, j.next_attempt_at, j.round FROM turn_final_jobs j JOIN adventures a ON a.id = j.adventure_id
            WHERE j.adventure_id = $id AND j.state = 'pending' AND NOT {WaitsForProvider}
              AND NOT EXISTS (SELECT 1 FROM turn_final_jobs e
                              WHERE e.adventure_id = j.adventure_id AND e.hook = j.hook AND e.round < j.round
                                AND e.state NOT IN ('done', 'skipped'))
            ORDER BY j.round, j.id
            """).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var candidates = new List<Candidate>();
        while (await reader.ReadAsync(ct))
        {
            var hook = reader.GetString(3);
            if (hooks.ByName.TryGetValue(hook, out var registered)
                && (registered.After is not { } after || !oldestOpen.TryGetValue(after, out var waiting) || waiting > reader.GetInt32(5)))
            {
                candidates.Add(new Candidate(new TurnFinalRun(reader.GetInt64(0), reader.GetInt32(1) + 1), adventureId, reader.GetInt64(2), hook,
                    reader.IsDBNull(4) ? null : AdventureStore.ParseTime(reader.GetString(4))));
            }
        }
        return candidates;
    }

    /// <summary>The adventure's next candidate that is due now and not among <paramref name="tried"/> (this pass ran it already), if any.</summary>
    private async Task<Candidate?> NextAsync(long adventureId, HashSet<long> tried, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return (await CandidatesAsync(adventureId, ct)).Find(c => (c.DueAt is null || c.DueAt <= now) && !tried.Contains(c.Run.JobId));
    }

    /// <summary>
    /// When the adventure next needs a pass: the earliest retry of a candidate (by the same rule as <see cref="NextAsync"/>, so a pass
    /// is never scheduled for a job it would not run) or the earliest end of a running job's lease of a registered hook.
    /// </summary>
    private async Task<DateTimeOffset?> NextWakeAsync(long adventureId, CancellationToken ct)
    {
        var retries = (await CandidatesAsync(adventureId, ct)).Where(c => c.DueAt is not null).Select(c => c.DueAt!.Value);
        var leases = new List<DateTimeOffset>();
        await using (var connection = await db.OpenAsync(ct))
        await using (var find = connection.Command("SELECT hook, running_since FROM turn_final_jobs WHERE adventure_id = $id AND state = 'running'")
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                if (hooks.ByName.ContainsKey(reader.GetString(0)) && !reader.IsDBNull(1))
                {
                    leases.Add(AdventureStore.ParseTime(reader.GetString(1)) + options.Value.TurnFinalLeaseTimeout);
                }
            }
        }
        var all = retries.Concat(leases).ToList();
        return all.Count == 0 ? null : all.Min();
    }

    /// <summary>The adventure's running jobs whose lease has run out: their background work never reported.</summary>
    private async Task<List<TurnFinalRun>> ExpiredLeasesAsync(long adventureId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            "SELECT id, attempts FROM turn_final_jobs WHERE adventure_id = $id AND state = 'running' AND running_since <= $before")
            .With("$id", adventureId).With("$before", AdventureStore.Timestamp(clock.GetUtcNow() - options.Value.TurnFinalLeaseTimeout));
        await using var reader = await find.ExecuteReaderAsync(ct);
        var expired = new List<TurnFinalRun>();
        while (await reader.ReadAsync(ct))
        {
            expired.Add(new TurnFinalRun(reader.GetInt64(0), reader.GetInt32(1)));
        }
        return expired;
    }

    /// <summary>
    /// Runs one job: the hook's work and the job's mark in one transaction. A failure, returned or thrown, rolls that transaction back and
    /// is recorded with backoff; the exception's type is logged, never its message, which may quote player or provider text. False when
    /// the job could not be marked (its run no longer held it): then the job, and the hook's database work with it, are as they were, and
    /// the job is still due.
    /// </summary>
    private async Task<bool> RunAsync(Candidate due, List<(Candidate Job, Func<Task> Work)> afterPass, CancellationToken ct)
    {
        string error;
        await using (var connection = await db.OpenAsync(ct))
        await using (var transaction = connection.BeginTransaction(deferred: false))
        {
            if (await FinalOfAsync(connection, transaction, due, ct) is not { } final)
            {
                return true;
            }
            var job = new TurnFinalJob(due.Run, connection, transaction);
            var run = InvokeAsync(hooks.ByName[due.Hook], final, job, ct);
            // Waits for the run without throwing its failure: it is recorded below.
            await Task.WhenAny(run);
            if (run.IsCompletedSuccessfully && run.Result.Outcome is TurnFinalOutcome.Done or TurnFinalOutcome.Started)
            {
                var marked = await StartRunAsync(connection, transaction, due.Run, run.Result.Outcome == TurnFinalOutcome.Done ? "done" : "running", ct);
                if (!marked)
                {
                    // The run no longer holds the job: its work is rolled back with it, so it never happens without the mark.
                    return false;
                }
                await transaction.CommitAsync(ct);
                foreach (var appended in job.Published)
                {
                    hub.Publish(due.AdventureId, appended);
                }
                afterPass.AddRange(job.AfterCommitWork.Select(work => (due, work)));
                return true;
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
        return await RecordFailureAsync(due.Run, "pending", error, ct);
    }

    /// <summary>Runs the committed jobs' after-commit work (<see cref="TurnFinalJob.AfterCommit"/>); a failure is logged with its type only.</summary>
    private async Task AfterCommitAsync(List<(Candidate Job, Func<Task> Work)> afterPass)
    {
        foreach (var (due, work) in afterPass)
        {
            try
            {
                await work();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("The after-commit work of turn final hook {Hook} for adventure {Adventure} threw {Exception}.", due.Hook, due.AdventureId,
                    ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// A pending job whose run could not be marked gets its next try at the retry delay from now (logged), so it is never due again at once
    /// nor scheduled into the past.
    /// </summary>
    private async Task DeferAsync(Candidate due, CancellationToken ct)
    {
        logger.LogWarning("Turn final job {Job} of adventure {Adventure} could not be marked after its run; it is tried again later.", due.Run.JobId,
            due.AdventureId);
        await using var connection = await db.OpenAsync(ct);
        await using var update = connection.Command("UPDATE turn_final_jobs SET next_attempt_at = $next WHERE id = $id AND state = 'pending'")
            .With("$id", due.Run.JobId).With("$next", AdventureStore.Timestamp(clock.GetUtcNow() + options.Value.TurnFinalRetryDelay));
        await update.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The hook's run as a task, so a hook that throws before it returns one fails like one whose task fails.</summary>
    private static async Task<TurnFinalResult> InvokeAsync(ITurnFinalHook hook, TurnFinal final, TurnFinalJob job, CancellationToken ct) =>
        await hook.RunAsync(final, job, ct);

    /// <summary>The final turn a job belongs to, read in its transaction; null if the job is no longer there.</summary>
    private static async Task<TurnFinal?> FinalOfAsync(SqliteConnection connection, SqliteTransaction transaction, Candidate due, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT r.number, d.id, d.attempt, d.kind, d.text, r.final_at
            FROM turn_final_jobs j JOIN rounds r ON r.id = j.round_id JOIN dm_turns d ON d.id = r.final_dm_turn_id
            WHERE j.id = $job
            """, transaction).With("$job", due.Run.JobId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new TurnFinal(due.AdventureId, due.RoundId, reader.GetInt32(0), reader.GetInt64(1), reader.GetInt32(2), reader.GetString(3),
                reader.GetString(4), AdventureStore.ParseTime(reader.GetString(5)))
            : null;
    }

    /// <summary>
    /// Counts the run's try and marks the pending job <paramref name="state"/> (done, or running with a lease from now); false if the run no
    /// longer held the job.
    /// </summary>
    private async Task<bool> StartRunAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinalRun run, string state, CancellationToken ct)
    {
        var now = AdventureStore.Timestamp(clock.GetUtcNow());
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = $state, attempts = $attempt, last_error = NULL, next_attempt_at = NULL,
                running_since = CASE WHEN $state = 'running' THEN $now END, finished_at = CASE WHEN $state = 'done' THEN $now END
            WHERE id = $id AND state = 'pending' AND attempts = $attempt - 1
            """, transaction).With("$id", run.JobId).With("$attempt", run.Attempt).With("$state", state).With("$now", now);
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Marks a running job done, if <paramref name="run"/> still holds it; false otherwise.</summary>
    private async Task<bool> FinishRunAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinalRun run, CancellationToken ct)
    {
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = 'done', running_since = NULL, finished_at = $now
            WHERE id = $id AND state = 'running' AND attempts = $attempt
            """, transaction).With("$id", run.JobId).With("$attempt", run.Attempt).With("$now", AdventureStore.Timestamp(clock.GetUtcNow()));
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>
    /// Records a failed run of a job in state <paramref name="from"/> (pending: the run did not start; running: its background work
    /// failed or its lease ran out), only if that run still holds the job: retried after the backoff (doubling with each try), or failed
    /// for good after <c>GhostQuill:TurnFinalMaxAttempts</c> tries since the admin's latest retry (<c>retry_base</c>, 0 without one), which is
    /// logged as an error with the code. False if the run no longer held it.
    /// A run that found no provider in an adventure that is not finished did not fail (#90): its try does not count and it gets no backoff. The job waits
    /// for the host to choose one (<see cref="WaitsForProvider"/>), or runs again at once if they have meanwhile. Part of a command of the adventure, so
    /// it cannot finish in between.
    /// </summary>
    private async Task<bool> RecordFailureAsync(TurnFinalRun run, string from, string error, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(
            """
            SELECT j.hook, j.round, j.adventure_id, j.retry_base, a.state = 'finished' FROM turn_final_jobs j JOIN adventures a ON a.id = j.adventure_id
            WHERE j.id = $id AND j.state = $from AND j.attempts = $held
            """)
            .With("$id", run.JobId).With("$from", from).With("$held", from == "pending" ? run.Attempt - 1 : run.Attempt);
        string hook;
        int round;
        long adventureId;
        int retryBase;
        bool finished;
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return false;
            }
            hook = reader.GetString(0);
            round = reader.GetInt32(1);
            adventureId = reader.GetInt64(2);
            retryBase = reader.GetInt32(3);
            finished = reader.GetBoolean(4);
        }
        if (error == TurnErrors.NoProvider && !finished)
        {
            if (!await SetAsideAsync(connection, run, from, error, ct))
            {
                return false;
            }
            logger.LogInformation("Turn final hook {Hook} has no provider for round {Round} of adventure {Adventure}: it waits until the host chooses one.",
                hook, round, adventureId);
            return true;
        }
        var now = clock.GetUtcNow();
        var attempts = run.Attempt;
        // Tries since the admin's latest retry: a retried job gets the whole budget and backoff again.
        var tries = attempts - retryBase;
        var givenUp = tries >= Math.Max(1, options.Value.TurnFinalMaxAttempts);
        var delay = options.Value.TurnFinalRetryDelay * Math.Pow(2, Math.Clamp(tries - 1, 0, 16));
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = $state, attempts = $attempts, last_error = $error, next_attempt_at = $next, running_since = NULL,
                finished_at = CASE WHEN $state = 'failed' THEN $now END
            WHERE id = $id AND state = $from AND attempts = $held
            """)
            .With("$id", run.JobId).With("$from", from).With("$held", from == "pending" ? attempts - 1 : attempts)
            .With("$state", givenUp ? "failed" : "pending").With("$attempts", attempts).With("$error", error)
            .With("$next", givenUp ? null : AdventureStore.Timestamp(now + delay)).With("$now", AdventureStore.Timestamp(now));
        if (await update.ExecuteNonQueryAsync(ct) == 0)
        {
            return false;
        }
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
        return true;
    }

    /// <summary>
    /// Puts a job in state <paramref name="from"/> back to pending as it was before <paramref name="run"/>, its try not counted and without backoff,
    /// <paramref name="reason"/> kept as its last error; false if the run no longer held it.
    /// </summary>
    private static async Task<bool> SetAsideAsync(SqliteConnection connection, TurnFinalRun run, string from, string reason, CancellationToken ct)
    {
        await using var update = connection.Command(
            """
            UPDATE turn_final_jobs SET state = 'pending', attempts = $attempt - 1, last_error = $reason, next_attempt_at = NULL, running_since = NULL
            WHERE id = $id AND state = $from AND attempts = $held
            """)
            .With("$id", run.JobId).With("$from", from).With("$attempt", run.Attempt).With("$held", from == "pending" ? run.Attempt - 1 : run.Attempt)
            .With("$reason", reason);
        return await update.ExecuteNonQueryAsync(ct) > 0;
    }

    private async Task<long?> AdventureOfAsync(long jobId, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT adventure_id FROM turn_final_jobs WHERE id = $id").With("$id", jobId);
        return await find.ExecuteScalarAsync(ct) as long?;
    }
}
