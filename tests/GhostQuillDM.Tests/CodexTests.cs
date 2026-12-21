using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.CodexApi;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// The Codex (#22, spec §6 Codex and §8, ADR-0030): the host and the players read the adventure's public memory (characters, public cards with
/// their public notes, chapters, the synopsis); nothing DM-only ever reaches a player, a user who only asked to join or an outsider; the host
/// asks for the DM-only view explicitly (staying surprised otherwise); every host edit is pinned, the Archivist may only add notes to it, a
/// rebuild keeps it, and the host can give it back; the host's names are taken for a pass running behind; finishing closes the open chapter; the
/// feed tells the table of an edit without a secret's content.
/// </summary>
public sealed class CodexTests : IAsyncDisposable
{
    /// <summary>In every DM-only text of these tests, so a scan of a response finds any secret that leaked.</summary>
    private const string Marker = "ZQX-SECRET";

    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    public CodexTests() => _app = new TestApp(dataDirectory: _directory, settings: new Dictionary<string, string>
    {
        ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050",
        ["GhostQuill:DmTurnReadsMemory"] = "false",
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
    /// A started adventure in round 1's player phase (bob plays Mira; with <paramref name="hostPlays"/> alice plays Corin too), a chapter fallback of
    /// <paramref name="fallback"/> rounds, the Archivist answering <paramref name="archivist"/> by round (the quiet result otherwise).
    /// </summary>
    private async Task<Table> Playing(Dictionary<int, string>? archivist = null, int fallback = 10, bool hostPlays = false)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply($"SECRET-BIBLE {Marker}"), Reply("The tide turns."),
            .. Enumerable.Range(1, 30).Select(n => Reply($"NARRATION-{n}."))]));
        _tables.Add(table);
        table.Llm.Archivist = ByRound(archivist ?? []);
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = fallback })).EnsureSuccessStatusCode();
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>Answers each Archivist request with the reply for its round ("Round n." in its record), or the quiet result.</summary>
    private static Func<HttpContext, Task> ByRound(Dictionary<int, string> replies) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        var reply = replies.FirstOrDefault(r => user.Contains($"Round {r.Key}.", StringComparison.Ordinal)).Value ?? QuietRound;
        return Completion(reply)(context);
    };

    private static string Result(string summary, object[]? facts = null, object[]? newCards = null, object[]? updates = null, object[]? notes = null,
        object[]? retired = null, object[]? threads = null) => Json(new
    {
        round_summary = summary,
        summary_importance = 3,
        facts = facts ?? [],
        thread_changes = threads ?? [],
        new_cards = newCards ?? [],
        card_updates = updates ?? [],
        card_notes = notes ?? [],
        retired_cards = retired ?? [],
        scene_ended = false,
    });

    private static object NewCard(string name, string kind = "npc", string[]? aliases = null, string description = "", string visibility = "public") =>
        new { name, kind, aliases = aliases ?? [], description, visibility };

    private static object Update(string card, string field, string value) => new { card, field, value };

    private static object Note(string card, string note, string visibility = "public") => new { card, note, visibility };

    /// <summary>Bob acts in rounds <paramref name="from"/> to <paramref name="to"/>; each action makes the round before final and starts the round's turn.</summary>
    private static async Task PlayAsync(Table table, int from, int to)
    {
        for (var round = from; round <= to; round++)
        {
            await table.ActOk(table.Bob, round, $"Mira acts in round {round}.");
            await table.WaitForPhaseAsync(round + 1, "players");
        }
    }

    /// <summary>Waits until rounds up to <paramref name="round"/> are archived and every chapters job is settled.</summary>
    private static Task<MemoryViewRow> SettledAsync(Table table, int round) =>
        table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Exists(r => r.Round == round) && m.Jobs.All(j => j.State is "done" or "skipped")
            && m.ChapterJobs!.All(j => j.State is "done" or "skipped"), $"rounds up to {round} archived and their chapters settled");

    /// <summary>
    /// Round 0 makes a public innkeeper with a public and a DM-only note, a DM-only faction, a public place and a quest, a public and a DM-only fact
    /// and a thread; round 1 retires the place. With a fallback of 2, chapter 1 (rounds 0 and 1) closes once round 1 is archived.
    /// </summary>
    private async Task<Table> SecretsAsync()
    {
        var table = await Playing(new Dictionary<int, string>
        {
            [0] = Result("Mira arrives at the Drowned Bell.",
                facts:
                [
                    new { text = "Mira reached Eldmoor.", importance = 4, visibility = "public", entities = new[] { "Eldmoor" } },
                    new { text = $"{Marker}: the wine is poisoned.", importance = 8, visibility = "dm_only", entities = new[] { "Jörg" } },
                ],
                newCards:
                [
                    NewCard("Jörg", aliases: ["the innkeeper"], description: "The innkeeper of the Drowned Bell."),
                    NewCard("Cult of the Tide", "faction", description: $"{Marker} plans", visibility: "dm_only"),
                    NewCard("Eldmoor", "place", description: "A village by the sea."),
                    NewCard("Find the Crown", "quest", description: "Mira seeks the drowned crown."),
                ],
                notes: [Note("Jörg", "He waves at Mira."), Note("Jörg", $"{Marker}: he poisons the wine.", "dm_only")],
                threads: [new { op = "open", thread = "The poisoned wine", note = $"{Marker}: who poisoned it?" }]),
            [1] = Result("The sea takes Eldmoor.", retired: [Note("Eldmoor", "The sea took it.")]),
        }, fallback: 2);
        await PlayAsync(table, 1, 2);
        await SettledAsync(table, 1);
        return table;
    }

    [Fact]
    public async Task Players_read_the_public_codex_and_nothing_dm_only_reaches_a_player_a_requester_or_an_outsider()
    {
        var table = await SecretsAsync();
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        var code = (await table.Alice.GetAdventure(table.Id)).InviteCode;
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();
        var (dave, _) = await _app.ActiveUser(table.Admin, "dave");

        var codex = await table.Bob.CodexOk(table.Id);

        Assert.False(codex.Secrets);
        Assert.False(codex.Host || codex.CanEdit);
        Assert.Equal(["Jörg", "Eldmoor", "Find the Crown"], codex.Cards.Select(c => c.Name));
        var joerg = codex.Cards[0];
        Assert.Equal(("npc", "public", "active", "archivist"), (joerg.Kind, joerg.Visibility, joerg.Status, joerg.Origin));
        Assert.Equal(["the innkeeper"], joerg.Aliases);
        Assert.Equal("The innkeeper of the Drowned Bell.", joerg.Description);
        Assert.Equal(["He waves at Mira."], joerg.Notes.Select(n => n.Text));
        // A retired card shows as retired, with why.
        var eldmoor = codex.Cards[1];
        Assert.Equal(("place", "retired"), (eldmoor.Kind, eldmoor.Status));
        Assert.Equal(["The sea took it."], eldmoor.Notes.Select(n => n.Text));
        Assert.Equal("quest", codex.Cards[2].Kind);
        Assert.Equal([new CodexChapterRow(1, 0, 1, "A quiet chapter passed.", false)], codex.Chapters);
        Assert.Equal(new CodexSynopsisRow(1, 1, "The story so far, in brief.", false), codex.Synopsis);
        var mira = Assert.Single(codex.Characters);
        Assert.Equal(("Mira", "Exiled cartographer", "playing", "bob"), (mira.Name, mira.Concept, mira.Status, mira.Player));
        Assert.Null(codex.Threads);
        Assert.Null(codex.Facts);

        // Every Codex endpoint, for a player, a user who only asked to join, an outsider and nobody: never a secret.
        var anonymous = _app.CreateClient();
        foreach (var (who, name) in new[] { (table.Bob, "player"), (carol, "requester"), (dave, "outsider"), (anonymous, "anonymous") })
        {
            var cardId = joerg.Id;
            var expected = name switch { "player" => HttpStatusCode.Forbidden, "anonymous" => HttpStatusCode.Unauthorized, _ => HttpStatusCode.NotFound };
            HttpResponseMessage[] responses =
            [
                await who.Codex(table.Id), await who.Codex(table.Id, secrets: true),
                await who.CreateCard(table.Id, Card("Bell Tower", "place")), await who.UpdateCard(table.Id, cardId, Card("Jörg")),
                await who.CreateCard(table.Id, new { kind = "place" }), await who.AddNote(table.Id, cardId, "A note."), await who.UnpinCard(table.Id, cardId),
                await who.SetChapter(table.Id, 1, "Mine."), await who.UnpinChapter(table.Id, 1), await who.SetSynopsis(table.Id, "Mine."),
                await who.UnpinSynopsis(table.Id),
            ];
            foreach (var (response, index) in responses.Select((r, i) => (r, i)))
            {
                var body = await response.Content.ReadAsStringAsync();
                Assert.DoesNotContain(Marker, body);
                Assert.DoesNotContain("Cult of the Tide", body);
                Assert.Equal(index == 0 && name == "player" ? HttpStatusCode.OK : expected, response.StatusCode);
                if (name == "player" && index > 0)
                {
                    Assert.Equal("not_host", await response.ErrorCode());
                }
            }
        }
        // Nothing the requests asked for was written.
        Assert.Equal(4, _app.Scalar("SELECT COUNT(*) FROM entity_cards WHERE adventure_id = $id", table.Id));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM card_values WHERE source = 'host'"));
        // Nor does the player's feed hold anything of it.
        Assert.DoesNotContain(Marker, string.Join("\n", _app.Text("SELECT group_concat(data, char(10)) FROM feed_events WHERE adventure_id = $id", table.Id)));
    }

    [Fact]
    public async Task The_host_sees_the_players_view_until_asking_for_the_secrets_and_then_everything_dm_only_marked_but_never_the_bible()
    {
        var table = await SecretsAsync();

        // Staying surprised: the host's Codex is the players' (and says the host may edit).
        var surprised = await table.Alice.CodexOk(table.Id);
        Assert.False(surprised.Secrets);
        Assert.True(surprised.Host && surprised.CanEdit);
        Assert.Equal(["Jörg", "Eldmoor", "Find the Crown"], surprised.Cards.Select(c => c.Name));
        Assert.DoesNotContain(Marker, await (await table.Alice.Codex(table.Id)).Content.ReadAsStringAsync());

        var secrets = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.True(secrets.Secrets);
        Assert.Equal(["Jörg", "Cult of the Tide", "Eldmoor", "Find the Crown"], secrets.Cards.Select(c => c.Name));
        Assert.Equal("dm_only", secrets.Cards[1].Visibility);
        Assert.Equal([("He waves at Mira.", "public"), ($"{Marker}: he poisons the wine.", "dm_only")],
            secrets.Cards[0].Notes.Select(n => (n.Text, n.Visibility)));
        var thread = Assert.Single(secrets.Threads!);
        Assert.Equal(("The poisoned wine", "open", $"{Marker}: who poisoned it?"), (thread.Title, thread.Status, thread.Note));
        Assert.Equal([new CodexFactRow(0, $"{Marker}: the wine is poisoned.", 8)], secrets.Facts);
        // The campaign bible is never part of the Codex.
        Assert.DoesNotContain("SECRET-BIBLE", await (await table.Alice.Codex(table.Id, secrets: true)).Content.ReadAsStringAsync());
    }

    /// <summary>The cards as admins see them, by name.</summary>
    private static CardRow CardNamed(MemoryViewRow memory, string name) => memory.Cards!.Single(c => c.Name == name);

    /// <summary>
    /// Round 0 makes Jörg; once it is archived the host edits him (renamed, the old name kept as an alias), makes the Bell Tower and notes on
    /// Jörg; round 1's Archivist then tries to change both and adds notes. With a fallback of 2 chapter 1 closes with round 1, and the host
    /// rewrites its summary and the synopsis. Returns the table and the two cards' ids.
    /// </summary>
    private async Task<(Table Table, long Joerg, long Tower)> HostEditsAsync()
    {
        var table = await Playing(new Dictionary<int, string>
        {
            [0] = Result("Mira meets Jörg.", newCards: [NewCard("Jörg", aliases: ["the innkeeper"], description: "The innkeeper.")]),
            [1] = Result("Jörg talks.",
                updates:
                [
                    Update("Jörg Ashford", "description", "The Archivist's innkeeper."), Update("Jörg", "name", "Jörgen"),
                    Update("Jörg Ashford", "add_alias", "Ashford"), Update("Bell Tower", "kind", "item"),
                ],
                notes: [Note("Jörg", "He pours wine."), Note("Bell Tower", "Its bell rang.")],
                retired: [Note("Bell Tower", "It fell.")]),
        }, fallback: 2);
        await PlayAsync(table, 1, 1);
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);
        var joerg = CardNamed(memory, "Jörg").Id;

        var edited = await table.Alice.UpdateCardOk(table.Id, joerg,
            Card("Jörg Ashford", aliases: ["Jörg", "the innkeeper"], description: "The host's innkeeper."));
        Assert.Equal(["name", "kind", "aliases", "description", "visibility", "status"], edited.Pinned);
        Assert.Equal(("Jörg Ashford", "The host's innkeeper.", "archivist"), (edited.Name, edited.Description, edited.Origin));
        var tower = await table.Alice.CreateCardOk(table.Id, Card("Bell Tower", "place", ["the tower"], "Where the bell hangs."));
        Assert.Equal(("host", "active", 6), (tower.Origin, tower.Status, tower.Pinned.Count));
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.AddNote(table.Id, joerg, "The host's note.")).StatusCode);

        await PlayAsync(table, 2, 2);
        await SettledAsync(table, 1);
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.SetChapter(table.Id, 1, "The host's chapter.")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.SetSynopsis(table.Id, "The host's synopsis.")).StatusCode);
        return (table, joerg, tower.Id);
    }

    [Fact]
    public async Task Every_host_edit_is_pinned_and_the_archivist_may_only_add_notes_to_it()
    {
        var (table, joerg, tower) = await HostEditsAsync();
        var memory = await table.Admin.MemoryOk(table.Id);

        // The whole card, every field a pinned host value; the host's note too.
        var card = memory.Cards!.Single(c => c.Id == joerg);
        Assert.Equal(("Jörg Ashford", "The host's innkeeper.", "npc", "active"), (card.Name, card.Description, card.Kind, card.Status));
        Assert.Equal(["Jörg", "the innkeeper"], card.Aliases);
        var host = card.History.Where(h => h.Source == "host").ToList();
        Assert.Equal(6, host.Count);
        Assert.All(host, h => Assert.True(h.Pinned));
        // The Archivist's updates of the pinned fields, its rename and its retirement were refused; its notes were added.
        Assert.Equal(5, memory.Rounds.Single(r => r.Round == 1).Dropped);
        Assert.Equal([("The host's note.", "host"), ("He pours wine.", "archivist")], card.Notes.Select(n => (n.Text, n.Source)));
        var bell = memory.Cards!.Single(c => c.Id == tower);
        Assert.Equal(("Bell Tower", "place", "active", "host"), (bell.Name, bell.Kind, bell.Status, bell.Origin));
        Assert.Equal(["Its bell rang."], bell.Notes.Select(n => n.Text));
        Assert.All(bell.History, h => Assert.Equal(("host", true), (h.Source, h.Pinned)));
        // The chapter and the synopsis are the host's, pinned.
        Assert.Equal(new ChapterRow(1, 0, 1, "fallback", "The host's chapter.", 2, true), Assert.Single(memory.Chapters!));
        Assert.Equal(new SynopsisRow(1, 1, "The host's synopsis.", true), memory.Synopses![0]);
        // The players read them so.
        var codex = await table.Bob.CodexOk(table.Id);
        Assert.Equal("The host's chapter.", codex.Chapters[0].Summary);
        Assert.Equal(("The host's synopsis.", true), (codex.Synopsis!.Text, codex.Synopsis.Pinned));
        Assert.Equal(["Jörg Ashford", "Bell Tower"], codex.Cards.Select(c => c.Name));
    }

    [Fact]
    public async Task A_rebuild_keeps_what_the_host_pinned_and_derives_the_rest_again()
    {
        var (table, joerg, tower) = await HostEditsAsync();
        await PlayAsync(table, 3, 3);
        await SettledAsync(table, 2);

        (await table.Admin.Rebuild(table.Id)).EnsureSuccessStatusCode();
        var memory = await SettledAsync(table, 2);

        // The host's card stays whole with its id, and round 0's create of "Jörg" (now its alias) changes nothing: no second card.
        var card = memory.Cards!.Single(c => c.Id == joerg);
        Assert.Equal(("Jörg Ashford", "The host's innkeeper."), (card.Name, card.Description));
        Assert.Equal(6, card.Pinned.Count);
        Assert.DoesNotContain(memory.Cards!, c => c.Name == "Jörg");
        Assert.Equal([("The host's note.", "host"), ("He pours wine.", "archivist")], card.Notes.Select(n => (n.Text, n.Source)));
        Assert.Contains(memory.Cards!, c => c.Id == tower && c.Name == "Bell Tower" && c.Origin == "host");
        // The pinned chapter and synopsis stay.
        Assert.Equal(("The host's chapter.", true), (memory.Chapters![0].Summary, memory.Chapters[0].Pinned));
        Assert.Equal(("The host's synopsis.", true), (memory.Synopses![0].Text, memory.Synopses[0].Pinned));
        Assert.Equal(5, memory.Rounds.Single(r => r.Round == 1).Dropped);
    }

    [Fact]
    public async Task A_card_the_host_makes_takes_its_name_from_an_archivist_pass_running_behind_and_from_a_rebuild()
    {
        var gate = new TaskCompletionSource();
        var table = await Playing();
        var reply = Result("Mira sees a tower.", newCards: [NewCard("Bell Tower", "place"), NewCard("Old Bell", "item", ["the tower bell", "Bell Tower"])]);
        table.Llm.Archivist = async context =>
        {
            await gate.Task;
            await Completion(reply)(context);
        };
        await table.ActOk(table.Bob, 1, "Mira looks up.");
        await PlayEvents.WaitUntilAsync(() => table.Llm.ArchivistRequests.Count == 1, "round 0's Archivist pass to ask");
        // The Archivist falls behind: round 1 becomes final too while round 0's pass waits for its reply.
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira climbs.");
        await table.WaitForPhaseAsync(3, "players");

        // Now the host makes the card, dated with round 1, the newest final round: after the round the pass is about.
        var made = await table.Alice.CreateCardOk(table.Id, Card("Bell Tower", "place", description: "The host's tower."));
        gate.SetResult();
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);

        // Both the create and the card with the host's name as an alias were refused when stored.
        Assert.Equal([made.Id], memory.Cards!.Select(c => c.Id));
        Assert.Equal(2, memory.Rounds.Single(r => r.Round == 0).Dropped);

        // A rebuild of round 0 refuses them too, although the cards as of round 0 do not hold the host's card.
        (await table.Admin.Rebuild(table.Id)).EnsureSuccessStatusCode();
        memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);
        Assert.Equal([made.Id], memory.Cards!.Select(c => c.Id));
        Assert.Equal(2, memory.Rounds.Single(r => r.Round == 0).Dropped);
    }

    [Fact]
    public async Task Unpinning_gives_a_card_a_chapter_and_the_synopsis_back_to_the_archivist()
    {
        var table = await Playing(new Dictionary<int, string>
        {
            [0] = Result("Mira meets Jörg.", newCards: [NewCard("Jörg", description: "The innkeeper.")]),
            [1] = Result("Jörg changes.", updates: [Update("Jörg", "description", "The Archivist's innkeeper.")]),
        }, fallback: 2);
        await PlayAsync(table, 1, 1);
        var joerg = CardNamed(await table.Admin.WaitForArchivedAsync(table.Id, 0), "Jörg").Id;
        await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", description: "The host's innkeeper."));

        var unpinned = await (await table.Alice.UnpinCard(table.Id, joerg)).Content.ReadFromJsonAsync<CodexCardRow>();
        Assert.Empty(unpinned!.Pinned);
        Assert.Equal("The host's innkeeper.", unpinned.Description);
        // The next pass may change it again.
        await PlayAsync(table, 2, 2);
        var memory = await SettledAsync(table, 1);
        Assert.Equal("The Archivist's innkeeper.", CardNamed(memory, "Jörg").Description);
        Assert.Equal(0, memory.Rounds.Single(r => r.Round == 1).Dropped);

        // A chapter and the synopsis the host wrote and gave back are derived again by a rebuild.
        await table.Alice.SetChapter(table.Id, 1, "The host's chapter.");
        await table.Alice.SetSynopsis(table.Id, "The host's synopsis.");
        var chapter = await (await table.Alice.UnpinChapter(table.Id, 1)).Content.ReadFromJsonAsync<CodexChapterRow>();
        Assert.Equal(("The host's chapter.", false), (chapter!.Summary, chapter.Pinned));
        var synopsis = await (await table.Alice.UnpinSynopsis(table.Id)).Content.ReadFromJsonAsync<CodexSynopsisRow>();
        Assert.Equal(("The host's synopsis.", false), (synopsis!.Text, synopsis.Pinned));
        (await table.Admin.Rebuild(table.Id)).EnsureSuccessStatusCode();
        memory = await SettledAsync(table, 1);
        Assert.Equal(("A quiet chapter passed.", false), (memory.Chapters![0].Summary, memory.Chapters[0].Pinned));
        Assert.Equal("The story so far, in brief.", memory.Synopses![0].Text);
    }

    [Fact]
    public async Task Finishing_closes_the_open_chapter_with_the_last_turn_in_the_background()
    {
        var table = await Playing();
        table.Llm.Chapter = Completion("""{"chapter_summary":"THE LAST CHAPTER."}""");
        // Rounds 0 and 1 are final; round 2's turn is in its edit window, and finishing makes it final.
        await PlayAsync(table, 1, 2);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        var memory = await SettledAsync(table, 2);

        Assert.Equal(new ChapterRow(1, 0, 2, "host", "THE LAST CHAPTER.", 3, false), Assert.Single(memory.Chapters!));
        Assert.Equal("The story so far, in brief.", memory.Synopses![0].Text);
        var codex = await table.Bob.CodexOk(table.Id);
        Assert.Equal(("finished", false), (codex.State, codex.CanEdit));
        Assert.Equal("THE LAST CHAPTER.", Assert.Single(codex.Chapters).Summary);
        Assert.Single(table.Llm.ChapterRequests);
        // A finished adventure's Codex is read-only, for the host too.
        Assert.Equal("adventure_finished", await (await table.Alice.SetChapter(table.Id, 1, "Mine.")).ErrorCode());
    }

    [Fact]
    public async Task Finishing_also_closes_a_chapter_whose_last_round_was_final_already()
    {
        var table = await Playing(hostPlays: true);
        table.Llm.Chapter = Completion("""{"chapter_summary":"THE LAST CHAPTER."}""");
        await table.ActOk(table.Alice, 1, "Corin acts.");
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        // Corin's action makes round 1 final; round 2's turn waits for Mira, and round 1's chapters job decided to close nothing.
        await table.ActOk(table.Alice, 2, "Corin waits.");
        await SettledAsync(table, 1);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        var memory = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Chapters!.Count == 1, "the last chapter to close");

        Assert.Equal(new ChapterRow(1, 0, 1, "host", "THE LAST CHAPTER.", 2, false), memory.Chapters![0]);
    }

    [Fact]
    public async Task The_feed_tells_the_table_the_codex_changed_naming_only_what_is_public()
    {
        var table = await Playing(new Dictionary<int, string>
        {
            [0] = Result("Mira arrives.", newCards: [NewCard("Jörg"), NewCard($"Cult {Marker}", "faction", visibility: "dm_only")]),
        }, fallback: 2);
        await PlayAsync(table, 1, 2);
        var memory = await SettledAsync(table, 1);
        var joerg = CardNamed(memory, "Jörg").Id;
        var cult = CardNamed(memory, $"Cult {Marker}").Id;
        await using var stream = await table.Stream(table.Bob);
        await stream.UntilAsync("dm_turn_final");

        await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", description: "The innkeeper."));
        await table.Alice.UpdateCardOk(table.Id, cult, Card($"Cult {Marker}", "faction", description: $"{Marker} plans", visibility: "dm_only"));
        await table.Alice.AddNote(table.Id, joerg, $"{Marker} note.", "dm_only");
        await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", description: $"{Marker} now.", visibility: "dm_only"));
        await table.Alice.SetChapter(table.Id, 1, "The host's chapter.");
        await table.Alice.SetSynopsis(table.Id, "The host's synopsis.");

        var events = new List<SseEvent>();
        for (var i = 0; i < 6; i++)
        {
            events.Add((await stream.UntilAsync("codex_changed")).Event);
        }
        Assert.All(events, e => Assert.DoesNotContain(Marker, e.Data));
        Assert.Equal(
            [("card", "Jörg", null), (null, null, null), (null, null, null), (null, null, null), ("chapter", null, 1), ("synopsis", null, null)],
            events.Select(e => e.Data<CodexChangedRow>()).Select(e => (e.Entry, e.Name, e.Chapter)));
    }

    [Fact]
    public async Task The_host_card_follows_the_archivists_rules_and_the_codex_refuses_edits_outside_a_running_adventure()
    {
        var table = await Playing(new Dictionary<int, string> { [0] = Result("Mira arrives.", newCards: [NewCard("Jörg", aliases: ["the innkeeper"])]) });
        await PlayAsync(table, 1, 1);
        var joerg = CardNamed(await table.Admin.WaitForArchivedAsync(table.Id, 0), "Jörg").Id;

        async Task Refused(HttpResponseMessage response, string code, HttpStatusCode status = HttpStatusCode.BadRequest)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(code, await response.ErrorCode());
        }
        await Refused(await table.Alice.CreateCard(table.Id, Card("The")), "invalid_card_name");
        await Refused(await table.Alice.CreateCard(table.Id, Card(new string('x', 61))), "invalid_card_name");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Mira")), "card_name_of_character");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", aliases: ["MIRA"])), "card_name_of_character");
        await Refused(await table.Alice.CreateCard(table.Id, Card("JÖRG")), "card_name_taken");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", aliases: ["The Innkeeper"])), "card_name_taken");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", aliases: ["ab"])), "invalid_card_alias");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", aliases: [.. Enumerable.Range(1, 9).Select(n => $"Tower {n}")])), "invalid_card_alias");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", "dragon")), "invalid_card_kind");
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower", visibility: "secret")), "invalid_visibility");
        await Refused(await table.Alice.UpdateCard(table.Id, joerg, Card("Jörg", status: "dead")), "invalid_card_status");
        var tooLong = await table.Alice.CreateCard(table.Id, Card("Tower", description: new string('x', 601)));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal(new LimitErrorBody("card_description_too_long", 600), await tooLong.Content.ReadFromJsonAsync<LimitErrorBody>());
        await Refused(await table.Alice.CreateCard(table.Id, new { kind = "place", visibility = "public" }), "invalid_request");
        await Refused(await table.Alice.UpdateCard(table.Id, joerg, new { name = "Jörg", kind = "npc", visibility = "public" }), "invalid_request");
        await Refused(await table.Alice.AddNote(table.Id, joerg, "  "), "invalid_note");
        await Refused(await table.Alice.AddNote(table.Id, joerg, new string('x', 401)), "invalid_note");
        await Refused(await table.Alice.AddNote(table.Id, joerg, "A note.", "secret"), "invalid_visibility");
        await Refused(await table.Alice.SetChapter(table.Id, 1, ""), "invalid_chapter_summary");
        await Refused(await table.Alice.SetSynopsis(table.Id, new string('x', 6001)), "invalid_synopsis");
        await Refused(await table.Alice.SetSynopsis(table.Id, "Mine."), "no_synopsis", HttpStatusCode.Conflict);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.SetChapter(table.Id, 1, "Mine.")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.UpdateCard(table.Id, joerg + 100, Card("Jörg"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.UnpinCard(table.Id, joerg + 100)).StatusCode);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM card_values WHERE source = 'host'"));

        // The card keeps its own names (an edit is not refused for them), and the host may retire it and bring it back.
        var retired = await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", aliases: ["the innkeeper"], status: "retired"));
        Assert.Equal("retired", retired.Status);
        Assert.Equal("active", (await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", aliases: ["the innkeeper"]))).Status);
        // A retired card takes the host's notes too.
        await table.Alice.UpdateCardOk(table.Id, joerg, Card("Jörg", status: "retired"));
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.AddNote(table.Id, joerg, "He is remembered.")).StatusCode);

        // The cross-origin guard stands before every edit.
        using var crossOrigin = new HttpRequestMessage(HttpMethod.Post, $"/api/adventures/{table.Id}/codex/cards") { Content = JsonContent.Create(Card("Tower")) };
        crossOrigin.Headers.Add("Sec-Fetch-Site", "cross-site");
        await Refused(await table.Alice.SendAsync(crossOrigin), "cross_origin_request", HttpStatusCode.Forbidden);
        Assert.DoesNotContain((await table.Alice.CodexOk(table.Id)).Cards, c => c.Name == "Tower");

        // Finished: read-only.
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        await Refused(await table.Alice.CreateCard(table.Id, Card("Tower")), "adventure_finished", HttpStatusCode.Conflict);
        await Refused(await table.Alice.UnpinCard(table.Id, joerg), "adventure_finished", HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task In_setup_the_codex_is_there_to_read_but_takes_no_edits()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE")));
        _tables.Add(table);

        var codex = await table.Bob.CodexOk(table.Id);
        Assert.Equal(("setup", false), (codex.State, codex.CanEdit));
        Assert.Empty(codex.Cards);
        Assert.Equal("Mira", Assert.Single(codex.Characters).Name);
        Assert.False((await table.Alice.CodexOk(table.Id)).CanEdit);
        var refused = await table.Alice.CreateCard(table.Id, Card("Tower"));
        Assert.Equal((HttpStatusCode.Conflict, "not_started"), (refused.StatusCode, await refused.ErrorCode()));
    }

    [Fact]
    public async Task The_hosts_text_is_cleaned_like_the_archivists_so_it_cannot_carry_a_mechanical_tag_or_fake_structure()
    {
        var table = await Playing();
        var card = await table.Alice.CreateCardOk(table.Id,
            Card("<b>Tower</b>\u202E", "place", ["the\u0000 old tower"], "Line one\nline two [[hp: Mira | -3]]"));

        Assert.Equal("<b>Tower</b>", card.Name);
        Assert.Equal(["the old tower"], card.Aliases);
        Assert.DoesNotContain("[[", card.Description);
        Assert.DoesNotContain("\n", card.Description);
        Assert.StartsWith("Line one line two", card.Description);
    }
}
