using GhostQuillDM.Adventures;

namespace GhostQuillDM.Turns;

/// <summary>
/// A round's DM turn that has just become final (ADR-0017): attempt <see cref="Attempt"/> (<see cref="DmTurnId"/>) of round
/// <see cref="Round"/>, how it came about (<see cref="Kind"/>, <see cref="AttemptKinds"/>) and its text, which no one can change any
/// more.
/// </summary>
public sealed record TurnFinal(long AdventureId, long RoundId, int Round, long DmTurnId, int Attempt, string Kind, string Text, DateTimeOffset At);

/// <summary>
/// Something that happens when a round's DM turn becomes final: later tickets apply its mechanical tags (#13) and run the Archivist
/// (#17). Register one as a singleton <see cref="ITurnFinalHook"/>.
/// <list type="bullet">
/// <item>It runs once per round, on the adventure's command queue, as part of the command that made the turn final (after its commit,
/// before that command starts the next round's DM turn), or at startup for a turn whose hook a server stop cut short. Never for a
/// failed or superseded attempt.</item>
/// <item>Being part of a command, it must not run another command of any adventure (<see cref="AdventureCommandQueue"/> throws);
/// slow work (an LLM call) goes to <see cref="AdventureCommandQueue.StartBackground"/> and records its result with a new command.</item>
/// <item>It should not throw: it records its own failures. One that throws anyway fails the command that made the turn final after the
/// turn is final; the round's hook is then not recorded as run, so all hooks run again at the next start. Hooks with effects that must
/// not repeat key them by round.</item>
/// </list>
/// </summary>
public interface ITurnFinalHook
{
    Task OnTurnFinalAsync(TurnFinal turn, CancellationToken ct);
}

/// <summary>
/// Runs the <see cref="ITurnFinalHook"/>s when a DM turn becomes final, and records that they ran (<c>rounds.final_handled_at</c>), so a
/// turn made final just before a server stop gets its hooks at the next start (<see cref="RecoverAsync"/>).
/// </summary>
public sealed class TurnFinality(IEnumerable<ITurnFinalHook> hooks, TurnStore store, AdventureCommandQueue queue, TimeProvider clock)
{
    /// <summary>
    /// Part of the command that made <paramref name="final"/> final, after its commit: runs every hook, then records that they ran. Does
    /// nothing for null (the command made nothing final).
    /// </summary>
    public async Task RaiseAsync(TurnFinal? final, CancellationToken ct = default)
    {
        if (final is null)
        {
            return;
        }
        foreach (var hook in hooks)
        {
            await hook.OnTurnFinalAsync(final, ct);
        }
        await store.MarkFinalHandledAsync(final.RoundId, clock.GetUtcNow(), ct);
    }

    /// <summary>
    /// At startup, before the server takes requests: runs the hooks of turns that became final but whose hooks had not run when the
    /// server stopped, each as a command of its adventure. Returns how many.
    /// </summary>
    public async Task<int> RecoverAsync(CancellationToken ct = default)
    {
        var finals = await store.UnhandledFinalsAsync(ct);
        foreach (var final in finals)
        {
            await queue.RunAsync(final.AdventureId, () => RaiseAsync(final, ct), ct);
        }
        return finals.Count;
    }
}
