using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// A model's reply: its text, usage and why it stopped (<c>length</c>: cut off by max_tokens), or the error code it failed with, whether
/// that failure is <see cref="Transient"/> (worth one automatic retry, #11, <see cref="LlmFailures"/>) and how long to wait before it.
/// <see cref="MaxTokens"/> is the token cap the reply had, for one that ended (0 for a call that failed otherwise).
/// </summary>
public sealed record DmReply(string Text, TokenUsage? Usage, string? FinishReason, string? Error, bool Transient = false, TimeSpan RetryDelay = default,
    int MaxTokens = 0)
{
    /// <summary>Whether the reply ended by its token cap, with or without any text.</summary>
    public bool CutOff => Error == TurnErrors.EmptyReplyCutOff || (Error is null && FinishReason == "length");

    public static DmReply Failed(string error, bool transient = false, TimeSpan retryDelay = default) =>
        new(string.Empty, null, null, error, transient, retryDelay);
}

/// <summary>
/// The messages of a DM turn's prompt, what it shows of each of the round's actions, and where its verbatim window and its compacted summaries start
/// (null when it read no memory), all recorded with the attempt.
/// </summary>
public sealed record TurnPrompt(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ActionRead> Reads, int? VerbatimFrom = null, int? SummariesFrom = null)
{
    /// <summary>A prompt that shows no actions (the opening).</summary>
    public static TurnPrompt Of(IReadOnlyList<ChatMessage> messages) => new(messages, []);
}

/// <summary>
/// The DM's slow work, outside the adventure's command queue (ADR-0010), shared by starting an adventure (<see cref="OpeningRunner"/>)
/// and the DM turns of later rounds (<see cref="TurnRunner"/>):
/// <list type="bullet">
/// <item>Each LLM call is an interactive job of the adventure's provider (someone is waiting), asks for at most
/// <c>GhostQuill:DmMaxTokens</c> tokens, but never more than a quarter of the provider's context (<see cref="DmPrompts.ReplyReserve"/>; only a
/// campaign bible that was cut off gets one call with more, <see cref="OpeningRunner"/>), and ends as <c>timeout</c> after <c>GhostQuill:LlmCallTimeout</c>, counted from when it
/// leaves the provider's queue.</item>
/// <item>A DM turn streams as a live text of the feed (<see cref="LiveTurn"/>), under a fresh live key per attempt, and its finished
/// text is stored in the event log together with the feed event that ends the live text, by a new command of the adventure.</item>
/// <item>Finishing or deleting the adventure cancels its work (<see cref="Cancel"/>): a queued call never runs, a running one stops,
/// and nothing is recorded (the finish records the drop itself). Pausing does not: the work finishes and is recorded.</item>
/// <item>When the server stops, the work is dropped unrecorded; <see cref="TurnStore.RecoverInterruptedAsync"/> records it as
/// interrupted at the next start.</item>
/// </list>
/// </summary>
public sealed class DmWork(
    TurnStore store,
    ProviderStore providers,
    LlmGateway llm,
    TagExtractor extractor,
    FeedHub hub,
    AdventureCommandQueue queue,
    TurnDeadlines deadlines,
    CardIndex cards,
    TokenCalibrationStore calibration,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<DmWork> logger)
{
    private readonly Lock _lock = new();

    /// <summary>The cancellation of each adventure's DM work in progress; the work that created it disposes it when it ends.</summary>
    private readonly Dictionary<long, CancellationTokenSource> _running = [];

    /// <summary>
    /// Starts <paramref name="work"/> in the background (<see cref="AdventureCommandQueue.StartBackground"/>), cancelled when the
    /// adventure is finished or deleted or the server stops. Call it from a command, after its commit.
    /// </summary>
    public void Begin(long adventureId, Func<CancellationToken, Task> work)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        lock (_lock)
        {
            _running[adventureId] = cancel;
        }
        Observe(adventureId, queue.StartBackground(() => RunAsync(adventureId, work, cancel)));
    }

    /// <summary>The work; it owns <paramref name="cancel"/> and forgets it when done.</summary>
    private async Task RunAsync(long adventureId, Func<CancellationToken, Task> work, CancellationTokenSource cancel)
    {
        using (cancel)
        {
            try
            {
                await work(cancel.Token);
            }
            finally
            {
                // Under the lock, so Cancel never touches it once it is disposed.
                lock (_lock)
                {
                    if (_running.TryGetValue(adventureId, out var current) && current == cancel)
                    {
                        _running.Remove(adventureId);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Cancels the adventure's DM work in progress, if any (the adventure was finished or deleted): its queued call never runs, a
    /// running one stops, and it records nothing. The adventure's entity cards leave the DM's card index (#19): nobody plays it any more.
    /// </summary>
    public void Cancel(long adventureId)
    {
        cards.Forget(adventureId);
        CancellationTokenSource? cancel;
        lock (_lock)
        {
            _running.TryGetValue(adventureId, out cancel);
        }
        // Outside the lock: cancelling runs the callbacks registered on the token (aborting the HTTP call) right here.
        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The work ended between the lookup and now: there is nothing left to cancel.
        }
    }

    /// <summary>
    /// Streams attempt <paramref name="job"/> at a DM turn to the feed and stores it with a new command. The prompt is built by
    /// <paramref name="prompt"/> inside the guarded part (it may wait, e.g. for the round's condensed actions), so a failure building it is
    /// recorded too; no prompt (null) means the provider's context is too small for one, and the attempt fails with
    /// <c>context_too_small</c> without a call. <paramref name="maxTokens"/> caps the reply (default as for <see cref="GenerateAsync"/>). What
    /// the prompt shows of each action is stored with the finished attempt.
    /// <list type="bullet">
    /// <item>Mechanical tags (ADR-0019) never stream (<see cref="LiveTurn"/>); the attempt is stored with its narration and its tags apart.
    /// Tags that do not parse, or a reply ending in the middle of a tag, are extracted by the utility model in <paramref name="language"/>
    /// (<see cref="TagExtractor"/>) before the attempt is recorded. A reply with no narration besides its tags fails like an empty one.</item>
    /// <item>A call that fails with a transient error (<see cref="LlmFailures.IsTransient"/>) is tried once more by itself (#11): a command
    /// records the failed attempt and adds the retry (<see cref="TurnStore.RetryTurnAsync"/>), whose event ends the failed attempt's live
    /// text, and the same prompt streams again under the retry's own live key, after the wait a busy provider asked for
    /// (<see cref="LlmFailures.RetryDelay"/>). The retry may start while the adventure is Paused: the turn was under way at the pause, and
    /// pausing never stops a turn under way.</item>
    /// <item>A failure that is not retried, or the retry's, is recorded by <paramref name="fail"/>, run as a command with the attempt and
    /// the error code; whatever goes wrong, the attempt does not stay pending.</item>
    /// <item>Nothing is recorded once <paramref name="cancel"/> is cancelled.</item>
    /// </list>
    /// </summary>
    public async Task StreamTurnAsync(TurnJob job, long providerId, string language, Func<Task<TurnPrompt?>> prompt, Func<TurnJob, string, Task> fail,
        CancellationToken cancel, int? maxTokens = null)
    {
        var settled = false;
        var current = job;
        try
        {
            if (await prompt() is not { } built)
            {
                await queue.RunAsync(job.AdventureId, () => fail(job, TurnErrors.ContextTooSmall));
                settled = true;
                return;
            }
            while (true)
            {
                var attempt = current;
                // Disposed after the attempt's own event ended its live text, so a stream subscribing meanwhile still gets the text so far.
                using var live = new LiveTurn(hub, attempt, clock);
                if (await GenerateAsync(providerId, CallOf(attempt), built.Messages, live.Append, cancel, maxTokens) is not { } reply)
                {
                    return;
                }
                live.Complete();
                // The narration is what players see; a reply that is nothing but tags has none and fails like an empty one.
                var turn = reply.Error is null ? MechanicalTags.Parse(reply.Text) : null;
                if (turn is not null && string.IsNullOrWhiteSpace(turn.Narration))
                {
                    reply = DmReply.Failed(TurnErrors.EmptyReply, transient: true);
                }
                if (reply is { Error: { } error, Transient: true } && !attempt.AutoRetry)
                {
                    logger.LogInformation("The DM's call for adventure {Adventure} is tried once more after {Code}.", attempt.AdventureId, error);
                    if (await queue.RunAsync(attempt.AdventureId, () => RetryAsync(attempt, error)) is not { } next)
                    {
                        // Settled meanwhile (a finish dropped it): there is nothing left to write.
                        settled = true;
                        return;
                    }
                    current = next;
                    if (reply.RetryDelay > TimeSpan.Zero)
                    {
                        // A finish or delete meanwhile cancels the wait like the call: nothing more is recorded.
                        await Task.Delay(reply.RetryDelay, clock, cancel);
                    }
                    continue;
                }
                if (reply.Error is not null || turn is null)
                {
                    // A reply without an error always has its parsed turn; anything else is recorded as a failure, never left pending.
                    var failure = reply.Error ?? TurnErrors.ServerError;
                    await queue.RunAsync(attempt.AdventureId, () => fail(attempt, failure));
                    settled = true;
                    return;
                }
                // Tags that did not parse are extracted by the utility model before the attempt is recorded (ADR-0019), so it carries its
                // mechanics from the start; null: cancelled meanwhile, and nothing is recorded.
                if (await MechanicsOfAsync(turn, providerId, attempt, language, cancel) is not { } mechanics)
                {
                    return;
                }
                await queue.RunAsync(attempt.AdventureId, () => RecordTurnAsync(attempt, reply with { Text = turn.Narration }, built, mechanics));
                settled = true;
                return;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Finished or deleted while the prompt was prepared (waiting for condensed actions): nothing is recorded.
        }
        finally
        {
            if (!settled && !cancel.IsCancellationRequested)
            {
                var attempt = current;
                await queue.RunAsync(attempt.AdventureId, () => fail(attempt, TurnErrors.ServerError));
            }
        }
    }

    /// <summary>
    /// The prompt of the opening, at a start or a regeneration: the bible in it is cut to what the context of the provider, as it is now, leaves
    /// (<see cref="DmPrompts.Opening(OpeningInput, string, int, int, double)"/>); the stored one stays whole.
    /// </summary>
    public async Task<TurnPrompt?> OpeningPromptAsync(long providerId, OpeningInput input, string bible, CancellationToken cancel) =>
        TurnPrompt.Of(await providers.GetAsync(providerId, cancel) is { } provider
            ? DmPrompts.Opening(input, bible, provider.ContextSize, DmPrompts.ReplyReserve(provider.ContextSize, options.Value.DmMaxTokens),
                await calibration.CharsPerTokenAsync(provider.Id, provider.NarrationModel, input.Language, cancel))
            : DmPrompts.Opening(input, bible));

    /// <summary>
    /// The mechanics an attempt is stored with (ADR-0019): its tags that parsed, plus its broken ones as the utility model rewrote them. If
    /// that fails, the tags that parsed stay and the attempt records <see cref="MechanicsErrors.Unreadable"/>, so the host learns that the rest
    /// was dropped. Null when cancelled.
    /// </summary>
    private async Task<ExtractedTags?> MechanicsOfAsync(ParsedTurn turn, long providerId, TurnJob attempt, string language, CancellationToken cancel)
    {
        if (!turn.Malformed)
        {
            return new ExtractedTags(turn.Tags, null);
        }
        if (await extractor.ExtractAsync(providerId, attempt, language, turn.Narration, turn.Broken, cancel) is not { } extracted)
        {
            return null;
        }
        return new ExtractedTags([.. turn.Tags, .. extracted.Tags], extracted.Error);
    }

    /// <summary>Command: records the failed attempt and adds the automatic retry, whose event ends the failed attempt's live text.</summary>
    private async Task<TurnJob?> RetryAsync(TurnJob failed, string error)
    {
        var (next, appended) = await store.RetryTurnAsync(failed, error, clock.GetUtcNow());
        if (appended is not null)
        {
            hub.Publish(failed.AdventureId, appended);
        }
        return next;
    }

    /// <summary>
    /// Command: stores the finished turn; its feed event ends the live text everywhere. The next round's player phase opens (or, after a
    /// regeneration, goes on), and with it its turn deadline (#12).
    /// </summary>
    private async Task RecordTurnAsync(TurnJob job, DmReply reply, TurnPrompt prompt, ExtractedTags mechanics)
    {
        if (await store.RecordTurnAsync(job, reply.Text, reply.Usage, reply.FinishReason, clock.GetUtcNow(), prompt.Reads, mechanics,
            verbatimFrom: prompt.VerbatimFrom, summariesFrom: prompt.SummariesFrom) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
            await deadlines.ScheduleAsync(job.AdventureId);
        }
    }

    /// <summary>What the call log records about an attempt's call: a regeneration, the opening, or a round's DM turn, and its retry.</summary>
    private static LlmCallInfo CallOf(TurnJob attempt) => new(
        attempt.Regeneration ? LlmPurposes.Regeneration : attempt.Round == 0 ? LlmPurposes.Opening : LlmPurposes.DmTurn,
        attempt.AdventureId, attempt.Round, attempt.Attempt, attempt.AutoRetry);

    /// <summary>
    /// Runs one chat completion as an interactive job of the provider and collects its reply, passing each piece of text to
    /// <paramref name="onText"/>. <paramref name="call"/> names the adventure and what the call is for (the call log records it).
    /// Failures become error codes; null means the work was cancelled (the adventure was finished or deleted, or the server is
    /// stopping) and nothing is to be recorded. <paramref name="maxTokens"/> caps the reply; by default it is the reply reserve of a DM turn on
    /// the provider's context (<see cref="DmPrompts.ReplyReserve"/>), so the bible and the opening do not ask for more than a quarter of it (but for
    /// the bible's second call after it was cut off, #87).
    /// </summary>
    public async Task<DmReply?> GenerateAsync(long providerId, LlmCallInfo call, IReadOnlyList<ChatMessage> messages, Action<string>? onText,
        CancellationToken cancel, int? maxTokens = null)
    {
        var adventureId = call.AdventureId;
        var text = new StringBuilder();
        TokenUsage? usage = null;
        string? finishReason = null;
        int replyTokens;
        try
        {
            if (await providers.GetNarrationTargetAsync(providerId, cancel) is not { } target)
            {
                return DmReply.Failed(TurnErrors.NoProvider);
            }
            replyTokens = maxTokens ?? (await providers.GetAsync(providerId, cancel) is { } provider
                ? DmPrompts.ReplyReserve(provider.ContextSize, options.Value.DmMaxTokens)
                : options.Value.DmMaxTokens);
            // The time cap starts when the job leaves the provider's queue (LlmGateway): waiting behind others is no fault of this call.
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Interactive, call, messages, replyTokens,
                options.Value.LlmCallTimeout, cancel))
            {
                switch (item)
                {
                    case LlmTextDelta delta:
                        text.Append(delta.Text);
                        onText?.Invoke(delta.Text);
                        break;
                    case LlmUsage used:
                        usage = used.Usage;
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
                logger.LogWarning("The DM's call for adventure {Adventure} failed: {Code}", adventureId, ex.Code);
            }
            return DmReply.Failed(ex.Code, LlmFailures.IsTransient(ex), LlmFailures.RetryDelay(ex, options.Value.LlmRetryDelay));
        }
        catch (HttpRequestException)
        {
            // Always logged by the gateway (LlmFailures.LoggedByGateway).
            return DmReply.Failed(TurnErrors.ConnectionFailed, transient: true);
        }
        catch (CryptographicException)
        {
            // The Data Protection keys that encrypted the API key are gone (e.g. the keys folder was not restored).
            return DmReply.Failed(TurnErrors.ApiKeyUnreadable);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
        var reply = text.ToString();
        if (!string.IsNullOrWhiteSpace(reply))
        {
            return new DmReply(reply, usage, finishReason, null, MaxTokens: replyTokens);
        }
        // No text at all: a passing hiccup, unless the model reached its token cap first (a reasoning model that spent it thinking), which
        // would end the same way again.
        return finishReason == "length" ? DmReply.Failed(TurnErrors.EmptyReplyCutOff) with { MaxTokens = replyTokens } : DmReply.Failed(TurnErrors.EmptyReply, transient: true);
    }

    /// <summary>Logs background work that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError(t.Exception, "The DM's work for adventure {Adventure} failed unexpectedly.", adventureId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
