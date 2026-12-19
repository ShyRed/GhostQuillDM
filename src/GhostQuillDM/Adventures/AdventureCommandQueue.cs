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
/// <item>A command must not wait for another command of its own adventure: that waits forever.</item>
/// </list>
/// The queue lives in memory and keeps nothing durable. An adventure's lane exists only while it has commands, so deleting an
/// adventure needs no clean-up here: the delete is itself a command, and commands behind it find the adventure gone.
/// </summary>
public sealed class AdventureCommandQueue
{
    private readonly Lock _lock = new();
    private readonly Dictionary<long, Lane> _lanes = [];

    /// <summary>Waits for the adventure's earlier commands, then runs this one.</summary>
    public async Task<T> RunAsync<T>(long adventureId, Func<Task<T>> command, CancellationToken ct = default)
    {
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
        try
        {
            return await command();
        }
        finally
        {
            Leave(adventureId, lane, done);
        }
    }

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
