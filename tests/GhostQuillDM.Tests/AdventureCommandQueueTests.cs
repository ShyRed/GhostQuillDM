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

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_command_that_runs_another_command_fails_at_once_instead_of_hanging(long innerAdventure)
    {
        var queue = new AdventureCommandQueue();

        var nested = queue.RunAsync(1, () => queue.RunAsync(innerAdventure, () => Task.FromResult(0)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => nested.WaitAsync(Timeout));
        Assert.Contains("another command", error.Message, StringComparison.Ordinal);
        Assert.Equal(5, await queue.RunAsync(1, () => Task.FromResult(5)).WaitAsync(Timeout));
    }

    [Fact]
    public async Task Work_a_command_started_in_the_background_may_queue_a_command_once_that_command_finished()
    {
        var queue = new AdventureCommandQueue();
        var commandDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<int>? background = null;

        await queue.RunAsync(1, () =>
        {
            background = Task.Run(async () =>
            {
                await commandDone.Task;
                return await queue.RunAsync(1, () => Task.FromResult(7));
            });
            return Task.CompletedTask;
        });
        commandDone.SetResult();

        Assert.Equal(7, await background!.WaitAsync(Timeout));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Background_work_started_with_the_queue_may_queue_commands_while_its_command_still_runs(long adventure)
    {
        var queue = new AdventureCommandQueue();
        var order = new List<string>();
        Task? background = null;

        await queue.RunAsync(1, async () =>
        {
            // E.g. a DM turn's LLM call that fails at once and queues "mark the turn failed".
            background = queue.StartBackground(() => queue.RunAsync(adventure, () =>
            {
                lock (order)
                {
                    order.Add("background command");
                }
                return Task.CompletedTask;
            }));
            await Task.Delay(100);
            lock (order)
            {
                order.Add("command done");
            }
        });
        await background!.WaitAsync(Timeout);

        Assert.Contains("background command", order);
        if (adventure == 1)
        {
            Assert.Equal(["command done", "background command"], order);
        }
    }

    [Fact]
    public async Task Plain_background_work_counts_as_part_of_its_command_while_that_command_runs()
    {
        var queue = new AdventureCommandQueue();
        Task? background = null;

        await queue.RunAsync(1, async () =>
        {
            background = Task.Run(() => queue.RunAsync(2, () => Task.CompletedTask));
            await background.ContinueWith(_ => { }, TaskScheduler.Default);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => background!.WaitAsync(Timeout));
    }

    [Fact]
    public async Task An_adventure_s_lane_is_dropped_once_its_last_command_is_done_even_if_that_one_was_cancelled()
    {
        var queue = new AdventureCommandQueue();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var running = queue.RunAsync(1, () => gate.Task);
        var cancelled = queue.RunAsync(1, () => Task.CompletedTask, cancel.Token);
        await queue.RunAsync(2, () => Task.CompletedTask);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(1, queue.LaneCount);
        gate.SetResult();
        await running;

        var deadline = DateTime.UtcNow + Timeout;
        while (queue.LaneCount > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.Equal(0, queue.LaneCount);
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
