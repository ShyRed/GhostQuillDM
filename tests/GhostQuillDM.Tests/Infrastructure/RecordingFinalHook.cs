using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>A turn-final hook that remembers every turn it was told became final, in order.</summary>
public sealed class RecordingFinalHook : ITurnFinalHook
{
    private readonly Lock _lock = new();
    private readonly List<TurnFinal> _finals = [];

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

    public Task OnTurnFinalAsync(TurnFinal turn, CancellationToken ct)
    {
        lock (_lock)
        {
            _finals.Add(turn);
        }
        return Task.CompletedTask;
    }
}
