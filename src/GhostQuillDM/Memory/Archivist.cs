using System.Security.Cryptography;
using GhostQuillDM.Adventures;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Memory;

/// <summary>
/// The work of one memory pass (<see cref="Archivist.StartPass"/>): it calls <c>giveWay</c> before its first LLM call, and returns the database
/// work that records its result (run in the transaction that marks its job done) or the error code it failed with. A provider's failure may be
/// thrown (<see cref="LlmException"/>): it is reported by its code.
/// </summary>
internal delegate Task<(Func<SqliteConnection, SqliteTransaction, Task>? Record, string? Error)> MemoryPass(Func<CancellationToken, Task> giveWay,
    CancellationToken cancel);

/// <summary>
/// The "archivist" turn-final hook (#17, spec §6, ADR-0002, ADR-0003, ADR-0017, ADR-0021): when a round's DM turn becomes final, its job starts
/// one Archivist pass in the background (a slow-work hook) and the job stays running until the pass records its result:
/// <list type="bullet">
/// <item>The pass reads the round from the event log (<see cref="MemoryStore.ReadInputAsync"/>: every action in full, never condensed),
/// asks the provider's utility model for an <see cref="ArchivistReply"/> with a JSON chat (<see cref="LlmGateway.ChatJsonAsync"/>, a background
/// LLM job in the adventure language, purpose <c>archivist</c>), and validates it (<see cref="ArchivistRules"/>).</item>
/// <item>A result with anything valid is stored by <see cref="TurnFinality.CompleteAsync"/>, in the transaction that marks the job done, so it is
/// stored once; dropped operations are logged by code. A result with nothing valid, or a failed call, ends in
/// <see cref="TurnFinality.FailAsync"/>: the outbox retries it with backoff, in round order, and resumes it after a restart.</item>
/// <item>Play never waits for it. A pass never queues its LLM call while a DM turn of its adventure is being written that is not waiting for it
/// (<see cref="TurnWritten"/>): it goes ahead once the turn is stored. A pass whose call was already queued or running when such a turn started is
/// stopped by the turn (<see cref="StopCalling"/>) and set aside without counting as a try (<see cref="TurnFinality.ReleaseAsync"/>), so the
/// turn's call never waits behind it in the adventure's LLM lane; it runs again after the turn.
/// Once the DM prompt reads memory (#19, <c>GhostQuill:DmTurnReadsMemory</c>), a DM turn starting while a pass still runs waits for it instead, at
/// most <c>GhostQuill:ArchivistWaitTimeout</c> (<see cref="WaitAsync"/>); then the pass is stopped and set aside the same way.</item>
/// <item>A rebuild (<see cref="RebuildAsync"/>) drops what the Archivist derived from a round on and queues those rounds again.</item>
/// </list>
/// </summary>
public sealed class Archivist(
    MemoryStore store,
    ProviderStore providers,
    LlmGateway llm,
    LlmJobQueue jobs,
    AdventureCommandQueue queue,
    IServiceProvider services,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<Archivist> logger) : ITurnFinalHook
{
    public const string HookName = "archivist";

    /// <summary>The Archivist's own pass, as the log names it (a chapter close is another pass, <see cref="ChapterHook"/>).</summary>
    private const string ArchivistPass = "Archivist";

    private readonly Lock _lock = new();

    /// <summary>The passes under way, by job; a pass removes itself when it has reported.</summary>
    private readonly Dictionary<long, Running> _running = [];

    /// <summary>
    /// The DM turns of each adventure whose work is under way (<see cref="TurnWritten"/>) and how many of them wait for the Archivist
    /// (<see cref="WaitAsync"/>); <see cref="TurnState.Changed"/> completes whenever either changes. One small entry per adventure, kept.
    /// </summary>
    private readonly Dictionary<long, TurnState> _turns = [];

    private sealed class TurnState
    {
        public int Writing { get; set; }

        public int Waiting { get; set; }

        public TaskCompletionSource Changed { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>How often a pass that gives way to a DM turn looks at the database again, besides being told when a turn changes.</summary>
    private static readonly TimeSpan YieldPoll = TimeSpan.FromSeconds(1);

    /// <summary>A pass under way: its adventure and round, its cancellation, why it was cancelled, and a task that completes once it has reported.</summary>
    private sealed class Running(long adventureId, int round, bool chapter, CancellationToken stopping)
    {
        public long AdventureId { get; } = adventureId;

        public int Round { get; } = round;

        /// <summary>A chapter close (#21), not the Archivist's own pass.</summary>
        public bool Chapter { get; } = chapter;

        public CancellationTokenSource Cancel { get; } = CancellationTokenSource.CreateLinkedTokenSource(stopping);

        /// <summary>A DM turn stopped it: its job is set aside (<see cref="MemoryErrors.ArchivistPreempted"/>), not failed.</summary>
        public bool Preempted { get; set; }

        /// <summary>It is past giving way: its LLM call is queued or running (set under the lock).</summary>
        public bool Calling { get; set; }

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public string Name => HookName;

    /// <summary>Resolved lazily: the dispatcher depends on the hooks, this hook among them.</summary>
    private TurnFinality Finality => services.GetRequiredService<TurnFinality>();

    /// <summary>Starts the pass in the background and leaves the job running until it reports (ADR-0017's slow work).</summary>
    public Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct) => StartPass(turn, job, ArchivistPass, ProduceAsync(turn));

    /// <summary>
    /// Starts a memory pass for <paramref name="job"/> in the background and returns <see cref="TurnFinalResult.Started"/>: the Archivist's own, or
    /// a chapter close (#21, <see cref="ChapterHook"/>). Every pass is handled alike: it gives way to DM turns before its first LLM call
    /// (<paramref name="produce"/> calls the given function for that), a DM turn reading memory waits for it (<see cref="WaitAsync"/>), one that
    /// does not stops it once it calls (<see cref="StopCalling"/>), a stopped pass is set aside rather than failed, a rebuild stops passes of the
    /// rounds it drops, and whatever happens the pass reports to the outbox: the database work it produced, with the job's done mark, or its
    /// error. <paramref name="pass"/> names it in the log.
    /// </summary>
    internal Task<TurnFinalResult> StartPass(TurnFinal turn, TurnFinalJob job, string pass, MemoryPass produce)
    {
        var running = new Running(turn.AdventureId, turn.Round, pass != ArchivistPass, lifetime.ApplicationStopping);
        Running? previous;
        lock (_lock)
        {
            _running.TryGetValue(job.Run.JobId, out previous);
            _running[job.Run.JobId] = running;
        }
        // A pass of an earlier run of this job (its lease ran out) can no longer record anything: stop it, so it gives up its place in the lane.
        if (previous is not null)
        {
            Stop(previous);
        }
        var run = job.Run;
        Observe(turn.AdventureId, queue.StartBackground(() => PassAsync(turn, run, running, pass, produce)));
        return Task.FromResult(TurnFinalResult.Started);
    }

    /// <summary>
    /// A DM turn's work for the adventure is under way, until the returned handle is disposed (<see cref="TurnRunner"/>): Archivist passes give way
    /// to it before they queue their LLM call, unless it waits for them (<see cref="WaitAsync"/>).
    /// </summary>
    public IDisposable TurnWritten(long adventureId)
    {
        Change(adventureId, writing: 1, waiting: 0);
        return new TurnHandle(this, adventureId);
    }

    private sealed class TurnHandle(Archivist archivist, long adventureId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                archivist.Change(adventureId, writing: -1, waiting: 0);
            }
        }
    }

    /// <summary>Counts a DM turn in or out (writing, waiting) and tells every pass that gives way to the adventure's turns.</summary>
    private void Change(long adventureId, int writing, int waiting)
    {
        TaskCompletionSource changed;
        lock (_lock)
        {
            var state = TurnsOf(adventureId);
            state.Writing += writing;
            state.Waiting += waiting;
            changed = state.Changed;
            state.Changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    /// <summary>The adventure's turn state, made when first needed; call it under the lock.</summary>
    private TurnState TurnsOf(long adventureId)
    {
        if (!_turns.TryGetValue(adventureId, out var state))
        {
            _turns[adventureId] = state = new TurnState();
        }
        return state;
    }

    /// <summary>
    /// Before a pass queues its LLM call: while a DM turn of the adventure is being written (its work under way, or an attempt pending in the
    /// database, which also covers the moment between the command that started it and its work) and no turn waits for the Archivist, waits until
    /// that changes, so the turn's call is never queued behind the pass in the adventure's lane. Then marks the pass as calling, under the lock and
    /// only if no turn has been counted meanwhile: a turn counted before that makes it give way, one counted after it stops it
    /// (<see cref="StopCalling"/>).
    /// </summary>
    private async Task GiveWayAsync(Running running, CancellationToken cancel)
    {
        var adventureId = running.AdventureId;
        while (true)
        {
            Task changed;
            bool writing;
            bool waited;
            lock (_lock)
            {
                var state = TurnsOf(adventureId);
                changed = state.Changed.Task;
                writing = state.Writing > 0;
                waited = state.Waiting > 0;
            }
            if (waited || (!writing && !await store.DmTurnBeingWrittenAsync(adventureId,
                clock.GetUtcNow() - options.Value.LlmCallTimeout - options.Value.CondenseWaitTimeout, cancel)))
            {
                lock (_lock)
                {
                    var state = TurnsOf(adventureId);
                    if (state.Waiting > 0 || state.Writing == 0)
                    {
                        running.Calling = true;
                        return;
                    }
                }
                continue;
            }
            await Task.WhenAny(changed, Task.Delay(YieldPoll, clock, cancel));
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// A DM turn starts while the DM prompt does not read memory (<c>GhostQuill:DmTurnReadsMemory</c> off, #19): it does not wait for the Archivist,
    /// so a pass of the adventure whose LLM call is already queued or running would hold the turn's call behind it in the adventure's lane. Such a
    /// pass is stopped and set aside (<see cref="MemoryErrors.ArchivistPreempted"/>, not counted as a try); it runs again, giving way, after the
    /// turn. Call it after <see cref="TurnWritten"/>, so a pass not yet calling gives way instead.
    /// </summary>
    public void StopCalling(long adventureId)
    {
        List<Running> calling;
        lock (_lock)
        {
            calling = [.. _running.Values.Where(r => r.AdventureId == adventureId && r.Calling && !r.Preempted)];
            foreach (var running in calling)
            {
                running.Preempted = true;
            }
        }
        foreach (var running in calling)
        {
            logger.LogInformation("A DM turn of adventure {Adventure} stopped the Archivist of round {Round}, whose call would have held it up.", adventureId,
                running.Round);
            Stop(running);
        }
    }

    /// <summary>
    /// Part of a DM turn's work, before its prompt is built, once the prompt reads memory (ADR-0003; <c>GhostQuill:DmTurnReadsMemory</c>, #19):
    /// if a memory pass of the adventure is still under way, waits for it, and for the passes it leads to (a chapter close the Archivist's pass made
    /// due, #21), at most <c>GhostQuill:ArchivistWaitTimeout</c> in all, lifting their LLM jobs ahead of other background work meanwhile (an
    /// interactive no-op job of the adventure on <paramref name="providerId"/>, spec §7); a pass that was giving way to this turn goes ahead. A pass
    /// still under way then is stopped, so the turn's own call is not queued behind it; its job is set aside
    /// (<see cref="MemoryErrors.ArchivistPreempted"/>, not counted as a try) and runs again after the turn. Returns at once if none runs.
    /// </summary>
    public async Task WaitAsync(long adventureId, long providerId, CancellationToken cancel)
    {
        var running = RunningOf(adventureId);
        if (running.Length == 0)
        {
            return;
        }
        Change(adventureId, writing: 0, waiting: 1);
        try
        {
            var until = clock.GetUtcNow() + options.Value.ArchivistWaitTimeout;
            // A pass that ends may have made another due (the Archivist's pass, a chapter close): it is waited for too, within the same bound.
            while (running.Length > 0 && await WaitForAsync(adventureId, providerId, running, until - clock.GetUtcNow(), cancel))
            {
                running = RunningOf(adventureId);
            }
        }
        finally
        {
            Change(adventureId, writing: 0, waiting: -1);
        }
        foreach (var late in running.Where(r => !r.Ended.Task.IsCompleted))
        {
            logger.LogInformation("A DM turn of adventure {Adventure} stopped the Archivist of round {Round} after waiting for it.", adventureId, late.Round);
            late.Preempted = true;
            Stop(late);
        }
    }

    /// <summary>The adventure's passes under way.</summary>
    private Running[] RunningOf(long adventureId)
    {
        lock (_lock)
        {
            return [.. _running.Values.Where(r => r.AdventureId == adventureId)];
        }
    }

    /// <summary>
    /// Waits until the passes have reported or <paramref name="timeout"/> has passed, with the barrier job that lifts them in the lane; true when they
    /// all reported.
    /// </summary>
    private async Task<bool> WaitForAsync(long adventureId, long providerId, Running[] running, TimeSpan timeout, CancellationToken cancel)
    {
        var ended = Task.WhenAll(running.Select(r => r.Ended.Task));
        if (timeout <= TimeSpan.Zero)
        {
            return ended.IsCompleted;
        }
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            var barrier = jobs.RunAsync(new LlmJob(providerId, LlmJobPriority.Interactive, adventureId), _ => Task.FromResult(true), wait.Token);
            try
            {
                await Task.WhenAny(ended, Task.Delay(timeout, clock, wait.Token));
                cancel.ThrowIfCancellationRequested();
            }
            finally
            {
                await wait.CancelAsync();
                try
                {
                    await barrier;
                }
                catch (Exception ex) when (ex is OperationCanceledException or LlmException { Code: LlmErrors.NoProvider })
                {
                    // It was still queued, or its provider was deleted (which ends the jobs it was to lift too).
                }
            }
        }
        return ended.IsCompleted;
    }

    /// <summary>
    /// An admin's rebuild (ADR-0021), as a command of the adventure: drops what the Archivist derived from round <paramref name="fromRound"/> on (or
    /// from an earlier round whose job was given up: the later rounds would wait for it for ever), queues every final round from there for it
    /// again, stops passes of those rounds still under way (they can no longer record anything), and starts the outbox. Where it started and how
    /// many rounds it queued, or null when the adventure does not exist.
    /// </summary>
    public Task<MemoryRebuildResponse?> RebuildAsync(long adventureId, int fromRound, CancellationToken ct = default) =>
        queue.RunAsync(adventureId, async () =>
        {
            if (await store.RebuildAsync(adventureId, fromRound, HookName, clock.GetUtcNow(), ct) is not { } rebuilt)
            {
                return null;
            }
            List<Running> dropped;
            lock (_lock)
            {
                // The Archivist's passes from the round the rebuild starts at, and the chapter closes from the chapter containing it.
                dropped = [.. _running.Values.Where(r => r.AdventureId == adventureId && r.Round >= (r.Chapter ? rebuilt.ChaptersFrom : rebuilt.FromRound))];
            }
            foreach (var running in dropped)
            {
                Stop(running);
            }
            logger.LogInformation("The memory of adventure {Adventure} is rebuilt from round {Round}: {Count} round(s) queued.", adventureId, rebuilt.FromRound,
                rebuilt.Rounds);
            // The rebuild has committed: its jobs must start even if the admin's request is gone by now.
            await Finality.RunDueAsync(adventureId, CancellationToken.None);
            return rebuilt;
        }, ct);

    /// <summary>One pass; whatever happens it reports to the outbox (unless the server is stopping: then the next start runs the job again).</summary>
    private async Task PassAsync(TurnFinal turn, TurnFinalRun run, Running running, string pass, MemoryPass produce)
    {
        try
        {
            string? error;
            Func<SqliteConnection, SqliteTransaction, Task>? record = null;
            try
            {
                (record, error) = await produce(cancel => GiveWayAsync(running, cancel), running.Cancel.Token);
            }
            catch (OperationCanceledException) when (running.Cancel.IsCancellationRequested)
            {
                error = running.Preempted ? MemoryErrors.ArchivistPreempted : TurnErrors.Interrupted;
            }
            catch (LlmException ex)
            {
                // Only the code: the provider's message is remote text and stays out of the log.
                if (!LlmFailures.LoggedByGateway(ex))
                {
                    logger.LogWarning("The {Pass} of round {Round} of adventure {Adventure} failed: {Code}", pass, turn.Round, turn.AdventureId, ex.Code);
                }
                error = ex.Code;
            }
            catch (HttpRequestException)
            {
                // Always logged by the gateway (LlmFailures.LoggedByGateway).
                error = TurnErrors.ConnectionFailed;
            }
            catch (CryptographicException)
            {
                error = TurnErrors.ApiKeyUnreadable;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("The {Pass} of round {Round} of adventure {Adventure} threw {Exception}.", pass, turn.Round, turn.AdventureId, ex.GetType().Name);
                error = TurnErrors.ServerError;
            }
            if (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return;
            }
            if (running.Preempted && record is null)
            {
                // Stopped by a DM turn that waited for it: not a failure, and not a try (I-1 of #17's review).
                await Finality.ReleaseAsync(run, MemoryErrors.ArchivistPreempted);
                return;
            }
            await ReportAsync(turn, run, pass, record, error);
        }
        finally
        {
            End(run.JobId, running);
        }
    }

    /// <summary>Records the pass's result, or its failure; a failure to record the result is recorded as a failure, so the job is tried again.</summary>
    private async Task ReportAsync(TurnFinal turn, TurnFinalRun run, string pass, Func<SqliteConnection, SqliteTransaction, Task>? record, string? error)
    {
        try
        {
            if (record is not null)
            {
                await Finality.CompleteAsync(run, record);
                // The round's new memories get their vectors in the background, if the provider has an embeddings endpoint (#24).
                services.GetService<MemoryEmbedder>()?.Kick();
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Storing the {Pass}'s result for round {Round} of adventure {Adventure} threw {Exception}.", pass, turn.Round, turn.AdventureId,
                ex.GetType().Name);
            error = TurnErrors.ServerError;
        }
        await Finality.FailAsync(run, error ?? TurnErrors.ServerError);
    }

    /// <summary>The Archivist's pass over the final turn <paramref name="turn"/>: the database work that stores its validated result, or the error code it failed with.</summary>
    private MemoryPass ProduceAsync(TurnFinal turn) => async (giveWay, cancel) =>
    {
        if (await store.ReadInputAsync(turn, cancel) is not { } input)
        {
            return (null, ErrorCodes.NotFound);
        }
        if (input.Cards.Where(c => EntityCards.SharesPlayerName(c, input.Players)).Select(c => c.Id).ToList() is { Count: > 0 } shared)
        {
            // Ids only: names are story text. Such a card is no trigger for the player character's mentions.
            logger.LogInformation("card_name_player: the card(s) {Cards} of adventure {Adventure} share a name with a player character.",
                string.Join(", ", shared), turn.AdventureId);
        }
        if (input.ProviderId is not { } providerId || await providers.GetUtilityTargetAsync(providerId, cancel) is not { } target)
        {
            return (null, TurnErrors.NoProvider);
        }
        await giveWay(cancel);
        // The strict schema goes to the server (whose grammar enforces its bounds, if it takes them); the reply is checked against its shape only, so one
        // operation out of bounds is dropped by ArchivistRules instead of costing the whole reply.
        var reply = await llm.ChatJsonAsync(target, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Archivist, turn.AdventureId, turn.Round),
            input.Language, ArchivistPrompts.Messages(input), ArchivistSchema.Schema, MemoryJsonContext.Default.ArchivistReply,
            ArchivistPrompts.MaxTokens(input.ContextSize), options.Value.LlmCallTimeout, cancel, ArchivistSchema.Shape);
        // The model's own secrets leave its public text first (#68), so everything after this, also the check at the store, sees the guarded reply.
        var result = ArchivistRules.Validate(SecretGuard.Apply(reply.Value, input), input.OpenThreads, new CardContext(input.Cards, input.NameHolders, input.Round, input.Language,
            input.HostTerms));
        if (result.Dropped.Count > 0)
        {
            // Codes only: the operations are model text.
            logger.LogWarning("The Archivist's result for round {Round} of adventure {Adventure} had {Count} invalid operation(s): {Codes}", turn.Round,
                turn.AdventureId, result.Dropped.Count, string.Join(", ", result.Dropped));
        }
        if (result.IsEmpty)
        {
            return (null, MemoryErrors.ArchivistInvalid);
        }
        return ((connection, transaction) => MemoryStore.ApplyAsync(connection, transaction, turn, result, clock.GetUtcNow(), logger), null);
    };

    /// <summary>Cancels a pass, tolerating one that has just ended.</summary>
    private static void Stop(Running running)
    {
        try
        {
            running.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The pass ended between the lookup and now.
        }
    }

    /// <summary>The pass has reported: it forgets itself and tells whoever waits for it.</summary>
    private void End(long jobId, Running running)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(jobId, out var current) && current == running)
            {
                _running.Remove(jobId);
            }
            running.Cancel.Dispose();
        }
        running.Ended.TrySetResult();
    }

    /// <summary>Logs background work that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError("The Archivist of adventure {Adventure} failed unexpectedly: {Exception}", adventureId,
                t.Exception?.InnerException?.GetType().Name),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
