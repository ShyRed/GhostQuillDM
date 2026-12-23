using System.Text;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>
/// The slow part of starting an adventure (ADR-0014), run as the DM's work (<see cref="DmWork"/>): generating the campaign bible,
/// then streaming the opening narration (round 0). Each result is recorded by a new command of the adventure.
/// <list type="bullet">
/// <item>The bible is DM-only: it is never streamed to the feed.</item>
/// <item>The opening streams as a live text of the feed, and its finished text is stored in the event log together with the feed
/// event that ends the live text; that also opens round 1's player phase.</item>
/// <item>A transient failure of either step is tried once more by itself (#11): the bible's call again, the opening as a new attempt
/// at round 0 under a fresh live key (<see cref="DmWork.StreamTurnAsync"/>).</item>
/// <item>A bible cut off by its token cap is written once more with a larger one, and kept as far as it is complete if that does not help (#87,
/// <see cref="WriteBibleAsync"/>). An opening cut off is kept as it is, like every DM turn: everyone sees it.</item>
/// <item>If a step still fails, the adventure returns to Setup with the error code (<see cref="TurnStore.FailStartAsync"/>), so the
/// host can fix the cause and start again.</item>
/// </list>
/// Finishing or deleting the adventure cancels the work through <see cref="DmWork.Cancel"/>.
/// </summary>
public sealed class OpeningRunner(TurnStore store, DmWork work, ProviderStore providers, TokenCalibrationStore calibration, FeedHub hub,
    AdventureCommandQueue queue, TimeProvider clock, ILogger<OpeningRunner> logger)
{
    /// <summary>
    /// Starts the work of a start: the bible and then the opening, or the opening alone when <paramref name="plan"/> keeps an
    /// earlier bible. Call it from the start command, after its commit.
    /// </summary>
    public void Begin(long adventureId, StartPlan plan, OpeningInput input) =>
        work.Begin(adventureId, cancel => plan.Opening is { } opening
            ? OpeningAsync(opening, plan.ProviderId, input, plan.Bible, cancel)
            : BibleAsync(adventureId, plan.BibleGeneration, plan.ProviderId, input, cancel));

    private async Task BibleAsync(long adventureId, long generation, long providerId, OpeningInput input, CancellationToken cancel)
    {
        var settled = false;
        try
        {
            if (await WriteBibleAsync(adventureId, providerId, input, cancel) is not { } bible)
            {
                return;
            }
            if (bible.Error is { } error)
            {
                await queue.RunAsync(adventureId, () => FailAsync(adventureId, error, null, generation));
            }
            else if (await queue.RunAsync(adventureId, () => store.RecordBibleAsync(adventureId, generation, bible.Text, clock.GetUtcNow())) is { } opening)
            {
                settled = true;
                if (bible.CutOff is { } why)
                {
                    // Nobody at the table can see that the bible breaks off, so the admin learns it here. Without any of its text: it is secret.
                    logger.LogWarning(
                        "The campaign bible of adventure {Adventure} was cut off by its token cap ({Why}): what there is was kept, {Length} characters, up to the last complete sentence or line. A higher GhostQuill:DmMaxTokens, a larger context or a model that thinks less helps.",
                        adventureId, why, DmPrompts.Length(bible.Text));
                }
                await OpeningAsync(opening, providerId, input, bible.Text, cancel);
            }
            settled = true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Finished or deleted while waiting to retry: nothing is recorded (the finish records the drop itself).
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

    /// <summary>
    /// The campaign bible to store, or the error it failed with. <see cref="CutOff"/> says, for a bible kept although no call finished it, what became
    /// of the larger call (never any text).
    /// </summary>
    private sealed record WrittenBible(string Text, string? Error = null, string? CutOff = null);

    /// <summary>
    /// Has the bible written, in at most three calls; null when cancelled.
    /// <list type="number">
    /// <item>The call every DM call makes, and its automatic retry after a transient failure (#11).</item>
    /// <item>If that ends by its token cap (a model that thinks before it writes spends most of it on that, #87), one more with a larger cap
    /// (<see cref="DmPrompts.LargerReply"/>), if there is room for one. It is not retried.</item>
    /// <item>If that one does not finish the bible either, the longer of the two texts is kept, each ended at its last complete sentence or line
    /// (<see cref="CutOffText"/>). What the larger call wrote before it failed counts too: a slow model may reach the call's time cap with most of
    /// the bible written. Without any text the start fails with what happened last.</item>
    /// </list>
    /// </summary>
    private async Task<WrittenBible?> WriteBibleAsync(long adventureId, long providerId, OpeningInput input, CancellationToken cancel)
    {
        var prompt = DmPrompts.Bible(input);
        var call = new LlmCallInfo(LlmPurposes.Bible, adventureId);
        if (await work.GenerateAsync(providerId, call, prompt, onText: null, cancel) is not { } first)
        {
            return null;
        }
        if (first is { Error: { } passing, Transient: true })
        {
            // Tried once more by itself (#11). The bible is DM-only and has no attempts, so only the log records the first failure;
            // a finish meanwhile cancels the retry like the first call.
            logger.LogInformation("The campaign bible of adventure {Adventure} is tried once more after {Code}.", adventureId, passing);
            if (first.RetryDelay > TimeSpan.Zero)
            {
                await Task.Delay(first.RetryDelay, clock, cancel);
            }
            if (await work.GenerateAsync(providerId, call with { Retry = true }, prompt, onText: null, cancel) is not { } again)
            {
                return null;
            }
            first = again;
        }
        if (!first.CutOff)
        {
            return new WrittenBible(first.Text, first.Error);
        }

        var kept = CutOffText.Ended(first.Text);
        var error = TurnErrors.EmptyReplyCutOff;
        var why = "no room for a larger one";
        if (await LargerCapAsync(providerId, input.Language, prompt, first.MaxTokens, cancel) is { } larger)
        {
            logger.LogInformation("The campaign bible of adventure {Adventure} was cut off at {First} tokens and is written once more with up to {Larger}.",
                adventureId, first.MaxTokens, larger);
            var streamed = new StringBuilder();
            if (await work.GenerateAsync(providerId, call with { Retry = true }, prompt, t => streamed.Append(t), cancel, larger) is not { } second)
            {
                return null;
            }
            if (second is { Error: null, CutOff: false })
            {
                return new WrittenBible(second.Text);
            }
            // A failed reply carries no text, so what came before the failure is taken from the stream.
            var other = CutOffText.Ended(streamed.ToString());
            kept = DmPrompts.Length(other) > DmPrompts.Length(kept) ? other : kept;
            error = second.Error ?? error;
            why = second.CutOff ? "the larger one too" : $"the call with a larger one failed: {second.Error}";
        }
        return kept.Length > 0 ? new WrittenBible(kept, CutOff: why) : new WrittenBible("", error);
    }

    /// <summary>The token cap of the bible's second call (<see cref="DmPrompts.LargerReply"/>) on the provider as it is now; null when there is none.</summary>
    private async Task<int?> LargerCapAsync(long providerId, string language, IReadOnlyList<ChatMessage> prompt, int first, CancellationToken cancel) =>
        await providers.GetAsync(providerId, cancel) is { } provider
            ? DmPrompts.LargerReply(provider.ContextSize, first, prompt,
                await calibration.CharsPerTokenAsync(provider.Id, provider.NarrationModel, language, cancel))
            : null;

    private Task OpeningAsync(TurnJob job, long providerId, OpeningInput input, string bible, CancellationToken cancel) =>
        work.StreamTurnAsync(job, providerId, input.Language, () => Task.FromResult<TurnPrompt?>(TurnPrompt.Of(DmPrompts.Opening(input, bible))),
            (attempt, error) => FailAsync(job.AdventureId, error, attempt, null), cancel);

    /// <summary>Command: records the failure and returns the adventure to Setup.</summary>
    private async Task FailAsync(long adventureId, string error, TurnJob? opening, long? bibleGeneration)
    {
        if (await store.FailStartAsync(adventureId, error, opening, bibleGeneration, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(adventureId, appended);
        }
    }
}
