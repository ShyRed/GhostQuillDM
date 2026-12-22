using GhostQuillDM.Feed;
using GhostQuillDM.Memory;
using Microsoft.Extensions.Options;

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
public sealed class TurnRunner(TurnStore store, DmWork work, ActionCondenser condenser, Archivist archivist, DmMemoryReader memory,
    TurnDeadlines deadlines, FeedHub hub, TimeProvider clock, IOptions<GhostQuillOptions> options, ILogger<TurnRunner> logger)
{
    /// <summary>
    /// Starts writing attempt <paramref name="job"/>. Call it from the command that started the turn, after its commit. Before the
    /// prompt is built, the turn waits for the round's actions still being condensed (<see cref="ActionCondenser.SettleAsync"/>), so
    /// the DM reads their condensed versions as finally recorded, never one made from an earlier text; and, as the prompt reads memory
    /// (<c>GhostQuill:DmTurnReadsMemory</c>, on by default since #19), at the same time for an Archivist pass of the adventure still under way
    /// (<see cref="Archivist.WaitAsync"/>, ADR-0003), bounded by its own timeout. Then it reads the memory (<see cref="DmMemoryReader"/>) and
    /// builds the prompt (<see cref="DmPrompts.TryPlan"/>). While the turn is written, Archivist passes that it does not wait for give way to it
    /// (<see cref="Archivist.TurnWritten"/>).
    /// </summary>
    public void Begin(TurnJob job, long providerId, TurnInput input)
    {
        var readsMemory = options.Value.DmTurnReadsMemory;
        BeginWritten(job.AdventureId, cancel => work.StreamTurnAsync(job, providerId, input.Adventure.Language, async () =>
            {
                var archived = readsMemory ? archivist.WaitAsync(job.AdventureId, providerId, cancel) : Task.CompletedTask;
                var settled = condenser.SettleAsync(job, providerId, input.Actions, cancel);
                await Task.WhenAll(archived, settled);
                var turn = input with { Actions = await settled };
                if (readsMemory)
                {
                    turn = await WithMemoryAsync(job.AdventureId, turn, Query(turn), cancel);
                }
                if (DmPrompts.TryPlan(turn, out var failure) is { } plan)
                {
                    return new TurnPrompt(plan.Messages, plan.Reads, plan.VerbatimFrom, plan.SummariesFrom);
                }
                // The turn fails as context_too_small; the log says which check refused (a code, no story text).
                logger.LogInformation("The DM turn of round {Round} of adventure {Adventure} has no prompt on a context of {Context} tokens: {Reason}", job.Round,
                    job.AdventureId, input.ContextSize, failure);
                return null;
            }, FailAsync, cancel, input.MaxTokens));
    }

    /// <summary>
    /// The turn with the memory its prompt reads (<see cref="DmMemoryReader"/>), retrieved for <paramref name="sources"/> (what the turn is about,
    /// <see cref="Query"/>): the actions, then the newest DM turn, if there is one. Also the memory test harness's probes (#25), which add their
    /// question to the sources: it is asked as an action asks.
    /// </summary>
    internal Task<TurnInput> WithMemoryAsync(long adventureId, TurnInput turn, IReadOnlyList<string> sources, CancellationToken cancel) =>
        WithMemoryAsync(memory, adventureId, turn, sources, cancel);

    /// <summary><see cref="WithMemoryAsync(long, TurnInput, IReadOnlyList{string}, CancellationToken)"/> with the reader given (tests).</summary>
    internal static async Task<TurnInput> WithMemoryAsync(DmMemoryReader memory, long adventureId, TurnInput turn, IReadOnlyList<string> sources,
        CancellationToken cancel) =>
        turn with
        {
            Memory = await memory.ReadAsync(adventureId, turn.Round, turn.Adventure.Language, [.. turn.Adventure.Characters.Select(c => c.Name)], sources,
                sources.Count - Math.Min(1, turn.History.Count), DmPrompts.MemoriesCap(turn), cancel),
        };

    /// <summary>
    /// What the turn is about, for the memory retrieval (#20), one source each: this round's actions as the DM reads them (an action's condensed
    /// version if it has one, ADR-0016) and the newest round's DM turn.
    /// </summary>
    internal static IReadOnlyList<string> Query(TurnInput turn) =>
        [.. turn.Actions.Where(a => !a.HoldingBack).Select(a => a.CondensedText ?? a.Text).Concat(turn.History.TakeLast(1).Select(r => r.Narration))];

    /// <summary>
    /// Starts writing <paramref name="job"/>, a regeneration of the opening (round 0), from the opening's prompt with the campaign bible
    /// as it is now. Unlike a failed start, a failed regeneration never returns the adventure to Setup: the opening stays as it was.
    /// </summary>
    public void BeginOpening(TurnJob job, long providerId, OpeningInput input, string bible)
    {
        BeginWritten(job.AdventureId, cancel => work.StreamTurnAsync(job, providerId, input.Language,
            () => Task.FromResult<TurnPrompt?>(TurnPrompt.Of(DmPrompts.Opening(input, bible))), FailAsync, cancel));
    }

    /// <summary>
    /// Starts the DM's work for the adventure, counted as a DM turn being written from now until it ends (<see cref="Archivist.TurnWritten"/>),
    /// so Archivist passes give way to it. Before it is counted, the turn's pending attempt in the database already makes them give way. Until the
    /// DM prompt reads memory, a pass whose call is already queued or running is stopped and set aside (<see cref="Archivist.StopCalling"/>).
    /// </summary>
    private void BeginWritten(long adventureId, Func<CancellationToken, Task> turn)
    {
        var writing = archivist.TurnWritten(adventureId);
        if (!options.Value.DmTurnReadsMemory)
        {
            // The turn does not wait for the Archivist: a pass whose call is already in the lane must not hold the turn's call behind it.
            archivist.StopCalling(adventureId);
        }
        try
        {
            work.Begin(adventureId, async cancel =>
            {
                using (writing)
                {
                    await turn(cancel);
                }
            });
        }
        catch (Exception)
        {
            writing.Dispose();
            throw;
        }
    }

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
