using GhostQuillDM.Feed;

namespace GhostQuillDM.Tests;

/// <summary>The in-memory fan-out behind adventure streams, tested without the web host.</summary>
public sealed class FeedHubTests
{
    private static FeedEvent Stored(long id) => new(id, "ooc", "{}");

    private static FeedEvent Delta(string key, string text) => new(0, "delta", text, key);

    private static FeedEvent Snapshot(string key, string text) => new(0, "snapshot", text, key);

    /// <summary>Everything queued for the subscription until the hub ends it (or 5 s pass).</summary>
    private static async Task<List<FeedEvent>> ReadToEnd(FeedHub.Subscription subscription)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var events = new List<FeedEvent>();
        while (await subscription.WaitToReadAsync(timeout.Token))
        {
            while (subscription.TryRead(out var e))
            {
                events.Add(e);
            }
        }
        return events;
    }

    private static List<FeedEvent> ReadQueued(FeedHub.Subscription subscription)
    {
        var events = new List<FeedEvent>();
        while (subscription.TryRead(out var e))
        {
            events.Add(e);
        }
        return events;
    }

    [Fact]
    public async Task A_stream_that_falls_too_far_behind_is_ended_after_what_it_already_has_so_its_client_replays()
    {
        var hub = new FeedHub();
        using var slow = hub.Subscribe(1);
        using var other = hub.Subscribe(2);

        for (var id = 1; id <= 300; id++)
        {
            hub.Publish(1, Stored(id));
        }
        hub.Publish(2, Stored(301));

        Assert.Equal(Enumerable.Range(1, 256).Select(i => (long)i), (await ReadToEnd(slow)).Select(e => e.Id));
        Assert.Equal([301L], ReadQueued(other).Select(e => e.Id));
    }

    [Fact]
    public async Task Live_deltas_do_not_count_toward_the_backlog_of_stored_events_but_have_their_own_limit()
    {
        var hub = new FeedHub();
        using var reader = hub.Subscribe(1);
        using var live = hub.StartLive(1, "turn:1", text => Snapshot("turn:1", text));

        for (var i = 0; i < 1000; i++)
        {
            hub.AppendLive(1, "turn:1", "x", Delta("turn:1", "x"));
        }
        hub.Publish(1, Stored(1));
        Assert.Equal(1001, ReadQueued(reader).Count);

        for (var i = 0; i <= FeedHub.LiveBacklog; i++)
        {
            hub.AppendLive(1, "turn:1", "y", Delta("turn:1", "y"));
        }
        Assert.Equal(FeedHub.LiveBacklog, (await ReadToEnd(reader)).Count);
    }

    [Fact]
    public void A_stream_subscribing_during_a_live_text_gets_its_snapshot_then_the_following_deltas_and_the_final_event()
    {
        var hub = new FeedHub();
        using var early = hub.Subscribe(1);
        using var live = hub.StartLive(1, "turn:7", text => Snapshot("turn:7", text));
        hub.AppendLive(1, "turn:7", "Once upon ", Delta("turn:7", "Once upon "));

        using var late = hub.Subscribe(1);
        hub.AppendLive(1, "turn:7", "a time", Delta("turn:7", "a time"));
        hub.Publish(1, new FeedEvent(9, "dm_turn", "Once upon a time.", "turn:7"));
        using var after = hub.Subscribe(1);
        hub.AppendLive(1, "turn:7", " ignored", Delta("turn:7", " ignored"));

        Assert.Equal(["delta:Once upon ", "delta:a time", "dm_turn:Once upon a time."], ReadQueued(early).Select(e => $"{e.Type}:{e.Data}"));
        Assert.Equal(["snapshot:Once upon ", "delta:a time", "dm_turn:Once upon a time."], ReadQueued(late).Select(e => $"{e.Type}:{e.Data}"));
        Assert.Empty(ReadQueued(after));
    }

    [Fact]
    public void A_live_text_ended_without_a_result_leaves_no_snapshot()
    {
        var hub = new FeedHub();
        using var live = hub.StartLive(1, "turn:2", text => Snapshot("turn:2", text));
        hub.AppendLive(1, "turn:2", "half a sent", Delta("turn:2", "half a sent"));

        hub.EndLive(1, "turn:2");
        using var subscriber = hub.Subscribe(1);

        Assert.Empty(ReadQueued(subscriber));
    }

    [Fact]
    public void Disposing_the_live_handle_ends_the_live_text_even_if_the_producer_never_finished()
    {
        var hub = new FeedHub();
        using (hub.StartLive(1, "turn:3:1", text => Snapshot("turn:3:1", text)))
        {
            hub.AppendLive(1, "turn:3:1", "Half", Delta("turn:3:1", "Half"));
            // The producer fails here, without publishing a result.
        }
        var rooms = hub.RoomCount;

        using var subscriber = hub.Subscribe(1);

        Assert.Equal(0, rooms);
        Assert.Empty(ReadQueued(subscriber));
    }

    [Fact]
    public void Disposing_the_handle_after_the_final_event_changes_nothing_for_the_next_attempt()
    {
        var hub = new FeedHub();
        IDisposable second;
        using (hub.StartLive(1, "turn:4:1", text => Snapshot("turn:4:1", text)))
        {
            hub.Publish(1, new FeedEvent(1, "dm_turn", "First.", "turn:4:1"));
            second = hub.StartLive(1, "turn:4:2", text => Snapshot("turn:4:2", text));
        }
        // The first attempt's handle is disposed now, while the second attempt runs.

        using (second)
        {
            hub.AppendLive(1, "turn:4:2", "Again", Delta("turn:4:2", "Again"));
            using var subscriber = hub.Subscribe(1);

            Assert.Equal(["snapshot:Again"], ReadQueued(subscriber).Select(e => $"{e.Type}:{e.Data}"));
        }
    }

    [Fact]
    public async Task A_deleted_adventure_takes_no_new_live_text_or_stream()
    {
        var hub = new FeedHub();
        hub.CloseAdventure(1);

        using var live = hub.StartLive(1, "turn:5:1", text => Snapshot("turn:5:1", text));
        hub.AppendLive(1, "turn:5:1", "x", Delta("turn:5:1", "x"));
        using var subscriber = hub.Subscribe(1);

        Assert.Empty(await ReadToEnd(subscriber));
        Assert.Equal(0, hub.RoomCount);
    }

    [Fact]
    public void A_live_text_without_news_for_too_long_is_dropped()
    {
        var clock = new ManualClock();
        var hub = new FeedHub(clock);
        using var live = hub.StartLive(1, "turn:6:1", text => Snapshot("turn:6:1", text));
        hub.AppendLive(1, "turn:6:1", "Still ", Delta("turn:6:1", "Still "));

        clock.Advance(FeedHub.LiveIdleLimit - TimeSpan.FromSeconds(1));
        using (var early = hub.Subscribe(1))
        {
            Assert.Single(ReadQueued(early));
        }
        clock.Advance(TimeSpan.FromSeconds(2));
        using var late = hub.Subscribe(1);

        Assert.Empty(ReadQueued(late));
    }

    [Fact]
    public void A_snapshot_that_throws_fails_only_that_subscription_and_leaves_nothing_behind()
    {
        var hub = new FeedHub();
        using var live = hub.StartLive(1, "turn:8:1", _ => throw new InvalidOperationException("broken producer"));

        Assert.Throws<InvalidOperationException>(() => hub.Subscribe(1));
        live.Dispose();

        Assert.Equal(0, hub.RoomCount);
    }

    [Fact]
    public async Task Subscribing_after_the_server_began_stopping_gets_an_ended_stream()
    {
        var hub = new FeedHub();
        hub.CloseAll();

        using var subscription = hub.Subscribe(1);

        Assert.Empty(await ReadToEnd(subscription));
    }
}

/// <summary>A clock that moves only when told to.</summary>
internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _now.UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public void Advance(TimeSpan by) => _now += by;
}
