using System.Net;
using System.Net.Http.Json;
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

    private async Task<Table> Table(Func<HttpContext, Task> script, string providerUrl = "", int maxParallel = 2) =>
        _table = await Infrastructure.Table.CreateAsync(_app, script, providerUrl: providerUrl, maxParallel: maxParallel);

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
        var table = await Table(Sequence(Reply("The bible."), Failing(how), Reply("The tide turns.")));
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

        // Starting again keeps the finished bible and makes a second attempt at round 0; the failed attempt stays in the event log.
        await table.StartOk();
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((0, 2, "The tide turns."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        Assert.Equal(2, _app.Count("dm_turns"));
        // Round 0, and round 1, whose player phase the stored opening opened.
        Assert.Equal(2, _app.Count("rounds"));
        Assert.Equal(3, table.Llm.Requests.Count);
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
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count > 0, "the bible's request");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/providers/{table.ProviderId}")).StatusCode);
        gate.SetResult();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("opening", "no_provider")), (settled.State, settled.StartFailure));
    }

    [Fact]
    public async Task A_call_that_runs_past_its_time_cap_ends_as_timeout_and_returns_the_start_to_setup()
    {
        // A piece every 200 ms keeps the idle timeout (1 s) quiet; the call cap (3 s) ends it.
        var table = await Table(Endless(TimeSpan.FromMilliseconds(200)));

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("bible", "timeout")), (settled.State, settled.StartFailure));
    }

    [Fact]
    public async Task Starting_again_after_a_failed_opening_keeps_the_bible_with_the_hosts_edits()
    {
        var table = await Table(Sequence(Reply("The generated bible."), Failing("http_500"), Reply("The tide turns.")));
        await table.StartOk();
        Assert.Equal("setup", (await table.WaitForOpeningAsync()).State);

        var edited = await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = "EDITED-BIBLE: the king lives." });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        await table.StartOk();
        await table.WaitForOpeningAsync();

        var requests = table.Llm.Requests;
        Assert.Equal(3, requests.Count);
        Assert.Contains("EDITED-BIBLE", requests[2].Body.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Equal("EDITED-BIBLE: the king lives.", (await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible"))!.Text);
    }

    [Fact]
    public async Task Starting_again_after_a_failed_bible_generates_a_new_one()
    {
        var table = await Table(Sequence(Failing("http_500"), Reply("The second bible."), Reply("The tide turns.")));
        await table.StartOk();
        Assert.Equal("setup", (await table.WaitForOpeningAsync()).State);

        await table.StartOk();
        await table.WaitForOpeningAsync();

        Assert.Equal(3, table.Llm.Requests.Count);
        Assert.Equal("The second bible.", (await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible"))!.Text);
    }

    [Fact]
    public async Task Waiting_in_the_providers_queue_does_not_count_toward_the_call_time_cap()
    {
        // One call at a time: the admin's provider test holds the provider for 4.5 s, longer than the 3 s cap, then the start's
        // calls run quickly.
        var table = await Table(Sequence(Trickle(TimeSpan.FromSeconds(4.5), TimeSpan.FromMilliseconds(200)), Reply("The bible."), Reply("The tide turns.")),
            maxParallel: 1);
        var test = table.Admin.GetAsync($"/api/admin/providers/{table.ProviderId}/test-stream");
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count > 0, "the provider test's request");
        var started = DateTime.UtcNow;

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("active", null), (settled.State, settled.StartFailure));
        Assert.True(DateTime.UtcNow - started > TimeSpan.FromSeconds(3), "The start should have waited behind the provider test.");
        Assert.Equal(3, table.Llm.Requests.Count);
        (await test).Dispose();
    }

    [Fact]
    public async Task A_reply_cut_off_by_max_tokens_is_kept_and_marked_as_such()
    {
        var table = await Table(Sequence(Reply("The bible."), Stream(Delta("The tide tu"), Finish("length"), "[DONE]")));

        await table.StartOk();
        await table.WaitForOpeningAsync();

        Assert.Equal("The tide tu", _app.Text("SELECT text FROM dm_turns WHERE status = 'done'"));
        Assert.Equal("length", _app.Text("SELECT finish_reason FROM dm_turns"));
    }
}
