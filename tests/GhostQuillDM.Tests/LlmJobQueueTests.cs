using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>The per-provider job queue on its own, without the web host (spec §7, ADR-0010).</summary>
public sealed class LlmJobQueueTests
{
    private readonly LlmJobQueue _queue = new();

    private static LlmJob Job(LlmJobPriority priority = LlmJobPriority.Background, long? adventure = null, int maxParallel = 1) =>
        new(ProviderId: 1, maxParallel, priority, adventure);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    public async Task A_provider_never_runs_more_calls_at_once_than_its_max_parallel(int maxParallel, int expectedPeak)
    {
        var probe = new ConcurrencyProbe();
        await using var llm = await FakeLlmServer.StartAsync(async context =>
        {
            using (probe.Enter())
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            }
            await FakeLlmServer.Stream(FakeLlmServer.Delta("Hi"), "[DONE]")(context);
        });
        using var http = new HttpClient();
        var client = new LlmClient(http, TimeSpan.FromSeconds(30));
        var endpoint = new LlmEndpoint(llm.BaseUrl, null, "qwen3:8b");

        var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Text(_queue.StreamAsync(Job(maxParallel: maxParallel), ct => client.StreamChatAsync(endpoint, [new("user", "Hello")], ct)))));

        Assert.All(replies, reply => Assert.Equal("Hi", reply));
        Assert.Equal(expectedPeak, probe.Peak);
    }

    [Fact]
    public async Task A_queued_dm_turn_starts_before_background_jobs_enqueued_earlier()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        var archivist = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 1), "archivist", log, autoFinish: true);
        var condensing = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 2), "condensing", log, autoFinish: true);
        var dmTurn = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 3), "dm turn", log, autoFinish: true);

        running.Finish();
        await TestJob.All(running, archivist, condensing, dmTurn);

        Assert.Equal(["blocker", "dm turn", "archivist", "condensing"], log.Starts);
    }

    [Fact]
    public async Task Jobs_of_one_adventure_run_in_enqueue_order_while_different_adventures_interleave()
    {
        var log = new EventLog();
        var first = TestJob.Start(_queue, Job(adventure: 1, maxParallel: 2), "adventure 1 first", log);
        var other = TestJob.Start(_queue, Job(adventure: 2, maxParallel: 2), "adventure 2", log);
        await Task.WhenAll(first.Started, other.Started);
        var second = TestJob.Start(_queue, Job(adventure: 1, maxParallel: 2), "adventure 1 second", log, autoFinish: true);
        var third = TestJob.Start(_queue, Job(adventure: 3, maxParallel: 2), "adventure 3", log, autoFinish: true);

        // A slot frees up, but adventure 1's second job must wait for its first; adventure 3 gets the slot instead.
        other.Finish();
        await TestJob.All(other, third);
        Assert.False(second.HasStarted);

        first.Finish();
        await TestJob.All(first, second);
        var entries = log.Entries.ToList();
        Assert.True(entries.IndexOf("end adventure 1 first") < entries.IndexOf("start adventure 1 second"));
    }

    [Fact]
    public async Task A_dm_turn_behind_its_own_adventures_background_job_lifts_that_job_ahead_of_other_adventures()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        var summary = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 2), "adventure 2 summary", log, autoFinish: true);
        var archivist = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 1), "adventure 1 archivist", log, autoFinish: true);
        var dmTurn = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 1), "adventure 1 dm turn", log, autoFinish: true);

        running.Finish();
        await TestJob.All(running, summary, archivist, dmTurn);

        Assert.Equal(["blocker", "adventure 1 archivist", "adventure 1 dm turn", "adventure 2 summary"], log.Starts);
    }

    [Fact]
    public async Task Cancelling_a_queued_job_removes_it_without_running_it()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        using var cancel = new CancellationTokenSource();
        var cancelled = TestJob.Start(_queue, Job(LlmJobPriority.Interactive), "cancelled", log, autoFinish: true, ct: cancel.Token);
        var next = TestJob.Start(_queue, Job(), "next", log, autoFinish: true);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        running.Finish();
        await TestJob.All(running, next);

        Assert.Equal(["blocker", "next"], log.Starts);
    }

    [Fact]
    public async Task A_running_job_sees_its_cancellation_token_and_frees_its_slot()
    {
        var log = new EventLog();
        using var cancel = new CancellationTokenSource();
        var running = TestJob.Start(_queue, Job(), "running", log, ct: cancel.Token);
        await running.Started;
        var next = TestJob.Start(_queue, Job(), "next", log, autoFinish: true);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.Completion.WaitAsync(TimeSpan.FromSeconds(10)));
        await TestJob.All(next);

        Assert.Equal(["start running", "start next", "end next"], log.Entries);
    }

    [Fact]
    public async Task Changing_a_providers_max_parallel_takes_effect_for_new_jobs()
    {
        var log = new EventLog();
        var first = TestJob.Start(_queue, Job(maxParallel: 1), "first", log);
        await first.Started;

        // Raised to 2: a new job starts next to the running one.
        var second = TestJob.Start(_queue, Job(maxParallel: 2), "second", log);
        await second.Started;

        // Lowered to 1: a new job waits until fewer than one job runs, not merely until a slot of the old limit frees up.
        var third = TestJob.Start(_queue, Job(maxParallel: 1), "third", log, autoFinish: true);
        second.Finish();
        await TestJob.All(second);
        Assert.False(third.HasStarted);

        first.Finish();
        await TestJob.All(first, third);
        Assert.Equal(["first", "second", "third"], log.Starts);
    }

    private static async Task<string> Text(IAsyncEnumerable<LlmStreamEvent> events)
    {
        var deltas = new List<string>();
        await foreach (var delta in events.OfType<LlmTextDelta>())
        {
            deltas.Add(delta.Text);
        }
        return string.Concat(deltas);
    }

    /// <summary>What happened to test jobs, in order, from any thread.</summary>
    private sealed class EventLog
    {
        private readonly Lock _lock = new();
        private readonly List<string> _entries = [];

        public void Add(string entry)
        {
            lock (_lock)
            {
                _entries.Add(entry);
            }
        }

        public IReadOnlyList<string> Entries
        {
            get
            {
                lock (_lock)
                {
                    return [.. _entries];
                }
            }
        }

        public IReadOnlyList<string> Starts => [.. Entries.Where(e => e.StartsWith("start ", StringComparison.Ordinal)).Select(e => e[6..])];
    }

    /// <summary>A queued job the test controls: it logs when it starts and ends, and runs until finished or cancelled.</summary>
    private sealed class TestJob
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TestJob()
        {
        }

        public Task Started => _started.Task.WaitAsync(Patience);

        public bool HasStarted => _started.Task.IsCompleted;

        public Task Completion { get; private set; } = Task.CompletedTask;

        public void Finish() => _finish.TrySetResult();

        public static TestJob Start(LlmJobQueue queue, LlmJob job, string name, EventLog log, bool autoFinish = false, CancellationToken ct = default)
        {
            var testJob = new TestJob();
            if (autoFinish)
            {
                testJob.Finish();
            }
            testJob.Completion = queue.RunAsync(job, async token =>
            {
                log.Add($"start {name}");
                testJob._started.TrySetResult();
                await testJob._finish.Task.WaitAsync(token);
                log.Add($"end {name}");
                return name;
            }, ct);
            return testJob;
        }

        public static Task All(params TestJob[] jobs) => Task.WhenAll(jobs.Select(j => j.Completion)).WaitAsync(Patience);
    }
}
