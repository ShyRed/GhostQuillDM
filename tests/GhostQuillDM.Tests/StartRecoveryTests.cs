using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>A server that stops while an adventure is starting finds the start interrupted when it comes back (ADR-0010, ADR-0014).</summary>
public sealed class StartRecoveryTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    [Theory]
    [InlineData("bible")]
    [InlineData("opening")]
    public async Task A_start_cut_short_by_a_restart_returns_to_setup_as_interrupted(string stage)
    {
        var requestArrived = new TaskCompletionSource();
        Func<Microsoft.AspNetCore.Http.HttpContext, Task> hang = async context =>
        {
            requestArrived.TrySetResult();
            await StreamThenStall(Delta("Partial "))(context);
        };
        long id;
        await using (var llm = await FakeLlmServer.StartAsync(stage == "bible" ? hang : Sequence(Reply("The bible."), hang)))
        {
            using var before = new TestApp(dataDirectory: _directory);
            await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
            id = table.Id;
            await table.StartOk();
            await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        using var after = new TestApp(dataDirectory: _directory);
        var alice = after.Browser();
        (await alice.Login("alice")).EnsureSuccessStatusCode();
        var adventure = await alice.GetAdventure(id);
        await using var feed = await FeedStream.OpenAsync(alice, id);
        var events = await feed.NextAsync(2);

        Assert.Equal("setup", adventure.State);
        Assert.Equal(new StartFailureRow(stage, "interrupted"),
            (await alice.GetFromJsonAsync<StartedAdventure>($"/api/adventures/{id}"))!.StartFailure);
        Assert.Equal(new StartFailureRow(stage, "interrupted"), events[1].Data<AdventureStateRow>().Failure);
        Assert.Equal(0, after.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'"));
        Assert.Equal(0, after.Scalar("SELECT COUNT(*) FROM campaign_bibles WHERE status = 'pending'"));
    }
}
