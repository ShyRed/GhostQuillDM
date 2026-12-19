using GhostQuillDM.Feed;

namespace GhostQuillDM.Tests;

/// <summary>The in-memory fan-out behind adventure streams, tested without the web host.</summary>
public sealed class FeedHubTests
{
    [Fact]
    public async Task A_stream_that_falls_too_far_behind_is_ended_after_what_it_already_has_so_its_client_replays()
    {
        var hub = new FeedHub();
        using var slow = hub.Subscribe(1);
        using var other = hub.Subscribe(2);

        for (var id = 1; id <= 300; id++)
        {
            hub.Publish(1, new FeedEvent(id, "ooc", "{}"));
        }
        hub.Publish(2, new FeedEvent(301, "ooc", "{}"));

        var received = new List<long>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var e in slow.Events.ReadAllAsync(timeout.Token))
        {
            received.Add(e.Id);
        }
        Assert.Equal(Enumerable.Range(1, 256).Select(i => (long)i), received);
        Assert.True(other.Events.TryRead(out var stillOpen));
        Assert.Equal(301, stillOpen.Id);
    }
}
