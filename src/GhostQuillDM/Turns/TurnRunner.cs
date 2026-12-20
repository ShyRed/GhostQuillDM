using GhostQuillDM.Feed;
using GhostQuillDM.Memory;

namespace GhostQuillDM.Turns;

/// <summary>
/// The DM turn of a round after the opening (#9), and every regeneration in the edit window, the opening's included (#10), run as the
/// DM's work (<see cref="DmWork"/>) exactly like the opening: the prompt is built from what the command that started the attempt read
/// (<see cref="TurnInput"/>), the turn streams to everyone, and a new command stores it (and opens the next round's player phase).
/// A provider whose context cannot hold a usable prompt fails the attempt with <c>context_too_small</c> before any call, never by
/// sending the turn without the players' actions. A transient failure is retried once by itself (#11, <see cref="DmWork.StreamTurnAsync"/>);
/// an attempt that still fails is recorded with its error code (<see cref="TurnStore.FailTurnAsync"/>): the round's actions stay final and
/// the host can retry the turn (ADR-0015); a failed regeneration leaves the version before it as the round's DM turn, and the host can
/// regenerate again (ADR-0017).
/// </summary>
public sealed class TurnRunner(TurnStore store, DmWork work, ActionCondenser condenser, Archivist archivist, TurnDeadlines deadlines, FeedHub hub,
    TimeProvider clock)
{
    /// <summary>
    /// Starts writing attempt <paramref name="job"/>. Call it from the command that started the turn, after its commit. Before the
    /// prompt is built, the turn waits for the round's actions still being condensed (<see cref="ActionCondenser.SettleAsync"/>), so
    /// the DM reads their condensed versions as finally recorded, never one made from an earlier text; and, at the same time, for an Archivist
    /// pass of the adventure still under way (<see cref="Archivist.WaitAsync"/>, ADR-0003), bounded by its own timeout.
    /// </summary>
    public void Begin(TurnJob job, long providerId, TurnInput input) =>
        work.Begin(job.AdventureId, cancel => work.StreamTurnAsync(job, providerId, input.Adventure.Language, async () =>
            {
                var archived = archivist.WaitAsync(job.AdventureId, providerId, cancel);
                var settled = condenser.SettleAsync(job, providerId, input.Actions, cancel);
                await Task.WhenAll(archived, settled);
                var actions = await settled;
                return DmPrompts.TryTurn(input with { Actions = actions }, out var messages, out var reads) ? new TurnPrompt(messages, reads) : null;
            }, FailAsync, cancel, input.MaxTokens));

    /// <summary>
    /// Starts writing <paramref name="job"/>, a regeneration of the opening (round 0), from the opening's prompt with the campaign bible
    /// as it is now. Unlike a failed start, a failed regeneration never returns the adventure to Setup: the opening stays as it was.
    /// </summary>
    public void BeginOpening(TurnJob job, long providerId, OpeningInput input, string bible) =>
        work.Begin(job.AdventureId, cancel => work.StreamTurnAsync(job, providerId, input.Language,
            () => Task.FromResult<TurnPrompt?>(TurnPrompt.Of(DmPrompts.Opening(input, bible))), FailAsync, cancel));

    /// <summary>
    /// Command: records the failed attempt; its event ends the live text everywhere. After a failed regeneration the next round's player
    /// phase goes on, and with it its turn deadline (#12).
    /// </summary>
    private async Task FailAsync(TurnJob job, string error)
    {
        if (await store.FailTurnAsync(job, error, clock.GetUtcNow()) is { } appended)
        {
            hub.Publish(job.AdventureId, appended);
            if (job.Regeneration)
            {
                await deadlines.ScheduleAsync(job.AdventureId);
            }
        }
    }
}
