using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace GhostQuillDM.Llm;

/// <summary>How urgently an LLM job should run.</summary>
public enum LlmJobPriority
{
    /// <summary>No one is waiting: Archivist passes, condensing, summaries.</summary>
    Background = 0,

    /// <summary>Someone is waiting: DM turns, an admin's provider test.</summary>
    Interactive = 1,
}

/// <summary>Where an LLM job queues: its provider and that provider's current max parallel calls, its priority and its adventure.</summary>
public sealed record LlmJob(long ProviderId, int MaxParallel, LlmJobPriority Priority, long? AdventureId = null);

/// <summary>
/// The per-provider LLM job queue (spec §7, ADR-0010). All LLM calls go through it.
/// <list type="bullet">
/// <item>Each provider runs at most its max parallel calls at once; the limit carried by the newest job applies from then on.</item>
/// <item>The next job to start is the highest-priority ready one, oldest first.</item>
/// <item>Jobs of one adventure run one at a time in enqueue order. An adventure's oldest job counts with the highest priority
/// among that adventure's queued jobs, so a DM turn behind its own Archivist job still beats other adventures' background work.</item>
/// <item>A job cancelled while queued never runs; a running job sees the cancellation through its token.</item>
/// </list>
/// The queue lives in memory: a restart forgets queued jobs, and their callers are gone with the process anyway.
/// </summary>
public sealed class LlmJobQueue
{
    private readonly ConcurrentDictionary<long, ProviderLane> _lanes = new();

    /// <summary>Waits for the job's turn, then runs it; the job holds its provider slot until it finishes.</summary>
    public async Task<T> RunAsync<T>(LlmJob job, Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        using var slot = await EnterAsync(job, ct);
        return await work(ct);
    }

    /// <summary>Waits for the job's turn, then streams it; the job holds its provider slot until the stream ends or is disposed.</summary>
    public async IAsyncEnumerable<T> StreamAsync<T>(
        LlmJob job, Func<CancellationToken, IAsyncEnumerable<T>> work, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var slot = await EnterAsync(job, ct);
        await foreach (var item in work(ct).WithCancellation(ct))
        {
            yield return item;
        }
    }

    private async Task<IDisposable> EnterAsync(LlmJob job, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(job.MaxParallel, 1);
        ct.ThrowIfCancellationRequested();
        var lane = _lanes.GetOrAdd(job.ProviderId, static _ => new ProviderLane());
        var waiter = lane.Enqueue(job);
        using (ct.Register(() => lane.Cancel(waiter, ct)))
        {
            return await waiter.Turn.Task;
        }
    }

    /// <summary>One provider's queued and running jobs.</summary>
    private sealed class ProviderLane
    {
        private readonly Lock _lock = new();
        private readonly List<Waiter> _queued = [];
        private readonly HashSet<long> _busyAdventures = [];
        private int _running;
        private int _maxParallel = 1;

        public Waiter Enqueue(LlmJob job)
        {
            var waiter = new Waiter(job);
            lock (_lock)
            {
                _maxParallel = job.MaxParallel;
                _queued.Add(waiter);
                StartReadyJobs();
            }
            return waiter;
        }

        /// <summary>Takes a job out of the queue if it has not started; a started job sees the cancellation through its token.</summary>
        public void Cancel(Waiter waiter, CancellationToken ct)
        {
            lock (_lock)
            {
                // Nothing new can start: a queued job never holds a slot, and its adventure's later jobs still wait for the running one.
                if (!_queued.Remove(waiter))
                {
                    return;
                }
            }
            waiter.Turn.TrySetCanceled(ct);
        }

        private void Release(long? adventureId)
        {
            lock (_lock)
            {
                _running--;
                if (adventureId is { } adventure)
                {
                    _busyAdventures.Remove(adventure);
                }
                StartReadyJobs();
            }
        }

        private void StartReadyJobs()
        {
            while (_running < _maxParallel && NextReady() is { } next)
            {
                _queued.Remove(next);
                _running++;
                if (next.Job.AdventureId is { } adventure)
                {
                    _busyAdventures.Add(adventure);
                }
                next.Turn.TrySetResult(new Slot(this, next.Job.AdventureId));
            }
        }

        /// <summary>The highest-priority ready job, oldest first (the sort is stable and the list is in enqueue order).</summary>
        private Waiter? NextReady() => _queued.Where(IsReady).OrderByDescending(EffectivePriority).FirstOrDefault();

        /// <summary>A job of an adventure may start only as that adventure's oldest queued job and while none of its jobs runs.</summary>
        private bool IsReady(Waiter waiter) => waiter.Job.AdventureId is not { } adventure
            || (!_busyAdventures.Contains(adventure) && _queued.First(w => w.Job.AdventureId == adventure) == waiter);

        /// <summary>
        /// An adventure's oldest job counts with the highest priority among that adventure's queued jobs,
        /// so a DM turn waiting behind its own adventure's background job is not also stuck behind other adventures' background work.
        /// </summary>
        private LlmJobPriority EffectivePriority(Waiter waiter) => waiter.Job.AdventureId is { } adventure
            ? _queued.Where(w => w.Job.AdventureId == adventure).Max(w => w.Job.Priority)
            : waiter.Job.Priority;

        /// <summary>A queued job; reference identity matters, so this is a class, not a record.</summary>
        public sealed class Waiter(LlmJob job)
        {
            public LlmJob Job { get; } = job;

            // Continuations run asynchronously so a job never starts inside the lane's lock.
            public TaskCompletionSource<IDisposable> Turn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        /// <summary>A running job's place in its provider's limit, given back exactly once.</summary>
        private sealed class Slot(ProviderLane lane, long? adventureId) : IDisposable
        {
            private int _released;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    lane.Release(adventureId);
                }
            }
        }
    }
}
