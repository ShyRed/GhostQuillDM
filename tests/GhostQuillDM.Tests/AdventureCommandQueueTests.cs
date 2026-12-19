using GhostQuillDM.Adventures;

namespace GhostQuillDM.Tests;

/// <summary>The per-adventure command queue (ADR-0010), tested without the web host.</summary>
public sealed class AdventureCommandQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Commands_of_one_adventure_run_one_at_a_time_in_the_order_they_arrive()
    {
        var queue = new AdventureCommandQueue();
        var running = 0;
        var maxRunning = 0;
        var order = new List<int>();

        var commands = Enumerable.Range(0, 50).Select(i => queue.RunAsync(7, async () =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref maxRunning, now);
            await Task.Delay(1);
            lock (order)
            {
                order.Add(i);
            }
            Interlocked.Decrement(ref running);
            return i;
        })).ToList();
        var results = await Task.WhenAll(commands).WaitAsync(Timeout);

        Assert.Equal(1, maxRunning);
        Assert.Equal(Enumerable.Range(0, 50), order);
        Assert.Equal(Enumerable.Range(0, 50), results);
    }

    [Fact]
    public async Task Different_adventures_do_not_wait_for_each_other()
    {
        var queue = new AdventureCommandQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blocked = queue.RunAsync(1, async () => { await gate.Task; return 1; });
        var other = await queue.RunAsync(2, () => Task.FromResult(2)).WaitAsync(Timeout);
        var sameAdventure = queue.RunAsync(1, () => Task.FromResult(3));

        Assert.Equal(2, other);
        Assert.False(blocked.IsCompleted);
        await Task.Delay(50);
        Assert.False(sameAdventure.IsCompleted);
        gate.SetResult();
        Assert.Equal(3, await sameAdventure.WaitAsync(Timeout));
    }

    [Fact]
    public async Task A_failing_command_reports_its_error_and_the_next_command_still_runs()
    {
        var queue = new AdventureCommandQueue();

        var failing = queue.RunAsync<int>(1, () => throw new InvalidOperationException("boom"));
        var next = queue.RunAsync(1, () => Task.FromResult(42));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.WaitAsync(Timeout));
        Assert.Equal("boom", error.Message);
        Assert.Equal(42, await next.WaitAsync(Timeout));
    }

    [Fact]
    public async Task A_command_cancelled_while_waiting_never_runs_and_keeps_the_order_of_the_rest()
    {
        var queue = new AdventureCommandQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        using var cancel = new CancellationTokenSource();

        var first = queue.RunAsync(1, async () => { await gate.Task; ran.Add("first"); });
        var cancelled = queue.RunAsync(1, () => { ran.Add("cancelled"); return Task.CompletedTask; }, cancel.Token);
        var last = queue.RunAsync(1, () => { ran.Add("last"); return Task.CompletedTask; });
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        await Task.Delay(50);
        Assert.False(last.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, last).WaitAsync(Timeout);
        Assert.Equal(["first", "last"], ran);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
            // retry until the larger value is stored
        }
    }
}
