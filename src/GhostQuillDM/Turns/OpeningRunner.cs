using System.Security.Cryptography;
using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>
/// The slow part of starting an adventure, outside its command queue (ADR-0010): generating the campaign bible, then streaming
/// the opening narration (round 0). Each LLM call is an interactive job of the adventure's provider (someone is waiting for the
/// adventure to begin); each result is recorded by a new command of the adventure.
/// <list type="bullet">
/// <item>The bible is DM-only: it is never streamed to the feed.</item>
/// <item>The opening streams as a live text of the feed (<see cref="LiveTurn"/>), and its finished text is stored in the event log
/// together with the feed event that ends the live text.</item>
/// <item>If either step fails, the adventure returns to Setup with the error code (<see cref="TurnStore.FailStartAsync"/>), so the
/// host can fix the cause and start again. Automatic retries and the host's Retry button are #11's.</item>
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
    IHostApplicationLifetime lifetime,
    ILogger<OpeningRunner> logger)
{
    /// <summary>A model's reply: its text and usage, or the error code it failed with.</summary>
    private sealed record Reply(string Text, TokenUsage? Usage, string? Error)
    {
        public static Reply Failed(string error) => new(string.Empty, null, error);
    }

    private CancellationToken Stopping => lifetime.ApplicationStopping;

    /// <summary>Starts generating the bible and then the opening; call it from the start command, after its commit.</summary>
    public void Begin(long adventureId, long providerId, OpeningInput input) =>
        Observe(adventureId, queue.StartBackground(() => BibleAsync(adventureId, providerId, input)));

    private async Task BibleAsync(long adventureId, long providerId, OpeningInput input)
    {
        var settled = false;
        try
        {
            if (await GenerateAsync(providerId, adventureId, DmPrompts.Bible(input), onText: null) is not { } reply)
            {
                return;
            }
            await queue.RunAsync(adventureId, () => reply.Error is { } error
                ? FailAsync(adventureId, StartStages.Bible, error, null)
                : RecordBibleAsync(adventureId, providerId, input, reply.Text));
            settled = true;
        }
        finally
        {
            // Whatever went wrong, the adventure must not stay waiting for a bible that never comes.
            if (!settled && !Stopping.IsCancellationRequested)
            {
                await queue.RunAsync(adventureId, () => FailAsync(adventureId, StartStages.Bible, TurnErrors.ServerError, null));
            }
        }
    }

    /// <summary>Command: stores the bible and starts the opening narration in the background.</summary>
    private async Task RecordBibleAsync(long adventureId, long providerId, OpeningInput input, string bible)
    {
        if (await store.RecordBibleAsync(adventureId, bible, clock.GetUtcNow()) is { } opening)
        {
            Observe(adventureId, queue.StartBackground(() => OpeningAsync(opening, providerId, input, bible)));
        }
    }

    private async Task OpeningAsync(TurnJob job, long providerId, OpeningInput input, string bible)
    {
        var settled = false;
        try
        {
            using var live = new LiveTurn(hub, job, clock);
            if (await GenerateAsync(providerId, job.AdventureId, DmPrompts.Opening(input, bible), live.Append) is not { } reply)
            {
                return;
            }
            live.Flush();
            await queue.RunAsync(job.AdventureId, () => reply.Error is { } error
                ? FailAsync(job.AdventureId, StartStages.Opening, error, job)
                : RecordTurnAsync(job, reply));
            settled = true;
        }
        finally
        {
            if (!settled && !Stopping.IsCancellationRequested)
            {
                await queue.RunAsync(job.AdventureId, () => FailAsync(job.AdventureId, StartStages.Opening, TurnErrors.ServerError, job));
            }
        }
    }

    /// <summary>Command: stores the finished turn; its feed event ends the live text everywhere.</summary>
    private async Task RecordTurnAsync(TurnJob job, Reply reply)
    {
        if (await store.RecordTurnAsync(job, reply.Text, reply.Usage, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
        }
    }

    /// <summary>Command: records the failure and returns the adventure to Setup.</summary>
    private async Task FailAsync(long adventureId, string stage, string error, TurnJob? opening)
    {
        if (await store.FailStartAsync(adventureId, stage, error, opening, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(adventureId, appended);
        }
    }

    /// <summary>
    /// Runs one chat completion as an interactive job of the provider and collects its reply, passing each piece of text to
    /// <paramref name="onText"/>. Failures become error codes; null means the server is stopping.
    /// </summary>
    private async Task<Reply?> GenerateAsync(long providerId, long adventureId, IReadOnlyList<ChatMessage> messages, Action<string>? onText)
    {
        var text = new StringBuilder();
        TokenUsage? usage = null;
        try
        {
            if (await providers.GetNarrationTargetAsync(providerId, Stopping) is not { } target)
            {
                return Reply.Failed(TurnErrors.NoProvider);
            }
            await foreach (var item in llm.StreamChatAsync(target, LlmJobPriority.Interactive, adventureId, messages, Stopping))
            {
                if (item is LlmTextDelta delta)
                {
                    text.Append(delta.Text);
                    onText?.Invoke(delta.Text);
                }
                else if (item is LlmUsage used)
                {
                    usage = used.Usage;
                }
            }
        }
        catch (LlmException ex)
        {
            logger.LogWarning("The DM's call for adventure {Adventure} failed ({Code}): {Message}", adventureId, ex.Code, ex.Message);
            return Reply.Failed(ex.Code);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("The DM's provider for adventure {Adventure} cannot be reached: {Message}", adventureId, ex.Message);
            return Reply.Failed("connection_failed");
        }
        catch (CryptographicException)
        {
            // The Data Protection keys that encrypted the API key are gone (e.g. the keys folder was not restored).
            return Reply.Failed(TurnErrors.ApiKeyUnreadable);
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
            return null;
        }
        var reply = text.ToString();
        return string.IsNullOrWhiteSpace(reply) ? Reply.Failed(TurnErrors.EmptyReply) : new Reply(reply, usage, null);
    }

    /// <summary>Logs a background step that failed in a way its own clean-up could not record.</summary>
    private void Observe(long adventureId, Task work) =>
        _ = work.ContinueWith(t => logger.LogError(t.Exception, "Starting adventure {Adventure} failed unexpectedly.", adventureId),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
