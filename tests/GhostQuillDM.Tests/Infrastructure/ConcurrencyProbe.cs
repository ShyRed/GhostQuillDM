namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>
/// Counts how many callers are inside at once and remembers the highest count.
/// <see cref="Full"/> completes once <c>fullAt</c> callers have been inside together, so a test can hold callers
/// until the expected overlap has happened instead of guessing a delay.
/// </summary>
public sealed class ConcurrencyProbe(int fullAt)
{
    private readonly Lock _lock = new();
    private readonly TaskCompletionSource _full = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _current;
    private int _peak;

    public Task Full => _full.Task;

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
            if (_peak >= fullAt)
            {
                _full.TrySetResult();
            }
        }
        return new Exit(this);
    }

    private sealed class Exit(ConcurrencyProbe probe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            lock (probe._lock)
            {
                probe._current--;
            }
        }
    }
}
