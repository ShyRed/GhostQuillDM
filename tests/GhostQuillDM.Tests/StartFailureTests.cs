using System.Net;
using Microsoft.AspNetCore.Http;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// A start that fails (the bible or the opening narration) leaves the adventure in Setup with the error code, so the host can fix
/// the cause and start again; a failed opening's streamed text is discarded (spec §5, ADR-0014). Retries are #11's.
/// </summary>
public sealed class StartFailureTests : IAsyncDisposable
{
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:LlmIdleTimeout"] = "00:00:01" });
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    private async Task<Table> Table(Func<HttpContext, Task> script, string providerUrl = "") =>
        _table = await Infrastructure.Table.CreateAsync(_app, script, providerUrl: providerUrl);

    /// <summary>Scripted ways a provider fails, with the error code LlmClient reports for each.</summary>
    public static TheoryData<string, string> Failures() => new()
    {
        { "http_500", "http_error" },
        { "error_in_200_stream", "provider_error" },
        { "cut_off", "connection_lost" },
        { "not_a_stream", "malformed_stream" },
        { "stalls", "timeout" },
        { "empty", "empty_reply" },
    };

    private static Func<HttpContext, Task> Failing(string how) => how switch
    {
        "http_500" => HttpError(500, """{"error":{"message":"model not loaded"}}"""),
        "error_in_200_stream" => Stream(Delta("Partial "), StreamError("context size exceeded")),
        "cut_off" => Stream(Delta("Partial ")),
        "not_a_stream" => HttpError(200, """{"choices":[]}"""),
        "stalls" => StreamThenStall(Delta("Partial ")),
        "empty" => Stream(Finish(), "[DONE]"),
        _ => throw new ArgumentOutOfRangeException(nameof(how)),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_bible_returns_the_adventure_to_setup_with_the_error_and_the_host_can_start_again(string how, string code)
    {
        var table = await Table(Sequence(Failing(how), Reply("The bible."), Reply("The tide turns.")));
        await using var bob = await table.Stream(table.Bob);

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("bible", code)), (settled.State, settled.StartFailure));
        Assert.Equal(new StartFailureRow("bible", code), (await table.Adventure(table.Bob)).StartFailure);
        var (active, _) = await bob.UntilAsync("adventure_state");
        var (back, _) = await bob.UntilAsync("adventure_state");
        Assert.Equal("active", active.Data<AdventureStateRow>().State);
        Assert.Equal(("setup", new StartFailureRow("bible", code)), (back.Data<AdventureStateRow>().State, back.Data<AdventureStateRow>().Failure));
        Assert.Equal(0, _app.Count("rounds"));

        await table.StartOk();
        var (turn, _) = await bob.UntilAsync("dm_turn");

        Assert.Equal("The tide turns.", turn.Data<DmTurnRow>().Text);
        Assert.Null((await table.Adventure()).StartFailure);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_failed_opening_discards_its_streamed_text_keeps_the_failed_attempt_and_the_host_can_start_again(string how, string code)
    {
        var table = await Table(Sequence(Reply("The bible."), Failing(how), Reply("A second bible."), Reply("The tide turns.")));
        await using var bob = await table.Stream(table.Bob);

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("opening", code)), (settled.State, settled.StartFailure));
        var (back, before) = await bob.UntilAsync("adventure_state");
        if (back.Data<AdventureStateRow>().State == "active")
        {
            (back, before) = await bob.UntilAsync("adventure_state");
        }
        Assert.Equal(new StartFailureRow("opening", code), back.Data<AdventureStateRow>().Failure);
        Assert.DoesNotContain(before, e => e.Type == "dm_turn");
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'failed' AND text = ''"));
        Assert.Equal(code, _app.Text("SELECT error FROM dm_turns WHERE status = 'failed'"));

        // A new stream gets no snapshot of the discarded text, and the replay holds no DM turn.
        await using (var late = await table.Stream(table.Alice))
        {
            var replayed = await late.NextAsync(2);
            Assert.All(replayed, e => Assert.Equal("adventure_state", e.Type));
            Assert.True(await late.QuietForAsync(TimeSpan.FromMilliseconds(200)));
        }

        // Starting again generates a new bible and a second attempt at round 0; the failed attempt stays in the event log.
        await table.StartOk();
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((0, 2, "The tide turns."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        Assert.Equal(2, _app.Count("dm_turns"));
        Assert.Equal(1, _app.Count("rounds"));
    }

    [Fact]
    public async Task An_unreachable_provider_is_reported_as_connection_failed()
    {
        // Nothing listens on port 1.
        var table = await Table(Reply("unused"), providerUrl: "http://127.0.0.1:1/v1");

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("bible", "connection_failed")), (settled.State, settled.StartFailure));
    }

    [Fact]
    public async Task A_provider_deleted_after_the_start_is_reported_as_no_provider()
    {
        var gate = new TaskCompletionSource();
        var table = await Table(Sequence(Stream(gate.Task, Delta("The bible."), Finish(), "[DONE]")));
        await table.StartOk();
        // The bible's call is under way before the provider goes.
        while (table.Llm.Requests.Count == 0)
        {
            await Task.Delay(10);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/providers/{table.ProviderId}")).StatusCode);
        gate.SetResult();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("opening", "no_provider")), (settled.State, settled.StartFailure));
    }
}
