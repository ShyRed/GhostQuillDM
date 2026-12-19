using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace GhostQuillDM.Tests;

/// <summary>When adventure streams end: deleted adventures, users who lose access, server shutdown (ADR-0013).</summary>
public sealed class FeedLifecycleTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(5);

    // A short keep-alive, so access re-checks happen within the test's patience.
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:FeedKeepAlive"] = "00:00:00.1" });

    public void Dispose() => _app.Dispose();

    private async Task<(long Id, HttpClient Admin, HttpClient Alice, HttpClient Bob, Me BobMe)> Table()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await AdventureApi.AddPlayer(alice, adventure.Id, bob, bobMe);
        return (adventure.Id, admin, alice, bob, bobMe);
    }

    private static async Task Post(HttpClient client, long id, string text) =>
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text })).StatusCode);

    [Fact]
    public async Task An_idle_stream_sends_keep_alives_without_an_event_id()
    {
        var (id, _, alice, _, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(alice, id);

        var first = (await stream.NextAsync(pings: true))!;
        var second = (await stream.NextAsync(pings: true))!;

        Assert.Equal(("ping", null), (first.Type, first.Id));
        Assert.Equal(("ping", null), (second.Type, second.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_an_adventure_ends_its_streams_and_reconnecting_gets_404(bool byAdmin)
    {
        var (id, admin, alice, bob, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(bob, id);

        var deleted = byAdmin ? await admin.DeleteAsync($"/api/admin/adventures/{id}") : await alice.DeleteAsync($"/api/adventures/{id}");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.True(await stream.EndsWithinAsync(Soon));
        await using var again = await FeedStream.OpenAsync(bob, id);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task A_player_taken_out_of_the_adventure_stops_receiving_events()
    {
        var (id, _, alice, bob, bobMe) = await Table();
        await using var bobStream = await FeedStream.OpenAsync(bob, id);
        await using var aliceStream = await FeedStream.OpenAsync(alice, id);

        // No kick exists yet (it comes with leaving and kicking); remove the player row as a kick will.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM adventure_players WHERE adventure_id = $id AND user_id = $user";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$user", bobMe.Id);
            command.ExecuteNonQuery();
        }

        Assert.True(await bobStream.EndsWithinAsync(Soon));
        await Post(alice, id, "still here");
        Assert.Equal("ooc", (await aliceStream.NextAsync())!.Type);
        await using var again = await FeedStream.OpenAsync(bob, id);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Theory]
    [InlineData("lock")]
    [InlineData("delete")]
    public async Task A_locked_or_deleted_user_stops_receiving_events(string action)
    {
        var (id, admin, _, bob, bobMe) = await Table();
        await using var stream = await FeedStream.OpenAsync(bob, id);

        var response = action == "lock"
            ? await admin.PostAsync($"/api/admin/users/{bobMe.Id}/lock", null)
            : await admin.DeleteAsync($"/api/admin/users/{bobMe.Id}");

        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        Assert.True(await stream.EndsWithinAsync(Soon));
        await using var again = await FeedStream.OpenAsync(bob, id);
        Assert.Equal(HttpStatusCode.Unauthorized, again.StatusCode);
    }

    [Fact]
    public async Task Stopping_the_server_ends_open_streams_so_shutdown_does_not_wait_for_them()
    {
        var (id, _, alice, _, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(alice, id);

        _app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        Assert.True(await stream.EndsWithinAsync(Soon));
    }
}
