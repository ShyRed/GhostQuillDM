using System.Runtime.CompilerServices;

namespace GhostQuillDM.Adventures;

/// <summary>
/// The per-adventure command queue (ADR-0010). Every state change of an adventure runs as a command through it.
/// <list type="bullet">
/// <item>Commands of one adventure run one at a time, in the order <see cref="RunAsync{T}"/> was called.</item>
/// <item>Commands of different adventures run independently of each other.</item>
/// <item>A command that throws hands its exception to its caller; the commands behind it still run.</item>
/// <item>The caller's token cancels only the wait: a command cancelled before its turn never runs, and once started a command
/// runs to the end. Keep commands short (a few database statements in one transaction); slow work such as LLM calls runs
/// outside the queue and hands its result to a later command.</item>
/// <item>A command cannot run another command, of its own adventure (that would wait forever) or of another one (two such
/// commands could wait for each other): <see cref="RunAsync{T}"/> throws <see cref="InvalidOperationException"/> instead.
/// Start background work from a command (e.g. streaming a DM turn) with <see cref="StartBackground"/>: it may queue commands at any
/// time, and they wait their turn. Background work started any other way (a plain <c>Task.Run</c>) counts as part of the command
/// until that command has finished.</item>
/// </list>
/// The queue lives in memory and keeps nothing durable. An adventure's lane exists only while it has commands, so deleting an
/// adventure needs no clean-up here: the delete is itself a command, and commands behind it find the adventure gone.
/// </summary>
public sealed class AdventureCommandQueue
{
    private readonly Lock _lock = new();
    private readonly Dictionary<long, Lane> _lanes = [];

    /// <summary>
    /// The running command's marker, seen by everything that command calls. Its value turns false when the command ends, so
    /// work the command started in the background may queue commands once the command is done.
    /// </summary>
    private readonly AsyncLocal<StrongBox<bool>?> _running = new();

    /// <summary>Adventures with commands queued or running (for tests).</summary>
    internal int LaneCount
    {
        get
        {
            lock (_lock)
            {
                return _lanes.Count;
            }
        }
    }

    /// <summary>The commands of an adventure queued or running (for tests).</summary>
    internal int PendingCount(long adventureId)
    {
        lock (_lock)
        {
            return _lanes.TryGetValue(adventureId, out var lane) ? lane.Pending : 0;
        }
    }

    /// <summary>Waits for the adventure's earlier commands, then runs this one.</summary>
    public async Task<T> RunAsync<T>(long adventureId, Func<Task<T>> command, CancellationToken ct = default)
    {
        if (_running.Value?.Value == true)
        {
            throw new InvalidOperationException(
                $"A command of an adventure tried to run another command (adventure {adventureId}). Commands must not nest: "
                + "do the work in the running command, or queue the next command after it finished.");
        }
        var (lane, previous, done) = Enter(adventureId);
        try
        {
            await previous.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // Keep the chain intact: give up this place only once the commands ahead of it are done.
            _ = previous.ContinueWith(_ => Leave(adventureId, lane, done), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
        // Setting an AsyncLocal inside an async method stays in its flow: the caller is unaffected.
        var running = new StrongBox<bool>(true);
        _running.Value = running;
        try
        {
            return await command();
        }
        finally
        {
            running.Value = false;
            Leave(adventureId, lane, done);
        }
    }

    /// <summary>
    /// Starts <paramref name="work"/> in the background, outside any running command, so it may queue commands even while the
    /// command that started it is still running (they then wait their turn). The caller owns the returned task: observe its
    /// failure, for example by queuing a command that records it.
    /// </summary>
    public Task StartBackground(Func<Task> work) => Task.Run(() =>
    {
        // Task.Run carried the command's marker into this flow; clear it here, which leaves the command itself unaffected.
        _running.Value = null;
        return work();
    });

    /// <inheritdoc cref="RunAsync{T}"/>
    public Task RunAsync(long adventureId, Func<Task> command, CancellationToken ct = default) =>
        RunAsync(adventureId, async () =>
        {
            await command();
            return true;
        }, ct);

    private (Lane Lane, Task Previous, TaskCompletionSource Done) Enter(long adventureId)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (!_lanes.TryGetValue(adventureId, out var lane))
            {
                lane = new Lane();
                _lanes[adventureId] = lane;
            }
            var previous = lane.Tail;
            lane.Tail = done.Task;
            lane.Pending++;
            return (lane, previous, done);
        }
    }

    private void Leave(long adventureId, Lane lane, TaskCompletionSource done)
    {
        lock (_lock)
        {
            if (--lane.Pending == 0)
            {
                _lanes.Remove(adventureId);
            }
        }
        done.SetResult();
    }

    /// <summary>One adventure's commands: each waits for the one before it (<see cref="Tail"/> is the newest).</summary>
    private sealed class Lane
    {
        public Task Tail { get; set; } = Task.CompletedTask;

        public int Pending { get; set; }
    }
}
