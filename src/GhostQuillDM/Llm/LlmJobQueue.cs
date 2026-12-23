using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace GhostQuillDM.Llm;

/// <summary>How urgently an LLM job should run.</summary>
public enum LlmJobPriority
{
    /// <summary>A background job: no one is waiting (Archivist passes, condensing, summaries).</summary>
    Background = 0,

    /// <summary>An interactive job: someone is waiting (DM turns, an admin's provider test).</summary>
    Interactive = 1,
}

/// <summary>
/// Where an LLM job queues: its provider, its priority and the adventure it belongs to, if any. <see cref="Embeddings"/>: a call to the provider's
/// embeddings endpoint (#24), which waits in a lane of its own: it is a server of its own (llama.cpp needs a second instance for it), so its calls
/// and the chat calls never wait for each other.
/// </summary>
public sealed record LlmJob(long ProviderId, LlmJobPriority Priority, long? AdventureId = null, bool Embeddings = false);

/// <summary>
/// The per-provider LLM job queue (spec §7, ADR-0010). All LLM calls go through it.
/// <list type="bullet">
/// <item>Each provider runs at most its max parallel calls at once, chat calls and embeddings calls each (two lanes, <see cref="LlmJob.Embeddings"/>). The queue reads the limit from the provider store when it
/// first meets a provider; afterwards only <see cref="SetMaxParallel"/> changes it, with effect on queued jobs at once.</item>
/// <item>The next job to start is the ready one with the highest priority, oldest first.
/// Priority is strict: background jobs wait as long as interactive jobs keep coming.</item>
/// <item>Jobs of one adventure run one at a time in enqueue order. An adventure's oldest job takes the place in line (priority
/// and age) of the highest-priority job its adventure has queued, so a DM turn behind its own Archivist job lifts that job ahead
/// of background work and of DM turns queued after it, while DM turns queued before it still go first. This order holds per
/// provider only: if an adventure switches provider, its jobs on the old and the new provider do not wait for each other.</item>
/// <item>A job cancelled while queued never runs; a running job sees the cancellation through its token.</item>
/// <item>Deleting a provider ends its queued jobs, which never run (<see cref="RemoveProvider"/>).</item>
/// </list>
/// The queue lives in memory: a restart forgets queued jobs, and their callers are gone with the process anyway.
/// </summary>
public sealed class LlmJobQueue(Func<long, CancellationToken, Task<int?>> storedMaxParallel)
{
    private readonly ConcurrentDictionary<(long ProviderId, bool Embeddings), ProviderLane> _lanes = new();

    /// <summary>Applies a provider's new max parallel calls at once, to queued jobs as well (called when a provider is saved).</summary>
    public void SetMaxParallel(long providerId, int maxParallel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallel, 1);
        foreach (var embeddings in new[] { false, true })
        {
            _lanes.GetOrAdd((providerId, embeddings), static (_, limit) => new ProviderLane(limit), maxParallel).SetMaxParallel(maxParallel);
        }
    }

    /// <summary>
    /// Closes a deleted provider's lanes for good (#90): its queued jobs fail with <see cref="LlmErrors.NoProvider"/> and never run, and so does a job
    /// that read the provider before the delete and only reaches the queue now; running jobs finish. The closed lanes stay, one small entry each: no
    /// later provider gets the id while the server runs (<see cref="ProviderStore.CreateAsync"/>).
    /// </summary>
    public void RemoveProvider(long providerId)
    {
        foreach (var embeddings in new[] { false, true })
        {
            _lanes.GetOrAdd((providerId, embeddings), static _ => new ProviderLane(1)).Close();
        }
    }

    /// <summary>The jobs of a provider waiting for their turn (for tests).</summary>
    internal int QueuedCount(long providerId, bool embeddings = false) => _lanes.TryGetValue((providerId, embeddings), out var lane) ? lane.QueuedCount : 0;

    /// <summary>Waits for the job's turn, then runs it; the job holds its provider slot until it finishes.</summary>
    public async Task<T> RunAsync<T>(LlmJob job, Func<CancellationToken, Task<T>> work, CancellationToken ct = default)
    {
        using var slot = await EnterAsync(job, ct);
        ct.ThrowIfCancellationRequested();
        return await work(ct);
    }

    /// <summary>
    /// Waits for the job's turn, then streams it. The job holds its provider slot until the stream ends or its enumerator is
    /// disposed, so always consume it with <c>await foreach</c> (or dispose the enumerator): an abandoned enumerator blocks the slot.
    /// </summary>
    public async IAsyncEnumerable<T> StreamAsync<T>(
        LlmJob job, Func<CancellationToken, IAsyncEnumerable<T>> work, [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var slot = await EnterAsync(job, ct);
        ct.ThrowIfCancellationRequested();
        await foreach (var item in work(ct).WithCancellation(ct))
        {
            yield return item;
        }
    }

    private async Task<IDisposable> EnterAsync(LlmJob job, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_lanes.TryGetValue((job.ProviderId, job.Embeddings), out var lane))
        {
            // A limit pushed by SetMaxParallel while this read was under way wins over the value read here.
            var maxParallel = Math.Max(1, await storedMaxParallel(job.ProviderId, ct) ?? 1);
            lane = _lanes.GetOrAdd((job.ProviderId, job.Embeddings), static (_, limit) => new ProviderLane(limit), maxParallel);
        }
        return await lane.EnterAsync(job, ct);
    }

    /// <summary>One provider's queued and running jobs.</summary>
    private sealed class ProviderLane(int maxParallel)
    {
        private readonly Lock _lock = new();
        private readonly List<Waiter> _queued = [];
        private readonly HashSet<long> _busyAdventures = [];
        private int _running;
        private int _maxParallel = maxParallel;
        private long _nextPosition;
        private bool _closed;

        public int QueuedCount
        {
            get
            {
                lock (_lock)
                {
                    return _queued.Count;
                }
            }
        }

        public void SetMaxParallel(int maxParallel)
        {
            lock (_lock)
            {
                _maxParallel = maxParallel;
                StartReadyJobs();
            }
        }

        /// <summary>Ends the queued jobs and refuses every later one.</summary>
        public void Close()
        {
            lock (_lock)
            {
                _closed = true;
                foreach (var waiter in _queued)
                {
                    waiter.Turn.TrySetException(Removed());
                }
                _queued.Clear();
            }
        }

        private static LlmException Removed() => new(LlmErrors.NoProvider, "The provider was deleted before the call was made.");

        public async Task<IDisposable> EnterAsync(LlmJob job, CancellationToken ct)
        {
            Waiter waiter;
            lock (_lock)
            {
                if (_closed)
                {
                    throw Removed();
                }
                waiter = new Waiter(job, _nextPosition++);
                _queued.Add(waiter);
                StartReadyJobs();
            }
            using (ct.Register(() => Cancel(waiter, ct)))
            {
                return await waiter.Turn.Task;
            }
        }

        /// <summary>Takes a job out of the queue if it has not started; a started job sees the cancellation through its token.</summary>
        private void Cancel(Waiter waiter, CancellationToken ct)
        {
            lock (_lock)
            {
                if (!_queued.Remove(waiter))
                {
                    return;
                }
                // A queued job holds no slot, so normally nothing new can start; checking anyway keeps the lane self-healing.
                StartReadyJobs();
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

        /// <summary>The ready job whose place in line (see <see cref="PlaceOf"/>) comes first: highest priority, then oldest.</summary>
        private Waiter? NextReady() => _queued
            .Where(IsReady)
            .Select(w => (Waiter: w, Place: PlaceOf(w)))
            .OrderByDescending(c => c.Place.Job.Priority)
            .ThenBy(c => c.Place.Position)
            .Select(c => c.Waiter)
            .FirstOrDefault();

        /// <summary>A job of an adventure may start only as that adventure's oldest queued job and while none of its jobs runs.</summary>
        private bool IsReady(Waiter waiter) => waiter.Job.AdventureId is not { } adventure
            || (!_busyAdventures.Contains(adventure) && _queued.First(w => w.Job.AdventureId == adventure) == waiter);

        /// <summary>
        /// The queued job whose priority and age a job is ranked by. An adventure's oldest job stands in line in place of its
        /// adventure's highest-priority queued job (the oldest of those): a DM turn behind its own Archivist job lifts that job to
        /// its own priority and position, so neither job is overtaken by DM turns that came later, and earlier DM turns still go first.
        /// </summary>
        private Waiter PlaceOf(Waiter waiter) => waiter.Job.AdventureId is { } adventure
            ? _queued.Where(w => w.Job.AdventureId == adventure).OrderByDescending(w => w.Job.Priority).First()
            : waiter;

        /// <summary>A queued job; reference identity matters, so this is a class, not a record.</summary>
        private sealed class Waiter(LlmJob job, long position)
        {
            public LlmJob Job { get; } = job;

            /// <summary>Enqueue order within the lane.</summary>
            public long Position { get; } = position;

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
