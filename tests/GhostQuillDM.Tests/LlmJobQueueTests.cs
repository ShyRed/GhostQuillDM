using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>The per-provider job queue on its own, without the web host (spec §7, ADR-0010).</summary>
public sealed class LlmJobQueueTests
{
    private const long Provider = 1;
    private const long OtherProvider = 2;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly LlmJobQueue _queue;

    /// <summary>The max parallel calls the provider store would report when the queue first meets a provider.</summary>
    private int _storedMaxParallel = 1;

    public LlmJobQueueTests() => _queue = new LlmJobQueue((_, _) => Task.FromResult<int?>(_storedMaxParallel));

    private static LlmJob Job(LlmJobPriority priority = LlmJobPriority.Background, long? adventure = null, long provider = Provider) =>
        new(provider, priority, adventure);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_provider_never_runs_more_calls_at_once_than_its_max_parallel(int maxParallel)
    {
        _storedMaxParallel = maxParallel;
        var probe = new ConcurrencyProbe(fullAt: maxParallel);
        await using var llm = await FakeLlmServer.StartAsync(FakeLlmServer.StreamCounted(probe, FakeLlmServer.Delta("Hi"), "[DONE]"));
        using var http = new HttpClient();
        var client = new LlmClient(http, TimeSpan.FromSeconds(30));
        var endpoint = new LlmEndpoint(llm.BaseUrl, null, "qwen3:8b");

        var replies = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Text(_queue.StreamAsync(Job(), ct => client.StreamChatAsync(endpoint, [new("user", "Hello")], ct: ct)))));

        Assert.All(replies, reply => Assert.Equal("Hi", reply));
        Assert.Equal(maxParallel, probe.Peak);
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
        _storedMaxParallel = 2;
        var log = new EventLog();
        var first = TestJob.Start(_queue, Job(adventure: 1), "adventure 1 first", log);
        var other = TestJob.Start(_queue, Job(adventure: 2), "adventure 2", log);
        await Task.WhenAll(first.Started, other.Started);
        var second = TestJob.Start(_queue, Job(adventure: 1), "adventure 1 second", log, autoFinish: true);
        var third = TestJob.Start(_queue, Job(adventure: 3), "adventure 3", log, autoFinish: true);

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
    public async Task A_dm_turn_behind_its_own_adventures_background_job_lifts_that_job_ahead_of_other_adventures_background_jobs()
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
    public async Task A_lifted_background_job_still_waits_for_other_adventures_dm_turns()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        var archivist = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 1), "adventure 1 archivist", log, autoFinish: true);
        var otherDmTurn = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 2), "adventure 2 dm turn", log, autoFinish: true);
        var ownDmTurn = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 1), "adventure 1 dm turn", log, autoFinish: true);

        running.Finish();
        await TestJob.All(running, archivist, otherDmTurn, ownDmTurn);

        Assert.Equal(["blocker", "adventure 2 dm turn", "adventure 1 archivist", "adventure 1 dm turn"], log.Starts);
    }

    [Fact]
    public async Task A_lifted_background_job_goes_ahead_of_dm_turns_queued_after_its_adventures_dm_turn()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        var archivist = TestJob.Start(_queue, Job(LlmJobPriority.Background, adventure: 1), "adventure 1 archivist", log, autoFinish: true);
        var ownDmTurn = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 1), "adventure 1 dm turn", log, autoFinish: true);
        var laterDmTurns = Enumerable.Range(2, 3)
            .Select(adventure => TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: adventure), $"adventure {adventure} dm turn", log, autoFinish: true))
            .ToList();

        running.Finish();
        await TestJob.All([running, archivist, ownDmTurn, .. laterDmTurns]);

        Assert.Equal(
            ["blocker", "adventure 1 archivist", "adventure 1 dm turn", "adventure 2 dm turn", "adventure 3 dm turn", "adventure 4 dm turn"],
            log.Starts);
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Completion.WaitAsync(Patience));
        running.Finish();
        await TestJob.All(running, next);

        Assert.Equal(["blocker", "next"], log.Starts);
    }

    [Fact]
    public async Task Cancelling_an_adventures_oldest_queued_job_lets_its_next_job_run()
    {
        var log = new EventLog();
        var running = TestJob.Start(_queue, Job(), "blocker", log);
        await running.Started;
        using var cancel = new CancellationTokenSource();
        var cancelled = TestJob.Start(_queue, Job(adventure: 1), "adventure 1 first", log, autoFinish: true, ct: cancel.Token);
        var next = TestJob.Start(_queue, Job(adventure: 1), "adventure 1 second", log, autoFinish: true);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.Completion.WaitAsync(Patience));
        running.Finish();
        await TestJob.All(running, next);

        Assert.Equal(["blocker", "adventure 1 second"], log.Starts);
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
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.Completion.WaitAsync(Patience));
        await TestJob.All(next);

        Assert.Equal(["start running", "start next", "end next"], log.Entries);
    }

    [Fact]
    public async Task A_job_that_throws_frees_its_slot()
    {
        var failing = _queue.RunAsync<string>(Job(), _ => throw new LlmException("provider_error", "boom"));

        await Assert.ThrowsAsync<LlmException>(() => failing.WaitAsync(Patience));
        Assert.Equal("next", await _queue.RunAsync(Job(), _ => Task.FromResult("next")).WaitAsync(Patience));
    }

    [Fact]
    public async Task A_stream_that_throws_frees_its_slot()
    {
        await Assert.ThrowsAsync<LlmException>(() => Drain(_queue.StreamAsync(Job(), _ => Failing())).WaitAsync(Patience));

        Assert.Equal("next", await _queue.RunAsync(Job(), _ => Task.FromResult("next")).WaitAsync(Patience));
    }

    [Fact]
    public async Task A_stream_left_early_frees_its_slot()
    {
        await foreach (var item in _queue.StreamAsync(Job(), _ => Endless()))
        {
            Assert.Equal(0, item);
            break;
        }

        Assert.Equal("next", await _queue.RunAsync(Job(), _ => Task.FromResult("next")).WaitAsync(Patience));
    }

    [Fact]
    public async Task Providers_do_not_block_each_other()
    {
        var log = new EventLog();
        var busy = TestJob.Start(_queue, Job(provider: Provider), "provider 1", log);
        await busy.Started;

        var other = TestJob.Start(_queue, Job(provider: OtherProvider), "provider 2", log, autoFinish: true);

        await TestJob.All(other);
        busy.Finish();
        await TestJob.All(busy);
    }

    [Fact]
    public async Task Raising_max_parallel_starts_queued_jobs_at_once()
    {
        var log = new EventLog();
        var first = TestJob.Start(_queue, Job(), "first", log);
        await first.Started;
        var second = TestJob.Start(_queue, Job(), "second", log);

        _queue.SetMaxParallel(Provider, 2);

        await second.Started;
        first.Finish();
        second.Finish();
        await TestJob.All(first, second);
    }

    [Fact]
    public async Task Lowering_max_parallel_lets_running_jobs_finish_but_starts_no_new_job_until_below_the_limit()
    {
        _queue.SetMaxParallel(Provider, 2);
        var log = new EventLog();
        var first = TestJob.Start(_queue, Job(), "first", log);
        var second = TestJob.Start(_queue, Job(), "second", log);
        await Task.WhenAll(first.Started, second.Started);
        var third = TestJob.Start(_queue, Job(), "third", log, autoFinish: true);

        _queue.SetMaxParallel(Provider, 1);
        second.Finish();
        await TestJob.All(second);
        Assert.False(third.HasStarted);

        first.Finish();
        await TestJob.All(first, third);
        Assert.Equal(["first", "second", "third"], log.Starts);
    }

    [Fact]
    public async Task A_limit_read_before_a_change_does_not_undo_the_change()
    {
        // The first job's limit lookup reads the old value but finishes only after the admin saved a new one.
        var staleRead = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new LlmJobQueue((_, _) => staleRead.Task);
        var log = new EventLog();
        var first = TestJob.Start(queue, Job(), "first", log);

        queue.SetMaxParallel(Provider, 2);
        staleRead.SetResult(1);
        var second = TestJob.Start(queue, Job(), "second", log);

        await Task.WhenAll(first.Started, second.Started);
        first.Finish();
        second.Finish();
        await TestJob.All(first, second);
    }

    [Fact]
    public async Task Embeddings_calls_wait_in_a_lane_of_their_own_that_the_providers_limit_applies_to_as_well()
    {
        // The provider's one chat slot is taken: a query's embedding (#24), on a server of its own, does not wait for it.
        var log = new EventLog();
        var chat = TestJob.Start(_queue, Job(LlmJobPriority.Interactive, adventure: 1), "dm turn", log);
        await chat.Started;
        var query = TestJob.Start(_queue, new LlmJob(Provider, LlmJobPriority.Interactive, Embeddings: true), "query", log);
        await query.Started;
        // Within the lane, the limit and the priorities hold: a background batch waits for the query, and the query's lane takes no chat call.
        var batch = TestJob.Start(_queue, new LlmJob(Provider, LlmJobPriority.Background, Embeddings: true), "batch", log, autoFinish: true);
        var condensing = TestJob.Start(_queue, Job(), "condensing", log, autoFinish: true);
        Assert.Equal(1, _queue.QueuedCount(Provider, embeddings: true));
        Assert.Equal(1, _queue.QueuedCount(Provider));
        Assert.False(batch.HasStarted || condensing.HasStarted);
        // Saving the provider sets both lanes' limit.
        _queue.SetMaxParallel(Provider, 2);
        await Task.WhenAll(batch.Started, condensing.Started);

        chat.Finish();
        query.Finish();
        await TestJob.All(chat, query, batch, condensing);
    }

    [Fact]
    public async Task Removing_a_provider_ends_its_waiting_jobs_in_both_lanes_lets_the_running_ones_finish_and_refuses_later_ones()
    {
        var log = new EventLog();
        var embedding = new LlmJob(Provider, LlmJobPriority.Background, Embeddings: true);
        var running = TestJob.Start(_queue, Job(adventure: 1), "running", log);
        var runningEmbedding = TestJob.Start(_queue, embedding, "running embedding", log);
        await Task.WhenAll(running.Started, runningEmbedding.Started);
        var other = TestJob.Start(_queue, Job(provider: OtherProvider), "other provider", log);
        await other.Started;
        TestJob[] waiting =
        [
            TestJob.Start(_queue, Job(adventure: 1), "same adventure", log, autoFinish: true),
            TestJob.Start(_queue, Job(LlmJobPriority.Interactive), "dm turn", log, autoFinish: true),
            TestJob.Start(_queue, embedding, "embedding", log, autoFinish: true),
        ];
        var otherWaiting = TestJob.Start(_queue, Job(provider: OtherProvider), "other provider's waiting job", log, autoFinish: true);

        _queue.RemoveProvider(Provider);

        foreach (var job in waiting)
        {
            Assert.Equal("no_provider", (await Assert.ThrowsAsync<LlmException>(() => job.Completion.WaitAsync(Patience))).Code);
        }
        // A job that read its target before the delete reaches the queue only now, whatever a late save says about the limit.
        _queue.SetMaxParallel(Provider, 5);
        var late = TestJob.Start(_queue, Job(), "late", log, autoFinish: true);
        Assert.Equal("no_provider", (await Assert.ThrowsAsync<LlmException>(() => late.Completion.WaitAsync(Patience))).Code);

        running.Finish();
        runningEmbedding.Finish();
        other.Finish();
        await TestJob.All(running, runningEmbedding, other, otherWaiting);
        Assert.Equal(["running", "running embedding", "other provider", "other provider's waiting job"], log.Starts);
    }

    [Fact]
    public async Task A_provider_removed_before_the_queue_met_it_takes_no_job_either()
    {
        _queue.RemoveProvider(Provider);

        var failure = await Assert.ThrowsAsync<LlmException>(() => _queue.RunAsync(Job(), _ => Task.FromResult(0)));
        Assert.Equal("no_provider", failure.Code);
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

    private static async Task Drain<T>(IAsyncEnumerable<T> items)
    {
        await foreach (var _ in items)
        {
            // Only the side effects of enumerating matter here.
        }
    }

    private static async IAsyncEnumerable<int> Failing()
    {
        yield return 0;
        await Task.Yield();
        throw new LlmException("connection_lost", "gone");
    }

    private static async IAsyncEnumerable<int> Endless()
    {
        for (var i = 0; ; i++)
        {
            await Task.Yield();
            yield return i;
        }
    }

    /// <summary>What happened to test jobs, in order, from any thread.</summary>
    private sealed class EventLog
    {
        private readonly Lock _lock = new();
        private readonly List<string> _entries = [];
        private readonly List<string> _starts = [];

        public void Started(string name)
        {
            lock (_lock)
            {
                _entries.Add($"start {name}");
                _starts.Add(name);
            }
        }

        public void Ended(string name)
        {
            lock (_lock)
            {
                _entries.Add($"end {name}");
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

        /// <summary>The names of the jobs in the order they started.</summary>
        public IReadOnlyList<string> Starts
        {
            get
            {
                lock (_lock)
                {
                    return [.. _starts];
                }
            }
        }
    }

    /// <summary>A queued job the test controls: it logs when it starts and ends, and runs until finished or cancelled.</summary>
    private sealed class TestJob
    {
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
                log.Started(name);
                testJob._started.TrySetResult();
                await testJob._finish.Task.WaitAsync(token);
                log.Ended(name);
                return name;
            }, ct);
            return testJob;
        }

        public static Task All(params TestJob[] jobs) => Task.WhenAll(jobs.Select(j => j.Completion)).WaitAsync(Patience);
    }
}
