using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>Dice for tests: rolls the given d20 results in turn (then repeats the last), and counts the rolls.</summary>
public sealed class ScriptedDice(params int[] results) : IDice
{
    private int _next;

    public int Rolls => Volatile.Read(ref _next);

    public int D20() => results[Math.Min(Interlocked.Increment(ref _next) - 1, results.Length - 1)];
}
