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
/// <item>If either step fails, the adventure returns to Setup with the error code (<see cref="TurnStore.FailStartAsync"/>), so the
/// host can fix the cause and start again. Automatic retries and the host's Retry button are #11's.</item>
/// </list>
/// Finishing or deleting the adventure cancels the work through <see cref="DmWork.Cancel"/>.
/// </summary>
public sealed class OpeningRunner(TurnStore store, DmWork work, FeedHub hub, AdventureCommandQueue queue, TimeProvider clock)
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
            if (await work.GenerateAsync(providerId, adventureId, DmPrompts.Bible(input), onText: null, cancel) is not { } reply)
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

    private Task OpeningAsync(TurnJob job, long providerId, OpeningInput input, string bible, CancellationToken cancel) =>
        work.StreamTurnAsync(job, providerId, () => Task.FromResult<TurnPrompt?>(TurnPrompt.Of(DmPrompts.Opening(input, bible))),
            error => FailAsync(job.AdventureId, error, job, null), cancel);

    /// <summary>Command: records the failure and returns the adventure to Setup.</summary>
    private async Task FailAsync(long adventureId, string error, TurnJob? opening, long? bibleGeneration)
    {
        if (await store.FailStartAsync(adventureId, error, opening, bibleGeneration, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(adventureId, appended);
        }
    }
}
