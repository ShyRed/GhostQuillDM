using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>A model's reply: its text, usage and why it stopped (<c>length</c>: cut off by max_tokens), or the error code it failed with.</summary>
public sealed record DmReply(string Text, TokenUsage? Usage, string? FinishReason, string? Error)
{
    public static DmReply Failed(string error) => new(string.Empty, null, null, error);
}

/// <summary>The messages of a DM turn's prompt, and what it shows of each of the round's actions (recorded with the attempt).</summary>
public sealed record TurnPrompt(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ActionRead> Reads)
{
    /// <summary>A prompt that shows no actions (the opening).</summary>
    public static TurnPrompt Of(IReadOnlyList<ChatMessage> messages) => new(messages, []);
}

/// <summary>
/// The DM's slow work, outside the adventure's command queue (ADR-0010), shared by starting an adventure (<see cref="OpeningRunner"/>)
/// and the DM turns of later rounds (<see cref="TurnRunner"/>):
/// <list type="bullet">
/// <item>Each LLM call is an interactive job of the adventure's provider (someone is waiting), asks for at most
/// <c>GhostQuill:DmMaxTokens</c> tokens and ends as <c>timeout</c> after <c>GhostQuill:LlmCallTimeout</c>, counted from when it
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
    FeedHub hub,
    AdventureCommandQueue queue,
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
    /// running one stops, and it records nothing.
    /// </summary>
    public void Cancel(long adventureId)
    {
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
    /// Streams attempt <paramref name="job"/> at a DM turn to the feed and stores it with a new command. A failure is recorded by
    /// <paramref name="fail"/>, run as a command with the error code; whatever goes wrong, the attempt does not stay pending. Nothing is
    /// recorded once <paramref name="cancel"/> is cancelled. The prompt is built by <paramref name="prompt"/> inside the guarded part
    /// (it may wait, e.g. for the round's condensed actions),
    /// so a failure building it is recorded too; no prompt (null) means the provider's context is too small for one, and the attempt
    /// fails with <c>context_too_small</c> without a call. <paramref name="maxTokens"/> caps the reply (default
    /// <c>GhostQuill:DmMaxTokens</c>). What the prompt shows of each action is stored with the finished attempt.
    /// </summary>
    public async Task StreamTurnAsync(TurnJob job, long providerId, Func<Task<TurnPrompt?>> prompt, Func<string, Task> fail,
        CancellationToken cancel, int? maxTokens = null)
    {
        var settled = false;
        try
        {
            if (await prompt() is not { } built)
            {
                await queue.RunAsync(job.AdventureId, () => fail(TurnErrors.ContextTooSmall));
                settled = true;
                return;
            }
            using var live = new LiveTurn(hub, job, clock);
            if (await GenerateAsync(providerId, job.AdventureId, built.Messages, live.Append, cancel, maxTokens) is not { } reply)
            {
                return;
            }
            live.Flush();
            await queue.RunAsync(job.AdventureId, () => reply.Error is { } error ? fail(error) : RecordTurnAsync(job, reply, built.Reads));
            settled = true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Finished or deleted while the prompt was prepared (waiting for condensed actions): nothing is recorded.
        }
        finally
        {
            if (!settled && !cancel.IsCancellationRequested)
            {
                await queue.RunAsync(job.AdventureId, () => fail(TurnErrors.ServerError));
            }
        }
    }

    /// <summary>Command: stores the finished turn; its feed event ends the live text everywhere.</summary>
    private async Task RecordTurnAsync(TurnJob job, DmReply reply, IReadOnlyList<ActionRead> reads)
    {
        if (await store.RecordTurnAsync(job, reply.Text, reply.Usage, reply.FinishReason, clock.GetUtcNow(), reads) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
        }
    }

    /// <summary>
    /// Runs one chat completion as an interactive job of the provider and collects its reply, passing each piece of text to
    /// <paramref name="onText"/>. Failures become error codes; null means the work was cancelled (the adventure was finished or
    /// deleted, or the server is stopping) and nothing is to be recorded.
    /// </summary>
    public async Task<DmReply?> GenerateAsync(long providerId, long adventureId, IReadOnlyList<ChatMessage> messages, Action<string>? onText,
        CancellationToken cancel, int? maxTokens = null)
    {
        var text = new StringBuilder();
        TokenUsage? usage = null;
        string? finishReason = null;
        try
        {
            if (await providers.GetNarrationTargetAsync(providerId, cancel) is not { } target)
            {
                return DmReply.Failed(TurnErrors.NoProvider);
            }
            // The time cap starts when the job leaves the provider's queue (LlmGateway): waiting behind others is no fault of this call.
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Interactive, adventureId, messages, maxTokens ?? options.Value.DmMaxTokens,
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
            logger.LogWarning("The DM's call for adventure {Adventure} failed: {Code}", adventureId, ex.Code);
            return DmReply.Failed(ex.Code);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("The DM's provider for adventure {Adventure} cannot be reached.", adventureId);
            return DmReply.Failed(TurnErrors.ConnectionFailed);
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
        return string.IsNullOrWhiteSpace(reply) ? DmReply.Failed(TurnErrors.EmptyReply) : new DmReply(reply, usage, finishReason, null);
    }

    /// <summary>Logs background work that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError(t.Exception, "The DM's work for adventure {Adventure} failed unexpectedly.", adventureId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
