using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Llm;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>One condense job: version <see cref="Version"/> of an action, to be condensed to at most <see cref="Limit"/> characters.</summary>
public sealed record CondenseJob(long AdventureId, long ActionId, long Version, long ProviderId, string Language, string CharacterName, string Text,
    int Limit);

/// <summary>
/// Condenses long actions in the background (#23, ADR-0016), outside the adventure's command queue (ADR-0010):
/// <list type="bullet">
/// <item>The command that stored the action starts the job after its commit (<see cref="Begin"/>). It is a background LLM job on the
/// provider's utility model, asks for a reply sized for the limit and ends as <c>timeout</c> after <c>GhostQuill:LlmCallTimeout</c>,
/// counted from when it leaves the provider's queue.</item>
/// <item>Its result, the condensed text or the error code, is recorded by a new command, and only for the version it was made from
/// (<see cref="RoundStore.RecordCondensedAsync"/>). A newer edit of the same action stops the job, so only the latest edit's result
/// is recorded.</item>
/// <item>A DM turn that starts while its round's actions are still condensed waits for them (<see cref="SettleAsync"/>), at most the
/// call timeout; whatever has not settled by then fails, and the DM reads that action's full text cut.</item>
/// <item>Finishing or deleting the adventure stops its jobs (<see cref="CancelAdventure"/>); a server stop drops them, and
/// <see cref="RoundStore.RecoverCondensingAsync"/> records them as failed at the next start.</item>
/// </list>
/// </summary>
public sealed class ActionCondenser(
    RoundStore rounds,
    ProviderStore providers,
    LlmGateway llm,
    LlmJobQueue jobs,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<ActionCondenser> logger)
{
    private readonly Lock _lock = new();

    /// <summary>The running job of each action; the job removes itself when it ends.</summary>
    private readonly Dictionary<long, Running> _running = [];

    /// <summary>A running job: its adventure, its cancellation, and a task that completes once it has ended (recorded or not).</summary>
    private sealed class Running(long adventureId, CancellationToken stopping)
    {
        public long AdventureId { get; } = adventureId;

        public CancellationTokenSource Cancel { get; } = CancellationTokenSource.CreateLinkedTokenSource(stopping);

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Starts condensing <paramref name="job"/> in the background, stopping the action's earlier job if one still runs. Call it from
    /// the command that stored the action, after its commit.
    /// </summary>
    public void Begin(CondenseJob job)
    {
        var running = new Running(job.AdventureId, lifetime.ApplicationStopping);
        Running? previous;
        lock (_lock)
        {
            _running.TryGetValue(job.ActionId, out previous);
            _running[job.ActionId] = running;
        }
        Stop(previous);
        Observe(job.AdventureId, queue.StartBackground(async () =>
        {
            try
            {
                await CondenseAsync(job, running.Cancel.Token);
            }
            finally
            {
                End(job.ActionId, running);
            }
        }));
    }

    /// <summary>Stops the action's running condense job, if any; it records nothing.</summary>
    public void Cancel(long actionId)
    {
        Running? running;
        lock (_lock)
        {
            _running.TryGetValue(actionId, out running);
        }
        Stop(running);
    }

    /// <summary>Stops every condense job of the adventure (it was finished or deleted); they record nothing.</summary>
    public void CancelAdventure(long adventureId)
    {
        List<Running> stopping;
        lock (_lock)
        {
            stopping = [.. _running.Values.Where(r => r.AdventureId == adventureId)];
        }
        foreach (var running in stopping)
        {
            Stop(running);
        }
    }

    /// <summary>
    /// Part of a DM turn's work, before its prompt is built: waits for the condense jobs of the adventure while any action of the
    /// turn's round still waits for its condensed version. Meanwhile an interactive no-op job of the adventure on the turn's provider
    /// lifts those jobs ahead of other background work (spec §7, order within an adventure). The wait ends after
    /// <c>GhostQuill:LlmCallTimeout</c> at most; actions still waiting then fail as <c>timeout</c> and their jobs stop. Returns the
    /// round's actions with their condensed versions as recorded now.
    /// </summary>
    public async Task<IReadOnlyList<RevealedAction>> SettleAsync(TurnJob turn, long providerId, IReadOnlyList<RevealedAction> actions,
        CancellationToken cancel)
    {
        if (!actions.Any(a => a.CondensePending))
        {
            return actions;
        }
        Task[] waiting;
        lock (_lock)
        {
            waiting = [.. _running.Values.Where(r => r.AdventureId == turn.AdventureId).Select(r => r.Ended.Task)];
        }
        if (waiting.Length > 0)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var barrier = jobs.RunAsync(new LlmJob(providerId, LlmJobPriority.Interactive, turn.AdventureId), _ => Task.FromResult(true), wait.Token);
            await Task.WhenAny(Task.WhenAll(waiting), Task.Delay(options.Value.LlmCallTimeout, clock, wait.Token));
            cancel.ThrowIfCancellationRequested();
            await wait.CancelAsync();
            try
            {
                await barrier;
            }
            catch (OperationCanceledException)
            {
                // The barrier was still queued: it was only there to lift the condense jobs.
            }
        }
        foreach (var actionId in await queue.RunAsync(turn.AdventureId, () => rounds.GiveUpCondensingAsync(turn.RoundId, TurnErrors.Timeout)))
        {
            Cancel(actionId);
        }
        return await rounds.ActionsOfRoundAsync(turn.RoundId, cancel);
    }

    private async Task CondenseAsync(CondenseJob job, CancellationToken cancel)
    {
        var settled = false;
        try
        {
            var (text, error) = await CallAsync(job, cancel);
            if (cancel.IsCancellationRequested)
            {
                return;
            }
            await queue.RunAsync(job.AdventureId, () => rounds.RecordCondensedAsync(job.ActionId, job.Version, text, error));
            settled = true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            settled = true;
        }
        finally
        {
            // Whatever went wrong, the action must not wait for condensing for ever.
            if (!settled)
            {
                await queue.RunAsync(job.AdventureId, () => rounds.RecordCondensedAsync(job.ActionId, job.Version, null, TurnErrors.ServerError));
            }
        }
    }

    /// <summary>One call to the utility model: the condensed text, or the error code it failed with.</summary>
    private async Task<(string? Text, string? Error)> CallAsync(CondenseJob job, CancellationToken cancel)
    {
        var reply = new StringBuilder();
        string? finishReason = null;
        try
        {
            if (await providers.GetUtilityTargetAsync(job.ProviderId, cancel) is not { } target)
            {
                return (null, TurnErrors.NoProvider);
            }
            var messages = CondensePrompts.Messages(job.Language, job.CharacterName, job.Text, job.Limit);
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Background, job.AdventureId, messages,
                CondensePrompts.MaxTokens(job.Language, job.Limit), options.Value.LlmCallTimeout, cancel))
            {
                switch (item)
                {
                    case LlmTextDelta delta:
                        reply.Append(delta.Text);
                        break;
                    case LlmFinish finish:
                        finishReason = finish.Reason;
                        break;
                }
            }
        }
        catch (LlmException ex)
        {
            // Only the code: the provider's message is remote text and stays out of the log.
            logger.LogWarning("Condensing an action of adventure {Adventure} failed: {Code}", job.AdventureId, ex.Code);
            return (null, ex.Code);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("The utility model's provider for adventure {Adventure} cannot be reached.", job.AdventureId);
            return (null, TurnErrors.ConnectionFailed);
        }
        catch (CryptographicException)
        {
            return (null, TurnErrors.ApiKeyUnreadable);
        }
        if (CondensePrompts.Clean(reply.ToString()) is not { } text)
        {
            return (null, TurnErrors.EmptyReply);
        }
        return finishReason == "length" || DmPrompts.Length(text) > job.Limit ? (null, PlayErrors.CondensedReplyTooLong) : (text, null);
    }

    /// <summary>Cancels a running job, if any, tolerating one that has just ended.</summary>
    private static void Stop(Running? running)
    {
        try
        {
            running?.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The job ended between the lookup and now: there is nothing left to stop.
        }
    }

    /// <summary>The job has ended: it forgets itself (unless a newer job of the action replaced it) and tells whoever waits for it.</summary>
    private void End(long actionId, Running running)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(actionId, out var current) && current == running)
            {
                _running.Remove(actionId);
            }
            // Under the lock; a Stop that looked it up just before tolerates the disposal (ObjectDisposedException).
            running.Cancel.Dispose();
        }
        running.Ended.TrySetResult();
    }

    /// <summary>Logs background work that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError(t.Exception, "Condensing an action of adventure {Adventure} failed unexpectedly.", adventureId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
