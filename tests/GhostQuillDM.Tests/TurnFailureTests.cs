using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// A DM turn after the opening that fails (#9, ADR-0015): the failed attempt is recorded with its error code, its streamed text is
/// discarded, everyone sees the round as failed, and the host can start the turn again. Automatic retries are #11's.
/// </summary>
public sealed class TurnFailureTests : IAsyncDisposable
{
    private readonly TestApp _app = new(settings: new Dictionary<string, string>
    {
        ["GhostQuill:LlmIdleTimeout"] = "00:00:01",
        ["GhostQuill:LlmCallTimeout"] = "00:00:03",
    });
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    public static TheoryData<string, string> Failures() => new()
    {
        { "http_500", "http_error" },
        { "error_in_200_stream", "provider_error" },
        { "cut_off", "connection_lost" },
        { "stalls", "timeout" },
        { "empty", "empty_reply" },
    };

    private static Func<HttpContext, Task> Failing(string how) => how switch
    {
        "http_500" => HttpError(500, """{"error":{"message":"model not loaded"}}"""),
        "error_in_200_stream" => Stream(Delta("Partial "), StreamError("context size exceeded")),
        "cut_off" => Stream(Delta("Partial ")),
        "stalls" => StreamThenStall(Delta("Partial ")),
        "empty" => Stream(Finish(), "[DONE]"),
        _ => throw new ArgumentOutOfRangeException(nameof(how)),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_turn_is_recorded_with_its_error_everyone_sees_the_round_failed_and_the_host_can_start_it_again(string how, string code)
    {
        var table = _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The opening."), Failing(how), Reply("Second try.")));
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await using var bob = await table.Stream(table.Bob);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.ActOk(table.Bob, 1, "Mira acts, edited.");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (failed, before) = await bob.UntilAsync("dm_turn_failed");

        var failure = failed.Data<DmTurnFailedRow>();
        Assert.Equal((1, 1, code), (failure.Round, failure.Attempt, failure.Error));
        Assert.NotNull(failed.Id);
        Assert.DoesNotContain(before, e => e.Type == "dm_turn" && e.Data<DmTurnRow>().Round == 1);
        var view = await table.Round(table.Bob);
        Assert.Equal((1, "failed", code), (view.Round, view.Phase, view.Error));
        Assert.Equal(code, _app.Text("SELECT error FROM dm_turns WHERE status = 'failed' AND text = ''"));
        Assert.Equal("active", (await table.Adventure()).State);
        var tooLate = await table.Act(table.Bob, 1, "Again?");
        Assert.Equal((HttpStatusCode.Conflict, "dm_turn_started"), (tooLate.StatusCode, await tooLate.ErrorCode()));

        // A new stream gets no snapshot of the discarded text.
        await using (var late = await table.Stream(table.Alice))
        {
            await late.UntilAsync("dm_turn_failed");
            Assert.True(await late.QuietForAsync(TimeSpan.FromMilliseconds(200)));
        }

        // The host starts it again: a second attempt at the same round, with the same actions; the failed one stays in the log.
        var player = await table.ForceTurn(table.Bob);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (again, _) = await bob.UntilAsync("dm_turn_started");
        var reveal = again.Data<DmTurnStartedRow>();
        Assert.Equal((2, "Mira acts, edited."), (reveal.Attempt, reveal.Actions.Single(a => a.CharacterName == "Mira").Text));
        Assert.True(reveal.Actions.Single(a => a.CharacterName == "Corin").HoldingBack);
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((1, 2, "Second try."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        await table.WaitForPhaseAsync(2, "players");
        // Mira's action and Corin holding back, recorded once; the opening and two attempts at round 1.
        Assert.Equal(2, _app.Count("actions"));
        Assert.Equal(3, _app.Count("dm_turns"));
    }

    [Fact]
    public async Task A_turn_cut_short_by_a_restart_is_recorded_as_interrupted_and_the_host_can_start_it_again()
    {
        var directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        var requestArrived = new TaskCompletionSource();
        Func<HttpContext, Task> hang = async context =>
        {
            requestArrived.TrySetResult();
            await StreamThenStall(Delta("Partial "))(context);
        };
        long id;
        await using (var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply("The opening."), hang)))
        {
            using var before = new TestApp(dataDirectory: directory);
            await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
            id = table.Id;
            await table.StartOk();
            await table.WaitForPhaseAsync(1, "players");
            await table.ActOk(table.Bob, 1, "Mira acts.");
            await requestArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await using var again = await FakeLlmServer.StartAsync(Reply("After the restart."));
        using (var after = new TestApp(dataDirectory: directory))
        {
            var alice = after.Browser();
            (await alice.Login("alice")).EnsureSuccessStatusCode();
            var view = (await alice.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
            await using var feed = await FeedStream.OpenAsync(alice, id);
            var (failed, _) = await feed.UntilAsync("dm_turn_failed");

            Assert.Equal(("failed", "interrupted"), (view.Phase, view.Error));
            Assert.Equal("interrupted", failed.Data<DmTurnFailedRow>().Error);
            Assert.Equal("active", (await alice.GetAdventure(id)).State);
            Assert.Equal(0, after.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'"));

            var admin = after.Browser();
            (await admin.Login("admin")).EnsureSuccessStatusCode();
            var providerId = after.Scalar("SELECT id FROM providers");
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{providerId}", new
            {
                name = "fake", baseUrl = again.BaseUrl, narrationModel = "fake-7b", maxParallel = 2,
            })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await alice.PostAsJsonAsync($"/api/adventures/{id}/turn", new { round = 1 })).StatusCode);
            var (turn, _) = await feed.UntilAsync("dm_turn");
            Assert.Equal((1, 2, "After the restart."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        }
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }
}
