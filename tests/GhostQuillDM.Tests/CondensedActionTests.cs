using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Condensed actions (#23, spec §5, ADR-0016): an action longer than the DM reads is condensed in the background on the provider's
/// utility model; its author sees the condensed text and can edit either version until the DM turn starts; the DM prompt reads the
/// condensed text, the event log keeps the full one.
/// </summary>
public sealed class CondensedActionTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly List<Table> _tables = [];
    private TestApp _app = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>
    /// A started adventure in round 1's player phase: bob plays Mira, alice hosts and plays Corin. Condensing requests are answered by
    /// <paramref name="condense"/>, the DM's by the bible, the opening and then <paramref name="turns"/>.
    /// </summary>
    private async Task<Table> Playing(Func<HttpContext, Task> condense, Func<HttpContext, Task>[] turns, string? utilityModel = "fake-utility",
        string language = "en")
    {
        var dm = Sequence([Reply("SECRET-BIBLE"), Reply(Opening), .. turns]);
        var table = await Table.CreateAsync(_app, Route(Table.IsCondensing, condense, dm), language: language, utilityModel: utilityModel);
        _tables.Add(table);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>A text of about <paramref name="length"/> code points that starts and ends with markers and quotes some dialogue.</summary>
    private static string Long(string name, int length) =>
        $"{name}-BEGIN \"We sail at dawn,\" {name} says. " + new string('x', Math.Max(0, length - 60)) + $" {name}-END";

    /// <summary>
    /// A text longer than the whole prompt budget of the default context, so the DM could not read it whole even if every other action
    /// were short and the campaign bible tiny (the read limit assumes the opposite): without a condensed version the prompt cuts it.
    /// </summary>
    private static string TooLongToFit(string name) => Long(name, 19_900);

    private static async Task Refused(Task<HttpResponseMessage> request, HttpStatusCode status, string code)
    {
        var response = await request;
        Assert.Equal((status, code), (response.StatusCode, await response.ErrorCode()));
    }

    private static async Task<int> ReadLimit(Table table) => (await table.Round(table.Bob)).ActionReadLimit
        ?? throw new InvalidOperationException("No read limit during the player phase.");

    [Fact]
    public async Task A_long_action_is_condensed_in_the_background_on_the_utility_model_and_its_author_sees_what_the_dm_will_read()
    {
        var table = await Playing(Reply("MIRA-CONDENSED \"We sail at dawn,\" Mira says."), [Reply("Fine.")]);
        var limit = await ReadLimit(table);
        var full = Long("MIRA", limit + 500);

        var submitted = await table.ActOk(table.Bob, 1, full);
        var done = await table.WaitForCondensedAsync(table.Bob);

        Assert.Equal("pending", submitted.MyAction!.Condensed!.State);
        Assert.Equal(full, done.MyAction!.Text);
        Assert.Equal(("done", "MIRA-CONDENSED \"We sail at dawn,\" Mira says.", null), (done.MyAction.Condensed!.State, done.MyAction.Condensed.Text,
            done.MyAction.Condensed.Error));
        var request = Assert.Single(table.CondenseRequests);
        Assert.Equal("fake-utility", request.Body.GetProperty("model").GetString());
        var maxTokens = request.Body.GetProperty("max_tokens").GetInt32();
        Assert.InRange(maxTokens, limit / 4, limit);
        var messages = request.Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
        Assert.Contains("word for word", messages[0]);
        Assert.Contains("first person", messages[0]);
        Assert.Contains("Add nothing", messages[0]);
        Assert.Contains($"<action character=\"Mira\">\n{full}\n</action>", messages[^1]);

        // A short action needs no condensing and makes no LLM call.
        var shortOne = await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        Assert.Null(shortOne.MyAction!.Condensed);
        Assert.Single(table.CondenseRequests);
    }

    [Fact]
    public async Task Without_a_utility_model_the_narration_model_condenses_and_in_a_german_adventure_the_instructions_are_german()
    {
        var table = await Playing(Reply("MIRA-KURZ"), [Reply("Gut.")], utilityModel: null, language: "de");
        var full = Long("MIRA", await ReadLimit(table) + 300);

        await table.ActOk(table.Bob, 1, full);
        await table.WaitForCondensedAsync(table.Bob);

        var request = Assert.Single(table.CondenseRequests);
        Assert.Equal("fake-7b", request.Body.GetProperty("model").GetString());
        var messages = request.Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
        Assert.Contains("Wort für Wort", messages[0]);
        Assert.Contains("Verdichte diese Handlung", messages[^1]);
    }

    [Fact]
    public async Task The_dm_prompt_reads_the_condensed_text_while_the_event_log_and_the_story_keep_the_full_one_and_everyone_can_open_what_the_dm_read()
    {
        var table = await Playing(Reply("MIRA-CONDENSED sails at dawn."), [Reply("Waves.")]);
        await using var aliceStream = await table.Stream(table.Alice);
        var full = Long("MIRA", await ReadLimit(table) + 800);
        await table.ActOk(table.Bob, 1, full);
        await table.WaitForCondensedAsync(table.Bob);
        await Refused(table.CondensedOf(table.Alice, 1), HttpStatusCode.Conflict, "dm_turn_not_started");
        await Refused(table.CondensedOf(table.Bob, 1), HttpStatusCode.Conflict, "dm_turn_not_started");

        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");

        var prompt = table.DmMessages(2)[^1].Content;
        Assert.Contains("<action character=\"Mira\">\nMIRA-CONDENSED sails at dawn.\n</action>", prompt);
        Assert.DoesNotContain("MIRA-BEGIN", prompt);
        Assert.DoesNotContain("[…shortened]\n</action>", prompt);
        Assert.Contains("<action character=\"Corin\">\nCorin keeps watch.\n</action>", prompt);
        Assert.Equal(full, _app.Text("SELECT text FROM actions WHERE character_name = 'Mira'"));
        // The story reveals the full action, marked as condensed; everyone may open what the DM read.
        var (started, _) = await aliceStream.UntilAsync("dm_turn_started");
        var reveal = started.Data<DmTurnStartedRow>().Actions;
        Assert.Contains(reveal, a => a is { CharacterName: "Mira", Condensed: true } && a.Text == full);
        Assert.Contains(reveal, a => a is { CharacterName: "Corin", Condensed: false });
        Assert.DoesNotContain("MIRA-CONDENSED", started.Data);
        foreach (var who in new[] { table.Alice, table.Bob })
        {
            var opened = (await (await table.CondensedOf(who, 1)).Content.ReadFromJsonAsync<CondensedRoundRow>())!;
            var mira = Assert.Single(opened.Actions);
            Assert.Equal(("Mira", "done", "MIRA-CONDENSED sails at dawn."), (mira.CharacterName, mira.State, mira.Text));
        }
        var (outsider, _) = await _app.ActiveUser(table.Admin, "eve");
        Assert.Equal(HttpStatusCode.NotFound, (await table.CondensedOf(outsider, 1)).StatusCode);
    }

    [Fact]
    public async Task Until_the_dm_turn_starts_the_condensed_text_reaches_no_one_but_its_author_through_any_api_or_the_feed()
    {
        var table = await Playing(Reply("HIDDEN-CONDENSED-42"), [Reply("Later.")]);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Cass"));
        await using var aliceStream = await table.Stream(table.Alice);

        await table.ActOk(table.Bob, 1, Long("HIDDEN-FULL", await ReadLimit(table) + 300));
        var own = await table.WaitForCondensedAsync(table.Bob);
        Assert.Equal("HIDDEN-CONDENSED-42", own.MyAction!.Condensed!.Text);
        await aliceStream.UntilAsync("action_submitted");

        foreach (var other in new[] { table.Alice, carol })
        {
            foreach (var url in new[] { "round", "", "characters", "bible", "rounds/1/condensed" })
            {
                var body = await (await other.GetAsync($"/api/adventures/{table.Id}/{url}".TrimEnd('/'))).Content.ReadAsStringAsync();
                Assert.DoesNotContain("HIDDEN", body);
            }
            await using var replay = await table.Stream(other);
            var events = new List<SseEvent>();
            while (await replay.NextAsync(TimeSpan.FromMilliseconds(500)) is { } e)
            {
                events.Add(e);
                if (e.Type == "action_submitted")
                {
                    break;
                }
            }
            Assert.DoesNotContain(events, e => e.Data.Contains("HIDDEN", StringComparison.Ordinal));
        }
        Assert.True(await aliceStream.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task Editing_the_full_text_discards_the_condensed_text_stops_the_running_job_and_condenses_the_new_text()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing(Sequence(Reply("FIRST-CONDENSED"), NoticeAbort(aborted, Stream(Delta("STALE-"), never.Task, Finish(), "[DONE]")),
            Reply("THIRD-CONDENSED")), [Reply("Fine.")]);
        var limit = await ReadLimit(table);
        await table.ActOk(table.Bob, 1, Long("V1", limit + 100));
        Assert.Equal("FIRST-CONDENSED", (await table.WaitForCondensedAsync(table.Bob)).MyAction!.Condensed!.Text);

        var second = await table.ActOk(table.Bob, 1, Long("V2", limit + 200));
        Assert.Equal(("pending", null), (second.MyAction!.Condensed!.State, second.MyAction.Condensed.Text));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 2, "the second condense request");
        await table.ActOk(table.Bob, 1, Long("V3", limit + 300));

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var done = await table.WaitForCondensedAsync(table.Bob);
        Assert.Equal("THIRD-CONDENSED", done.MyAction!.Condensed!.Text);
        Assert.Contains("V3-BEGIN", table.CondenseRequests[2].Body.GetRawText());
        Assert.Equal(3, table.CondenseRequests.Count);
    }

    [Theory]
    [InlineData("before-the-edit")]
    [InlineData("after-the-edit")]
    public async Task A_condensed_result_of_an_earlier_text_is_never_recorded_over_a_newer_edit_and_never_read_by_the_dm(string arrives)
    {
        var release = new TaskCompletionSource();
        var table = await Playing(Sequence(Stream(Delta("STALE-CONDENSED"), release.Task, Finish(), "[DONE]"), Reply("FRESH-CONDENSED")),
            [Reply("Fine.")]);
        var queue = _app.Services.GetRequiredService<GhostQuillDM.Adventures.AdventureCommandQueue>();
        var limit = await ReadLimit(table);
        await table.ActOk(table.Bob, 1, Long("OLD", limit + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the first condense request");

        // The adventure's commands are held, so the first job's result can only be recorded after the edit that makes it stale.
        var hold = new TaskCompletionSource();
        var held = queue.RunAsync(table.Id, () => hold.Task);
        Task<HttpResponseMessage> edit;
        if (arrives == "before-the-edit")
        {
            // The old reply is complete and its record waits in the queue, ahead of the edit: recorded, then discarded by the edit.
            release.SetResult();
            await Task.Delay(300);
            edit = table.Act(table.Bob, 1, Long("NEW", limit + 200));
        }
        else
        {
            // The edit waits in the queue first; the old reply completes behind it and its record finds a newer version.
            edit = table.Act(table.Bob, 1, Long("NEW", limit + 200));
            await Task.Delay(300);
            release.SetResult();
        }
        await Task.Delay(300);
        hold.SetResult();
        await held;
        Assert.Equal(HttpStatusCode.OK, (await edit).StatusCode);

        var done = await table.WaitForCondensedAsync(table.Bob);
        Assert.Equal("FRESH-CONDENSED", done.MyAction!.Condensed!.Text);
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");
        var prompt = table.DmMessages(2)[^1].Content;
        Assert.Contains("FRESH-CONDENSED", prompt);
        Assert.DoesNotContain("STALE", prompt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_turn_forced_while_the_newest_text_is_condensed_waits_for_it_and_never_reads_the_condensed_text_of_an_earlier_one(bool succeeds)
    {
        var release = new TaskCompletionSource();
        var second = succeeds
            ? Stream(Delta("FRESH-CONDENSED"), release.Task, Finish(), "[DONE]")
            : Stream(Delta("half"), release.Task, StreamError("model crashed"));
        var table = await Playing(Sequence(Reply("STALE-CONDENSED"), second), [Reply("Waves.")]);
        await using var bobStream = await table.Stream(table.Bob);
        var limit = await ReadLimit(table);
        await table.ActOk(table.Bob, 1, Long("OLD", limit + 100));
        await table.WaitForCondensedAsync(table.Bob);
        var newest = TooLongToFit("NEW");
        await table.ActOk(table.Bob, 1, newest);
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 2, "the second condense request");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await bobStream.UntilAsync("dm_turn_started");
        // The turn waits: no DM request until condensing has settled.
        await Task.Delay(300);
        Assert.Equal(2, table.DmRequests.Count);
        release.SetResult();
        await table.WaitForPhaseAsync(2, "players");

        var prompt = table.DmMessages(2)[^1].Content;
        Assert.DoesNotContain("STALE", prompt);
        if (succeeds)
        {
            Assert.Contains("<action character=\"Mira\">\nFRESH-CONDENSED\n</action>", prompt);
        }
        else
        {
            Assert.Contains("NEW-BEGIN", prompt);
            Assert.Contains("[…shortened]\n</action>", prompt);
        }
        // What the DM read is on record, settled after the turn started.
        var opened = (await (await table.CondensedOf(table.Alice, 1)).Content.ReadFromJsonAsync<CondensedRoundRow>())!;
        Assert.Equal(succeeds ? ("done", "FRESH-CONDENSED", null) : ("failed", null, "provider_error"),
            (opened.Actions[0].State, opened.Actions[0].Text, opened.Actions[0].Error));
    }

    [Fact]
    public async Task The_author_can_write_the_condensed_text_which_is_never_condensed_again_must_fit_the_limit_and_is_what_the_dm_reads()
    {
        var release = new TaskCompletionSource();
        var table = await Playing(Stream(Delta("MODEL-CONDENSED"), release.Task, Finish(), "[DONE]"), [Reply("Waves.")]);
        var limit = await ReadLimit(table);
        var full = Long("MIRA", limit + 200);
        await Refused(table.Condense(table.Bob, 1, "Too early."), HttpStatusCode.Conflict, "action_not_condensed");
        await table.ActOk(table.Bob, 1, "Short enough.");
        await Refused(table.Condense(table.Bob, 1, "Nothing to condense."), HttpStatusCode.Conflict, "action_not_condensed");
        await table.ActOk(table.Bob, 1, full);
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        // While the model is still at work, the author's own version wins and the model's result is dropped.
        var tooLong = await table.Condense(table.Bob, 1, new string('y', limit + 1));
        var tooLongBody = (await tooLong.Content.ReadFromJsonAsync<LimitErrorBody>())!;
        Assert.Equal((HttpStatusCode.BadRequest, "condensed_too_long", limit), (tooLong.StatusCode, tooLongBody.Error, tooLongBody.Limit));
        await Refused(table.Condense(table.Bob, 1, "  "), HttpStatusCode.BadRequest, "invalid_action");
        await Refused(table.Condense(table.Bob, 2, "Wrong round."), HttpStatusCode.BadRequest, "invalid_round");
        var written = await table.Condense(table.Bob, 1, "AUTHOR-CONDENSED: Mira sails at dawn.");
        Assert.Equal(HttpStatusCode.OK, written.StatusCode);
        var writtenView = (await written.Content.ReadFromJsonAsync<RoundRow>())!;
        Assert.Equal(("author", "AUTHOR-CONDENSED: Mira sails at dawn."), (writtenView.MyAction!.Condensed!.State, writtenView.MyAction.Condensed.Text));
        release.SetResult();
        await Task.Delay(300);
        Assert.Equal("author", (await table.Round(table.Bob)).MyAction!.Condensed!.State);

        // Saving the same full text again keeps the author's version; nothing is condensed again.
        await table.ActOk(table.Bob, 1, full);
        Assert.Equal("AUTHOR-CONDENSED: Mira sails at dawn.", (await table.Round(table.Bob)).MyAction!.Condensed!.Text);
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Contains("<action character=\"Mira\">\nAUTHOR-CONDENSED: Mira sails at dawn.\n</action>", table.DmMessages(2)[^1].Content);
        Assert.Single(table.CondenseRequests);
        await Refused(table.Condense(table.Bob, 1, "Too late."), HttpStatusCode.Conflict, "dm_turn_started");
    }

    [Fact]
    public async Task A_failed_condensing_keeps_the_full_action_tells_the_author_and_the_dm_reads_the_cut_text_and_saving_again_retries()
    {
        var table = await Playing(Sequence(HttpError(500, "{\"error\":\"down\"}"), Reply("RETRIED-CONDENSED")), [Reply("Waves.")]);
        var limit = await ReadLimit(table);
        var full = Long("MIRA", limit + 600);

        await table.ActOk(table.Bob, 1, full);
        var failed = await table.WaitForCondensedAsync(table.Bob, "failed");

        Assert.Equal(full, failed.MyAction!.Text);
        Assert.Equal(("failed", null), (failed.MyAction.Condensed!.State, failed.MyAction.Condensed.Text));
        Assert.Equal("http_error", failed.MyAction.Condensed.Error);
        Assert.Equal(limit, failed.ActionReadLimit);

        // Saving the same text again condenses it again.
        await table.ActOk(table.Bob, 1, full);
        Assert.Equal("RETRIED-CONDENSED", (await table.WaitForCondensedAsync(table.Bob)).MyAction!.Condensed!.Text);
    }

    [Fact]
    public async Task A_condensed_reply_longer_than_the_limit_counts_as_failed_and_the_dm_reads_the_cut_text()
    {
        var table = await Playing(Reply(new string('z', 30_000)), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, TooLongToFit("MIRA"));

        var failed = await table.WaitForCondensedAsync(table.Bob, "failed");
        Assert.Equal("condensed_reply_too_long", failed.MyAction!.Condensed!.Error);

        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");
        var prompt = table.DmMessages(2)[^1].Content;
        Assert.Contains("MIRA-BEGIN", prompt);
        Assert.Contains("[…shortened]\n</action>", prompt);
        Assert.DoesNotContain("zzzz", prompt);
    }

    [Fact]
    public async Task Shortening_the_action_below_the_limit_drops_its_condensed_version_and_stops_the_running_job()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing(NoticeAbort(aborted, Stream(Delta("x"), never.Task, Finish(), "[DONE]")), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        var shortened = await table.ActOk(table.Bob, 1, "Mira waits.");

        Assert.Null(shortened.MyAction!.Condensed);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("delete")]
    public async Task Finishing_or_deleting_the_adventure_stops_condensing(string how)
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing(NoticeAbort(aborted, Stream(Delta("x"), never.Task, Finish(), "[DONE]")), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        var response = how == "finish" ? await table.Lifecycle("finish") : await table.Alice.DeleteAsync($"/api/adventures/{table.Id}");

        Assert.True(response.IsSuccessStatusCode);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (how == "finish")
        {
            Assert.Equal("adventure_finished", _app.Text("SELECT condensed_error FROM actions WHERE character_name = 'Mira'"));
        }
    }

    [Fact]
    public async Task Once_the_dm_turn_has_started_the_condensed_version_is_final()
    {
        var table = await Playing(Reply("MIRA-CONDENSED"), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
        await table.WaitForCondensedAsync(table.Bob);
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");
        await table.WaitForPhaseAsync(2, "players");

        foreach (var change in new[]
        {
            "condensed_text = 'changed'", "condensed_state = 'author'", "condensed_state = 'failed', condensed_text = NULL, condensed_error = 'x'",
            "version = version + 1",
        })
        {
            Assert.Contains("final", Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
                _app.Scalar($"UPDATE actions SET {change} WHERE character_name = 'Mira' RETURNING 0")).Message);
        }
    }

    /// <summary>The app with a short call timeout, for condense jobs that never finish.</summary>
    private void WithCallTimeout(TimeSpan timeout)
    {
        _app.Dispose();
        _app = new TestApp(settings: new Dictionary<string, string> { ["GhostQuill:LlmCallTimeout"] = timeout.ToString("c") });
    }

    [Fact]
    public async Task A_condense_job_that_runs_past_the_call_timeout_fails_as_timeout()
    {
        WithCallTimeout(TimeSpan.FromSeconds(1));
        var table = await Playing(Endless(TimeSpan.FromMilliseconds(50)), [Reply("Waves.")]);

        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));

        Assert.Equal("timeout", (await table.WaitForCondensedAsync(table.Bob, "failed")).MyAction!.Condensed!.Error);
    }

    [Fact]
    public async Task A_turn_forced_while_condensing_never_finishes_waits_at_most_the_call_timeout_then_the_dm_reads_the_cut_text()
    {
        WithCallTimeout(TimeSpan.FromSeconds(2));
        var table = await Playing(Endless(TimeSpan.FromMilliseconds(50)), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, TooLongToFit("MIRA"));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");
        var forcedAt = DateTime.UtcNow;

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");

        Assert.InRange(DateTime.UtcNow - forcedAt, TimeSpan.Zero, TimeSpan.FromSeconds(8));
        var prompt = table.DmMessages(2)[^1].Content;
        Assert.Contains("MIRA-BEGIN", prompt);
        Assert.Contains("[…shortened]\n</action>", prompt);
        var opened = (await (await table.CondensedOf(table.Alice, 1)).Content.ReadFromJsonAsync<CondensedRoundRow>())!;
        Assert.Equal(("failed", "timeout"), (opened.Actions[0].State, opened.Actions[0].Error));
    }

    [Fact]
    public async Task The_submit_that_completes_the_round_with_a_long_action_starts_the_turn_which_reads_the_condensed_text()
    {
        var table = await Playing(Reply("LAST-CONDENSED"), [Reply("Waves.")]);
        await table.ActOk(table.Alice, 1, "Corin keeps watch.");

        var last = await table.ActOk(table.Bob, 1, TooLongToFit("MIRA"));
        await table.WaitForPhaseAsync(2, "players");

        Assert.Equal(("writing", "pending"), (last.Phase, last.MyAction!.Condensed!.State));
        Assert.Contains("<action character=\"Mira\">\nLAST-CONDENSED\n</action>", table.DmMessages(2)[^1].Content);
    }

    [Fact]
    public async Task Condensing_cut_short_by_a_restart_is_recorded_as_failed_and_saving_again_condenses_anew()
    {
        var directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        var arrived = new TaskCompletionSource();
        string full;
        await using (var llm = await FakeLlmServer.StartAsync(_ => Task.CompletedTask))
        {
            llm.Script = Route(Table.IsCondensing, async context =>
            {
                arrived.TrySetResult();
                await StreamThenStall(Delta("Partial "))(context);
            }, Sequence(Reply("The bible."), Reply(Opening)));
            using var before = new TestApp(dataDirectory: directory);
            await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
            await table.HostPlaysAsync();
            await table.StartOk();
            await table.WaitForPhaseAsync(1, "players");
            full = Long("MIRA", await ReadLimit(table) + 100);
            await table.ActOk(table.Bob, 1, full);
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        try
        {
            using var after = new TestApp(dataDirectory: directory);
            await using var llm = await FakeLlmServer.StartAsync(Reply("AFTER-RESTART"));
            var bob = after.Browser();
            (await bob.Login("bob")).EnsureSuccessStatusCode();
            var id = after.Scalar("SELECT id FROM adventures");
            var admin = after.Browser();
            (await admin.Login("admin")).EnsureSuccessStatusCode();
            var provider = after.Scalar("SELECT id FROM providers");
            Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync($"/api/admin/providers/{provider}",
                new { name = "fake", baseUrl = llm.BaseUrl, narrationModel = "fake-7b", maxParallel = 2 })).StatusCode);

            var view = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
            Assert.Equal(("failed", "interrupted"), (view.MyAction!.Condensed!.State, view.MyAction.Condensed.Error));

            Assert.Equal(HttpStatusCode.OK, (await bob.PutAsJsonAsync($"/api/adventures/{id}/action", new { round = 1, text = full })).StatusCode);
            await PlayEvents.WaitUntilAsync(() => after.Text("SELECT condensed_text FROM actions WHERE character_name = 'Mira'") == "AFTER-RESTART",
                "condensing after the restart");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
}
