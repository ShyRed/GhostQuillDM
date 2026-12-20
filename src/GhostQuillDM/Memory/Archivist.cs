using System.Security.Cryptography;
using GhostQuillDM.Adventures;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Memory;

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
/// <item>Play never waits for it, except that a DM turn starting while a pass still runs waits for it, at most
/// <c>GhostQuill:ArchivistWaitTimeout</c> (<see cref="WaitAsync"/>); then the pass is stopped and tried again after the turn.</item>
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

    private readonly Lock _lock = new();

    /// <summary>The passes under way, by job; a pass removes itself when it has reported.</summary>
    private readonly Dictionary<long, Running> _running = [];

    /// <summary>A pass under way: its adventure and round, its cancellation, why it was cancelled, and a task that completes once it has reported.</summary>
    private sealed class Running(long adventureId, int round, CancellationToken stopping)
    {
        public long AdventureId { get; } = adventureId;

        public int Round { get; } = round;

        public CancellationTokenSource Cancel { get; } = CancellationTokenSource.CreateLinkedTokenSource(stopping);

        /// <summary>A DM turn stopped it after waiting: it fails as <see cref="MemoryErrors.ArchivistPreempted"/> and is tried again.</summary>
        public bool Preempted { get; set; }

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public string Name => HookName;

    /// <summary>Resolved lazily: the dispatcher depends on the hooks, this hook among them.</summary>
    private TurnFinality Finality => services.GetRequiredService<TurnFinality>();

    /// <summary>Starts the pass in the background and leaves the job running until it reports (ADR-0017's slow work).</summary>
    public Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct)
    {
        var running = new Running(turn.AdventureId, turn.Round, lifetime.ApplicationStopping);
        lock (_lock)
        {
            _running[job.Run.JobId] = running;
        }
        var run = job.Run;
        Observe(turn.AdventureId, queue.StartBackground(() => PassAsync(turn, run, running)));
        return Task.FromResult(TurnFinalResult.Started);
    }

    /// <summary>The passes of the adventure still under way (for tests).</summary>
    internal int RunningCount(long adventureId)
    {
        lock (_lock)
        {
            return _running.Values.Count(r => r.AdventureId == adventureId);
        }
    }

    /// <summary>
    /// Part of a DM turn's work, before its prompt is built (ADR-0003): if an Archivist pass of the adventure is still under way, waits for it,
    /// at most <c>GhostQuill:ArchivistWaitTimeout</c>, lifting its LLM job ahead of other background work meanwhile (an interactive no-op job of
    /// the adventure on <paramref name="providerId"/>, spec §7). A pass still under way then is stopped, so the turn's own call is not queued behind
    /// it; its job fails as <see cref="MemoryErrors.ArchivistPreempted"/> and the outbox tries it again after the turn. Returns at once if none runs.
    /// </summary>
    public async Task WaitAsync(long adventureId, long providerId, CancellationToken cancel)
    {
        Running[] running;
        lock (_lock)
        {
            running = [.. _running.Values.Where(r => r.AdventureId == adventureId)];
        }
        if (running.Length == 0)
        {
            return;
        }
        using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            var barrier = jobs.RunAsync(new LlmJob(providerId, LlmJobPriority.Interactive, adventureId), _ => Task.FromResult(true), wait.Token);
            try
            {
                await Task.WhenAny(Task.WhenAll(running.Select(r => r.Ended.Task)), Task.Delay(options.Value.ArchivistWaitTimeout, clock, wait.Token));
                cancel.ThrowIfCancellationRequested();
            }
            finally
            {
                await wait.CancelAsync();
                try
                {
                    await barrier;
                }
                catch (OperationCanceledException)
                {
                    // It was still queued.
                }
            }
        }
        foreach (var late in running.Where(r => !r.Ended.Task.IsCompleted))
        {
            logger.LogInformation("A DM turn of adventure {Adventure} stopped the Archivist of round {Round} after waiting for it.", adventureId, late.Round);
            late.Preempted = true;
            Stop(late);
        }
    }

    /// <summary>
    /// An admin's rebuild (ADR-0021), as a command of the adventure: drops what the Archivist derived from round <paramref name="fromRound"/> on,
    /// queues every final round from there for it again, stops passes of those rounds still under way (they can no longer record anything), and
    /// starts the outbox. The number of rounds queued, or null when the adventure does not exist.
    /// </summary>
    public Task<int?> RebuildAsync(long adventureId, int fromRound, CancellationToken ct = default) =>
        queue.RunAsync(adventureId, async () =>
        {
            if (await store.RebuildAsync(adventureId, fromRound, HookName, clock.GetUtcNow(), ct) is not { } queued)
            {
                return (int?)null;
            }
            List<Running> dropped;
            lock (_lock)
            {
                dropped = [.. _running.Values.Where(r => r.AdventureId == adventureId && r.Round >= fromRound)];
            }
            foreach (var running in dropped)
            {
                Stop(running);
            }
            logger.LogInformation("The memory of adventure {Adventure} is rebuilt from round {Round}: {Count} round(s) queued.", adventureId, fromRound, queued);
            await Finality.RunDueAsync(adventureId, ct);
            return queued;
        }, ct);

    /// <summary>One pass; whatever happens it reports to the outbox (unless the server is stopping: then the next start runs the job again).</summary>
    private async Task PassAsync(TurnFinal turn, TurnFinalRun run, Running running)
    {
        try
        {
            string? error;
            ArchivistResult? result = null;
            try
            {
                (result, error) = await ProduceAsync(turn, running.Cancel.Token);
            }
            catch (OperationCanceledException) when (running.Cancel.IsCancellationRequested)
            {
                error = running.Preempted ? MemoryErrors.ArchivistPreempted : TurnErrors.Interrupted;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("The Archivist of round {Round} of adventure {Adventure} threw {Exception}.", turn.Round, turn.AdventureId, ex.GetType().Name);
                error = TurnErrors.ServerError;
            }
            if (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                return;
            }
            await ReportAsync(turn, run, result, error);
        }
        finally
        {
            End(run.JobId, running);
        }
    }

    /// <summary>Records the pass's result, or its failure; a failure to record the result is recorded as a failure, so the job is tried again.</summary>
    private async Task ReportAsync(TurnFinal turn, TurnFinalRun run, ArchivistResult? result, string? error)
    {
        try
        {
            if (result is not null)
            {
                await Finality.CompleteAsync(run, (connection, transaction) => MemoryStore.ApplyAsync(connection, transaction, turn, result, clock.GetUtcNow()));
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Storing the Archivist's result for round {Round} of adventure {Adventure} threw {Exception}.", turn.Round, turn.AdventureId,
                ex.GetType().Name);
            error = TurnErrors.ServerError;
        }
        await Finality.FailAsync(run, error ?? TurnErrors.ServerError);
    }

    /// <summary>The validated result of the round, or the error code the pass failed with.</summary>
    private async Task<(ArchivistResult? Result, string? Error)> ProduceAsync(TurnFinal turn, CancellationToken cancel)
    {
        if (await store.ReadInputAsync(turn, cancel) is not { } input)
        {
            return (null, ErrorCodes.NotFound);
        }
        try
        {
            if (input.ProviderId is not { } providerId || await providers.GetUtilityTargetAsync(providerId, cancel) is not { } target)
            {
                return (null, TurnErrors.NoProvider);
            }
            var reply = await llm.ChatJsonAsync(target, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Archivist, turn.AdventureId, turn.Round),
                input.Language, ArchivistPrompts.Messages(input), ArchivistSchema.Schema, MemoryJsonContext.Default.ArchivistReply,
                ArchivistPrompts.MaxTokens(input.ContextSize), options.Value.LlmCallTimeout, cancel);
            var result = ArchivistRules.Validate(reply.Value, input.OpenThreads);
            if (result.Dropped.Count > 0)
            {
                // Codes only: the operations are model text.
                logger.LogWarning("The Archivist's result for round {Round} of adventure {Adventure} had {Count} invalid operation(s): {Codes}", turn.Round,
                    turn.AdventureId, result.Dropped.Count, string.Join(", ", result.Dropped));
            }
            return result.IsEmpty ? (null, MemoryErrors.ArchivistInvalid) : (result, null);
        }
        catch (LlmException ex)
        {
            // Only the code: the provider's message is remote text and stays out of the log.
            logger.LogWarning("The Archivist of round {Round} of adventure {Adventure} failed: {Code}", turn.Round, turn.AdventureId, ex.Code);
            return (null, ex.Code);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("The utility model's provider for adventure {Adventure} cannot be reached for the Archivist.", turn.AdventureId);
            return (null, TurnErrors.ConnectionFailed);
        }
        catch (CryptographicException)
        {
            return (null, TurnErrors.ApiKeyUnreadable);
        }
    }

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
