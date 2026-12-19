using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading.Channels;

namespace GhostQuillDM.Feed;

/// <summary>
/// Hands feed events to the streams that are open for their adventure, in memory (ADR-0013).
/// <list type="bullet">
/// <item><b>Persisted</b> events (<see cref="Publish"/>) were appended to the database first. A stream that misses some (it fell too
/// far behind, or the server restarted) is ended, and its client reconnects with Last-Event-ID and replays them.</item>
/// <item><b>Live text</b> (<see cref="StartLive"/>, <see cref="AppendLive"/>) is text still being produced, such as a streaming DM
/// turn. Its deltas are live-only events (no id). The hub keeps the text so far, and a stream that subscribes meanwhile gets a
/// snapshot of it first, then the following deltas, so nothing is missed or doubled. The persisted event that carries the
/// finished text names the live text in <see cref="FeedEvent.LiveKey"/> and ends it.</item>
/// </list>
/// </summary>
public sealed class FeedHub
{
    /// <summary>Persisted events a stream may fall behind by before it is ended (its client then replays from the database).</summary>
    internal const int Backlog = 256;

    /// <summary>
    /// Live-only events a stream may fall behind by before it is ended (its client then reconnects and gets a fresh snapshot).
    /// Counted apart from <see cref="Backlog"/>, so a long streaming turn does not cut off a slow phone. Producers should still
    /// coalesce deltas (about every 100 ms rather than per token).
    /// </summary>
    internal const int LiveBacklog = 2048;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, Room> _rooms = [];
    private bool _closed;

    /// <summary>
    /// Starts receiving the adventure's events: first a snapshot of every live text in progress, then each new event.
    /// Dispose the subscription when the stream ends.
    /// </summary>
    public Subscription Subscribe(long adventureId)
    {
        var subscription = new Subscription(this, adventureId);
        lock (_lock)
        {
            if (_closed)
            {
                subscription.End();
                return subscription;
            }
            var room = RoomFor(adventureId);
            room.Subscriptions.Add(subscription);
            foreach (var live in room.Live.Values)
            {
                subscription.Offer(live.Snapshot());
            }
        }
        return subscription;
    }

    /// <summary>
    /// Passes a persisted event on to the adventure's open streams. Call it after the event is committed, from inside the adventure's
    /// command, so streams see an adventure's events in id order. If the event names a live text, that live text ends.
    /// </summary>
    public void Publish(long adventureId, FeedEvent feedEvent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(feedEvent.Id, 1);
        lock (_lock)
        {
            if (!_rooms.TryGetValue(adventureId, out var room))
            {
                return;
            }
            if (feedEvent.LiveKey is { } key)
            {
                room.Live.Remove(key);
            }
            Fan(adventureId, room, feedEvent);
        }
    }

    /// <summary>Starts a live text; <paramref name="snapshot"/> turns the text so far into the event a newly subscribed stream gets.</summary>
    public void StartLive(long adventureId, string key, Func<string, FeedEvent> snapshot)
    {
        lock (_lock)
        {
            if (!_closed)
            {
                RoomFor(adventureId).Live[key] = new LiveText(snapshot);
            }
        }
    }

    /// <summary>
    /// Adds <paramref name="text"/> to a live text and sends <paramref name="delta"/> (a live-only event for the same key) to the open
    /// streams, both at once, so a stream subscribing in between gets either the old snapshot and this delta or the new snapshot.
    /// Ignored when the live text is not running (it ended, or the adventure was deleted).
    /// </summary>
    public void AppendLive(long adventureId, string key, string text, FeedEvent delta)
    {
        if (delta.Id != 0 || delta.LiveKey != key)
        {
            throw new ArgumentException("A delta is a live-only event (id 0) of the same live text.", nameof(delta));
        }
        lock (_lock)
        {
            if (_rooms.TryGetValue(adventureId, out var room) && room.Live.TryGetValue(key, out var live))
            {
                live.Text.Append(text);
                Fan(adventureId, room, delta);
            }
        }
    }

    /// <summary>Drops a live text without a persisted result (a failed DM turn discards its partial text, spec §5).</summary>
    public void EndLive(long adventureId, string key)
    {
        lock (_lock)
        {
            if (_rooms.TryGetValue(adventureId, out var room) && room.Live.Remove(key))
            {
                ForgetIfEmpty(adventureId, room);
            }
        }
    }

    /// <summary>Ends every stream of the adventure and drops its live texts (it was deleted).</summary>
    public void CloseAdventure(long adventureId)
    {
        lock (_lock)
        {
            if (_rooms.Remove(adventureId, out var room))
            {
                foreach (var subscription in room.Subscriptions)
                {
                    subscription.End();
                }
            }
        }
    }

    /// <summary>Ends every stream and refuses new ones (the server is stopping, and must not wait for open streams).</summary>
    public void CloseAll()
    {
        lock (_lock)
        {
            _closed = true;
            foreach (var subscription in _rooms.Values.SelectMany(r => r.Subscriptions))
            {
                subscription.End();
            }
            _rooms.Clear();
        }
    }

    private Room RoomFor(long adventureId)
    {
        if (!_rooms.TryGetValue(adventureId, out var room))
        {
            room = new Room();
            _rooms[adventureId] = room;
        }
        return room;
    }

    private void Fan(long adventureId, Room room, FeedEvent feedEvent)
    {
        // A stream that cannot take the event any more has been ended by Offer; drop it.
        room.Subscriptions.RemoveWhere(s => !s.Offer(feedEvent));
        ForgetIfEmpty(adventureId, room);
    }

    private void ForgetIfEmpty(long adventureId, Room room)
    {
        if (room.Subscriptions.Count == 0 && room.Live.Count == 0)
        {
            _rooms.Remove(adventureId);
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_lock)
        {
            if (_rooms.TryGetValue(subscription.AdventureId, out var room) && room.Subscriptions.Remove(subscription))
            {
                ForgetIfEmpty(subscription.AdventureId, room);
            }
        }
    }

    /// <summary>One adventure's open streams and live texts.</summary>
    private sealed class Room
    {
        public HashSet<Subscription> Subscriptions { get; } = [];

        public Dictionary<string, LiveText> Live { get; } = new(StringComparer.Ordinal);
    }

    private sealed class LiveText(Func<string, FeedEvent> snapshot)
    {
        public StringBuilder Text { get; } = new();

        public FeedEvent Snapshot() => snapshot(Text.ToString());
    }

    /// <summary>One open stream's inbox. Reading reports false once the hub has ended the stream and the inbox is empty.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly FeedHub _hub;
        private readonly Channel<FeedEvent> _channel = Channel.CreateUnbounded<FeedEvent>(new UnboundedChannelOptions { SingleReader = true });
        private int _persisted;
        private int _live;

        internal Subscription(FeedHub hub, long adventureId)
        {
            _hub = hub;
            AdventureId = adventureId;
        }

        public long AdventureId { get; }

        /// <summary>Waits until an event can be read; false once the stream is ended and every event read.</summary>
        public ValueTask<bool> WaitToReadAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);

        public bool TryRead([MaybeNullWhen(false)] out FeedEvent feedEvent)
        {
            if (!_channel.Reader.TryRead(out feedEvent))
            {
                return false;
            }
            Interlocked.Decrement(ref feedEvent.IsLive ? ref _live : ref _persisted);
            return true;
        }

        /// <summary>Queues the event; false (and the stream ended) when this stream is too far behind or already ended.</summary>
        internal bool Offer(FeedEvent feedEvent)
        {
            var behind = feedEvent.IsLive
                ? Interlocked.Increment(ref _live) > LiveBacklog
                : Interlocked.Increment(ref _persisted) > Backlog;
            if (behind)
            {
                End();
                return false;
            }
            return _channel.Writer.TryWrite(feedEvent);
        }

        internal void End() => _channel.Writer.TryComplete();

        public void Dispose()
        {
            End();
            _hub.Remove(this);
        }
    }
}
