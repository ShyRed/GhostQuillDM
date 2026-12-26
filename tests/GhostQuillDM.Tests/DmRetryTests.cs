using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// DM failures (#11, spec §5): a DM call that fails with a transient error is tried once more by itself, as a new attempt under a fresh
/// live key, so players see the stream restart cleanly; a second failure marks the turn failed, discards its partial text and leaves the
/// host a Retry. Deterministic failures and cancelled work are not retried.
/// </summary>
public sealed class DmRetryTests : IAsyncDisposable
{
    private readonly RecordingFinalHook _hook = new();
    private readonly TestApp _app;
    private Table? _table;

    /// <summary>The app's settings, read when it starts (with its first client): no reply goes silent long enough to stall, unless a test says so first.</summary>
    private readonly Dictionary<string, string> _settings = new()
    {
        ["GhostQuill:LlmIdleTimeout"] = "00:01:00",
        ["GhostQuill:LlmCallTimeout"] = "00:00:05",
        ["GhostQuill:LlmRetryDelay"] = "00:00:00.300",
    };

    public DmRetryTests() => _app = new TestApp(services: s => s.AddSingleton<ITurnFinalHook>(_hook), settings: _settings);

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>A started adventure in round 1's player phase, Bob's Mira has acted; the DM then answers with <paramref name="turns"/>.</summary>
    private async Task<Table> Round1(params Func<HttpContext, Task>[] turns)
    {
        var table = _table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply("The opening."), .. turns]));
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, "Mira acts.");
        return table;
    }

    /// <summary>The attempts at round <paramref name="round"/>'s DM turn as the event log holds them: (attempt, status, error, automatic retry).</summary>
    private List<(int Attempt, string Status, string? Error, bool AutoRetry)> Attempts(int round)
    {
        var attempts = new List<(int, string, string?, bool)>();
        for (var attempt = 1; ; attempt++)
        {
            var where = $"FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = {round} AND d.attempt = {attempt}";
            if (_app.Scalar($"SELECT COUNT(*) {where}") == 0)
            {
                return attempts;
            }
            attempts.Add((attempt, _app.Text($"SELECT d.status {where}")!, _app.Text($"SELECT d.error {where}"),
                _app.Scalar($"SELECT d.auto_retry {where}") == 1));
        }
    }

    [Theory]
    [MemberData(nameof(TransientFailures), MemberType = typeof(FakeLlmServer))]
    public async Task A_turn_that_fails_once_is_retried_by_itself_and_players_see_one_normal_turn(string how, string code)
    {
        _settings["GhostQuill:LlmIdleTimeout"] = IdleTimeoutFor(how);
        var table = await Round1(Failing(how), Reply("Second ", "try."));
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (retrying, before) = await bob.UntilAsync("dm_turn_retrying");
        var (turn, between) = await bob.UntilAsync("dm_turn");

        var retry = retrying.Data<DmTurnRetryingRow>();
        Assert.Equal((1, 2, 1, code, false), (retry.Round, retry.Attempt, retry.FailedAttempt, retry.Error, retry.Regeneration));
        Assert.NotNull(retrying.Id);
        // The failed attempt's live text, if any, is never seen again; the retry streams under its own live key.
        Assert.All(before.Where(e => e.Type is "dm_turn_snapshot" or "dm_turn_delta"), e => Assert.Equal(1, e.Data<DmTurnLiveRow>().Attempt));
        Assert.All(between.Where(e => e.Type is "dm_turn_snapshot" or "dm_turn_delta"), e => Assert.Equal(2, e.Data<DmTurnLiveRow>().Attempt));
        Assert.DoesNotContain(before.Concat(between), e => e.Type == "dm_turn_failed");
        var finished = turn.Data<DmTurnRow>();
        Assert.Equal((1, 2, "Second try.", "generated", true), (finished.Round, finished.Attempt, finished.Text, finished.Kind, finished.AutoRetry));
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal([(1, "failed", code, false), (2, "done", null, true)], Attempts(1));
        Assert.Equal(4, table.Llm.Requests.Count);
    }

    [Theory]
    [MemberData(nameof(TransientFailures), MemberType = typeof(FakeLlmServer))]
    public async Task A_turn_that_fails_twice_is_marked_failed_without_its_partial_text_and_the_host_can_retry_it(string how, string code)
    {
        _settings["GhostQuill:LlmIdleTimeout"] = IdleTimeoutFor(how);
        var table = await Round1(Failing(how), Failing(how), Reply("Third time lucky."));
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (failed, before) = await bob.UntilAsync("dm_turn_failed");

        Assert.Equal((1, 2, code, false, true), (failed.Data<DmTurnFailedRow>().Round, failed.Data<DmTurnFailedRow>().Attempt, failed.Data<DmTurnFailedRow>().Error,
            failed.Data<DmTurnFailedRow>().Regeneration, failed.Data<DmTurnFailedRow>().AutoRetry));
        Assert.Equal(2, before.Single(e => e.Type == "dm_turn_retrying").Data<DmTurnRetryingRow>().Attempt);
        Assert.DoesNotContain(before, e => e.Type == "dm_turn" && e.Data<DmTurnRow>().Round == 1);
        Assert.Equal([(1, "failed", code, false), (2, "failed", code, true)], Attempts(1));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'failed' AND text <> ''"));
        var view = await table.Round(table.Bob);
        Assert.Equal((1, "failed", code), (view.Round, view.Phase, view.Error));
        // A stream that connects now gets no snapshot of either attempt's partial text.
        await using (var late = await table.Stream(table.Alice))
        {
            await late.UntilAsync("dm_turn_failed");
            Assert.True(await late.QuietForAsync(TimeSpan.FromMilliseconds(200)));
        }

        // Only the host retries: a new attempt at the same round, with the same actions.
        var player = await table.ForceTurn(table.Bob);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (again, _) = await bob.UntilAsync("dm_turn_started");
        Assert.Equal((3, "Mira acts."), (again.Data<DmTurnStartedRow>().Attempt, again.Data<DmTurnStartedRow>().Actions.Single(a => a.CharacterName == "Mira").Text));
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((3, "Third time lucky.", false), (turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text, turn.Data<DmTurnRow>().AutoRetry));
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal([(1, "failed", code, false), (2, "failed", code, true), (3, "done", null, false)], Attempts(1));
    }

    [Theory]
    [MemberData(nameof(DeterministicFailures), MemberType = typeof(FakeLlmServer))]
    public async Task A_deterministic_failure_is_not_retried(string how, string code)
    {
        _settings["GhostQuill:LlmIdleTimeout"] = IdleTimeoutFor(how);
        var table = await Round1(Failing(how), Reply("Never asked for."));
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (failed, before) = await bob.UntilAsync("dm_turn_failed");

        Assert.Equal((1, code, false), (failed.Data<DmTurnFailedRow>().Attempt, failed.Data<DmTurnFailedRow>().Error, failed.Data<DmTurnFailedRow>().AutoRetry));
        Assert.DoesNotContain(before, e => e.Type == "dm_turn_retrying");
        Assert.Equal([(1, "failed", code, false)], Attempts(1));
        Assert.Equal(3, table.Llm.Requests.Count);
    }

    [Theory]
    [InlineData(503, null, 300)]
    [InlineData(429, null, 300)]
    [InlineData(429, "1", 1000)]
    [InlineData(503, "1", 1000)]
    [InlineData(503, "soon", 300)]
    public async Task A_busy_provider_is_retried_after_the_wait_it_asked_for_or_a_default_one(int status, string? retryAfter, int waitMs)
    {
        var table = await Round1(HttpError(status, """{"error":{"message":"busy"}}""", retryAfter), Reply("After the wait."));

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");

        var requests = table.Llm.Requests;
        Assert.Equal(4, requests.Count);
        Assert.True(requests[3].At - requests[2].At >= TimeSpan.FromMilliseconds(waitMs - 20),
            $"The retry came {(requests[3].At - requests[2].At).TotalMilliseconds} ms after the failure.");
        Assert.Equal("After the wait.", table.TurnText(1));
    }

    [Fact]
    public void The_wait_before_a_retry_honours_retry_after_for_429_and_503_only_and_at_most_a_minute()
    {
        var fallback = TimeSpan.FromSeconds(5);
        static LlmException Http(int status, TimeSpan? retryAfter = null) => new(LlmErrors.HttpError, "x", status) { RetryAfter = retryAfter };

        Assert.Equal(fallback, LlmFailures.RetryDelay(Http(429), fallback));
        Assert.Equal(TimeSpan.FromSeconds(12), LlmFailures.RetryDelay(Http(503, TimeSpan.FromSeconds(12)), fallback));
        Assert.Equal(TimeSpan.FromSeconds(60), LlmFailures.RetryDelay(Http(429, TimeSpan.FromHours(1)), fallback));
        Assert.Equal(TimeSpan.Zero, LlmFailures.RetryDelay(Http(500, TimeSpan.FromSeconds(12)), fallback));
        Assert.Equal(TimeSpan.Zero, LlmFailures.RetryDelay(new LlmException(LlmErrors.ConnectionLost, "x"), fallback));
    }

    [Fact]
    public async Task A_turn_whose_first_attempt_was_under_way_at_the_pause_is_retried_while_paused()
    {
        // Paused while attempt 1 streams; it then fails, and its automatic retry starts and finishes while Paused: pausing never stops a
        // turn that was under way.
        var gate = new TaskCompletionSource();
        var table = await Round1(Stream(Delta("Begun before the pause "), gate.Task, StreamError("model crashed")), Reply("Retried while paused."));
        await using var bob = await table.Stream(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bob.UntilAsync("dm_turn_delta");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        gate.SetResult();

        var (retrying, _) = await bob.UntilAsync("dm_turn_retrying");
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal(2, retrying.Data<DmTurnRetryingRow>().Attempt);
        Assert.Equal((2, "Retried while paused.", true), (turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text, turn.Data<DmTurnRow>().AutoRetry));
        Assert.Equal("paused", (await table.Adventure()).State);
        Assert.Equal(4, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task A_context_too_small_for_the_prompt_is_not_retried()
    {
        var table = await Round1(Reply("Never asked for."));
        await PlayerPhaseTests.SetContextSize(table, 1024);
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (failed, before) = await bob.UntilAsync("dm_turn_failed");

        Assert.Equal((1, "context_too_small"), (failed.Data<DmTurnFailedRow>().Attempt, failed.Data<DmTurnFailedRow>().Error));
        Assert.DoesNotContain(before, e => e.Type == "dm_turn_retrying");
        Assert.Equal([(1, "failed", "context_too_small", false)], Attempts(1));
        Assert.Equal(2, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task Finishing_the_adventure_during_the_retry_stops_it_and_records_nothing_more()
    {
        var aborted = new TaskCompletionSource();
        var table = await Round1(Failing("http_500"), NoticeAbort(aborted, StreamThenStall(Delta("Half of the retry "))));
        await using var bob = await table.Stream(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bob.UntilAsync("dm_turn_retrying");
        var (delta, _) = await bob.UntilAsync("dm_turn_delta");
        Assert.Equal(2, delta.Data<DmTurnLiveRow>().Attempt);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var (state, before) = await bob.UntilAsync("adventure_state");
        Assert.Equal("finished", state.Data<AdventureStateRow>().State);
        Assert.DoesNotContain(before, e => e.Type is "dm_turn" or "dm_turn_retrying");
        // The finish settles the dropped retry explicitly, so every browser, live or replaying, drops its "starting over" note.
        var dropped = before.Single(e => e.Type == "dm_turn_failed").Data<DmTurnFailedRow>();
        Assert.Equal((2, "adventure_finished", true), (dropped.Attempt, dropped.Error, dropped.AutoRetry));
        // The finish recorded the dropped retry; the turn before it (the opening) became final, the failed round did not.
        Assert.Equal([(1, "failed", "http_error", false), (2, "failed", "adventure_finished", true)], Attempts(1));
        Assert.True(await bob.QuietForAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal(4, table.Llm.Requests.Count);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM rounds WHERE number = 1 AND final_dm_turn_id IS NOT NULL"));
    }

    [Fact]
    public async Task Deleting_the_adventure_during_the_retry_stops_it_and_leaves_nothing_behind()
    {
        var aborted = new TaskCompletionSource();
        var table = await Round1(Failing("http_500"), NoticeAbort(aborted, StreamThenStall(Delta("Half of the retry "))));
        await using var bob = await table.Stream(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bob.UntilAsync("dm_turn_retrying");
        await bob.UntilAsync("dm_turn_delta");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.GetAsync($"/api/adventures/{table.Id}")).StatusCode);
        await PlayEvents.WaitUntilAsync(() => _app.Count("dm_turns") == 0, "the adventure's event log to go with it");
        Assert.Equal(4, table.Llm.Requests.Count);
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("delete")]
    public async Task A_retry_whose_attempt_a_finish_or_delete_settled_first_adds_no_attempt(string how)
    {
        // The race between the failed call and the retry's command: the finish or delete runs first, so the retry finds nothing to retry.
        var table = await Round1(StreamThenStall(Delta("Stalled ")));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 3, "round 1's request");
        var job = new TurnJob(table.Id, _app.Scalar("SELECT d.id FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1"),
            _app.Scalar("SELECT id FROM rounds WHERE number = 1"), 1, 1);
        var settled = how == "finish" ? await table.Lifecycle("finish") : await table.Alice.DeleteAsync($"/api/adventures/{table.Id}");
        Assert.True(settled.IsSuccessStatusCode);

        var (next, appended) = await _app.Services.GetRequiredService<TurnStore>().RetryTurnAsync(job, "http_error", DateTimeOffset.UtcNow);

        Assert.Equal((null, null), (next, appended));
        Assert.Equal(how == "finish" ? 1 : 0, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1"));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE auto_retry = 1"));
    }

    [Fact]
    public async Task A_retry_cut_short_by_a_restart_is_recorded_as_interrupted_and_the_host_can_retry()
    {
        var directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        var retryArrived = new TaskCompletionSource();
        Func<HttpContext, Task> hang = async context =>
        {
            retryArrived.TrySetResult();
            await StreamThenStall(Delta("Half of the retry "))(context);
        };
        long id;
        await using (var llm = await FakeLlmServer.StartAsync(Sequence(Reply("The bible."), Reply("The opening."), Failing("http_500"), hang)))
        {
            using var before = new TestApp(dataDirectory: directory);
            await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
            id = table.Id;
            await table.StartOk();
            await table.WaitForPhaseAsync(1, "players");
            await table.ActOk(table.Bob, 1, "Mira acts.");
            await retryArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await using var again = await FakeLlmServer.StartAsync(Reply("After the restart."));
        using (var after = new TestApp(dataDirectory: directory))
        {
            var alice = after.Browser();
            (await alice.Login("alice")).EnsureSuccessStatusCode();
            await using var feed = await FeedStream.OpenAsync(alice, id);
            var (retrying, _) = await feed.UntilAsync("dm_turn_retrying");
            var (failed, between) = await feed.UntilAsync("dm_turn_failed");

            Assert.Equal(2, retrying.Data<DmTurnRetryingRow>().Attempt);
            Assert.Equal((2, "interrupted", true), (failed.Data<DmTurnFailedRow>().Attempt, failed.Data<DmTurnFailedRow>().Error, failed.Data<DmTurnFailedRow>().AutoRetry));
            Assert.DoesNotContain(between, e => e.Type is "dm_turn_snapshot" or "dm_turn_delta");
            Assert.Equal(0, after.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'"));
            Assert.Equal("failed", (await alice.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!.Phase);

            var admin = after.Browser();
            (await admin.Login("admin")).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{after.Scalar("SELECT id FROM providers")}", new
            {
                name = "fake", baseUrl = again.BaseUrl, narrationModel = "fake-7b", maxParallel = 2,
            })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await alice.PostAsJsonAsync($"/api/adventures/{id}/turn", new { round = 1 })).StatusCode);
            var (turn, _) = await feed.UntilAsync("dm_turn");
            Assert.Equal((3, "After the restart."), (turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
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

    [Fact]
    public async Task The_host_cannot_retry_while_paused_and_can_once_resumed()
    {
        var table = await Round1(Failing("http_500"), Failing("http_500"), Reply("After the break."));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(1, "failed");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);

        var paused = await table.ForceTurn();

        Assert.Equal((HttpStatusCode.Conflict, "not_active"), (paused.StatusCode, await paused.ErrorCode()));
        Assert.Equal(2, Attempts(1).Count);
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal("After the break.", table.TurnText(1));
    }

    [Fact]
    public async Task An_automatic_retry_under_way_when_the_host_pauses_finishes_and_is_recorded_while_paused()
    {
        var gate = new TaskCompletionSource();
        var table = await Round1(Failing("http_500"), Stream(Delta("Written "), gate.Task, Delta("while paused."), Finish(), "[DONE]"));
        await using var bob = await table.Stream(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bob.UntilAsync("dm_turn_retrying");
        await bob.UntilAsync("dm_turn_delta");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        gate.SetResult();

        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((2, "Written while paused."), (turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
        Assert.Equal("paused", (await table.Adventure()).State);
    }

    /// <summary>Like <see cref="Round1"/>, with round 1's DM turn ("Round one.") written and round 2 open; then the DM answers with <paramref name="turns"/>.</summary>
    private async Task<Table> Round1Written(params Func<HttpContext, Task>[] turns)
    {
        var table = await Round1([Reply("Round one."), .. turns]);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        return table;
    }

    [Fact]
    public async Task A_regeneration_that_fails_once_is_retried_by_itself_as_a_regeneration()
    {
        var table = await Round1Written(Failing("error_in_200_stream"), Reply("Rewritten."));
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        var (retrying, _) = await bob.UntilAsync("dm_turn_retrying");
        var (turn, between) = await bob.UntilAsync("dm_turn");

        var retry = retrying.Data<DmTurnRetryingRow>();
        Assert.Equal((3, 2, "provider_error", true), (retry.Attempt, retry.FailedAttempt, retry.Error, retry.Regeneration));
        Assert.DoesNotContain(between, e => e.Type == "dm_turn_failed");
        var finished = turn.Data<DmTurnRow>();
        Assert.Equal((3, "Rewritten.", "regenerated", true), (finished.Attempt, finished.Text, finished.Kind, finished.AutoRetry));
        Assert.Equal("Rewritten.", table.TurnText(1));
        Assert.Equal(new EditWindowRow(1, 3, "regenerated"), (await table.Round()).EditWindow);
    }

    [Fact]
    public async Task A_regeneration_that_fails_twice_keeps_the_previous_version_and_the_host_can_regenerate_again()
    {
        var table = await Round1Written(Failing("http_500"), Failing("cut_off"), Reply("Third version."));
        await using var bob = await table.Stream(table.Bob);

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        var (failed, _) = await bob.UntilAsync("dm_turn_failed");

        var failure = failed.Data<DmTurnFailedRow>();
        Assert.Equal((3, "connection_lost", true), (failure.Attempt, failure.Error, failure.Regeneration));
        Assert.Equal("Round one.", table.TurnText(1));
        Assert.Equal(new EditWindowRow(1, 1, "generated"), (await table.Round()).EditWindow);
        Assert.Equal([(1, "done", null, false), (2, "failed", "http_error", false), (3, "failed", "connection_lost", true)], Attempts(1));

        var player = await table.Regenerate(1, table.Bob);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((4, "Third version.", "regenerated"), (turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text, turn.Data<DmTurnRow>().Kind));
        Assert.Equal("Third version.", table.TurnText(1));
    }

    [Fact]
    public async Task A_failed_turn_never_becomes_final_and_no_turn_final_job_is_added_for_it()
    {
        // Round 1 fails twice; finishing the adventure makes its latest written turn final: the opening, never the failed round.
        var table = await Round1(Failing("http_500"), Failing("http_500"));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(1, "failed");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        Assert.Equal([0], _hook.Finals.Select(f => f.Round));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE round = 1"));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM rounds WHERE number = 1 AND final_dm_turn_id IS NOT NULL"));
    }

    [Fact]
    public async Task After_failed_attempts_only_the_attempt_that_is_the_turn_becomes_final()
    {
        // Round 1 is written on the automatic retry; regenerating it fails twice; round 2's first action makes it final.
        var table = await Round1(Failing("http_500"), Reply("Round one."), Failing("http_500"), Failing("http_500"));
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => Attempts(1).Count == 4 && Attempts(1)[3].Status == "failed", "the failed regeneration");

        await table.ActOk(table.Bob, 2, "Mira acts again.");

        await PlayEvents.WaitUntilAsync(() => _hook.Finals.Count == 2, "round 1's final hook");
        var final = _hook.Finals[1];
        Assert.Equal((1, 2, "Round one."), (final.Round, final.Attempt, final.Text));
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE round = 1 AND hook = 'recording'"));
    }

    [Fact]
    public async Task An_opening_that_fails_once_is_retried_by_itself_and_the_adventure_begins()
    {
        _settings["GhostQuill:LlmIdleTimeout"] = IdleTimeoutFor("stalls");
        var table = _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Failing("stalls"), Reply("The opening.")));
        await using var bob = await table.Stream(table.Bob);

        await table.StartOk();
        var (retrying, _) = await bob.UntilAsync("dm_turn_retrying");
        var (turn, _) = await bob.UntilAsync("dm_turn");

        Assert.Equal((0, 2, 1, "timeout"), (retrying.Data<DmTurnRetryingRow>().Round, retrying.Data<DmTurnRetryingRow>().Attempt,
            retrying.Data<DmTurnRetryingRow>().FailedAttempt, retrying.Data<DmTurnRetryingRow>().Error));
        Assert.Equal((0, 2, "The opening.", true), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text,
            turn.Data<DmTurnRow>().AutoRetry));
        Assert.Equal(("active", null), ((await table.Adventure()).State, (await table.Adventure()).StartFailure));
        Assert.Equal([(1, "failed", "timeout", false), (2, "done", null, true)], Attempts(0));
        await table.WaitForPhaseAsync(1, "players");
    }

    [Fact]
    public async Task An_opening_that_fails_twice_returns_the_adventure_to_setup()
    {
        var table = _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Failing("http_503"), Failing("empty"), Reply("The opening.")));

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("setup", new StartFailureRow("opening", "empty_reply")), (settled.State, settled.StartFailure));
        Assert.Equal([(1, "failed", "http_error", false), (2, "failed", "empty_reply", true)], Attempts(0));
        await table.StartOk();
        Assert.Equal("active", (await table.WaitForOpeningAsync()).State);
        Assert.Equal("The opening.", table.TurnText(0));
    }

    [Fact]
    public async Task A_bible_that_fails_once_is_retried_by_itself_and_the_adventure_begins()
    {
        var table = _table = await Table.CreateAsync(_app, Sequence(Failing("dropped_mid_stream"), Reply("The bible."), Reply("The opening.")));

        await table.StartOk();
        var settled = await table.WaitForOpeningAsync();

        Assert.Equal(("active", null), (settled.State, settled.StartFailure));
        Assert.Equal("The opening.", table.TurnText(0));
        Assert.Equal(3, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task A_bible_that_fails_twice_returns_the_adventure_to_setup_and_one_that_fails_deterministically_is_not_retried()
    {
        var table = _table = await Table.CreateAsync(_app, Sequence(Failing("http_429"), Failing("refused"), Failing("http_401")));

        await table.StartOk();
        Assert.Equal(("setup", new StartFailureRow("bible", "connection_failed")), ((await table.WaitForOpeningAsync()).State, (await table.Adventure()).StartFailure));
        Assert.Equal(2, table.Llm.Requests.Count);

        await table.StartOk();
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count == 3, "the second start's bible request");
        Assert.Equal(new StartFailureRow("bible", "http_error"), (await table.WaitForOpeningAsync()).StartFailure);
        Assert.Equal(3, table.Llm.Requests.Count);
    }
}
