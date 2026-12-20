using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>
/// A turn-final hook for tests. By default it remembers every turn it ran for and is done; <see cref="Script"/> can make a run fail,
/// throw, do database work or start background work instead. <see cref="Finals"/> lists only the runs that ended done or started.
/// </summary>
public sealed class RecordingFinalHook(string name = "recording") : ITurnFinalHook
{
    private readonly Lock _lock = new();
    private readonly List<TurnFinal> _finals = [];
    private readonly List<TurnFinal> _calls = [];

    public string Name { get; } = name;

    /// <summary>What a run does, given the turn, the job and how many runs came before it; null: done at once.</summary>
    public Func<TurnFinal, TurnFinalJob, int, Task<TurnFinalResult>>? Script { get; set; }

    public IReadOnlyList<TurnFinal> Finals
    {
        get
        {
            lock (_lock)
            {
                return [.. _finals];
            }
        }
    }

    /// <summary>Every run, whatever it ended with.</summary>
    public IReadOnlyList<TurnFinal> Calls
    {
        get
        {
            lock (_lock)
            {
                return [.. _calls];
            }
        }
    }

    public async Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct)
    {
        int before;
        lock (_lock)
        {
            before = _calls.Count;
            _calls.Add(turn);
        }
        var result = Script is { } script ? await script(turn, job, before) : TurnFinalResult.Done;
        if (result.Outcome != TurnFinalOutcome.Failed)
        {
            lock (_lock)
            {
                _finals.Add(turn);
            }
        }
        return result;
    }
}
