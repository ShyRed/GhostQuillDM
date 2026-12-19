using System.Threading.Channels;

namespace GhostQuillDM.Feed;

/// <summary>
/// Hands newly appended feed events to the streams that are open for their adventure, in memory.
/// Nothing here is durable: a stream that misses events (it was too slow, or the server restarted) is ended, and its client
/// reconnects with Last-Event-ID and gets them from the database.
/// </summary>
public sealed class FeedHub
{
    /// <summary>Events a stream may fall behind by before it is ended (its client then replays from the database).</summary>
    internal const int Backlog = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<long, HashSet<Subscription>> _subscriptions = [];
    private bool _closed;

    /// <summary>Starts receiving the adventure's new events. Dispose the subscription when the stream ends.</summary>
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
            if (!_subscriptions.TryGetValue(adventureId, out var set))
            {
                set = [];
                _subscriptions[adventureId] = set;
            }
            set.Add(subscription);
        }
        return subscription;
    }

    /// <summary>
    /// Passes an event on to the adventure's open streams. Call it after the event is committed, from inside the adventure's
    /// command, so streams see an adventure's events in id order.
    /// </summary>
    public void Publish(long adventureId, FeedEvent feedEvent)
    {
        lock (_lock)
        {
            if (!_subscriptions.TryGetValue(adventureId, out var set))
            {
                return;
            }
            foreach (var slow in set.Where(s => !s.Offer(feedEvent)).ToList())
            {
                slow.End();
                set.Remove(slow);
            }
        }
    }

    /// <summary>Ends every stream of the adventure (it was deleted).</summary>
    public void CloseAdventure(long adventureId)
    {
        lock (_lock)
        {
            if (_subscriptions.Remove(adventureId, out var set))
            {
                foreach (var subscription in set)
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
            foreach (var subscription in _subscriptions.Values.SelectMany(s => s))
            {
                subscription.End();
            }
            _subscriptions.Clear();
        }
    }

    private void Remove(Subscription subscription)
    {
        lock (_lock)
        {
            if (_subscriptions.TryGetValue(subscription.AdventureId, out var set) && set.Remove(subscription) && set.Count == 0)
            {
                _subscriptions.Remove(subscription.AdventureId);
            }
        }
    }

    /// <summary>One open stream's inbox. Its reader completes when the hub ends the stream.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly FeedHub _hub;
        private readonly Channel<FeedEvent> _channel = Channel.CreateBounded<FeedEvent>(
            new BoundedChannelOptions(Backlog) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        internal Subscription(FeedHub hub, long adventureId)
        {
            _hub = hub;
            AdventureId = adventureId;
        }

        public long AdventureId { get; }

        public ChannelReader<FeedEvent> Events => _channel.Reader;

        internal bool Offer(FeedEvent feedEvent) => _channel.Writer.TryWrite(feedEvent);

        internal void End() => _channel.Writer.TryComplete();

        public void Dispose()
        {
            End();
            _hub.Remove(this);
        }
    }
}
