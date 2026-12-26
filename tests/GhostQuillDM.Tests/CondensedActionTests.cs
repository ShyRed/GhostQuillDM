using System.Net;
using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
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
    /// <summary>
    /// The app without the Archivist (#17): these tests count the adventure's queued LLM jobs and commands exactly, and every final turn's
    /// Archivist pass would add to them. The Archivist's own reading of condensed actions is tested in ArchivistTests.
    /// </summary>
    private TestApp _app = new(services: TestApp.WithoutArchivist);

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
        var full = TooLongToFit("MIRA");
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
            Assert.Equal(("Mira", "done", "MIRA-CONDENSED sails at dawn.", "condensed"), (mira.CharacterName, mira.State, mira.Text, mira.Read));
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

        // The adventure's commands are held, and the order in which the edit and the old result's record queue up is set exactly.
        var hold = new TaskCompletionSource();
        var held = queue.RunAsync(table.Id, () => hold.Task);
        await PlayEvents.WaitUntilAsync(() => queue.PendingCount(table.Id) == 1, "the held command");
        Task<HttpResponseMessage> edit;
        if (arrives == "before-the-edit")
        {
            // The old reply is complete and its record waits in the queue, ahead of the edit: recorded, then discarded by the edit.
            release.SetResult();
            await PlayEvents.WaitUntilAsync(() => queue.PendingCount(table.Id) == 2, "the old result's record queued");
            edit = table.Act(table.Bob, 1, TooLongToFit("NEW"));
            await PlayEvents.WaitUntilAsync(() => queue.PendingCount(table.Id) == 3, "the edit queued behind it");
        }
        else
        {
            // The edit waits in the queue first; the old reply completes behind it and its record finds a newer version.
            edit = table.Act(table.Bob, 1, TooLongToFit("NEW"));
            await PlayEvents.WaitUntilAsync(() => queue.PendingCount(table.Id) == 2, "the edit queued");
            release.SetResult();
            await PlayEvents.WaitUntilAsync(() => queue.PendingCount(table.Id) == 3, "the old result's record queued behind it");
        }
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
        // The condense job is still held, and only its own result (FRESH, or the model's provider_error rather than the turn giving up
        // with timeout) shows below: so the turn waited for it.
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
        var condenser = _app.Services.GetRequiredService<GhostQuillDM.Turns.ActionCondenser>();
        await PlayEvents.WaitUntilAsync(() => condenser.RunningCount(table.Id) == 0, "the model's job to end");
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
        // A 400 is not transient, so it is not tried again by itself.
        var table = await Playing(Sequence(HttpError(400, "{\"error\":\"bad\"}"), Reply("RETRIED-CONDENSED")), [Reply("Waves.")]);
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
        // Everyone can see that the DM read only the start of the whole action.
        var mira = Assert.Single((await (await table.CondensedOf(table.Alice, 1)).Content.ReadFromJsonAsync<CondensedRoundRow>())!.Actions);
        Assert.Equal(("failed", "full_cut"), (mira.State, mira.Read));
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

    [Fact]
    public async Task A_player_who_leaves_takes_their_action_with_them_and_its_running_condense_job_stops()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing(NoticeAbort(aborted, Stream(Delta("x"), never.Task, Finish(), "[DONE]")), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Bob.PostAsync($"/api/adventures/{table.Id}/leave", null)).StatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM actions"));
    }

    [Fact]
    public async Task Deleting_a_player_takes_their_action_along_and_stops_its_condense_job()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Playing(NoticeAbort(aborted, Stream(Delta("x"), never.Task, Finish(), "[DONE]")), [Reply("Waves.")]);
        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{table.BobMe.Id}")).StatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM actions"));
    }

    [Fact]
    public async Task A_new_character_after_death_takes_the_dead_ones_unrevealed_action_along_and_stops_its_condense_job()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var dm = Sequence(Reply("SECRET-BIBLE"), Reply(Opening), Reply("A wave.\n[[hp: Mira | -10]]"), Reply("Silence."));
        var table = await Table.CreateAsync(_app, Route(Table.IsCondensing, NoticeAbort(aborted, Stream(Delta("x"), never.Task, Finish(), "[DONE]")), dm),
            utilityModel: "fake-utility", deathMode: "deadly");
        _tables.Add(table);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, "Mira swims.");
        await table.ActOk(table.Alice, 1, "Corin steers.");
        await table.WaitForPhaseAsync(2, "players");
        // Mira acts first in round 2, which makes round 1's turn final: its mechanics kill her, but her long action is condensing meanwhile.
        await table.ActOk(table.Bob, 2, Long("MIRA", await ReadLimit(table) + 100));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");
        Assert.True((await table.Round(table.Bob)).MyCharacterDead);

        Assert.Equal(HttpStatusCode.Created, (await table.Bob.CreateCharacter(table.Id, CharacterApi.Mira("Nell"))).StatusCode);

        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM actions a JOIN rounds r ON r.id = a.round_id WHERE r.number = 2"));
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

    /// <summary>The app with other settings (e.g. short timeouts, for condense jobs that never finish).</summary>
    private void WithSettings(params (string Key, string Value)[] settings)
    {
        _app.Dispose();
        _app = new TestApp(settings: settings.ToDictionary(s => s.Key, s => s.Value), services: TestApp.WithoutArchivist);
    }

    [Fact]
    public async Task A_condense_job_that_runs_past_the_call_timeout_fails_as_timeout_without_another_try()
    {
        // Long enough for the bible and the opening, which the cap covers too.
        WithSettings(("GhostQuill:LlmCallTimeout", "00:00:03"));
        var table = await Playing(Endless(TimeSpan.FromMilliseconds(50)), [Reply("Waves.")]);

        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));

        Assert.Equal("timeout", (await table.WaitForCondensedAsync(table.Bob, "failed")).MyAction!.Condensed!.Error);
        // Only a stall is a passing fault (ADR-0018): a call too slow for its cap would be as slow again.
        Assert.Single(table.CondenseRequests);
    }

    [Theory]
    [InlineData(503)]
    [InlineData(0)]
    public async Task A_transient_failure_is_tried_once_more_by_itself(int status)
    {
        WithSettings(("GhostQuill:LlmRetryDelay", "00:00:00.100"));
        var first = status > 0
            ? HttpError(status, "{\"error\":\"busy\"}")
            : StreamThenDrop(Task.CompletedTask, Delta("half"));
        var table = await Playing(Sequence(first, Reply("AFTER-RETRY")), [Reply("Waves.")]);

        await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));

        Assert.Equal("AFTER-RETRY", (await table.WaitForCondensedAsync(table.Bob)).MyAction!.Condensed!.Text);
        Assert.Equal(2, table.CondenseRequests.Count);
    }

    [Fact]
    public async Task A_turn_forced_while_condensing_never_finishes_waits_at_most_the_condense_wait_timeout_then_the_dm_reads_the_cut_text()
    {
        WithSettings(("GhostQuill:CondenseWaitTimeout", "00:00:02"), ("GhostQuill:LlmCallTimeout", "00:05:00"));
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
    public async Task Condensing_cut_short_by_a_restart_starts_once_more_at_the_next_start_and_fails_as_interrupted_if_cut_short_again()
    {
        var directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        var condenseRequests = 0;
        await using var llm = await FakeLlmServer.StartAsync(_ => Task.CompletedTask);
        llm.Script = Route(Table.IsCondensing, async context =>
        {
            Interlocked.Increment(ref condenseRequests);
            await StreamThenStall(Delta("Partial "))(context);
        }, Sequence(Reply("The bible."), Reply(Opening)));
        try
        {
            string full;
            using (var before = new TestApp(dataDirectory: directory))
            {
                await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
                await table.HostPlaysAsync();
                await table.StartOk();
                await table.WaitForPhaseAsync(1, "players");
                full = Long("MIRA", await ReadLimit(table) + 100);
                await table.ActOk(table.Bob, 1, full);
                await PlayEvents.WaitUntilAsync(() => condenseRequests == 1, "the first condense request");
            }

            // The first restart starts the job once more, by itself.
            using (var once = new TestApp(dataDirectory: directory))
            {
                (await once.Browser().GetAsync("/health")).EnsureSuccessStatusCode();
                await PlayEvents.WaitUntilAsync(() => condenseRequests == 2, "the resumed condense request");
                Assert.Equal("pending", once.Text("SELECT condensed_state FROM actions WHERE character_name = 'Mira'"));
            }

            // Cut short a second time, it fails as interrupted; saving again condenses anew.
            llm.Script = Route(Table.IsCondensing, Reply("AFTER-RESTART"), Reply("unused"));
            using var twice = new TestApp(dataDirectory: directory);
            var bob = twice.Browser();
            (await bob.Login("bob")).EnsureSuccessStatusCode();
            var id = twice.Scalar("SELECT id FROM adventures");
            var view = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;
            Assert.Equal(("failed", "interrupted"), (view.MyAction!.Condensed!.State, view.MyAction.Condensed.Error));
            Assert.Equal(2, condenseRequests);

            Assert.Equal(HttpStatusCode.OK, (await bob.PutAsJsonAsync($"/api/adventures/{id}/action", new { round = 1, text = full })).StatusCode);
            await PlayEvents.WaitUntilAsync(() => twice.Text("SELECT condensed_text FROM actions WHERE character_name = 'Mira'") == "AFTER-RESTART",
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

    [Fact]
    public async Task Condensing_cut_short_by_a_restart_is_not_needed_when_the_read_limit_has_grown_past_the_action_and_the_dm_reads_it_whole()
    {
        var directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
        var condenseRequests = 0;
        await using var llm = await FakeLlmServer.StartAsync(_ => Task.CompletedTask);
        llm.Script = Route(Table.IsCondensing, async context =>
        {
            Interlocked.Increment(ref condenseRequests);
            await StreamThenStall(Delta("Partial "))(context);
        }, Sequence(Reply("The bible."), Reply(Opening)));
        try
        {
            using (var before = new TestApp(dataDirectory: directory))
            {
                await using var table = await Table.CreateAsync(before, Reply("unused"), providerUrl: llm.BaseUrl);
                await table.HostPlaysAsync();
                await table.StartOk();
                await table.WaitForPhaseAsync(1, "players");
                await table.ActOk(table.Bob, 1, Long("MIRA", await ReadLimit(table) + 100));
                await PlayEvents.WaitUntilAsync(() => condenseRequests == 1, "the condense request");
            }
            // Meanwhile the admin gave the provider a context four times as large.
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Join(directory, "ghostquill.db")}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE providers SET context_size = 32768";
                command.ExecuteNonQuery();
            }

            using var after = new TestApp(dataDirectory: directory);
            var bob = after.Browser();
            (await bob.Login("bob")).EnsureSuccessStatusCode();
            var id = after.Scalar("SELECT id FROM adventures");
            var view = (await bob.GetFromJsonAsync<RoundRow>($"/api/adventures/{id}/round"))!;

            Assert.Null(view.MyAction!.Condensed);
            Assert.True(view.MyAction.Text.Length <= view.ActionReadLimit);
            Assert.Equal("none", after.Text("SELECT condensed_state FROM actions WHERE character_name = 'Mira'"));
            Assert.Equal(1, condenseRequests);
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

    [Fact]
    public async Task A_reply_up_to_a_fifth_over_the_limit_is_kept_and_one_cut_off_by_its_token_cap_fails_with_its_own_reason()
    {
        var table = await Playing(Reply("unused"), [Reply("Waves.")]);
        var limit = await ReadLimit(table);
        table.Llm.Script = Route(Table.IsCondensing, Sequence(Reply(new string('k', limit * 11 / 10)),
            Stream(Delta("half a sentence"), Finish("length"), "[DONE]")), Reply("unused"));

        await table.ActOk(table.Bob, 1, Long("MIRA", limit + 100));
        Assert.Equal(limit * 11 / 10, (await table.WaitForCondensedAsync(table.Bob)).MyAction!.Condensed!.Text!.Length);

        await table.ActOk(table.Bob, 1, Long("MIRA2", limit + 100));
        Assert.Equal("condensed_reply_cut_off", (await table.WaitForCondensedAsync(table.Bob, "failed")).MyAction!.Condensed!.Error);
    }

    [Fact]
    public async Task When_the_round_leaves_room_for_the_full_text_the_dm_reads_it_unless_the_author_wrote_the_condensed_version()
    {
        var table = await Playing(Reply("MODEL-CONDENSED"), [Reply("R1."), Reply("R2.")]);
        var limit = await ReadLimit(table);

        // Corin holds back, so Mira's text, longer than the read limit, fits whole.
        await table.ActOk(table.Bob, 1, Long("MIRA", limit + 300));
        await table.WaitForCondensedAsync(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        var first = table.DmMessages(2)[^1].Content;
        Assert.Contains("MIRA-BEGIN", first);
        Assert.Contains("MIRA-END\n</action>", first);
        Assert.DoesNotContain("MODEL-CONDENSED", first);
        Assert.Equal("full", await ReadOf(table, 1));

        // A version the author wrote is what the DM reads even then.
        await table.ActOk(table.Bob, 2, Long("SECOND", limit + 300));
        await table.WaitForCondensedAsync(table.Bob);
        Assert.Equal(HttpStatusCode.OK, (await table.Condense(table.Bob, 2, "AUTHOR-SHORT")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 2)).StatusCode);
        await table.WaitForPhaseAsync(3, "players");
        var second = table.DmMessages(3)[^1].Content;
        Assert.Contains("<action character=\"Mira\">\nAUTHOR-SHORT\n</action>", second);
        Assert.DoesNotContain("SECOND-BEGIN", second);
        Assert.Equal("condensed", await ReadOf(table, 2));
    }

    /// <summary>What the DM read of Mira's action in round <paramref name="round"/>, as everyone may open it.</summary>
    private static async Task<string?> ReadOf(Table table, int round) =>
        Assert.Single((await (await table.CondensedOf(table.Bob, round)).Content.ReadFromJsonAsync<CondensedRoundRow>())!.Actions).Read;

    [Fact]
    public async Task Saving_the_same_text_again_while_it_is_condensed_keeps_the_running_job_and_its_result()
    {
        var release = new TaskCompletionSource();
        var table = await Playing(Stream(Delta("KEPT-CONDENSED"), release.Task, Finish(), "[DONE]"), [Reply("Waves.")]);
        var full = Long("MIRA", await ReadLimit(table) + 100);
        await table.ActOk(table.Bob, 1, full);
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");
        var version = _app.Scalar("SELECT version FROM actions WHERE character_name = 'Mira'");

        var again = await table.ActOk(table.Bob, 1, full);

        Assert.Equal("pending", again.MyAction!.Condensed!.State);
        Assert.Equal(version, _app.Scalar("SELECT version FROM actions WHERE character_name = 'Mira'"));
        release.SetResult();
        Assert.Equal("KEPT-CONDENSED", (await table.WaitForCondensedAsync(table.Bob)).MyAction!.Condensed!.Text);
        Assert.Single(table.CondenseRequests);
    }

    [Fact]
    public async Task A_job_running_when_the_host_switches_provider_finishes_on_the_old_one_and_the_turn_on_the_new_one_reads_its_result()
    {
        var release = new TaskCompletionSource();
        var table = await Playing(Stream(Delta("OLD-PROVIDER-CONDENSED"), release.Task, Finish(), "[DONE]"), [Reply("unused")]);
        await using var other = await FakeLlmServer.StartAsync(Route(Table.IsCondensing, Reply("NEW-PROVIDER-CONDENSED"), Reply("New provider.")));
        var created = await table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "other", baseUrl = other.BaseUrl, narrationModel = "other-7b" });
        var otherId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        await table.ActOk(table.Bob, 1, TooLongToFit("MIRA"));
        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 1, "the condense request");

        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = otherId })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        release.SetResult();
        await table.WaitForPhaseAsync(2, "players");

        var turn = Assert.Single(other.Requests);
        Assert.Contains("<action character=\"Mira\">\nOLD-PROVIDER-CONDENSED\n</action>",
            turn.Body.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString());
        Assert.Single(table.CondenseRequests);
    }

    [Fact]
    public async Task A_turn_forced_while_its_round_is_condensed_lifts_the_condense_job_ahead_of_older_background_work()
    {
        var hold = new TaskCompletionSource();
        var dm = Sequence([Reply("SECRET-BIBLE"), Reply(Opening), Reply("C-BIBLE"), Reply("C-OPENING"), Reply("A-TURN"), Reply("C-TURN")]);
        var condense = Route(b => b.GetRawText().Contains("A-ACTION-BEGIN", StringComparison.Ordinal), Reply("A-CONDENSED"), Reply("C-CONDENSED"));
        var script = Route(b => b.GetProperty("messages")[0].GetProperty("content").GetString() == "HOLD",
            Stream(Delta("held"), hold.Task, Finish(), "[DONE]"), Route(Table.IsCondensing, condense, dm));
        var table = await Table.CreateAsync(_app, script, maxParallel: 1);
        _tables.Add(table);
        // Two characters per adventure, so one action does not complete a round and start its turn.
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        var c = await SecondAdventureAsync(table);
        var jobs = _app.Services.GetRequiredService<GhostQuillDM.Llm.LlmJobQueue>();
        var limit = await ReadLimit(table);

        // The provider's only slot is busy; C's condense job queues first, then A's, then A's turn starts.
        using var holding = table.Admin.GetAsync($"/api/admin/providers/{table.ProviderId}/test-stream?prompt=HOLD",
            HttpCompletionOption.ResponseHeadersRead);
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Any(r => r.Body.GetRawText().Contains("HOLD", StringComparison.Ordinal)), "the held call");
        Assert.Equal(HttpStatusCode.OK, (await table.Bob.PutAsJsonAsync($"/api/adventures/{c}/action",
            new { round = 1, text = Long("C-ACTION", limit + 100) })).StatusCode);
        await PlayEvents.WaitUntilAsync(() => jobs.QueuedCount(table.ProviderId) == 1, "C's condense job queued");
        await table.ActOk(table.Bob, 1, Long("A-ACTION", limit + 100));
        await PlayEvents.WaitUntilAsync(() => jobs.QueuedCount(table.ProviderId) == 2, "A's condense job queued");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await PlayEvents.WaitUntilAsync(() => jobs.QueuedCount(table.ProviderId) == 3, "A's turn waiting in the queue");
        hold.SetResult();

        await PlayEvents.WaitUntilAsync(() => table.CondenseRequests.Count == 2, "both condense requests");
        Assert.Contains("A-ACTION-BEGIN", table.CondenseRequests[0].Body.GetRawText());
        Assert.Contains("C-ACTION-BEGIN", table.CondenseRequests[1].Body.GetRawText());
        await table.WaitForPhaseAsync(2, "players");
    }

    /// <summary>A second adventure on the table's provider, hosted by alice playing Corin, bob playing Mira, started and in round 1.</summary>
    private async Task<long> SecondAdventureAsync(Table table)
    {
        var adventure = await table.Alice.CreateAdventureOk("The Second Crown");
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PutAsJsonAsync($"/api/adventures/{adventure.Id}", new
        {
            title = adventure.Title, premise = Table.Premise, providerId = table.ProviderId, deathMode = "heroic",
            attributes = new[] { "Strength", "Agility", "Wits", "Charm" }, attributeMin = -2, attributeMax = 3, maxPlayers = 4, maxHp = 10,
        })).StatusCode);
        await table.Bob.JoinOk(table.Alice, adventure, table.BobMe);
        await table.Bob.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        await table.Alice.CreateCharacterOk(adventure.Id, CharacterApi.Mira("Corin"));
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PostAsync($"/api/adventures/{adventure.Id}/start", null)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => _app.Scalar(
            "SELECT COUNT(*) FROM rounds r WHERE r.adventure_id = $id AND r.number = 1", adventure.Id) == 1, "the second adventure's round 1");
        return adventure.Id;
    }

    /// <summary>A long text of sentences in paragraphs, starting and ending with markers.</summary>
    private static string Paragraphs(string name, int length)
    {
        var text = new StringBuilder($"{name}-BEGIN ");
        for (var n = 1; text.Length < length - 80; n++)
        {
            text.Append(CultureInfo.InvariantCulture, $"Satz {n} der langen Handlung, in dem viel geschieht. ");
            if (n % 12 == 0)
            {
                text.Append("\n\n");
            }
        }
        return text.Append(name).Append("-END").ToString();
    }

    /// <summary>Answers a request for part n of m with <paramref name="part"/>(n, m), any other condense request with <paramref name="whole"/>.</summary>
    private static Func<HttpContext, Task> Parts(Func<int, int, string> part, string whole) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString()!;
        var match = Regex.Match(user, @"(?:part|Teil) (\d+) (?:of|von) (\d+)", RegexOptions.None, TimeSpan.FromSeconds(1));
        return Reply(match.Success
            ? part(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : whole)(context);
    };

    /// <summary>Every condense request fits the default context of 8,192 tokens by the app's own estimate.</summary>
    private static void AssertEachFits(Table table, double charsPerToken)
    {
        foreach (var request in table.CondenseRequests)
        {
            var characters = request.Body.GetProperty("messages").EnumerateArray().Sum(m => m.GetProperty("content").GetString()!.EnumerateRunes().Count());
            var tokens = (characters / charsPerToken) + request.Body.GetProperty("max_tokens").GetInt32() + 16;
            Assert.True(tokens <= 8192, $"A condense request needs about {tokens:0} tokens.");
        }
    }

    [Fact]
    public async Task A_german_action_of_20000_characters_is_condensed_in_parts_that_each_fit_an_8k_context_and_then_joined()
    {
        var table = await Playing(Parts((n, _) => $"TEIL-{n}", "unused"), [Reply("Gut.")], language: "de");
        var full = Paragraphs("MIRA", 20_000);

        await table.ActOk(table.Bob, 1, full);
        var done = await table.WaitForCondensedAsync(table.Bob);

        var parts = table.CondenseRequests.Count;
        Assert.InRange(parts, 2, 4);
        Assert.Equal(string.Join("\n\n", Enumerable.Range(1, parts).Select(n => $"TEIL-{n}")), done.MyAction!.Condensed!.Text);
        AssertEachFits(table, 2.7);
        var sent = table.CondenseRequests.Select(r => Regex.Match(r.Body.GetProperty("messages")[1].GetProperty("content").GetString()!,
            "<action character=\"Mira\">\n(.*)\n</action>", RegexOptions.Singleline, TimeSpan.FromSeconds(1)).Groups[1].Value).ToList();
        Assert.StartsWith("MIRA-BEGIN", sent[0]);
        Assert.EndsWith("MIRA-END", sent[^1]);
        // The parts end at sentence or paragraph ends and together hold the whole action.
        Assert.All(sent.SkipLast(1), part => Assert.EndsWith(".", part));
        Assert.Equal(Regex.Replace(full, @"\s+", ""), Regex.Replace(string.Concat(sent), @"\s+", ""));
    }

    [Fact]
    public async Task An_action_above_20000_characters_is_condensed_in_parts_and_the_joined_parts_once_more_when_still_too_long()
    {
        var table = await Playing(Reply("unused"), [Reply("Fine.")]);
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 50_000 })).StatusCode);
        var limit = await ReadLimit(table);
        table.Llm.Script = Route(Table.IsCondensing, Parts((n, _) => $"PART-{n} " + new string('p', limit * 7 / 10), "FINAL-CONDENSED"), Reply("Fine."));

        await table.ActOk(table.Bob, 1, Paragraphs("MIRA", 45_000));
        var done = await table.WaitForCondensedAsync(table.Bob);

        Assert.Equal("FINAL-CONDENSED", done.MyAction!.Condensed!.Text);
        var requests = table.CondenseRequests;
        Assert.InRange(requests.Count, 3, 6);
        Assert.Contains("PART-1 ppp", requests[^1].Body.GetRawText());
        Assert.DoesNotContain("part 1 of", requests[^1].Body.GetRawText());
        AssertEachFits(table, 3.2);
    }
}
