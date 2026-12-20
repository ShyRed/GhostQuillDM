using GhostQuillDM.Adventures;

namespace GhostQuillDM.Turns;

/// <summary>
/// The timers of turn deadlines (#12, docs/spec.md §5): at most one per adventure, set to when the newest round's deadline passes
/// (<see cref="TurnDeadlineStore"/>). The database is the truth and the timer only a reminder: when one fires, a command of the adventure
/// (ADR-0010) reads the deadline again and starts the DM turn only if it has passed (<see cref="IRoundStarter.StartAtDeadlineAsync"/>, as
/// if the host forced it); otherwise it sets the timer again. A submit racing the deadline is therefore just another command: it lands in
/// the round before the turn starts, or is refused with <c>dm_turn_started</c> after it.
/// <list type="bullet">
/// <item>Call <see cref="ScheduleAsync"/> from a command, after its commit, whenever a deadline may have appeared or moved: a DM turn stored
/// (a new player phase), a failed regeneration (the phase goes on), the setting changed, pause, resume, finish. Call <see cref="Cancel"/>
/// when a DM turn starts or the adventure is deleted.</item>
/// <item>At startup <see cref="ResumeAsync"/> schedules every Active adventure's deadline from the database; one that passed while the server
/// was down starts its turn at once.</item>
/// <item>The timers come from the <see cref="TimeProvider"/>, so tests drive them with a fake clock.</item>
/// </list>
/// </summary>
public sealed class TurnDeadlines(
    TurnDeadlineStore store,
    AdventureCommandQueue queue,
    TimeProvider clock,
    IServiceProvider services,
    ILogger<TurnDeadlines> logger) : IDisposable
{
    /// <summary>The longest one timer waits; a later deadline is read again then (a timer cannot wait much past 49 days).</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromDays(30);

    /// <summary>How long after an unexpected failure starting a turn at its deadline the deadline is tried again.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private readonly Dictionary<long, ITimer> _timers = [];
    private bool _disposed;

    /// <summary>How many adventures have a deadline timer (for tests: no timer outlives its deadline).</summary>
    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _timers.Count;
            }
        }
    }

    /// <summary>Whether the adventure has a deadline timer (for tests).</summary>
    internal bool IsScheduled(long adventureId)
    {
        lock (_lock)
        {
            return _timers.ContainsKey(adventureId);
        }
    }

    /// <summary>Sets the adventure's timer to its newest round's deadline as the database has it now, or removes it when no deadline runs.</summary>
    public async Task ScheduleAsync(long adventureId)
    {
        var deadline = await store.CurrentAsync(adventureId, clock.GetUtcNow());
        Set(adventureId, deadline is { Running: true } ? deadline.At : null);
    }

    /// <summary>Removes the adventure's timer: its DM turn started, or it was deleted.</summary>
    public void Cancel(long adventureId) => Set(adventureId, null);

    /// <summary>At startup: schedules the deadline of every Active adventure that has one, each in a command of its adventure. Returns how many.</summary>
    public async Task<int> ResumeAsync(CancellationToken ct = default)
    {
        var ids = await store.ScheduledAdventuresAsync(ct);
        foreach (var id in ids)
        {
            await queue.RunAsync(id, () => ScheduleAsync(id), ct);
        }
        return ids.Count;
    }

    private void Set(long adventureId, DateTimeOffset? at)
    {
        ITimer? replaced;
        lock (_lock)
        {
            _timers.Remove(adventureId, out replaced);
            if (at is { } due && !_disposed)
            {
                var wait = due - clock.GetUtcNow();
                wait = wait < TimeSpan.Zero ? TimeSpan.Zero : wait > LongestWait ? LongestWait : wait;
                // A timer due now may fire inside CreateTimer; Due only queues work, so it never needs this lock.
                _timers[adventureId] = clock.CreateTimer(Due, adventureId, wait, Timeout.InfiniteTimeSpan);
            }
        }
        replaced?.Dispose();
    }

    private void Due(object? state)
    {
        var adventureId = (long)state!;
        _ = queue.StartBackground(() => FireAsync(adventureId)).ContinueWith(failed =>
            {
                logger.LogError(failed.Exception, "The turn deadline of adventure {Adventure} could not be handled; it is tried again.", adventureId);
                Set(adventureId, clock.GetUtcNow() + RetryDelay);
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Command: the timer fired. Starts the DM turn if the deadline has passed and its clock still runs; otherwise (it moved, the turn started,
    /// the round changed, the adventure was paused, finished or deleted) sets the timer to what the database says now.
    /// </summary>
    private Task FireAsync(long adventureId) => queue.RunAsync(adventureId, async () =>
    {
        var now = clock.GetUtcNow();
        var deadline = await store.CurrentAsync(adventureId, now);
        if (deadline is { Running: true } && deadline.At <= now)
        {
            Set(adventureId, null);
            logger.LogInformation("The turn deadline of round {Round} of adventure {Adventure} passed: its DM turn starts.", deadline.Round, adventureId);
            await services.GetRequiredService<IRoundStarter>().StartAtDeadlineAsync(adventureId, deadline.RoundId);
            return;
        }
        Set(adventureId, deadline is { Running: true } ? deadline.At : null);
    });

    public void Dispose()
    {
        List<ITimer> timers;
        lock (_lock)
        {
            _disposed = true;
            timers = [.. _timers.Values];
            _timers.Clear();
        }
        foreach (var timer in timers)
        {
            timer.Dispose();
        }
    }
}
