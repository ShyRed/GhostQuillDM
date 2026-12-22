using System.Net;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// Retrieved memories in the DM turn's prompt (#20, spec §6, ADR-0026): section 10 filled greedily within its cap in the retrieval's order, without
/// the round summaries the prompt already shows; end to end, a later turn reads the fact its round is about, DM-only memories reach the DM and never
/// the players, the same state gives the same prompt, a rebuild rebuilds the index, and migration 0019 indexes the memories of a version 18
/// database.
/// </summary>
public sealed class RetrievalPromptTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private TestApp _app;

    public RetrievalPromptTests() => _app = NewApp();

    private TestApp NewApp() => new(dataDirectory: _directory, settings: new Dictionary<string, string> { ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050" });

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

    private static readonly OpeningInput Adventure = new("en", "The Sunken Crown", "A drowned kingdom rises.", "Fantasy", "Wistful", "", "",
        Adventures.DeathMode.Heroic, [new PromptCharacter("Mira", "Cartographer", "Inky fingers", "Exiled", [new("Wits", 2)], 10, 10, [], [], Id: 1)]);

    private static DmMemory Memory(IReadOnlyList<RetrievedMemory> memories, IReadOnlyList<RoundSummary>? summaries = null, int verbatimFrom = 0,
        int summariesFrom = 0, IEnumerable<int>? sceneEnds = null) =>
        new("", [], summaries ?? [], Chapters(sceneEnds ?? []), [], new AliasMatcher([]), memories, verbatimFrom, summariesFrom);

    /// <summary>Closed chapters without summaries, each ending with one of <paramref name="ends"/> (#21): only where the open chapter, the scene, begins.</summary>
    private static List<ChapterText> Chapters(IEnumerable<int> ends)
    {
        var sorted = ends.Order().ToList();
        return [.. sorted.Select((end, i) => new ChapterText(i + 1, i == 0 ? 0 : sorted[i - 1] + 1, end, ""))];
    }

    private static List<PastRound> History(int rounds) => [.. Enumerable.Range(0, rounds)
        .Select(n => new PastRound(n, n == 0 ? [] : [new RevealedAction(1, "Mira", false, $"ACTION-{n}")], $"NARRATION-{n} " + new string('x', 300)))];

    private static TurnInput Turn(IReadOnlyList<PastRound> history, DmMemory memory, int contextSize = 8192) =>
        new(Adventure, "BIBLE", history.Count == 0 ? 1 : history[^1].Number + 1, history,
            [new RevealedAction(1, "Mira", false, "Mira looks around.") { ActionId = 7 }], contextSize, 2048, Memory: memory);

    /// <summary>The memories block of the round's notes ("Remembered:" to the end of the notes), or empty.</summary>
    private static string Block(TurnPlan plan)
    {
        var last = plan.Messages[^1].Content;
        var at = last.IndexOf("Remembered:", StringComparison.Ordinal);
        return at < 0 ? "" : last[at..last.LastIndexOf("</dm-notes>", StringComparison.Ordinal)].TrimEnd();
    }

    [Fact]
    public void Retrieved_memories_fill_their_cap_greedily_in_the_retrievals_order_whole_and_one_too_long_gives_way_to_the_next()
    {
        var memories = new List<RetrievedMemory> { new(1, 0, "fact", "MEM-A " + new string('a', 250), 5, "public") };
        memories.Add(new(2, 0, "fact", "MEM-BIG " + new string('b', 1400), 9, "public"));
        memories.AddRange(Enumerable.Range(3, 12).Select(n => new RetrievedMemory(n, 0, "fact", $"MEM-{n} " + new string('m', 250), 5, n == 4 ? "dm_only" : "public")));

        var plan = DmPrompts.TryPlan(Turn(History(3), Memory(memories)))!;

        var block = Block(plan);
        var cap = (int)((8192 - 2048) * 3.2 * 0.08);
        // The notes' heading is paid by the first block: here the memories, the only one.
        Assert.InRange(DmPrompts.Length(plan.Messages[^1].Content[..plan.Messages[^1].Content.LastIndexOf("</dm-notes>", StringComparison.Ordinal)]), 1, cap + 400);
        Assert.InRange(DmPrompts.Length(block), 1, cap);
        // Whole memories in the retrieval's order; the long one does not fit and the shorter ones after it still go in, until the cap.
        var shown = Enumerable.Range(1, 14).Where(n => block.Contains(n == 2 ? "MEM-BIG" : n == 1 ? "MEM-A" : $"MEM-{n} ", StringComparison.Ordinal)).ToList();
        Assert.Equal([1, .. Enumerable.Range(3, shown.Count - 1)], shown);
        Assert.InRange(shown.Count, 3, 6);
        Assert.Contains("MEM-4 " + new string('m', 250) + " (secret)", block);
        Assert.All(block.Split('\n').Skip(1), line => Assert.StartsWith("- Round 0: MEM-", line));
    }

    [Fact]
    public void Round_summaries_the_prompt_shows_compacted_verbatim_or_as_the_scene_are_not_retrieved_again_but_facts_are()
    {
        // Rounds 3 and 4 are compacted, 5 to 11 verbatim, a scene began after round 1 (rounds 2 to 9 are the scene's).
        var summaries = Enumerable.Range(0, 12).Select(n => new RoundSummary(n, $"SUMMARY-{n} happened.")).ToList();
        var retrieved = Enumerable.Range(0, 12).Select(n => new RetrievedMemory(100 + n, n, "round_summary", $"RETRIEVED-SUMMARY-{n}.", 5, "public"))
            .Concat([new RetrievedMemory(1, 3, "fact", "FACT-3.", 5, "dm_only"), new RetrievedMemory(2, 10, "fact", "FACT-10.", 5, "public")]).ToList();

        var plan = DmPrompts.TryPlan(Turn(History(12), Memory(retrieved, summaries, verbatimFrom: 5, summariesFrom: 3, sceneEnds: [1]), contextSize: 16384))!;

        var block = Block(plan);
        Assert.Equal(["RETRIEVED-SUMMARY-0.", "RETRIEVED-SUMMARY-1.", "FACT-3. (secret)", "FACT-10."],
            block.Split('\n').Skip(1).Select(l => l[(l.IndexOf(": ", StringComparison.Ordinal) + 2)..]));
        Assert.Equal((5, 3), (plan.VerbatimFrom, plan.SummariesFrom));
    }

    [Fact]
    public void In_a_scene_longer_than_its_cap_the_summaries_it_cannot_show_are_retrieved()
    {
        // Round 30, no round ever ended a scene: the scene is every round, its block holds only the newest of the rounds the prompt does not show
        // otherwise. Rounds 20 on are compacted or verbatim.
        var summaries = Enumerable.Range(0, 30).Select(n => new RoundSummary(n, $"SUMMARY-{n} " + new string('s', 120))).ToList();
        var retrieved = Enumerable.Range(0, 30).Select(n => new RetrievedMemory(100 + n, n, "round_summary", $"SUMMARY-{n} " + new string('s', 120), 5, "public"))
            .ToList();

        var plan = DmPrompts.TryPlan(Turn(History(30), Memory(retrieved, summaries, verbatimFrom: 26, summariesFrom: 20)))!;

        var notes = plan.Messages[^1].Content;
        var block = Block(plan);
        var elsewhere = string.Join("\n", plan.Messages.Take(plan.Messages.Count - 1).Select(m => m.Content)) + notes[..Math.Max(0, notes.IndexOf("Remembered:", StringComparison.Ordinal))];
        bool In(string text, int n) => text.Contains($"SUMMARY-{n} ", StringComparison.Ordinal) || text.Contains($"NARRATION-{n} ", StringComparison.Ordinal);
        var scene = notes[notes.IndexOf("Current scene", StringComparison.Ordinal)..notes.IndexOf("Remembered:", StringComparison.Ordinal)];
        // The scene shows a few of the newest rounds before the compacted ones; the memories hold older ones, none shown elsewhere.
        Assert.InRange(Enumerable.Range(0, 20).Count(n => In(scene, n)), 1, 10);
        Assert.Contains("SUMMARY-0 ", block);
        Assert.All(Enumerable.Range(0, 30), n => Assert.False(In(block, n) && In(elsewhere, n), $"Round {n} is shown twice."));
        // Each round the cap allows is in one place or the other: only the memories' own cap leaves some out.
        var missing = Enumerable.Range(0, 30).Where(n => !In(block, n) && !In(elsewhere, n)).ToList();
        Assert.True(missing.Count == 0 || DmPrompts.Length(block) > (int)((8192 - 2048) * 3.2 * 0.08) - 200, string.Join(", ", missing));
    }

    [Fact]
    public void The_system_message_does_not_depend_on_what_the_retrieval_offers()
    {
        // Round 4 at 8k with a long bible: every older round is verbatim, so the bible takes what the rounds leave beyond its cap.
        var bible = string.Join(" ", Enumerable.Range(0, 2000).Select(n => $"lore{n}"));
        TurnPlan Plan(IReadOnlyList<RetrievedMemory> memories) =>
            DmPrompts.TryPlan(Turn(History(4), Memory(memories)) with { Bible = bible })!;
        IReadOnlyList<RetrievedMemory>[] offers =
        [
            [],
            [new(1, 1, "fact", new string('a', 100), 5, "public")],
            [new(1, 1, "fact", new string('a', 1000), 5, "public")],
            [new(1, 1, "fact", new string('a', 1300), 5, "public")],
            [.. Enumerable.Range(1, 30).Select(n => new RetrievedMemory(n, 1, "fact", new string('b', 60), 5, "public"))],
        ];

        var systems = offers.Select(o => Plan(o).Messages[0].Content).ToList();

        Assert.All(systems, system => Assert.Equal(systems[0], system));
        // The bible is cut beyond its cap (some 500 words): the cut that the memories' size once moved.
        Assert.Contains(" lore600 ", systems[0]);
        Assert.DoesNotContain(" lore1999", systems[0]);
        Assert.Contains(new string('a', 100), Block(Plan(offers[1])));
        Assert.Equal("", Block(Plan(offers[3])));
    }

    /// <summary>A started adventure in round 1's player phase (bob plays Mira); the DM answers the bible, the opening, then <paramref name="turns"/>.</summary>
    private async Task<Table> Playing(Func<HttpContext, Task> archivist, params string[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), .. turns.Select(t => Reply(t))]));
        table.Llm.Archivist = archivist;
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>Bob acts in round <paramref name="round"/> (making the turn before final, which is archived), and the DM turn of that round is written.</summary>
    private static async Task PlayRoundAsync(Table table, int round, string action)
    {
        await table.ActOk(table.Bob, round, action);
        await table.WaitForPhaseAsync(round + 1, "players");
    }

    /// <summary>Answers each Archivist request with the reply for its round ("Round n." in its record), or the quiet result.</summary>
    private static Func<HttpContext, Task> ByRound(Func<int, string?> reply) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        var round = Enumerable.Range(0, 50).FirstOrDefault(n => user.Contains($"Round {n}.", StringComparison.Ordinal), -1);
        return Completion(round >= 0 && reply(round) is { } found ? found : QuietRound)(context);
    };

    private static string Facts(string summary, params (string Text, int Importance, string Visibility, string[] Entities)[] facts) => Json(new
    {
        round_summary = summary, summary_importance = 3,
        facts = facts.Select(f => new { text = f.Text, importance = f.Importance, visibility = f.Visibility, entities = f.Entities }).ToArray(),
        thread_changes = Array.Empty<object>(), scene_ended = false,
    });

    /// <summary>The DM's turn requests (not the bible's or the opening's), in order, as their messages' contents.</summary>
    private static List<List<string>> TurnPrompts(Table table) =>
        [.. table.DmRequests.Skip(2).Select(r => r.Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList())];

    [Fact]
    public async Task A_later_turn_retrieves_the_fact_its_round_is_about_and_dm_only_memories_reach_the_dm_but_never_the_players()
    {
        var table = await Playing(ByRound(round => round == 0
                ? Facts("The party met at the harbour.",
                    ("OSWIN-SECRET: the lighthouse keeper hid the silver key under the third step.", 4, "dm_only", ["Oswin"]),
                    ("MILL-FACT: the old mill burned down long ago.", 6, "public", []))
                : null),
            "Gulls cry.", "Rain falls.", "The stairs creak.", "The stairs creak again.");

        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await PlayRoundAsync(table, 2, "Mira waits for the rain to stop.");
        await PlayRoundAsync(table, 3, "Mira climbs the LIGHTHOUSE stairs and looks for the key.");

        var prompts = TurnPrompts(table);
        var notes = prompts[2][^1];
        var block = notes[notes.IndexOf("Remembered:", StringComparison.Ordinal)..notes.LastIndexOf("</dm-notes>", StringComparison.Ordinal)];
        // The fact the round is about comes first, ahead of a more important one; it is marked secret, for the DM only.
        Assert.Contains("- Round 0: OSWIN-SECRET: the lighthouse keeper hid the silver key under the third step. (secret)", block);
        Assert.True(block.IndexOf("OSWIN-SECRET", StringComparison.Ordinal) < block.IndexOf("MILL-FACT", StringComparison.Ordinal), block);
        Assert.True(notes.IndexOf("Remembered:", StringComparison.Ordinal) < notes.IndexOf("Round 3: what the player characters do now", StringComparison.Ordinal));
        // Before it, the more important fact went first: what the round is about decides.
        var earlier = prompts[0][^1];
        Assert.True(earlier.IndexOf("MILL-FACT", StringComparison.Ordinal) < earlier.IndexOf("OSWIN-SECRET", StringComparison.Ordinal), earlier);
        // The round summaries the prompt shows verbatim around are not repeated.
        Assert.DoesNotContain("The party met at the harbour.", block);

        // The same state gives the same prompt: a regeneration sends it again, byte for byte.
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(3)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(3) == "The stairs creak again.", "the regenerated turn");
        Assert.Equal(table.DmRequests[^2].Body.GetProperty("messages").GetRawText(), table.DmRequests[^1].Body.GetProperty("messages").GetRawText());

        // Nothing of it reaches a player: not the round, the adventure, the sheets, nor the feed's replay.
        var seen = new List<string>
        {
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/round"),
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}"),
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/characters"),
        };
        await using (var stream = await table.Stream(table.Bob))
        {
            var (turn, before) = await stream.UntilAsync("dm_turn");
            while (!turn.Data.Contains("\"round\":3", StringComparison.Ordinal))
            {
                seen.AddRange(before.Select(e => e.Data).Append(turn.Data));
                (turn, before) = await stream.UntilAsync("dm_turn");
            }
            seen.AddRange(before.Select(e => e.Data).Append(turn.Data));
        }
        Assert.All(seen, text => Assert.DoesNotContain("OSWIN-SECRET", text));
        Assert.All(seen, text => Assert.DoesNotContain("silver key", text));
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync($"/api/admin/calls")).StatusCode);
    }

    /// <summary>The adventure's index tables hold exactly its memories' rows, and FTS5 finds them consistent.</summary>
    private void AssertIndexInStep(long id)
    {
        foreach (var table in new[] { MemoryIndex.WordsTable(id), MemoryIndex.TrigramsTable(id) })
        {
            Assert.Equal(_app.Scalar("SELECT COUNT(*) FROM memories WHERE adventure_id = $id", id), _app.Scalar($"SELECT COUNT(*) FROM {table}"));
            Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM {table} f WHERE NOT EXISTS (SELECT 1 FROM memories m WHERE m.id = f.rowid)"));
            Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM memories m WHERE m.adventure_id = $id AND NOT EXISTS (SELECT 1 FROM {table} f WHERE f.rowid = m.id)", id));
            _app.Scalar($"INSERT INTO {table} ({table}) VALUES ('integrity-check') RETURNING 0");
        }
    }

    [Fact]
    public async Task A_rebuild_rebuilds_the_index_and_later_turns_retrieve_what_it_derived()
    {
        var version = "OLD";
        var table = await Playing(ByRound(round => Facts($"Round {round} passed.", ($"{version}-FACT-{round}: the lighthouse lamp flickered.", 5, "public", []))),
            "Gulls cry.", "Rain falls.", "The lamp glows.");
        await PlayRoundAsync(table, 1, "Mira walks along the shore.");
        await PlayRoundAsync(table, 2, "Mira waits.");
        await table.Admin.WaitForArchivedAsync(table.Id, 1);
        AssertIndexInStep(table.Id);
        var (words, trigrams) = (MemoryIndex.WordsTable(table.Id), MemoryIndex.TrigramsTable(table.Id));
        Assert.True(_app.Scalar($"SELECT COUNT(*) FROM {words} WHERE {words} MATCH 'old*'") >= 2);

        version = "NEW";
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);
        // The rebuild drops what it drops from the index at once.
        Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM {words} WHERE {words} MATCH 'old*'"));
        Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM {trigrams} WHERE {trigrams} MATCH '\"OLD-\"'"));
        await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 2 && m.Memories.Count(x => x.Text.StartsWith("NEW-", StringComparison.Ordinal)) == 2,
            "the rebuilt memory");

        // The next turn indexes what the rounds derived again, and reads it.
        await PlayRoundAsync(table, 3, "Mira climbs to the lighthouse lamp.");
        var notes = TurnPrompts(table)[2][^1];
        Assert.Contains("NEW-FACT-0: the lighthouse lamp flickered.", notes);
        Assert.Contains("NEW-FACT-1: the lighthouse lamp flickered.", notes);
        Assert.DoesNotContain("OLD-FACT", notes);
        AssertIndexInStep(table.Id);

        // Finishing the adventure drops its index: no DM turn reads it any more.
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM sqlite_master WHERE name IN ('{words}', '{trigrams}')"));

        // Deleting the adventure deletes its index.
        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Equal(0, _app.Scalar($"SELECT COUNT(*) FROM sqlite_master WHERE name IN ('{words}', '{trigrams}')"));
    }

    [Fact]
    public async Task Migration_0019_indexes_the_memories_of_a_version_18_database()
    {
        long id;
        await using (var table = await Playing(ByRound(round => Facts($"Round {round} passed.", ($"Jörg betrat die Drachenhöhle in Runde {round}.", 5, "public", ["Jörg"]))),
            "Gulls cry.", "Rain falls."))
        {
            _tables.Remove(table);
            id = table.Id;
            await PlayRoundAsync(table, 1, "Mira walks along the shore.");
            await PlayRoundAsync(table, 2, "Mira waits.");
            await table.Admin.WaitForArchivedAsync(table.Id, 1);
        }
        _app.Dispose();
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // 0020's tables (#21) and 0021's (#24) go too, so the migrations after 18 can run again.
            command.CommandText = EmbeddingTests.UndoMigration0021 + " DROP TABLE chapter_ends; DROP TABLE synopses; DROP TABLE chapters; "
                + "DROP TRIGGER memories_version_insert; DROP TRIGGER memories_version_delete; DROP TABLE memory_versions; "
                + $"DROP TABLE memory_indexes; DROP TABLE IF EXISTS {MemoryIndex.WordsTable(id)}; DROP TABLE IF EXISTS {MemoryIndex.TrigramsTable(id)}; "
                + "PRAGMA user_version = 18;";
            command.ExecuteNonQuery();
        }
        // A memory written decomposed before #20 is indexed normalized.
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA foreign_keys = ON;
                INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
                SELECT adventure_id, round_id, round, 'fact', 'Die Bru' || char(776) || 'cke ist eingestürzt.', 4, 'dm_only', 'x' FROM round_archives
                WHERE adventure_id = $id AND round = 1;
                """;
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }
        _app = NewApp();
        (await _app.Browser().GetAsync("/health")).EnsureSuccessStatusCode();

        Assert.Equal(GhostQuillDM.Data.Migrator.Scripts().Max(s => s.Number), _app.Scalar("PRAGMA user_version"));
        Assert.True(_app.Count("memories") >= 5);
        // Every adventure with memories has a version; its first retrieval indexes them.
        Assert.Equal(_app.Count("memories"), _app.Scalar("SELECT version FROM memory_versions WHERE adventure_id = $id", id));
        var retrieval = new FtsMemoryRetrieval(new GhostQuillDM.Data.Db(_app.DatabasePath), NullLogger<FtsMemoryRetrieval>.Instance);
        var found = await retrieval.RetrieveAsync(new MemoryQuery(id, 3, "de", [], ["Mira sucht die drachenhohle und die BRÜCKE."]));
        AssertIndexInStep(id);
        // Found by a word without its umlaut, and by one written decomposed, in any case: the three facts before the round summaries.
        Assert.Equal(["Die Brücke ist eingestürzt.", "Jörg betrat die Drachenhöhle in Runde 0.", "Jörg betrat die Drachenhöhle in Runde 1."],
            found.Take(3).Select(m => GhostQuillDM.StoryNames.Normalize(m.Text)).Order(StringComparer.Ordinal));
    }
}
