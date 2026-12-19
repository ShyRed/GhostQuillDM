namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>Counts how many callers are inside at once and remembers the highest count.</summary>
public sealed class ConcurrencyProbe
{
    private readonly Lock _lock = new();
    private int _current;
    private int _peak;

    public int Peak
    {
        get
        {
            lock (_lock)
            {
                return _peak;
            }
        }
    }

    public IDisposable Enter()
    {
        lock (_lock)
        {
            _current++;
            _peak = Math.Max(_peak, _current);
        }
        return new Exit(this);
    }

    private sealed class Exit(ConcurrencyProbe probe) : IDisposable
    {
        public void Dispose()
        {
            lock (probe._lock)
            {
                probe._current--;
            }
        }
    }
}
