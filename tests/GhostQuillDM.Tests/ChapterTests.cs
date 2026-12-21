using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// Chapters and the synopsis (#21, spec §6 Hierarchy and Chapters, ADR-0027): a chapter closes when the Archivist marks a scene as ended, after the
/// server's chapter fallback, or when the host ends it; closing writes its summary from its round summaries and then refreshes the synopsis from the
/// chapter summaries, in the background through the turn-final outbox on the utility model, after the Archivist's job of its round; failures retry
/// like any hook's; a rebuild closes the chapters it invalidates again and keeps what the host pinned; the DM reads the synopsis and the chapters.
/// </summary>
public sealed class ChapterTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    public ChapterTests() => _app = new TestApp(dataDirectory: _directory, settings: new Dictionary<string, string>
    {
        ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050",
        ["GhostQuill:TurnFinalMaxAttempts"] = "3",
    });

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    /// <summary>
    /// A started adventure in round 1's player phase (bob plays Mira) with a chapter fallback of <paramref name="fallback"/> rounds; the Archivist
    /// summarizes each round as "SUMMARY-n" (and ends a scene in the rounds of <paramref name="scenes"/>).
    /// </summary>
    private async Task<Table> Playing(int fallback = 10, string language = "en", int[]? scenes = null)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."),
            .. Enumerable.Range(1, 30).Select(n => Reply($"NARRATION-{n}."))]), language: language);
        _tables.Add(table);
        table.Llm.Archivist = Summaries(scenes ?? []);
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = fallback })).EnsureSuccessStatusCode();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>The Archivist's answer for the round its record names: the summary "SUMMARY-n", the scene ended in <paramref name="scenes"/>.</summary>
    private static Func<HttpContext, Task> Summaries(int[] scenes) => context =>
    {
        var round = RoundOf(BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "");
        return Completion(Json(new
        {
            round_summary = $"SUMMARY-{round} happened.", summary_importance = 3, facts = Array.Empty<object>(), thread_changes = Array.Empty<object>(),
            scene_ended = scenes.Contains(round),
        }))(context);
    };

    private static int RoundOf(string record)
    {
        var match = System.Text.RegularExpressions.Regex.Match(record, @"(?:Round|Runde) (\d+)\.");
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
    }

    /// <summary>Answers each chapter summary's request with "CHAPTER-first-last", its rounds as its record names them.</summary>
    private static Func<HttpContext, Task> ChapterByRounds() => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        var match = System.Text.RegularExpressions.Regex.Match(user, @"(?:rounds|Runden) (\d+) (?:to|bis) (\d+)");
        return Completion($$"""{"chapter_summary":"CHAPTER-{{match.Groups[1].Value}}-{{match.Groups[2].Value}} passed."}""")(context);
    };

    /// <summary>Bob acts in rounds <paramref name="from"/> to <paramref name="to"/>; each action makes the round before final and starts the round's turn.</summary>
    private static async Task PlayAsync(Table table, int from, int to)
    {
        for (var round = from; round <= to; round++)
        {
            await table.ActOk(table.Bob, round, $"Mira acts in round {round}.");
            await table.WaitForPhaseAsync(round + 1, "players");
        }
    }

    private static Task<MemoryViewRow> WaitForChaptersAsync(Table table, int count) =>
        table.Admin.WaitForMemoryAsync(table.Id, m => m.Chapters!.Count >= count && m.ChapterJobs!.All(j => j.State is "done" or "skipped"),
            $"{count} chapter(s) to close");

    private static string UserOf(CapturedRequest request) => MessagesOf(request)[1].Content;

    [Fact]
    public async Task A_chapter_closes_after_the_fallback_of_rounds_writing_its_summary_from_its_round_summaries_and_the_synopsis_from_the_chapters()
    {
        var table = await Playing(fallback: 3);
        table.Llm.Chapter = ChapterByRounds();
        table.Llm.Synopsis = Completion("""{"story_synopsis":"SYNOPSIS-ONE"}""");

        // Rounds 0 to 2 are final once round 3's action is in: three rounds, the fallback.
        await PlayAsync(table, 1, 3);
        var memory = await WaitForChaptersAsync(table, 1);

        var chapter = Assert.Single(memory.Chapters!);
        Assert.Equal(new ChapterRow(1, 0, 2, "fallback", "CHAPTER-0-2 passed.", 3, false), chapter);
        Assert.Equal([new SynopsisRow(2, 1, "SYNOPSIS-ONE", false)], memory.Synopses);
        // Its summary from its rounds' summaries, fenced as a record, on the utility model as a JSON chat in the adventure language.
        var request = Assert.Single(table.Llm.ChapterRequests);
        Assert.Equal("json_schema", ResponseFormatOf(request.Body));
        var user = UserOf(request);
        Assert.Contains("<chapter>\nChapter 1, rounds 0 to 2, as the Archivist summarized each round:\nRound 0: SUMMARY-0 happened.\nRound 1: SUMMARY-1 happened.\n"
            + "Round 2: SUMMARY-2 happened.\n</chapter>", user);
        Assert.Contains("Write in English", MessagesOf(request)[0].Content);
        // The synopsis from the chapter summaries.
        Assert.Contains("Chapter 1 (rounds 0 to 2): CHAPTER-0-2 passed.", UserOf(Assert.Single(table.Llm.SynopsisRequests)));
        // The call log records both by their purposes (its entries are written after the reply).
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM call_log WHERE purpose = 'chapter_summary' AND round = 2 AND outcome = 'ok'") == 1
            && _app.Scalar("SELECT COUNT(*) FROM call_log WHERE purpose = 'synopsis' AND round = 2 AND outcome = 'ok'") == 1, "both calls in the call log");
        // Every final round had a chapters job; only round 2's closed anything.
        Assert.Equal([0, 1, 2], memory.ChapterJobs!.Select(j => j.Round));

        // The next chapter starts with round 3 and closes after three more rounds; the synopsis reads both chapters.
        table.Llm.Synopsis = Completion("""{"story_synopsis":"SYNOPSIS-TWO"}""");
        await PlayAsync(table, 4, 6);
        memory = await WaitForChaptersAsync(table, 2);
        Assert.Equal((2, 3, 5, "CHAPTER-3-5 passed."), (memory.Chapters![1].Number, memory.Chapters[1].FirstRound, memory.Chapters[1].LastRound,
            memory.Chapters[1].Summary));
        Assert.Contains("Chapter 1 (rounds 0 to 2): CHAPTER-0-2 passed.\nChapter 2 (rounds 3 to 5): CHAPTER-3-5 passed.",
            UserOf(table.Llm.SynopsisRequests[^1]));
        // The synopsis keeps its history, newest first.
        Assert.Equal(["SYNOPSIS-TWO", "SYNOPSIS-ONE"], memory.Synopses!.Select(s => s.Text));
        Assert.Equal((5, 2), (memory.Synopses![0].ThroughRound, memory.Synopses![0].Chapters));
    }

    [Fact]
    public async Task A_round_the_archivist_marks_as_ending_a_scene_closes_a_chapter_of_three_rounds_or_more_in_german_with_the_german_templates()
    {
        // Rounds 1 and 2 end scenes: round 1's would leave a chapter of two rounds, too short (each close costs calls and the cached prompt).
        var table = await Playing(language: "de", scenes: [1, 2]);

        await PlayAsync(table, 1, 3);
        var memory = await WaitForChaptersAsync(table, 1);

        Assert.Equal([(0, 2, "scene")], memory.Chapters!.Select(c => (c.FirstRound, c.LastRound, c.ClosedBy)));
        Assert.Equal([0, 1, 2], memory.ChapterJobs!.Select(j => j.Round));
        var request = Assert.Single(table.Llm.ChapterRequests);
        Assert.Contains("Schreibe auf Deutsch", MessagesOf(request)[0].Content);
        Assert.Contains("Kapitel 1, Runden 0 bis 2, wie der Archivar jede Runde zusammengefasst hat:\nRunde 0: SUMMARY-0 happened.", UserOf(request));
        Assert.Contains("Kapitel 1 (Runden 0 bis 2): A quiet chapter passed.", UserOf(Assert.Single(table.Llm.SynopsisRequests)));
        Assert.Contains("Schreibe die Synopsis", UserOf(table.Llm.SynopsisRequests[0]));
    }

    [Fact]
    public async Task The_host_ends_the_chapter_with_the_turn_in_its_edit_window_and_only_the_host_may()
    {
        var table = await Playing();
        var url = $"/api/adventures/{table.Id}/chapter";

        var open = await (await table.Alice.GetAsync(url)).Content.ReadFromJsonAsync<ChapterStatusRow>();
        Assert.Equal(new ChapterStatusRow(1, 0, 1, null, 10, false), open);
        // Players see nothing of it, and others not even that it exists.
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.PostAsync($"{url}/end", null)).StatusCode);
        var (stranger, _) = await _app.ActiveUser(table.Admin, "stranger");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"{url}/end", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Admin.PostAsync($"{url}/end", null)).StatusCode);
        // No round of the chapter is final yet (the opening is in its edit window): ending it now would make a chapter of one round.
        var early = await table.Alice.PostAsync($"{url}/end", null);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        Assert.Contains("chapter_just_started", await early.Content.ReadAsStringAsync());

        // Round 1's DM turn is written and in its edit window: ending the chapter now ends it with round 1, once round 1 is final.
        await table.ActOk(table.Bob, 1, "Mira closes the door behind her.");
        await table.WaitForPhaseAsync(2, "players");
        var ended = await table.Alice.PostAsync($"{url}/end", null);
        Assert.Equal(HttpStatusCode.OK, ended.StatusCode);
        Assert.Equal(new ChapterStatusRow(1, 0, 2, 1, 10, true), await ended.Content.ReadFromJsonAsync<ChapterStatusRow>());
        // Asking again changes nothing.
        Assert.Equal(1, (await (await table.Alice.PostAsync($"{url}/end", null)).Content.ReadFromJsonAsync<ChapterStatusRow>())!.EndsWith);
        Assert.Empty((await table.Admin.MemoryOk(table.Id)).Chapters!);

        await PlayAsync(table, 2, 2);
        var memory = await WaitForChaptersAsync(table, 1);
        Assert.Equal((0, 1, "host"), (memory.Chapters![0].FirstRound, memory.Chapters[0].LastRound, memory.Chapters[0].ClosedBy));
        // Right after a chapter closed, the next one has no final round yet: a second "end chapter" is refused rather than ending it with one round.
        Assert.Equal(new ChapterStatusRow(2, 2, 1, null, 10, false), await table.Alice.GetFromJsonAsync<ChapterStatusRow>(url));
        var again = await table.Alice.PostAsync($"{url}/end", null);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("chapter_just_started", await again.Content.ReadAsStringAsync());

        // Not once the adventure is finished.
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        var refused = await table.Alice.PostAsync($"{url}/end", null);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("adventure_finished", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_host_end_asked_for_while_a_scene_close_was_still_to_come_is_settled_by_that_close()
    {
        var table = await Playing(scenes: [2]);
        var url = $"/api/adventures/{table.Id}/chapter";
        // Round 2's Archivist pass is held until the host has pressed "end chapter".
        var release = new TaskCompletionSource();
        table.Llm.Archivist = async context =>
        {
            if (RoundOf(BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "") == 2)
            {
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            await Summaries([2])(context);
        };
        await PlayAsync(table, 1, 2);

        // Round 3's action makes round 2 final; its scene's close is still to come when the host ends the chapter, which records round 3.
        await table.ActOk(table.Bob, 3, "Mira leaves the harbour.");
        var ended = await (await table.Alice.PostAsync($"{url}/end", null)).Content.ReadFromJsonAsync<ChapterStatusRow>();
        Assert.Equal((3, true), (ended!.EndsWith, ended.CanEnd));
        release.SetResult();
        var memory = await WaitForChaptersAsync(table, 1);

        // The scene closed chapter 1 with round 2, which is what the host meant: their end is settled, not left to make round 3 a chapter of its own.
        Assert.Equal([(0, 2, "scene")], memory.Chapters!.Select(c => (c.FirstRound, c.LastRound, c.ClosedBy)));
        await table.WaitForPhaseAsync(4, "players");
        Assert.Equal(new ChapterStatusRow(2, 3, 1, null, 10, false), await table.Alice.GetFromJsonAsync<ChapterStatusRow>(url));
        await PlayAsync(table, 4, 4);
        memory = await table.Admin.WaitForMemoryAsync(table.Id, m => m.ChapterJobs!.Count == 4 && m.ChapterJobs.All(j => j.State == "done"), "round 3's job");
        Assert.Single(memory.Chapters!);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM chapter_ends WHERE adventure_id = $id", table.Id));
    }

    [Fact]
    public async Task The_host_cannot_end_a_chapter_before_the_adventure_starts()
    {
        var table = await Table.CreateAsync(_app, Reply("x"));
        _tables.Add(table);

        var refused = await table.Alice.PostAsync($"/api/adventures/{table.Id}/chapter/end", null);

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("not_started", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_chapter_closes_only_once_its_rounds_are_archived_however_long_the_archivist_fails()
    {
        var table = await Playing(fallback: 2);
        var failing = true;
        table.Llm.Archivist = context => failing && RoundOf(BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "") == 1
            ? HttpError(500, """{"error":{"message":"down"}}""")(context)
            : Summaries([])(context);

        await PlayAsync(table, 1, 3);
        // Round 1's Archivist job is given up after its three tries; the chapter of rounds 0 and 1 waits for it.
        var memory = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Jobs.Exists(j => j.Round == 1 && j.State == "failed"), "round 1 given up");
        Assert.Empty(memory.Chapters!);
        Assert.Contains(memory.ChapterJobs!, j => j.Round == 1 && j.State == "pending");
        Assert.Empty(table.Llm.ChapterRequests);

        // Once an admin retries it and it succeeds, the chapter closes with its round's summary.
        failing = false;
        var job = _app.Scalar($"SELECT id FROM turn_final_jobs WHERE adventure_id = $id AND hook = 'archivist' AND round = 1", table.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job}/retry", null)).StatusCode);
        memory = await WaitForChaptersAsync(table, 1);
        Assert.Equal((0, 1, 2), (memory.Chapters![0].FirstRound, memory.Chapters[0].LastRound, memory.Chapters[0].RoundsSummarized));
        Assert.Contains("Round 1: SUMMARY-1 happened.", UserOf(Assert.Single(table.Llm.ChapterRequests)));
    }

    [Fact]
    public async Task A_failed_chapter_summary_is_retried_given_up_for_the_admin_and_closes_the_chapter_once_retried()
    {
        var table = await Playing(fallback: 2);
        table.Llm.Chapter = HttpError(500, """{"error":{"message":"down"}}""");

        await PlayAsync(table, 1, 2);
        await table.Admin.WaitForMemoryAsync(table.Id, m => m.ChapterJobs!.Exists(j => j.Round == 1 && j.State == "failed"), "the chapter job given up");

        // Tried three times, then given up: admins see it in the list of given-up jobs, by its hook.
        Assert.Equal(3, table.Llm.ChapterRequests.Count);
        var given = await table.Admin.GetStringAsync("/api/admin/turn-final-jobs");
        Assert.Contains("\"round\":1,\"hook\":\"chapters\",\"error\":\"http_error\",\"attempts\":3", given);
        Assert.Empty((await table.Admin.MemoryOk(table.Id)).Chapters!);
        Assert.Empty(table.Llm.SynopsisRequests);

        table.Llm.Chapter = Completion(QuietChapter);
        var job = _app.Scalar("SELECT id FROM turn_final_jobs WHERE adventure_id = $id AND hook = 'chapters' AND round = 1", table.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.PostAsync($"/api/admin/turn-final-jobs/{job}/retry", null)).StatusCode);
        var memory = await WaitForChaptersAsync(table, 1);
        Assert.Equal("A quiet chapter passed.", Assert.Single(memory.Chapters!).Summary);
        Assert.Equal("The story so far, in brief.", Assert.Single(memory.Synopses!).Text);
    }

    [Fact]
    public async Task An_empty_synopsis_fails_the_close_which_stores_nothing_until_a_retry_writes_both()
    {
        var table = await Playing(fallback: 2);
        table.Llm.Synopsis = Sequence(Completion("""{"story_synopsis":"  "}"""), Completion("""{"story_synopsis":"SYNOPSIS-AT-LAST"}"""));

        await PlayAsync(table, 1, 2);
        var memory = await WaitForChaptersAsync(table, 1);

        // The first try's chapter summary was not stored on its own: the close is one job, and its retry wrote both.
        Assert.Single(memory.Chapters!);
        Assert.Equal("SYNOPSIS-AT-LAST", Assert.Single(memory.Synopses!).Text);
        Assert.Equal(2, table.Llm.ChapterRequests.Count);
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE adventure_id = $id AND hook = 'chapters' AND round = 1 AND attempts = 2",
            table.Id));
    }

    [Fact]
    public async Task A_synopsis_longer_than_the_dm_prompt_holds_is_asked_for_once_more_shorter_with_a_reply_cap_tied_to_its_length()
    {
        var table = await Playing(fallback: 2);
        var tooLong = string.Join(" ", Enumerable.Range(1, 200).Select(n => $"Event {n} happened."));
        table.Llm.Synopsis = Sequence(Completion($$"""{"story_synopsis":"{{tooLong}}"}"""), Completion("""{"story_synopsis":"SYNOPSIS-SHORT"}"""));

        await PlayAsync(table, 1, 2);
        var memory = await WaitForChaptersAsync(table, 1);

        Assert.Equal("SYNOPSIS-SHORT", Assert.Single(memory.Synopses!).Text);
        Assert.Equal(2, table.Llm.SynopsisRequests.Count);
        // The second asks for it again within the synopsis's room in the DM's prompt (5% of 19,660 characters, less the heading), after the first.
        var retry = MessagesOf(table.Llm.SynopsisRequests[1]);
        Assert.Contains("Event 200 happened.", retry[^2].Content);
        Assert.Matches(@"^Your synopsis has \d{4} characters, more than the Dungeon Master's notes hold\. Write it again in at most 9\d\d characters", retry[^1].Content);
        // The reply cap follows the length asked for (twice it in tokens, and room to think), below the chapter summary's.
        var cap = table.Llm.SynopsisRequests[0].Body.GetProperty("max_tokens").GetInt32();
        Assert.InRange(cap, 2048 + 500, 2048 + 700);
        Assert.True(cap < table.Llm.ChapterRequests[0].Body.GetProperty("max_tokens").GetInt32());
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM call_log WHERE purpose = 'synopsis' AND retry = 1") == 1, "the retry in the call log");
    }

    [Fact]
    public async Task A_synopsis_still_too_long_is_stored_whole_and_the_dm_reads_its_end_from_a_sentences_start()
    {
        var table = await Playing(fallback: 2);
        var tooLong = string.Join(" ", Enumerable.Range(1, 200).Select(n => $"Event {n} happened."));
        table.Llm.Synopsis = Completion($$"""{"story_synopsis":"{{tooLong}}"}""");

        await PlayAsync(table, 1, 2);
        Assert.Equal(tooLong, Assert.Single((await WaitForChaptersAsync(table, 1)).Synopses!).Text);
        await PlayAsync(table, 3, 3);

        var system = table.DmMessages(table.DmRequests.Count - 1)[0].Content;
        var section = system[system.IndexOf("<synopsis>", StringComparison.Ordinal)..system.IndexOf("</synopsis>", StringComparison.Ordinal)];
        // Where the story stands now stays; the cut takes the oldest events, at a sentence's start.
        Assert.Contains("Event 200 happened.\n", section);
        Assert.DoesNotContain("Event 1 happened.", section);
        Assert.Matches(@"^<synopsis>\n\[…shortened\] Event \d+ happened\. ", section);
    }

    [Fact]
    public async Task A_rebuild_from_a_round_in_a_closed_chapter_closes_that_chapter_and_the_later_ones_again_and_keeps_the_earlier()
    {
        var table = await Playing(fallback: 3);
        table.Llm.Chapter = ChapterByRounds();
        await PlayAsync(table, 1, 7);
        var before = await WaitForChaptersAsync(table, 2);
        Assert.Equal([(0, 2), (3, 5)], before.Chapters!.Select(c => (c.FirstRound, c.LastRound)));
        var chapterCalls = table.Llm.ChapterRequests.Count;
        var closedAt = _app.Text("SELECT closed_at FROM chapters WHERE adventure_id = $id AND first_round = 0", table.Id);

        // Rebuilding from round 4 drops chapter 2 (rounds 3 to 5) and the synopsis built with it, and closes it again from round 3.
        var rebuilt = await table.Admin.Rebuild(table.Id, 4);
        Assert.Contains("\"fromRound\":4,\"rounds\":3,\"chaptersFrom\":3", await rebuilt.Content.ReadAsStringAsync());
        var after = await table.Admin.WaitForMemoryAsync(table.Id,
            m => m.Rounds.Count == 7 && m.Chapters!.Count == 2 && m.ChapterJobs!.All(j => j.State == "done"), "the rebuild");

        Assert.Equal([(0, 2), (3, 5)], after.Chapters!.Select(c => (c.FirstRound, c.LastRound)));
        Assert.Equal(closedAt, _app.Text("SELECT closed_at FROM chapters WHERE adventure_id = $id AND first_round = 0", table.Id));
        Assert.Equal(chapterCalls + 1, table.Llm.ChapterRequests.Count);
        Assert.Contains("rounds 3 to 5", UserOf(table.Llm.ChapterRequests[^1]));
        // The synopsis built through chapter 2 went and was written again; the one of chapter 1 stays in the history.
        Assert.Equal([5, 2], after.Synopses!.Select(s => s.ThroughRound));
        Assert.Contains("Chapter 2 (rounds 3 to 5): CHAPTER-3-5 passed.", UserOf(table.Llm.SynopsisRequests[^1]));
    }

    [Fact]
    public async Task A_rebuild_keeps_a_pinned_chapter_summary_and_a_pinned_synopsis_and_closes_the_other_chapters_around_them()
    {
        var table = await Playing(fallback: 3);
        table.Llm.Chapter = ChapterByRounds();
        await PlayAsync(table, 1, 7);
        await WaitForChaptersAsync(table, 2);
        // The host's values (#22 writes them; the flag is set here directly).
        _app.Scalar("UPDATE chapters SET pinned = 1, summary = 'HOST-CHAPTER' WHERE adventure_id = $id AND first_round = 3 RETURNING id", table.Id);
        _app.Scalar("UPDATE synopses SET pinned = 1 WHERE id = (SELECT MAX(id) FROM synopses WHERE adventure_id = $id) RETURNING id", table.Id);
        var pinned = _app.Text("SELECT text FROM synopses WHERE adventure_id = $id AND pinned = 1", table.Id);
        var synopsisCalls = table.Llm.SynopsisRequests.Count;

        await table.Admin.Rebuild(table.Id, 0);
        var after = await table.Admin.WaitForMemoryAsync(table.Id,
            m => m.Rounds.Count == 7 && m.Chapters!.Count == 2 && m.ChapterJobs!.All(j => j.State == "done"), "the rebuild");

        Assert.Equal([(0, 2, "CHAPTER-0-2 passed.", false), (3, 5, "HOST-CHAPTER", true)],
            after.Chapters!.Select(c => (c.FirstRound, c.LastRound, c.Summary, c.Pinned)));
        // The pinned synopsis is the only one left, and stays the current one: no refresh replaces it.
        Assert.Equal([(pinned!, true)], after.Synopses!.Select(s => (s.Text, s.Pinned)));
        Assert.Equal(synopsisCalls, table.Llm.SynopsisRequests.Count);
    }

    [Fact]
    public async Task A_later_dm_turn_reads_the_synopsis_and_the_open_chapters_rounds_as_its_scene()
    {
        var table = await Playing(fallback: 2);
        table.Llm.Synopsis = Completion("""{"story_synopsis":"SYNOPSIS-OF-THE-STORY"}""");

        // Chapter 1 (rounds 0 and 1) closes with round 2's action; round 3's turn is the first to read it.
        await PlayAsync(table, 1, 2);
        await WaitForChaptersAsync(table, 1);
        await PlayAsync(table, 3, 3);

        var messages = table.DmMessages(table.DmRequests.Count - 1);
        var system = messages[0].Content;
        Assert.Contains("## The story so far\n<synopsis>\nSYNOPSIS-OF-THE-STORY\n</synopsis>", system);
        Assert.True(system.IndexOf("SYNOPSIS-OF-THE-STORY", StringComparison.Ordinal) < system.IndexOf("<character-sheets>", StringComparison.Ordinal));
        // Rounds 1 and 2 are the two newest, verbatim; round 2 is in the open chapter, so the scene has nothing else to show.
        Assert.DoesNotContain("Current scene", messages[^1].Content);
        // Neither the synopsis nor the chapter summary is a memory: the retrieval (#20) never offers them in the round's notes.
        Assert.DoesNotContain("SYNOPSIS-OF-THE-STORY", messages[^1].Content);
        Assert.DoesNotContain("A quiet chapter passed.", string.Join("\n", messages.Select(m => m.Content)));
    }

    [Fact]
    public async Task The_read_limit_counts_on_the_synopsis_once_the_adventure_has_one()
    {
        var table = await Playing(fallback: 2);
        await PlayAsync(table, 1, 1);
        var before = (await table.Round(table.Bob)).ActionReadLimit!.Value;

        await PlayAsync(table, 2, 2);
        await WaitForChaptersAsync(table, 1);
        var after = (await table.Round(table.Bob)).ActionReadLimit!.Value;

        // The synopsis's cap is 5% of the budget (8,192 − 2,048 tokens at 3.2 characters, 19,660), of which the read limit's two thirds share
        // goes: 655 characters less for the one acting character, rounded down to hundreds.
        Assert.InRange(before - after, 600, 700);
    }

    /// <summary>The host's view of the open chapter.</summary>
    private sealed record ChapterStatusRow(int Number, int FromRound, int Rounds, int? EndsWith, int FallbackRounds, bool CanEnd);
}
