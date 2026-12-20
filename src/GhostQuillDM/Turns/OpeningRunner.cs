using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Turns;

/// <summary>
/// The slow part of starting an adventure, outside its command queue (ADR-0010): generating the campaign bible, then streaming
/// the opening narration (round 0). Each LLM call is an interactive job of the adventure's provider (someone is waiting for the
/// adventure to begin); each result is recorded by a new command of the adventure.
/// <list type="bullet">
/// <item>The bible is DM-only: it is never streamed to the feed.</item>
/// <item>The opening streams as a live text of the feed (<see cref="LiveTurn"/>), and its finished text is stored in the event log
/// together with the feed event that ends the live text.</item>
/// <item>Each call asks for at most <c>GhostQuill:DmMaxTokens</c> tokens and ends as <c>timeout</c> after
/// <c>GhostQuill:LlmCallTimeout</c>, counted from when it leaves the provider's queue.</item>
/// <item>If either step fails, the adventure returns to Setup with the error code (<see cref="TurnStore.FailStartAsync"/>), so the
/// host can fix the cause and start again. Automatic retries and the host's Retry button are #11's.</item>
/// <item>Finishing or deleting the adventure cancels its work (<see cref="Cancel"/>): a queued call never runs, a running one stops,
/// and nothing is recorded (the finish records the drop itself). Pausing does not: the work finishes and is recorded.</item>
/// <item>When the server stops, the work is dropped unrecorded; <see cref="TurnStore.RecoverInterruptedAsync"/> records it as
/// interrupted at the next start.</item>
/// </list>
/// </summary>
public sealed class OpeningRunner(
    TurnStore store,
    ProviderStore providers,
    LlmGateway llm,
    FeedHub hub,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IOptions<GhostQuillOptions> options,
    IHostApplicationLifetime lifetime,
    ILogger<OpeningRunner> logger)
{
    /// <summary>A model's reply: its text, usage and why it stopped (<c>length</c>: cut off by max_tokens), or the error code it failed with.</summary>
    private sealed record Reply(string Text, TokenUsage? Usage, string? FinishReason, string? Error)
    {
        public static Reply Failed(string error) => new(string.Empty, null, null, error);
    }

    private readonly Lock _lock = new();

    /// <summary>The cancellation of each adventure's start in progress; the start that created it disposes it when it ends.</summary>
    private readonly Dictionary<long, CancellationTokenSource> _starts = [];

    /// <summary>
    /// Starts the work of a start: the bible and then the opening, or the opening alone when <paramref name="plan"/> keeps an
    /// earlier bible. Call it from the start command, after its commit.
    /// </summary>
    public void Begin(long adventureId, StartPlan plan, OpeningInput input)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        lock (_lock)
        {
            _starts[adventureId] = cancel;
        }
        Observe(adventureId, queue.StartBackground(() => RunAsync(adventureId, plan, input, cancel)));
    }

    /// <summary>The start's work; it owns <paramref name="cancel"/> and forgets it when done.</summary>
    private async Task RunAsync(long adventureId, StartPlan plan, OpeningInput input, CancellationTokenSource cancel)
    {
        using (cancel)
        {
            try
            {
                if (plan.Opening is { } opening)
                {
                    await OpeningAsync(opening, plan.ProviderId, input, plan.Bible, cancel.Token);
                }
                else
                {
                    await BibleAsync(adventureId, plan.BibleGeneration, plan.ProviderId, input, cancel.Token);
                }
            }
            finally
            {
                // Under the lock, so Cancel never touches it once it is disposed.
                lock (_lock)
                {
                    if (_starts.TryGetValue(adventureId, out var current) && current == cancel)
                    {
                        _starts.Remove(adventureId);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Cancels the adventure's start in progress, if any (the adventure was finished or deleted): its queued call never runs, a
    /// running one stops, and it records nothing.
    /// </summary>
    public void Cancel(long adventureId)
    {
        CancellationTokenSource? cancel;
        lock (_lock)
        {
            _starts.TryGetValue(adventureId, out cancel);
        }
        // Outside the lock: cancelling runs the callbacks registered on the token (aborting the HTTP call) right here.
        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The start ended between the lookup and now: there is nothing left to cancel.
        }
    }

    private async Task BibleAsync(long adventureId, long generation, long providerId, OpeningInput input, CancellationToken cancel)
    {
        var settled = false;
        try
        {
            if (await GenerateAsync(providerId, adventureId, DmPrompts.Bible(input), onText: null, cancel) is not { } reply)
            {
                return;
            }
            if (reply.Error is { } error)
            {
                await queue.RunAsync(adventureId, () => FailAsync(adventureId, error, null, generation));
            }
            else if (await queue.RunAsync(adventureId, () => store.RecordBibleAsync(adventureId, generation, reply.Text, clock.GetUtcNow())) is { } opening)
            {
                settled = true;
                await OpeningAsync(opening, providerId, input, reply.Text, cancel);
            }
            settled = true;
        }
        finally
        {
            // Whatever went wrong, the adventure must not stay waiting for a bible that never comes.
            if (!settled && !cancel.IsCancellationRequested)
            {
                await queue.RunAsync(adventureId, () => FailAsync(adventureId, TurnErrors.ServerError, null, generation));
            }
        }
    }

    private async Task OpeningAsync(TurnJob job, long providerId, OpeningInput input, string bible, CancellationToken cancel)
    {
        var settled = false;
        try
        {
            using var live = new LiveTurn(hub, job, clock);
            if (await GenerateAsync(providerId, job.AdventureId, DmPrompts.Opening(input, bible), live.Append, cancel) is not { } reply)
            {
                return;
            }
            live.Flush();
            await queue.RunAsync(job.AdventureId, () => reply.Error is { } error
                ? FailAsync(job.AdventureId, error, job, null)
                : RecordTurnAsync(job, reply));
            settled = true;
        }
        finally
        {
            if (!settled && !cancel.IsCancellationRequested)
            {
                await queue.RunAsync(job.AdventureId, () => FailAsync(job.AdventureId, TurnErrors.ServerError, job, null));
            }
        }
    }

    /// <summary>Command: stores the finished turn; its feed event ends the live text everywhere.</summary>
    private async Task RecordTurnAsync(TurnJob job, Reply reply)
    {
        if (await store.RecordTurnAsync(job, reply.Text, reply.Usage, reply.FinishReason, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
        }
    }

    /// <summary>Command: records the failure and returns the adventure to Setup.</summary>
    private async Task FailAsync(long adventureId, string error, TurnJob? opening, long? bibleGeneration)
    {
        if (await store.FailStartAsync(adventureId, error, opening, bibleGeneration, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(adventureId, appended);
        }
    }

    /// <summary>
    /// Runs one chat completion as an interactive job of the provider and collects its reply, passing each piece of text to
    /// <paramref name="onText"/>. Failures become error codes; null means the work was cancelled (the adventure was finished or
    /// deleted, or the server is stopping) and nothing is to be recorded.
    /// </summary>
    private async Task<Reply?> GenerateAsync(long providerId, long adventureId, IReadOnlyList<ChatMessage> messages, Action<string>? onText,
        CancellationToken cancel)
    {
        var text = new StringBuilder();
        TokenUsage? usage = null;
        string? finishReason = null;
        try
        {
            if (await providers.GetNarrationTargetAsync(providerId, cancel) is not { } target)
            {
                return Reply.Failed(TurnErrors.NoProvider);
            }
            // The time cap starts when the job leaves the provider's queue (LlmGateway): waiting behind others is no fault of this call.
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Interactive, adventureId, messages, options.Value.DmMaxTokens,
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
            return Reply.Failed(ex.Code);
        }
        catch (HttpRequestException)
        {
            logger.LogWarning("The DM's provider for adventure {Adventure} cannot be reached.", adventureId);
            return Reply.Failed(TurnErrors.ConnectionFailed);
        }
        catch (CryptographicException)
        {
            // The Data Protection keys that encrypted the API key are gone (e.g. the keys folder was not restored).
            return Reply.Failed(TurnErrors.ApiKeyUnreadable);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
        var reply = text.ToString();
        return string.IsNullOrWhiteSpace(reply) ? Reply.Failed(TurnErrors.EmptyReply) : new Reply(reply, usage, finishReason, null);
    }

    /// <summary>Logs a background step that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError(t.Exception, "Starting adventure {Adventure} failed unexpectedly.", adventureId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
