using GhostQuillDM.Feed;

namespace GhostQuillDM.Turns;

/// <summary>
/// The DM turn of a round after the opening (#9), run as the DM's work (<see cref="DmWork"/>) exactly like the opening: the prompt is
/// built from what the command that started the turn read (<see cref="TurnInput"/>), the turn streams to everyone, and a new command
/// stores it and opens the next round's player phase.
/// A provider whose context cannot hold a usable prompt fails the attempt with <c>context_too_small</c> before any call, never by
/// sending the turn without the players' actions. A failed attempt is recorded with its error code (<see cref="TurnStore.FailTurnAsync"/>); the round's actions stay final and the
/// host can start the turn again (ADR-0015). Automatic retries are #11's.
/// </summary>
public sealed class TurnRunner(TurnStore store, DmWork work, ActionCondenser condenser, FeedHub hub, TimeProvider clock)
{
    /// <summary>
    /// Starts writing attempt <paramref name="job"/>. Call it from the command that started the turn, after its commit. Before the
    /// prompt is built, the turn waits for the round's actions still being condensed (<see cref="ActionCondenser.SettleAsync"/>), so
    /// the DM reads their condensed versions as finally recorded, never one made from an earlier text.
    /// </summary>
    public void Begin(TurnJob job, long providerId, TurnInput input) =>
        work.Begin(job.AdventureId, cancel => work.StreamTurnAsync(job, providerId, async () =>
            {
                var actions = await condenser.SettleAsync(job, providerId, input.Actions, cancel);
                return DmPrompts.TryTurn(input with { Actions = actions }, out var messages) ? messages : null;
            }, error => FailAsync(job, error), cancel, input.MaxTokens));

    /// <summary>Command: records the failed attempt; its event ends the live text everywhere.</summary>
    private async Task FailAsync(TurnJob job, string error)
    {
        if (await store.FailTurnAsync(job, error, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
        }
    }
}
