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
/// <item>An action too long for one prompt on the provider's context is condensed in parts, then joined. A transient failure of a
/// call is tried once more.</item>
/// <item>A DM turn that starts while its round's actions are still condensed waits for them (<see cref="SettleAsync"/>), at most
/// <c>GhostQuill:CondenseWaitTimeout</c>; whatever has not settled by then fails, and the DM reads that action cut.</item>
/// <item>Finishing or deleting the adventure stops its jobs (<see cref="CancelAdventure"/>); a server stop drops them, and
/// <see cref="RoundStore.RecoverCondensingAsync"/> records them as failed at the next start.</item>
/// </list>
/// </summary>
public sealed class ActionCondenser(
    RoundStore rounds,
    ProviderStore providers,
    TokenCalibrationStore calibration,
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

    /// <summary>The adventure's condense jobs still running (for tests).</summary>
    internal int RunningCount(long adventureId)
    {
        lock (_lock)
        {
            return _running.Values.Count(r => r.AdventureId == adventureId);
        }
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
    /// <c>GhostQuill:CondenseWaitTimeout</c> at most; actions still waiting then fail as <c>timeout</c> and their jobs stop. Returns the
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
            try
            {
                await Task.WhenAny(Task.WhenAll(waiting), Task.Delay(options.Value.CondenseWaitTimeout, clock, wait.Token));
                cancel.ThrowIfCancellationRequested();
            }
            finally
            {
                // The barrier was only there to lift the condense jobs: drop it if it is still queued, and observe its end either way.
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
            var (text, error) = await ProduceAsync(job, cancel);
            if (cancel.IsCancellationRequested)
            {
                // Stopped (a newer edit, the author's own version, finish, delete or a server stop): nothing is recorded, and a stop
                // leaves the action to the recovery at the next start.
                settled = true;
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

    /// <summary>
    /// The condensed version of the job's action, or the error code condensing failed with. An action that fits one prompt on the
    /// provider's context is condensed in one call. A longer one is split at paragraph or sentence boundaries into parts that fit
    /// (<see cref="CondensePrompts.Split"/>); each part is condensed to its share of the target, the parts are joined, and if the result
    /// is still longer than accepted it is condensed once more as a whole.
    /// </summary>
    private async Task<(string? Text, string? Error)> ProduceAsync(CondenseJob job, CancellationToken cancel)
    {
        if (await providers.GetUtilityTargetAsync(job.ProviderId, cancel) is not { } target)
        {
            return (null, TurnErrors.NoProvider);
        }
        // The utility model's own context and calibration (#19, ADR-0025).
        var provider = await providers.GetAsync(job.ProviderId, cancel);
        var contextSize = provider?.UtilityContext ?? 8192;
        var perToken = provider is null
            ? TokenEstimates.Seed(job.Language)
            : await calibration.CharsPerTokenAsync(provider.Id, provider.UtilityModelOrNarration, job.Language, cancel);
        var capacity = CondensePrompts.Capacity(job.Language, job.CharacterName, contextSize, job.Limit, perToken);
        var accepted = CondensePrompts.Accepted(job.Limit);
        var total = DmPrompts.Length(job.Text);
        if (total <= capacity)
        {
            return Checked(await CallAsync(job, target, job.Text, job.Limit, 1, 1, cancel), accepted);
        }
        if (CondensePrompts.Split(job.Text, capacity) is not { } parts)
        {
            return (null, PlayErrors.ActionTooLongToCondense);
        }
        var condensed = new List<string>();
        for (var i = 0; i < parts.Count; i++)
        {
            // Each part gets its share of the limit, in proportion to its length.
            var share = Math.Max(1, (int)((long)job.Limit * DmPrompts.Length(parts[i]) / total));
            var (text, error) = Checked(await CallAsync(job, target, parts[i], share, i + 1, parts.Count, cancel), int.MaxValue);
            if (text is null)
            {
                return (null, error);
            }
            condensed.Add(text);
        }
        var joined = string.Join("\n\n", condensed);
        if (DmPrompts.Length(joined) <= accepted)
        {
            return (joined, null);
        }
        return DmPrompts.Length(joined) > capacity
            ? (null, PlayErrors.CondensedReplyTooLong)
            : Checked(await CallAsync(job, target, joined, job.Limit, 1, 1, cancel), accepted);
    }

    /// <summary>A reply as a condensed version: cleaned, and refused when empty, cut off by its token cap or longer than accepted.</summary>
    private static (string? Text, string? Error) Checked(Reply reply, int accepted)
    {
        if (reply.Error is { } error)
        {
            return (null, error);
        }
        if (reply.FinishReason == "length")
        {
            return (null, PlayErrors.CondensedReplyCutOff);
        }
        if (CondensePrompts.Clean(reply.Text) is not { } text)
        {
            return (null, TurnErrors.EmptyReply);
        }
        return DmPrompts.Length(text) > accepted ? (null, PlayErrors.CondensedReplyTooLong) : (text, null);
    }

    /// <summary>A model's reply: its text and why it stopped, or the error code the call failed with.</summary>
    private sealed record Reply(string Text, string? FinishReason, string? Error);

    /// <summary>
    /// One call to the utility model for <paramref name="text"/> (the action, or part <paramref name="part"/> of
    /// <paramref name="parts"/>), asked for at most <paramref name="limit"/> characters. A transient failure (<see cref="LlmFailures.IsTransient"/>,
    /// as for the DM's calls, or a failed connection) is tried once more, after the wait a busy provider asked for.
    /// </summary>
    private async Task<Reply> CallAsync(CondenseJob job, LlmTarget target, string text, int limit, int part, int parts, CancellationToken cancel)
    {
        var messages = CondensePrompts.Messages(job.Language, job.CharacterName, text, limit, part, parts);
        var maxTokens = CondensePrompts.MaxTokens(job.Language, limit);
        var (reply, transient, delay) = await CallOnceAsync(job, target, messages, maxTokens, retry: false, cancel);
        if (!transient)
        {
            return reply;
        }
        logger.LogInformation("Condensing an action of adventure {Adventure} is tried once more after {Code}.", job.AdventureId, reply.Error);
        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, clock, cancel);
        }
        return (await CallOnceAsync(job, target, messages, maxTokens, retry: true, cancel)).Reply;
    }

    private async Task<(Reply Reply, bool Transient, TimeSpan Delay)> CallOnceAsync(CondenseJob job, LlmTarget target, IReadOnlyList<ChatMessage> messages,
        int maxTokens, bool retry, CancellationToken cancel)
    {
        var reply = new StringBuilder();
        string? finishReason = null;
        try
        {
            var call = new LlmCallInfo(LlmPurposes.Condense, job.AdventureId, Retry: retry);
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Background, call, messages, maxTokens, options.Value.LlmCallTimeout, cancel))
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
            if (!LlmFailures.LoggedByGateway(ex))
            {
                logger.LogWarning("Condensing an action of adventure {Adventure} failed: {Code}", job.AdventureId, ex.Code);
            }
            return (new Reply("", null, ex.Code), LlmFailures.IsTransient(ex), LlmFailures.RetryDelay(ex, options.Value.LlmRetryDelay));
        }
        catch (HttpRequestException)
        {
            // Always logged by the gateway (LlmFailures.LoggedByGateway).
            return (new Reply("", null, TurnErrors.ConnectionFailed), true, TimeSpan.Zero);
        }
        catch (CryptographicException)
        {
            return (new Reply("", null, TurnErrors.ApiKeyUnreadable), false, TimeSpan.Zero);
        }
        return (new Reply(reply.ToString(), finishReason, null), false, TimeSpan.Zero);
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
