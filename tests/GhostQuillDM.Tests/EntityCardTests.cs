using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// Entity cards (#18, spec §6, ADR-0001, ADR-0009, ADR-0023): the Archivist creates, updates, retires and appends notes to cards of NPCs, places,
/// items, factions and quests, given the cards the round involves (by alias trigger); the server validates every operation (the card exists,
/// fields are valid, names do not collide, pinned values stay) and keeps every superseded value with its round; facts link to the cards they
/// concern; a character turned into an NPC seeds a card; a rebuild derives the cards again.
/// </summary>
public sealed class EntityCardTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly CapturedLogs _logs = new();
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private TestApp _app;

    public EntityCardTests() => _app = NewApp();

    private TestApp NewApp() => new(dataDirectory: _directory, settings: new Dictionary<string, string>
    {
        ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050",
        ["GhostQuill:DmTurnReadsMemory"] = "false",
    }, services: s => s.AddSingleton<ILoggerProvider>(_logs));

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

    /// <summary>A started adventure in round 1's player phase (bob plays Mira); the DM answers the bible, the opening, then <paramref name="turns"/>.</summary>
    private Task<Table> Playing(string language, params string[] turns) => Playing(language, false, turns);

    /// <summary>As <see cref="Playing(string, string[])"/>; with <paramref name="hostPlays"/> alice plays Corin too.</summary>
    private async Task<Table> Playing(string language, bool hostPlays, params string[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), .. turns.Select(t => Reply(t))]), language: language);
        _tables.Add(table);
        if (hostPlays)
        {
            await table.HostPlaysAsync();
        }
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>Bob acts in round <paramref name="round"/>: the turn before it becomes final and is archived; waits for that.</summary>
    private static async Task<MemoryViewRow> ArchiveRoundBeforeAsync(Table table, int round)
    {
        await table.ActOk(table.Bob, round, $"Mira acts in round {round}.");
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, round - 1);
        await table.WaitForPhaseAsync(round + 1, "players");
        return memory;
    }

    /// <summary>Answers each Archivist request with the reply for its round ("Round n." / "Runde n." in its record), or the quiet result.</summary>
    private static Func<HttpContext, Task> ByRound(Dictionary<int, string> replies) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        var reply = replies.FirstOrDefault(r => user.Contains($"Round {r.Key}.", StringComparison.Ordinal) || user.Contains($"Runde {r.Key}.", StringComparison.Ordinal))
            .Value ?? QuietRound;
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

    private static object Fact(string text, params string[] entities) => new { text, importance = 5, visibility = "public", entities };

    /// <summary>The Archivist requests about round <paramref name="round"/>.</summary>
    private static List<CapturedRequest> RequestsFor(Table table, int round) =>
        [.. table.Llm.ArchivistRequests.Where(r => UserOf(r).Contains($"Round {round}.", StringComparison.Ordinal))];

    /// <summary>The host's edit of a card field, pinned, as #22 will write it: a value no Archivist pass derived (written directly here).</summary>
    private void Pin(long cardId, string field, string value, int round)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO card_values (card_id, round, field, value, pinned, source, created_at)
            VALUES ($card, $round, $field, $value, 1, 'host', '2026-12-21T00:00:00Z')
            """;
        command.Parameters.AddWithValue("$card", cardId);
        command.Parameters.AddWithValue("$round", round);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    private static CardRow CardNamed(MemoryViewRow memory, string name) => memory.Cards!.Single(c => c.Name == name);

    /// <summary>Round 0 creates Jörg and Eldmoor; round 1 changes Jörg; round 2 retires him. Returns the memory after round 2.</summary>
    private async Task<(Table Table, MemoryViewRow Memory)> JoergsStoryAsync()
    {
        var table = await Playing("en", "The innkeeper pours wine.", "THE INNKEEPER falls.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Mira arrives.", newCards:
            [
                NewCard("Jörg", aliases: ["the innkeeper", " ", "JÖRG"], description: "The innkeeper of the Drowned Bell."),
                NewCard("Eldmoor", "place", description: "A village by the sea.", visibility: "dm_only"),
            ]),
            [1] = Result("Jörg pours wine.",
                updates: [Update("the innkeeper", "description", "The innkeeper, who poisons his guests."), Update("jörg", "add_alias", "Jörgs")],
                notes: [Note("JÖRG", "He owes the smugglers money.", "dm_only")]),
            [2] = Result("Jörg falls.", retired: [Note("Jörgs", "He drowned in the harbour.")]),
        });
        await ArchiveRoundBeforeAsync(table, 1);
        await ArchiveRoundBeforeAsync(table, 2);
        var memory = await ArchiveRoundBeforeAsync(table, 3);
        return (table, memory);
    }

    [Fact]
    public async Task The_archivist_creates_updates_notes_and_retires_cards_and_every_superseded_value_stays_with_its_round()
    {
        var (table, memory) = await JoergsStoryAsync();

        Assert.Equal(["Jörg", "Eldmoor"], memory.Cards!.Select(c => c.Name));
        var joerg = CardNamed(memory, "Jörg");
        Assert.Equal(("npc", "retired", "public", 0, "archivist"), (joerg.Kind, joerg.Status, joerg.Visibility, joerg.Round, joerg.Origin));
        Assert.Equal(["the innkeeper", "Jörgs"], joerg.Aliases);
        Assert.Equal("The innkeeper, who poisons his guests.", joerg.Description);
        Assert.Empty(joerg.Pinned);
        // Every value it was given, with its round: the superseded ones stay.
        Assert.Equal(
            [
                (0, "name", "Jörg"), (0, "kind", "npc"), (0, "aliases", "the innkeeper"), (0, "description", "The innkeeper of the Drowned Bell."),
                (0, "visibility", "public"), (0, "status", "active"),
                (1, "description", "The innkeeper, who poisons his guests."), (1, "aliases", "the innkeeper\nJörgs"),
                (2, "status", "retired"),
            ],
            joerg.History.Select(h => (h.Round, h.Field, h.Value)));
        Assert.All(joerg.History, h => Assert.Equal(("archivist", false), (h.Source, h.Pinned)));
        Assert.Equal([new CardNoteRow(1, "He owes the smugglers money.", "dm_only", "archivist"), new CardNoteRow(2, "He drowned in the harbour.", "public", "archivist")],
            joerg.Notes);
        var eldmoor = CardNamed(memory, "Eldmoor");
        Assert.Equal(("place", "dm_only", "active"), (eldmoor.Kind, eldmoor.Visibility, eldmoor.Status));
        Assert.All(memory.Rounds, r => Assert.Equal(0, r.Dropped));

        // The Archivist of round 1 was shown Jörg's card (the narration names him by an alias, in another case), not Eldmoor's.
        var user = UserOf(Assert.Single(RequestsFor(table, 1)));
        Assert.Contains("- Jörg (npc, active, public)\n  aliases: the innkeeper\n  description: The innkeeper of the Drowned Bell.", user);
        Assert.DoesNotContain("Eldmoor", user);
        // Round 2's record shows the newest notes and the retired card stays known to it.
        Assert.Contains("newest notes: (round 1, dm_only) He owes the smugglers money.", UserOf(Assert.Single(RequestsFor(table, 2))));
        var system = MessagesOf(RequestsFor(table, 1)[0])[0].Content;
        Assert.Contains("new_cards", system);
        Assert.Contains("\"retired_cards\"", system);
    }

    [Fact]
    public async Task A_card_as_of_round_n_has_the_values_and_notes_it_had_then()
    {
        var (table, memory) = await JoergsStoryAsync();
        var store = _app.Services.GetRequiredService<EntityCardStore>();
        var id = CardNamed(memory, "Jörg").Id;

        var atStart = (await store.CardAsOfAsync(table.Id, id, 0))!;
        var afterOne = (await store.CardAsOfAsync(table.Id, id, 1))!;
        var now = (await store.CardAsOfAsync(table.Id, id, 2))!;

        Assert.Equal(("The innkeeper of the Drowned Bell.", "active", 0), (atStart.Description, atStart.Status, atStart.Notes.Count));
        Assert.Equal(["the innkeeper"], atStart.Aliases);
        Assert.Equal(("The innkeeper, who poisons his guests.", "active"), (afterOne.Description, afterOne.Status));
        Assert.Equal(["the innkeeper", "Jörgs"], afterOne.Aliases);
        Assert.Equal("He owes the smugglers money.", Assert.Single(afterOne.Notes).Text);
        Assert.Equal(("retired", 2), (now.Status, now.Notes.Count));
        Assert.Null(await store.CardAsOfAsync(table.Id + 100, id, 2));
        Assert.Null(await store.CardAsOfAsync(table.Id, id + 100, 2));
    }

    [Fact]
    public async Task Invalid_card_operations_are_dropped_one_by_one_and_logged_by_code_and_the_valid_rest_is_stored()
    {
        var table = await Playing("en", "Round one.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Cards.", newCards:
            [
                NewCard("Jörg", aliases: ["the innkeeper"]),
                NewCard("Old Mara", "place", aliases: ["the rest"]),
                NewCard("Bad kind", "dragon"),
                NewCard("Bad visibility", visibility: "secret"),
                NewCard(new string('n', 61)),
                NewCard("  "),
                NewCard("THE INNKEEPER"),
                NewCard("Brann", aliases: ["jörg"]),
                NewCard("Mira"),
                NewCard("Long", description: new string('d', 601)),
                NewCard("Many", aliases: ["a", "b", "c", "d", "e", "f", "g", "h", "i"]),
            ],
            updates:
            [
                Update("Nobody", "description", "SECRET-UNKNOWN"),
                Update("Jörg", "status", "retired"),
                Update("Jörg", "description", new string('d', 601)),
                Update("Jörg", "add_alias", "old mara"),
                Update("Jörg", "add_alias", "Mira"),
                Update("Jörg", "remove_alias", "the cook"),
                Update("Jörg", "kind", "npc"),
                Update("Old Mara", "name", "Mara's Rest"),
                Update("Mara's Rest", "description", "SECRET-NINTH update is one too many."),
            ],
            notes: [Note("Jörg", " "), Note("Jörg", "Fine.", "secret"), Note("Nobody", "SECRET-NOTE"), Note("the rest", "Quiet here.")],
            retired: [Note("Nobody", "Gone."), Note("Jörg", "Dead."), Note("Jörg", "Dead again.")]),
        });

        var memory = await ArchiveRoundBeforeAsync(table, 1);

        // Valid: two cards, a rename with a new alias, a note, a retirement.
        Assert.Equal(["Jörg", "Mara's Rest"], memory.Cards!.Select(c => c.Name));
        var rest = CardNamed(memory, "Mara's Rest");
        Assert.Equal(("place", "Quiet here."), (rest.Kind, rest.Notes.Single().Text));
        Assert.Equal(["the rest"], rest.Aliases);
        Assert.Equal("retired", CardNamed(memory, "Jörg").Status);
        // Past the 8th card or update is too many; every other refusal has its code. An update that changes nothing is logged, not counted.
        Assert.Equal(21, memory.Rounds.Single().Dropped);
        var logged = Assert.Single(_logs.Messages, m => m.Contains("invalid operation", StringComparison.Ordinal));
        foreach (var code in new[]
        {
            "card_kind", "card_visibility", "card_name", "card_exists", "card_character", "card_unknown", "card_field", "card_description",
            "card_alias", "card_unchanged", "card_note", "card_retired", "too_many",
        })
        {
            Assert.Contains(code, logged);
        }
        Assert.DoesNotContain(_logs.Messages, m => m.Contains("SECRET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_pinned_field_is_never_changed_by_the_archivist_but_notes_may_still_be_added()
    {
        var table = await Playing("en", "Jörg waits.", "Jörg still waits.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Jörg.", newCards: [NewCard("Jörg", aliases: ["the innkeeper"], description: "An innkeeper.")]),
        });
        var id = CardNamed(await ArchiveRoundBeforeAsync(table, 1), "Jörg").Id;
        Pin(id, "description", "The host's innkeeper, kind and honest.", 0);
        Pin(id, "aliases", "the innkeeper\nJörgi", 0);
        Pin(id, "status", "active", 0);
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [1] = Result("Jörg changes.",
                updates:
                [
                    Update("Jörg", "description", "A poisoner."), Update("Jörgi", "add_alias", "Poisoner"), Update("Jörg", "remove_alias", "Jörgi"),
                    Update("Jörg", "kind", "faction"),
                ],
                notes: [Note("Jörgi", "He smiled.")],
                retired: [Note("Jörg", "Gone.")]),
        });

        var memory = await ArchiveRoundBeforeAsync(table, 2);

        var card = CardNamed(memory, "Jörg");
        Assert.Equal(("The host's innkeeper, kind and honest.", "active", "faction"), (card.Description, card.Status, card.Kind));
        Assert.Equal(["the innkeeper", "Jörgi"], card.Aliases);
        Assert.Equal(["aliases", "description", "status"], card.Pinned.Order(StringComparer.Ordinal));
        Assert.Equal("He smiled.", Assert.Single(card.Notes).Text);
        Assert.Equal(4, memory.Rounds.Single(r => r.Round == 1).Dropped);
        Assert.Contains("card_pinned", Assert.Single(_logs.Messages, m => m.Contains("invalid operation", StringComparison.Ordinal)));
        Assert.Contains(card.History, h => h is { Source: "host", Pinned: true, Field: "description" });
        // The Archivist was told which fields are pinned.
        Assert.Contains("pinned by the host, never change: aliases, description, status", UserOf(Assert.Single(RequestsFor(table, 1))));
    }

    [Fact]
    public async Task A_value_pinned_while_the_pass_runs_is_checked_again_when_the_result_is_stored()
    {
        var release = new TaskCompletionSource();
        var table = await Playing("en", "Jörg waits.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string> { [0] = Result("Jörg.", newCards: [NewCard("Jörg", description: "An innkeeper.")]) });
        var id = CardNamed(await ArchiveRoundBeforeAsync(table, 1), "Jörg").Id;
        var update = Result("Jörg changes.", updates: [Update("Jörg", "description", "A poisoner.")], notes: [Note("Jörg", "Noted.")]);
        table.Llm.Archivist = async context =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Completion(update)(context);
        };
        await table.ActOk(table.Bob, 2, "Mira acts.");
        await PlayEvents.WaitUntilAsync(() => RequestsFor(table, 1).Count == 1, "round 1's Archivist request");

        Pin(id, "description", "The host's innkeeper.", 1);
        release.SetResult();

        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 1);
        var card = CardNamed(memory, "Jörg");
        Assert.Equal("The host's innkeeper.", card.Description);
        Assert.Equal("Noted.", Assert.Single(card.Notes).Text);
        Assert.Equal(1, memory.Rounds.Single(r => r.Round == 1).Dropped);
    }

    [Fact]
    public async Task Facts_link_to_the_cards_they_concern_by_name_or_alias_also_cards_created_later_and_unmatched_names_stay_names()
    {
        var table = await Playing("en", "Round one.", "Round two.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Jörg.", facts: [Fact("Jörg runs the inn.", "JÖRG", "the  innkeeper", "Nobody", "Eldmoor")],
                newCards: [NewCard("Jörg", aliases: ["the innkeeper"])]),
            [1] = Result("Eldmoor.", newCards: [NewCard("Eldmoor", "place")]),
        });
        await ArchiveRoundBeforeAsync(table, 1);

        var before = (await table.Admin.MemoryOk(table.Id));
        var joerg = CardNamed(before, "Jörg").Id;
        var fact = before.Memories.Single(m => m.Kind == "fact");
        Assert.Equal(["JÖRG", "the  innkeeper", "Nobody", "Eldmoor"], fact.Entities);
        Assert.Equal(new long?[] { joerg, joerg, null, null }, fact.EntityCards!);

        // A card made later links the earlier fact too: links are resolved when read.
        var after = await ArchiveRoundBeforeAsync(table, 2);
        Assert.Equal(new long?[] { joerg, joerg, null, CardNamed(after, "Eldmoor").Id }, after.Memories.Single(m => m.Kind == "fact").EntityCards!);
        Assert.Empty(after.Memories.Single(m => m.Kind == "round_summary" && m.Round == 0).EntityCards!);
    }

    [Fact]
    public async Task The_archivist_is_given_the_cards_the_round_mentions_then_those_of_open_threads_at_most_twelve()
    {
        var table = await Playing("en", "Round one.", "Round two: the Red Hand meets Ash, Birch, Cedar, Dune, Elm, Fern, Gale, Heath, Iris and Juniper.");
        string[] names = ["Ash", "Birch", "Cedar", "Dune", "Elm", "Fern", "Gale", "Heath", "Iris", "Juniper", "Kestrel", "Linden"];
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Many.", newCards: [.. names.Take(8).Select(n => NewCard(n))],
                threads: [new { op = "open", thread = "The hidden vault", note = "Kestrel guards it with Linden." }]),
            [1] = Result("More.", newCards: [NewCard("the Red Hand", "faction"), .. names.Skip(8).Select(n => NewCard(n)), NewCard("Moss")]),
        });
        await ArchiveRoundBeforeAsync(table, 1);
        await ArchiveRoundBeforeAsync(table, 2);

        await ArchiveRoundBeforeAsync(table, 3);

        var user = UserOf(Assert.Single(RequestsFor(table, 2)));
        var shown = (await table.Admin.MemoryOk(table.Id)).Cards!.Select(c => c.Name).Where(n => user.Contains($"- {n} (", StringComparison.Ordinal)).ToList();
        // The narration mentions eleven cards in this order, the thread two more: twelve are shown, the last thread card left out; Moss is not mentioned.
        Assert.Equal(12, shown.Count);
        Assert.DoesNotContain("Moss", shown);
        Assert.Contains("- the Red Hand (faction, active, public)", user);
        Assert.Contains("- Kestrel (", user);
        Assert.DoesNotContain("- Linden (", user);
        Assert.True(user.IndexOf("- the Red Hand (", StringComparison.Ordinal) < user.IndexOf("- Ash (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_german_adventure_shows_the_cards_with_the_german_templates()
    {
        var table = await Playing("de", "Jörg wartet in Jörgs Hof.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Jörg.", newCards: [NewCard("JÖRG", aliases: ["Jörgs Hof"], description: "Der Wirt.")]),
        });
        await ArchiveRoundBeforeAsync(table, 1);

        await table.ActOk(table.Bob, 2, "Mira wartet.");
        await table.Admin.WaitForArchivedAsync(table.Id, 1);

        var request = table.Llm.ArchivistRequests.Single(r => UserOf(r).Contains("Runde 1.", StringComparison.Ordinal));
        Assert.Contains("- JÖRG (npc, active, public)\n  Aliasse: Jörgs Hof\n  Beschreibung: Der Wirt.\n  vom Host festgelegt, nie ändern: (keine)", UserOf(request));
        Assert.Contains("Karteikarten", MessagesOf(request)[0].Content);
    }

    [Fact]
    public async Task A_rebuild_derives_the_cards_again_shows_each_pass_the_cards_of_its_round_and_keeps_seeded_and_host_edited_cards_whole()
    {
        var (table, before) = await JoergsStoryAsync();
        var oldJoerg = CardNamed(before, "Jörg");
        var eldmoor = CardNamed(before, "Eldmoor");
        // The host edited Eldmoor's description, pinned (#22); Mira got a card in round 2 (the seam #14's NPC conversion uses).
        Pin(eldmoor.Id, "description", "The host's Eldmoor.", 2);
        var mira = table.App.Scalar("SELECT id FROM characters WHERE name = 'Mira' AND adventure_id = $id", table.Id);
        var seeded = await _app.Services.GetRequiredService<EntityCardStore>().SeedCharacterAsync(table.Id, mira, 2, DateTimeOffset.UtcNow);
        // A card made in round 2 that the rebuild keeps (the host edited it), named by a word of rounds 1 and 2.
        InsertCard(95, table.Id, "Acts", kind: "quest", round: 2);
        Pin(95, "description", "The host's quest.", 2);
        var requests = table.Llm.ArchivistRequests.Count;

        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);

        var memory = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 3 && m.Jobs.All(j => j.State == "done"), "the rebuild");
        // The Archivist's own card is derived again, the same, with a new id.
        var joerg = CardNamed(memory, "Jörg");
        Assert.NotEqual(oldJoerg.Id, joerg.Id);
        Assert.Equal((oldJoerg.Description, oldJoerg.Status), (joerg.Description, joerg.Status));
        Assert.Equal(oldJoerg.Aliases, joerg.Aliases);
        Assert.Equal(oldJoerg.History.Select(h => (h.Round, h.Field, h.Value)), joerg.History.Select(h => (h.Round, h.Field, h.Value)));
        Assert.Equal(oldJoerg.Notes, joerg.Notes);
        // The host-edited card is kept whole, with its id and its whole history; creating it again in round 0 changes nothing.
        var kept = CardNamed(memory, "Eldmoor");
        Assert.Equal((eldmoor.Id, "The host's Eldmoor.", "dm_only"), (kept.Id, kept.Description, kept.Visibility));
        Assert.Equal(eldmoor.History.Count + 1, kept.History.Count);
        Assert.All(memory.Rounds, r => Assert.Equal(0, r.Dropped));
        // The seeded card stays too, and so does the later one; the pass of a round before a card was made did not see it.
        Assert.Equal(seeded, CardNamed(memory, "Mira").Id);
        Assert.Equal(95, CardNamed(memory, "Acts").Id);
        Assert.Equal(4, memory.Cards!.Count);
        var rebuilt = table.Llm.ArchivistRequests.Skip(requests).Select(UserOf).ToList();
        Assert.DoesNotContain("- Acts (", rebuilt.Single(u => u.Contains("Round 1.", StringComparison.Ordinal)));
        Assert.Contains("- Acts (quest, active, public)", rebuilt.Single(u => u.Contains("Round 2.", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_character_the_host_kicks_as_an_npc_gets_one_linked_npc_card_once_the_round_that_told_the_dm_is_archived()
    {
        var table = await Playing("en", hostPlays: true, "Mira stays behind as Corin goes on.", "Mira waves after Corin.", "Quiet.");
        var mira = table.App.Scalar("SELECT id FROM characters WHERE name = 'Mira' AND adventure_id = $id", table.Id);
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [2] = Result("Mira waves.", newCards: [NewCard("Mira")], notes: [Note("Mira", "She stayed in Eldmoor.")]),
        });

        // #14's NPC conversion in round 1: round 1's DM turn is told; until then the host may still switch, so no card yet.
        var kicked = await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = true, block = false });
        Assert.Equal(HttpStatusCode.NoContent, kicked.StatusCode);
        await table.ActOk(table.Alice, 1, "Corin goes on.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Empty((await table.Admin.WaitForArchivedAsync(table.Id, 0)).Cards!);

        // Round 1 becomes final and is archived: the NPC's card is seeded in that round.
        await table.ActOk(table.Alice, 2, "Corin waves back.");
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 1);
        var card = Assert.Single(memory.Cards!);
        Assert.Equal(("Mira", "npc", "active", "public", "character", mira, 1),
            (card.Name, card.Kind, card.Status, card.Visibility, card.Origin, card.CharacterId!.Value, card.Round));
        Assert.Equal("Exiled cartographer; Ink-stained fingers, a scar across one brow.", card.Description);
        Assert.All(card.History, h => Assert.Equal(("character", 1), (h.Source, h.Round)));

        // The Archivist keeps it up: it is shown the card when the round names the NPC, a second "Mira" is refused, its note is kept.
        await table.WaitForPhaseAsync(3, "players");
        await table.ActOk(table.Alice, 3, "Corin rests.");
        var after = await table.Admin.WaitForArchivedAsync(table.Id, 2);
        var kept = Assert.Single(after.Cards!);
        Assert.Equal((card.Id, "She stayed in Eldmoor."), (kept.Id, Assert.Single(kept.Notes).Text));
        Assert.Equal(1, after.Rounds.Single(r => r.Round == 2).Dropped);
        Assert.Contains("- Mira (npc, former player character, active, public)", UserOf(Assert.Single(RequestsFor(table, 2))));

        // A rebuild keeps it: it is not the Archivist's.
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);
        var rebuilt = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 3 && m.Jobs.All(j => j.State == "done"), "the rebuild");
        Assert.Equal(card.Id, Assert.Single(rebuilt.Cards!).Id);
    }

    [Fact]
    public async Task The_npc_seam_is_idempotent_and_links_a_card_already_named_like_the_character()
    {
        var table = await Playing("en", "Quiet.");
        await ArchiveRoundBeforeAsync(table, 1);
        var mira = table.App.Scalar("SELECT id FROM characters WHERE name = 'Mira' AND adventure_id = $id", table.Id);
        var store = _app.Services.GetRequiredService<EntityCardStore>();
        // A card the Archivist made under the character's name (e.g. once its player had left), written directly.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT INTO entity_cards (id, adventure_id, round, origin, created_at) VALUES (77, $id, 0, 'archivist', 'x');
                INSERT INTO card_values (card_id, round, field, value, source, created_at)
                VALUES (77, 0, 'name', 'Mira', 'archivist', 'x'), (77, 0, 'aliases', 'MIRA THE CARTOGRAPHER', 'archivist', 'x');
                """;
            insert.Parameters.AddWithValue("$id", table.Id);
            insert.ExecuteNonQuery();
        }

        Assert.Equal(77, await store.SeedCharacterAsync(table.Id, mira, 1, DateTimeOffset.UtcNow));
        Assert.Equal(77, await store.SeedCharacterAsync(table.Id, mira, 1, DateTimeOffset.UtcNow));
        Assert.Null(await store.SeedCharacterAsync(table.Id + 100, mira, 1, DateTimeOffset.UtcNow));

        var card = Assert.Single((await table.Admin.MemoryOk(table.Id)).Cards!);
        Assert.Equal((77L, "archivist", mira), (card.Id, card.Origin, card.CharacterId!.Value));
    }

    /// <summary>Writes a card directly (an earlier pass's or a test's): its identity, its name, kind and status, and its aliases.</summary>
    private void InsertCard(long id, long adventureId, string name, string kind = "npc", string status = "active", string aliases = "",
        long? characterId = null, int round = 0)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO entity_cards (id, adventure_id, round, origin, character_id, linked_round, created_at)
            VALUES ($card, $adventure, $round, 'archivist', $character, CASE WHEN $character IS NULL THEN NULL ELSE $round END, 'x');
            INSERT INTO card_values (card_id, round, field, value, source, created_at)
            VALUES ($card, $round, 'name', $name, 'archivist', 'x'), ($card, $round, 'kind', $kind, 'archivist', 'x'),
                   ($card, $round, 'status', $status, 'archivist', 'x'), ($card, $round, 'aliases', $aliases, 'archivist', 'x');
            """;
        insert.Parameters.AddWithValue("$card", id);
        insert.Parameters.AddWithValue("$adventure", adventureId);
        insert.Parameters.AddWithValue("$name", name);
        insert.Parameters.AddWithValue("$kind", kind);
        insert.Parameters.AddWithValue("$status", status);
        insert.Parameters.AddWithValue("$aliases", aliases);
        insert.Parameters.AddWithValue("$round", round);
        if (characterId is { } character)
        {
            insert.Parameters.AddWithValue("$character", character);
        }
        else
        {
            insert.Parameters.AddWithValue("$character", DBNull.Value);
        }
        insert.ExecuteNonQuery();
    }

    [Fact]
    public async Task The_npc_seam_never_takes_another_characters_card_nor_a_retired_or_other_kind_card_and_seeds_a_new_one()
    {
        var table = await Playing("en", hostPlays: true, "Quiet.");
        var mira = table.App.Scalar("SELECT id FROM characters WHERE name = 'Mira' AND adventure_id = $id", table.Id);
        var corin = table.App.Scalar("SELECT id FROM characters WHERE name = 'Corin' AND adventure_id = $id", table.Id);
        // Corin's card answers to "Mira" too; a dead innkeeper Mira's card is retired; a place is called Mira.
        InsertCard(70, table.Id, "Corin", aliases: "Mira", characterId: corin);
        InsertCard(71, table.Id, "Mira", status: "retired");
        InsertCard(72, table.Id, "Mira's", kind: "place", aliases: "MIRA");
        var store = _app.Services.GetRequiredService<EntityCardStore>();

        var id = await store.SeedCharacterAsync(table.Id, mira, 1, DateTimeOffset.UtcNow);

        Assert.DoesNotContain(id!.Value, new long[] { 70, 71, 72 });
        Assert.Equal(id, await store.SeedCharacterAsync(table.Id, mira, 1, DateTimeOffset.UtcNow));
        var cards = (await table.Admin.MemoryOk(table.Id)).Cards!;
        Assert.Equal(corin, cards.Single(c => c.Id == 70).CharacterId);
        Assert.Null(cards.Single(c => c.Id == 71).CharacterId);
        Assert.Null(cards.Single(c => c.Id == 72).CharacterId);
        var seeded = cards.Single(c => c.Id == id);
        Assert.Equal(("Mira", "npc", "active", "character", mira), (seeded.Name, seeded.Kind, seeded.Status, seeded.Origin, seeded.CharacterId!.Value));
        // Seeding Corin keeps the card it has.
        Assert.Equal(70, await store.SeedCharacterAsync(table.Id, corin, 1, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_player_character_taking_a_cards_name_later_is_never_refused_never_triggers_the_card_and_a_rebuild_keeps_the_card()
    {
        var table = await Playing("en", "The smith Kael arrives.", "Kael hammers.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Kael.", newCards: [NewCard("Kael", description: "The smith.", visibility: "dm_only"), NewCard("Old Hesk"), NewCard("Mira")]),
            [1] = Result("Kael strikes.", facts: [Fact("Kael struck the anvil.", "Kael")]),
        });
        var archived = await ArchiveRoundBeforeAsync(table, 1);
        Assert.Equal(["Kael", "Old Hesk"], archived.Cards!.Select(c => c.Name));

        // A late player names their character Kael: character names are never refused for cards' sake (a refusal would tell players the
        // names of secret cards), so it is created.
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));
        await table.ActOk(carol, 2, "Kael strikes the anvil.");
        await table.ActOk(table.Bob, 2, "Mira watches.");
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 1);

        // The card is no trigger any more for the name the player character has: round 1 ("Kael hammers.") does not bring it in.
        // (Bob's action starts round 2's DM turn, which may stop the pass already calling: it then asks again after the turn.)
        Assert.NotEmpty(RequestsFor(table, 1));
        Assert.All(RequestsFor(table, 1), request => Assert.DoesNotContain("- Kael (", UserOf(request)));
        Assert.True(CardNamed(memory, "Kael").SharedName);
        // Nor does a fact about Kael link to the card: today the name is the player character's.
        Assert.Equal(new long?[] { null }, memory.Memories.Single(m => m.Text == "Kael struck the anvil.").EntityCards!);
        Assert.Contains(_logs.Messages, m => m.Contains("card_name_player", StringComparison.Ordinal));

        // Mira's player is kicked and Mira written out. A rebuild checks round 0 against the players of round 0 only: the card "Mira" is
        // refused again, and the card "Kael" (Kael the player character came later) is derived again.
        Assert.Equal(HttpStatusCode.NoContent,
            (await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = false, block = false })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);
        var rebuilt = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 2 && m.Jobs.All(j => j.State == "done"), "the rebuild");
        Assert.Equal(["Kael", "Old Hesk"], rebuilt.Cards!.Select(c => c.Name));
        Assert.Equal(1, rebuilt.Rounds.Single(r => r.Round == 0).Dropped);
    }

    [Fact]
    public async Task A_rebuild_keeps_an_archivist_card_linked_to_an_npc_with_its_history_and_its_link()
    {
        var table = await Playing("en", hostPlays: true, "Mira stays behind.", "Mira waves.", "Quiet.");
        var mira = table.App.Scalar("SELECT id FROM characters WHERE name = 'Mira' AND adventure_id = $id", table.Id);
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [1] = Result("Mira stays.", newCards: [NewCard("Mira", description: "The cartographer who stayed.")]),
            [2] = Result("Mira waves.", notes: [Note("Mira", "She waved.")], updates: [Update("Mira", "add_alias", "the cartographer")]),
        });
        Assert.Equal(HttpStatusCode.NoContent,
            (await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = true, block = false })).StatusCode);
        for (var round = 1; round <= 3; round++)
        {
            await table.ActOk(table.Alice, round, $"Corin acts in round {round}.");
            await table.WaitForPhaseAsync(round + 1, "players");
        }
        var before = await table.Admin.WaitForArchivedAsync(table.Id, 2);
        var card = Assert.Single(before.Cards!);
        // The Archivist made the card in round 1 (Mira was no player character then), and the seeding linked it.
        Assert.Equal(("archivist", mira, "The cartographer who stayed."), (card.Origin, card.CharacterId!.Value, card.Description));

        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);

        var after = await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 3 && m.Jobs.All(j => j.State == "done"), "the rebuild");
        var kept = Assert.Single(after.Cards!);
        Assert.Equal((card.Id, mira, card.Description), (kept.Id, kept.CharacterId!.Value, kept.Description));
        Assert.Equal(card.History, kept.History);
        Assert.Equal(card.Notes, kept.Notes);
        Assert.All(after.Rounds, r => Assert.Equal(0, r.Dropped));
    }

    [Fact]
    public async Task A_retired_card_is_frozen_but_takes_notes_and_its_name_stays_taken()
    {
        var table = await Playing("en", "Jörg lies still.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Jörg dies.", newCards: [NewCard("Jörg", aliases: ["the innkeeper"])], retired: [Note("Jörg", "He drowned.")]),
            [1] = Result("Jörg is mourned.",
                newCards: [NewCard("Jörg")],
                updates:
                [
                    Update("Jörg", "description", "A ghost now."), Update("Jörg", "add_alias", "the ghost"), Update("Jörg", "remove_alias", "the innkeeper"),
                    Update("the innkeeper", "name", "Jörg the Dead"),
                ],
                notes: [Note("Jörg", "His ghost haunts the inn.")]),
        });
        await ArchiveRoundBeforeAsync(table, 1);

        var memory = await ArchiveRoundBeforeAsync(table, 2);

        var card = Assert.Single(memory.Cards!);
        Assert.Equal(("Jörg", "retired", ""), (card.Name, card.Status, card.Description));
        Assert.Equal(["the innkeeper"], card.Aliases);
        Assert.Equal(["He drowned.", "His ghost haunts the inn."], card.Notes.Select(n => n.Text));
        Assert.Equal(5, memory.Rounds.Single(r => r.Round == 1).Dropped);
        var logged = _logs.Messages.Last(m => m.Contains("invalid operation", StringComparison.Ordinal));
        Assert.Contains("card_retired", logged);
        Assert.Contains("card_exists", logged);
    }

    [Fact]
    public async Task An_alias_removed_and_added_again_keeps_each_value_with_its_round_and_a_card_renamed_to_its_alias_loses_that_alias()
    {
        var table = await Playing("en", "One.", "Two.", "Three.", "Four.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Jörg.", newCards: [NewCard("Jörg", aliases: ["the innkeeper", "Jörgs"])]),
            [1] = Result("Twice.", updates: [Update("Jörg", "remove_alias", "the innkeeper"), Update("Jörg", "add_alias", "THE INNKEEPER")]),
            [2] = Result("Gone.", updates: [Update("Jörg", "remove_alias", "the innkeeper")]),
            [3] = Result("Back.", updates: [Update("Jörg", "add_alias", "the innkeeper"), Update("Jörg", "name", "the innkeeper")]),
        });
        for (var round = 1; round <= 4; round++)
        {
            await ArchiveRoundBeforeAsync(table, round);
        }

        var card = Assert.Single((await table.Admin.MemoryOk(table.Id)).Cards!);
        Assert.Equal("the innkeeper", card.Name);
        Assert.Equal(["Jörgs"], card.Aliases);
        Assert.Equal(
            [(0, "the innkeeper\nJörgs"), (1, "Jörgs"), (1, "Jörgs\nTHE INNKEEPER"), (2, "Jörgs"), (3, "Jörgs\nthe innkeeper"), (3, "Jörgs")],
            card.History.Where(h => h.Field == "aliases").Select(h => (h.Round, h.Value)));
        var store = _app.Services.GetRequiredService<EntityCardStore>();
        Assert.Equal(["Jörgs", "THE INNKEEPER"], (await store.CardAsOfAsync(table.Id, card.Id, 1))!.Aliases);
        Assert.Equal(["Jörgs"], (await store.CardAsOfAsync(table.Id, card.Id, 2))!.Aliases);
        Assert.Equal("Jörg", (await store.CardAsOfAsync(table.Id, card.Id, 2))!.Name);
    }

    [Fact]
    public async Task An_alias_needs_three_letters_no_stop_words_and_no_word_of_a_player_characters_name()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply("The tide turns."), Reply("Quiet.")));
        _tables.Add(table);
        await table.Alice.CreateCharacterOk(table.Id, CharacterApi.Mira("Corin Vale"));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Aliases.", newCards:
            [
                NewCard("Brann", aliases: ["Al"]), NewCard("Hesk", aliases: ["the old one"]), NewCard("Ulla", aliases: ["Vale"]),
                NewCard("Tomas", aliases: ["the smith", "Tom"]),
            ], updates: [Update("Tomas", "add_alias", "her"), Update("Tomas", "add_alias", "Corin"), Update("Tomas", "add_alias", "Mira")]),
        });

        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.ActOk(table.Alice, 1, "Corin acts.");
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);

        var card = Assert.Single(memory.Cards!);
        Assert.Equal("Tomas", card.Name);
        Assert.Equal(["the smith", "Tom"], card.Aliases);
        Assert.Equal(6, memory.Rounds.Single().Dropped);
        var logged = _logs.Messages.Last(m => m.Contains("invalid operation", StringComparison.Ordinal));
        Assert.Contains("card_alias", logged);
        Assert.Contains("card_character", logged);
    }

    [Fact]
    public async Task Names_are_normalized_so_decomposed_letters_and_invisible_characters_never_make_a_second_name()
    {
        var table = await Playing("en", "Jörg waits.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Names.", newCards:
            [
                NewCard("Jörg", aliases: ["Jö\u200Brgi"]), NewCard("Jo\u0308rg"), NewCard("Mi\u00ADra"), NewCard("Eld\u2060moor", "place"),
            ]),
        });

        var memory = await ArchiveRoundBeforeAsync(table, 1);

        Assert.Equal(["Jörg", "Eldmoor"], memory.Cards!.Select(c => c.Name));
        Assert.Equal(["Jörgi"], CardNamed(memory, "Jörg").Aliases);
        Assert.Equal(2, memory.Rounds.Single().Dropped);
    }

    [Fact]
    public async Task A_character_created_while_the_pass_runs_keeps_its_name_from_the_card_that_pass_then_creates()
    {
        var release = new TaskCompletionSource();
        var table = await Playing("en", "The smith Kael arrives.", "Quiet.");
        await ArchiveRoundBeforeAsync(table, 1);
        table.Llm.Archivist = async context =>
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Completion(Result("Kael.", newCards: [NewCard("Kael", description: "The smith."), NewCard("Hesk", aliases: ["Kael's forge"])]))(context);
        };
        await table.ActOk(table.Bob, 2, "Mira greets the smith.");
        await PlayEvents.WaitUntilAsync(() => RequestsFor(table, 1).Count == 1, "round 1's Archivist request");

        // A player joins and names their character Kael while the pass that will create the card "Kael" waits for its reply.
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));
        release.SetResult();

        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 1);
        Assert.Equal(["Hesk"], memory.Cards!.Select(c => c.Name));
        Assert.Equal(["Kael's forge"], CardNamed(memory, "Hesk").Aliases);
        Assert.Equal(1, memory.Rounds.Single(r => r.Round == 1).Dropped);
        Assert.Contains("card_character", _logs.Messages.Last(m => m.Contains("when stored", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Card_names_follow_the_trigger_rules_too()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply("The tide turns."), Reply("Quiet.")));
        _tables.Add(table);
        await table.Alice.CreateCharacterOk(table.Id, CharacterApi.Mira("Corin Vale"));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Names.", newCards: [NewCard("Vale"), NewCard("the"), NewCard("Al"), NewCard("Jörg")],
                updates: [Update("Al", "name", "Corin"), Update("Al", "name", "she")]),
        });
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.ActOk(table.Alice, 1, "Corin acts.");

        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);

        // A short name is fine; a single stop word or a word of a player character's name is not, at creation or by a rename.
        Assert.Equal(["Al", "Jörg"], memory.Cards!.Select(c => c.Name));
        Assert.Equal(4, memory.Rounds.Single().Dropped);
    }

    [Theory]
    [InlineData("en", new[] { "The Old Man", "The Mine", "Nobody", "Sir", "An", "The Lady" }, new[] { "the", "She" })]
    [InlineData("de", new[] { "Der Alte", "Herr Mann", "Mann", "Von", "Die Alte" }, new[] { "Er", "der" })]
    public async Task A_card_name_of_common_words_names_a_thing_but_a_single_stop_word_does_not_and_aliases_stay_stricter(string language, string[] names,
        string[] refused)
    {
        var table = await Playing(language, "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Names.", newCards: [.. names.Select(n => NewCard(n)), .. refused.Select(n => NewCard(n)),
                NewCard("Brann", aliases: [language == "de" ? "der Alte" : "the old man"])]),
        });

        var memory = await ArchiveRoundBeforeAsync(table, 1);

        Assert.Equal(names, memory.Cards!.Select(c => c.Name));
        Assert.Equal(refused.Length + 1, memory.Rounds.Single().Dropped);
    }

    [Fact]
    public async Task A_repeated_rebuild_adds_no_notes_to_a_kept_card_and_undoes_a_retirement_made_with_its_creation()
    {
        var table = await Playing("en", "Brann waits.", "Brann waves.", "Quiet.");
        var creations = 0;
        var passes = 0;
        table.Llm.Archivist = context =>
        {
            var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
            if (user.Contains("Round 0.", StringComparison.Ordinal))
            {
                // The first pass was talked into retiring Brann in the very reply that made his card.
                var first = Interlocked.Increment(ref creations) == 1;
                return Completion(Result("Brann.", newCards: [NewCard("Brann", description: "The ferryman.")],
                    retired: first ? [Note("Brann", "Gone for good.")] : null))(context);
            }
            // Round 1 reads differently each time, as a model's reply does.
            var pass = Interlocked.Increment(ref passes);
            return Completion(Result("Brann waves.", notes: [Note("Brann", $"He waved (pass {pass}).")]))(context);
        };
        await ArchiveRoundBeforeAsync(table, 1);
        var first = Assert.Single((await ArchiveRoundBeforeAsync(table, 2)).Cards!);
        Assert.Equal("retired", first.Status);
        // The host edited the card, so a rebuild keeps it (#22's edit, written directly here).
        Pin(first.Id, "kind", "npc", 1);

        for (var rebuild = 1; rebuild <= 2; rebuild++)
        {
            Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);
            await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Count == 2 && m.Jobs.All(j => j.State == "done"), "the rebuild");
        }

        var memory = await table.Admin.MemoryOk(table.Id);
        var card = Assert.Single(memory.Cards!);
        Assert.Equal((first.Id, "active", "Brann", "The ferryman."), (card.Id, card.Status, card.Name, card.Description));
        Assert.Equal(["He waved (pass 3)."], card.Notes.Select(n => n.Text));
        Assert.All(memory.Rounds, r => Assert.Equal(0, r.Dropped));
    }

    [Fact]
    public async Task An_npc_card_sharing_an_active_cards_name_is_seeded_marked_and_logged_and_the_npcs_name_finds_it()
    {
        var table = await Playing("en", hostPlays: true, "Mira stays behind.", "Mira waves at Mira's Rest.", "Quiet.");
        InsertCard(90, table.Id, "Mira", kind: "place", aliases: "Mira's Rest");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [2] = Result("Mira waves.", facts: [Fact("Mira waved.", "Mira"), Fact("Mira's Rest is an inn.", "Mira's Rest")],
                notes: [Note("Mira", "She waved.")]),
        });
        Assert.Equal(HttpStatusCode.NoContent,
            (await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = true, block = false })).StatusCode);
        for (var round = 1; round <= 3; round++)
        {
            await table.ActOk(table.Alice, round, $"Corin acts in round {round}.");
            await table.WaitForPhaseAsync(round + 1, "players");
        }

        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 2);

        var npc = memory.Cards!.Single(c => c.Origin == "character");
        var place = memory.Cards!.Single(c => c.Id == 90);
        Assert.Equal(("Mira", true, true), (npc.Name, npc.SharedName, place.SharedName));
        Assert.Contains(_logs.Messages, m => m.Contains("card_name_shared", StringComparison.Ordinal) && !m.Contains("Mira", StringComparison.Ordinal));
        // The NPC's own name finds its card; the place keeps its alias.
        Assert.Equal("She waved.", Assert.Single(npc.Notes).Text);
        Assert.Empty(place.Notes);
        var facts = memory.Memories.Where(m => m.Kind == "fact").ToList();
        Assert.Equal(npc.Id, facts.Single(f => f.Text == "Mira waved.").EntityCards!.Single());
        Assert.Equal(90, facts.Single(f => f.Text == "Mira's Rest is an inn.").EntityCards!.Single());
    }

    [Fact]
    public async Task A_card_named_by_a_common_word_is_never_triggered_by_that_word_only_by_its_other_aliases()
    {
        var table = await Playing("en", "She sees an owl. Will you come, she asks.", "Annick meets Will Tanner.", "Quiet.");
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Cards.", newCards: [NewCard("An", aliases: ["Annick"]), NewCard("Will", aliases: ["Will Tanner"])]),
        });
        await ArchiveRoundBeforeAsync(table, 1);
        await ArchiveRoundBeforeAsync(table, 2);

        var memory = await ArchiveRoundBeforeAsync(table, 3);

        // Both names are accepted, but "an" and "will" in round 1 bring in neither card; their aliases in round 2 bring in both.
        Assert.Equal(["An", "Will"], memory.Cards!.Select(c => c.Name));
        var plain = UserOf(Assert.Single(RequestsFor(table, 1)));
        Assert.DoesNotContain("- An (", plain);
        Assert.DoesNotContain("- Will (", plain);
        var aliases = UserOf(Assert.Single(RequestsFor(table, 2)));
        Assert.Contains("- An (npc, active, public)", aliases);
        Assert.Contains("- Will (npc, active, public)", aliases);
    }

    [Fact]
    public async Task A_rebuild_gives_a_final_round_never_archived_its_first_pass_live_checked_against_todays_player_characters()
    {
        var table = await Playing("en", "The smith Kael arrives.", "Quiet.");
        // The Archivist cannot answer: round 0 becomes final but is not archived.
        table.Llm.Archivist = HttpError(500, """{"error":{"message":"model not loaded"}}""");
        await table.ActOk(table.Bob, 1, "Mira greets the smith.");
        await table.WaitForPhaseAsync(2, "players");
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));
        table.Llm.Archivist = ByRound(new Dictionary<int, string> { [0] = Result("Kael.", newCards: [NewCard("Kael"), NewCard("Old Hesk")]) });

        Assert.Equal(HttpStatusCode.OK, (await table.Admin.Rebuild(table.Id)).StatusCode);

        // Round 0 was never archived, so its pass is its first, live: today's player character Kael keeps the name from the card.
        var memory = await table.Admin.WaitForArchivedAsync(table.Id, 0);
        Assert.Equal(["Old Hesk"], memory.Cards!.Select(c => c.Name));
        Assert.Equal(1, memory.Rounds.Single().Dropped);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM archivist_rebuilds"));
    }

    [Fact]
    public async Task Migration_0016_on_a_version_15_database_adds_the_card_tables_and_keeps_the_memory()
    {
        long id;
        await using (var table = await Playing("en", "Round one."))
        {
            _tables.Remove(table);
            id = table.Id;
            await ArchiveRoundBeforeAsync(table, 1);
        }
        _app.Dispose();
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // Later migrations are undone too (0018's columns and table, 0019's index, 0020's tables, 0021's), so they can run again after 0016.
            command.CommandText = EmbeddingTests.UndoMigration0021 + " DROP TABLE chapter_ends; DROP TABLE synopses; DROP TABLE chapters; "
                + "DROP TRIGGER memories_version_insert; DROP TRIGGER memories_version_delete; DROP TABLE memory_versions; DROP TABLE memory_indexes; "
                + "DROP TABLE archivist_rebuilds; DROP TABLE card_notes; DROP TABLE card_values; DROP TABLE entity_cards; "
                + "DROP TABLE token_calibrations; DROP TABLE card_versions; ALTER TABLE providers DROP COLUMN utility_context_size; "
                + "ALTER TABLE dm_turns DROP COLUMN verbatim_from; ALTER TABLE dm_turns DROP COLUMN summaries_from; "
                + "PRAGMA user_version = 15;";
            command.ExecuteNonQuery();
        }

        _app = NewApp();
        var admin = _app.Browser();
        (await admin.Login("admin")).EnsureSuccessStatusCode();

        Assert.Equal(GhostQuillDM.Data.Migrator.Scripts().Max(s => s.Number), _app.Scalar("PRAGMA user_version"));
        var memory = await admin.MemoryOk(id);
        Assert.Equal("A quiet round.", Assert.Single(memory.Memories).Text);
        Assert.Empty(memory.Cards!);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM entity_cards"));
        // The history is kept: values and notes are never edited.
        using var check = new SqliteConnection($"Data Source={_app.DatabasePath}");
        check.Open();
        using var insert = check.CreateCommand();
        insert.CommandText = """
            INSERT INTO entity_cards (id, adventure_id, round, origin, created_at) VALUES (1, $id, 0, 'archivist', 'x');
            INSERT INTO card_values (card_id, round, field, value, source, created_at) VALUES (1, 0, 'name', 'Jörg', 'archivist', 'x');
            """;
        insert.Parameters.AddWithValue("$id", id);
        insert.ExecuteNonQuery();
        using var update = check.CreateCommand();
        update.CommandText = "UPDATE card_values SET value = 'Other'";
        Assert.Throws<SqliteException>(() => update.ExecuteNonQuery());
    }
}
