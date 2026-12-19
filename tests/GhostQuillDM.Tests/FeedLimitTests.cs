using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>Limits that keep one user from flooding an adventure or the server: OOC rate, open streams (spec §5, §8).</summary>
public sealed class FeedLimitTests : IDisposable
{
    private readonly TestApp _app = new(settings: new Dictionary<string, string>
    {
        ["GhostQuill:OocMessagesPerMinute"] = "3",
        ["GhostQuill:MaxStreamsPerUser"] = "2",
        // A closed client is noticed at the next write; keep-alives make that quick.
        ["GhostQuill:FeedKeepAlive"] = "00:00:00.1",
    });

    public void Dispose() => _app.Dispose();

    private async Task<(long Id, HttpClient Alice, HttpClient Bob)> Table()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await AdventureApi.AddPlayer(alice, adventure.Id, bob, bobMe);
        return (adventure.Id, alice, bob);
    }

    [Fact]
    public async Task Ooc_messages_are_rate_limited_per_user()
    {
        var (id, alice, bob) = await Table();

        var alices = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            alices.Add((await alice.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text = $"spam {i}" })).StatusCode);
        }
        var bobs = await bob.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text = "hi" });

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.TooManyRequests], alices);
        Assert.Equal(HttpStatusCode.Created, bobs.StatusCode);
    }

    [Fact]
    public async Task A_user_may_hold_only_a_few_streams_at_once_and_gets_a_place_back_when_one_closes()
    {
        var (id, alice, bob) = await Table();
        var first = await FeedStream.OpenAsync(alice, id);
        await using var second = await FeedStream.OpenAsync(alice, id);

        await using (var third = await FeedStream.OpenAsync(alice, id))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
            Assert.Equal("too_many_streams", await third.Response.ErrorCode());
        }
        await using (var bobs = await FeedStream.OpenAsync(bob, id))
        {
            Assert.Equal(HttpStatusCode.OK, bobs.StatusCode);
        }
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await first.DisposeAsync();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        HttpStatusCode again;
        do
        {
            await using var retry = await FeedStream.OpenAsync(alice, id);
            again = retry.StatusCode;
            if (again != HttpStatusCode.OK)
            {
                await Task.Delay(50);
            }
        }
        while (again != HttpStatusCode.OK && DateTime.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.OK, again);
    }
}
