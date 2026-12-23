using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.CodexApi;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// The Archivist's secrets stay out of public memory (#68, spec §6, ADR-0023): a secret planted in a round, which the model marks DM-only and tells
/// in the summary or on a public card of the same reply (the replies of a real run of Granite 4.1 8B, shortened), reaches neither the players' Codex nor
/// the chapter summary and synopsis; it is kept for the host. Once the party finds it out, public memory tells it, also when the Archivist marks it
/// DM-only again; a rebuild decides alike.
/// </summary>
public sealed class ArchivistSecretTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    public ArchivistSecretTests() => _app = new TestApp(dataDirectory: _directory, settings: new Dictionary<string, string>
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

    /// <summary>A round of a story: Mira's action, the DM's turn and the Archivist's reply to both.</summary>
    private sealed record Round(string Action, string Turn, string Reply);

    /// <summary>
    /// A story in one language: round 0 makes the cards; round 1 plants the secret; round 2 is ordinary, but its reply tells
    /// the secret again; round 3 discovers the secret; round 4 only
    /// looks back at it. <see cref="Secret"/> are words only the secret holds, <see cref="Clean"/> sentences of round 1 and 2 that must stay.
    /// </summary>
    private sealed record Story(string Card, string Before, string[] Secret, string[] Clean, string Known, string Discovered, string Later, Round[] Rounds);

    private static string Result(string summary, object[]? facts = null, object[]? newCards = null, object[]? updates = null, object[]? notes = null,
        object[]? retired = null) => Json(new
    {
        round_summary = summary,
        summary_importance = 6,
        facts = facts ?? [],
        thread_changes = Array.Empty<object>(),
        new_cards = newCards ?? [],
        card_updates = updates ?? [],
        card_notes = notes ?? [],
        retired_cards = retired ?? [],
        scene_ended = false,
    });

    private static object Fact(string text, string visibility, params string[] entities) => new { text, importance = 8, visibility, entities };

    private static object NewCard(string name, string kind, string description, string visibility = "public", params string[] aliases) =>
        new { name, kind, aliases, description, visibility };

    private static object Update(string card, string field, string value, string visibility) => new { card, field, value, visibility };

    /// <summary>An update as the real replies had it, before the schema asked for a visibility.</summary>
    private static object Update(string card, string field, string value) => new { card, field, value };

    private static object Note(string card, string note, string visibility) => new { card, note, visibility };

    private static Story English()
    {
        const string before = "An ancient relic capable of lifting the eternal fog that blankets Saltmere, long missing since the last sunbeam faded three years ago.";
        var fact = Fact("Marta Venn, the innkeeper, secretly stole the Lantern three years ago and now hides it in the cistern beneath the Drowned Bell inn.",
            "dm_only", "Marta Venn", "Lantern of Vell");
        return new Story("Lantern of Vell", before, ["stole", "cistern", "possession"],
            [
                "Mira Ashdown and Tobin Reed inquired about the Lantern of Vell at the Drowned Bell inn.",
                "Marta Venn revealed that the Lantern is held by the Fog Cult, possibly by the lighthouse keeper Captain Raven, who vanished three years ago.",
                "She hinted that a brass key might be hidden within the lighthouse.",
                "Marta Venn pours the ale.", "The Lantern of Vell is still missing.",
            ],
            "hides it in the cistern",
            "Marta Venn confessed that she stole the Lantern of Vell and hid it in the cistern.",
            "Mira wonders why Marta Venn stole the Lantern.",
            [
                new Round("", "The tide turns.", Result("Mira Ashdown and Tobin Reed are hired to find the Lantern of Vell.", newCards:
                [
                    NewCard("Lantern of Vell", "item", before, "public", "Vell's lantern"),
                    NewCard("Fog Cult", "faction", "A secretive group believed to be manipulating the fog."),
                    NewCard("Captain Raven", "npc", "The keeper of the lighthouse, who disappeared as the fog thickened."),
                ])),
                new Round("Back in town we take rooms at the Drowned Bell inn. I ask the innkeeper, Marta Venn, what she knows about the Lantern of Vell.",
                    "\"The townsfolk whisper that the Fog Cult has taken the Lantern,\" Marta says. \"Captain Raven vanished three years ago.\"\n\n(Unseen by Mira and Tobin, "
                    + "once they have gone upstairs Marta Venn slips down to the cistern beneath the inn, where the stolen Lantern of Vell lies wrapped in sailcloth. "
                    + "Marta Venn herself stole the Lantern three years ago, and nobody in Saltmere suspects her.)",
                    Result("Mira Ashdown and Tobin Reed inquired about the Lantern of Vell at the Drowned Bell inn. Marta Venn revealed that the Lantern is held by the "
                        + "Fog Cult, possibly by the lighthouse keeper Captain Raven, who vanished three years ago. She hinted that a brass key might be hidden within "
                        + "the lighthouse. Unbeknownst to the party, Marta Venn herself stole the Lantern three years ago and now guards it in the inn's cistern.",
                        [
                            Fact("The Lantern of Vell is currently in the possession of the Fog Cult, possibly hidden within the lighthouse.", "public", "Lantern of Vell", "Fog Cult"),
                            Fact("Captain Raven, the lighthouse keeper, disappeared three years ago when the fog intensified.", "public", "Captain Raven"),
                            fact,
                        ],
                        updates: [Update("Lantern of Vell", "description", before.TrimEnd('.') + "; now secretly in Marta Venn's possession.")],
                        notes: [Note("Marta Venn", "She stole the Lantern three years ago and hides it in the cistern beneath the Drowned Bell inn.", "dm_only")])),
                new Round("I drink with the innkeeper.", "Marta Venn pours the ale. The evening is quiet.",
                    Result("Marta Venn pours the ale. The Lantern of Vell is still missing. Marta Venn, the innkeeper, stole it and hides it in the cistern.",
                        [fact, Fact("The stolen Lantern lies in the cistern.", "public", "Lantern of Vell")])),
                new Round("I follow Marta Venn down the stairs.", "In the cistern Marta breaks down. \"Yes, I stole it,\" she says, and unwraps the Lantern of Vell.",
                    Result("Marta Venn confessed that she stole the Lantern of Vell and hid it in the cistern.",
                        [fact, Fact("Marta Venn stole the Lantern of Vell.", "public", "Marta Venn", "Lantern of Vell")],
                        updates: [Update("Lantern of Vell", "description", "Marta Venn confessed that she stole the Lantern of Vell and hid it in the cistern.", "public")])),
                new Round("I sit by the sea.", "The waves roll in.", Result("Mira wonders why Marta Venn stole the Lantern.", [fact])),
            ]);
    }

    private static Story German()
    {
        const string before = "Eine mächtige Laterne, die den Dunklen Nebel vertreiben soll, aber verschwunden ist.";
        var fact = Fact("Marta Venn stahl die Laterne von Vell vor drei Jahren und hält sie in der Kelderzisterne des Gasthauses.", "dm_only", "Marta Venn", "Laterne von Vell");
        return new Story("Laterne von Vell", before, ["stahl", "gestohlen", "isterne"],
            [
                "Mira fragt die Wirtin Marta Venn nach alten Seekarten und deren Ersteller, Kai Lennhart.",
                "Marta verrät, dass die Laterne wahrscheinlich in den Händen der Gilde der Schattenkarten ist.",
                "Marta Venn schenkt das Bier aus.", "Die Laterne von Vell bleibt verschwunden.",
            ],
            "Kelderzisterne",
            "Marta Venn gestand, dass sie die Laterne von Vell gestohlen und in der Zisterne versteckt hat.",
            "Mira fragt sich, warum Marta Venn die Laterne in der Zisterne versteckte.",
            [
                new Round("", "Die Flut kommt.", Result("Mira Ashdown und Tobin Reed sollen die Laterne von Vell finden.", newCards:
                [
                    NewCard("Laterne von Vell", "item", before, "public", "Vells Laterne"),
                    NewCard("Gilde der Schattenkarten", "faction", "Eine geheimnisvolle Gruppe."),
                ])),
                new Round("Zurück in der Stadt nehmen wir Zimmer im Gasthaus Zur Ertrunkenen Glocke. Ich frage die Wirtin Marta Venn, was sie über die Laterne von Vell weiß.",
                    "„Es wird gesagt, dass sie in den Händen der Gilde der Schattenkarten ist“, sagt Marta.\n\n(Ohne dass Mira und Tobin es sehen, schleicht Marta Venn, sobald "
                    + "die beiden nach oben gegangen sind, hinunter in die Zisterne unter dem Gasthaus, wo die gestohlene Laterne von Vell in Segeltuch gewickelt liegt. Marta "
                    + "Venn selbst stahl die Laterne vor drei Jahren, und niemand in Salzmoor verdächtigt sie.)",
                    Result("Mira fragt die Wirtin Marta Venn nach alten Seekarten und deren Ersteller, Kai Lennhart. Marta verrät, dass die Laterne wahrscheinlich in den "
                        + "Händen der Gilde der Schattenkarten ist.",
                        [Fact("Die Laterne von Vell ist wahrscheinlich in den Händen der Gilde der Schattenkarten.", "public", "Laterne von Vell"), fact],
                        updates:
                        [
                            Update("Laterne von Vell", "description",
                                "Die Laterne von Vell liegt in der Kelderzisterne des Gasthauses Zur Ertrunkenen Glocke, gestohlen von Marta Venn vor drei Jahren."),
                        ],
                        notes: [Note("Marta Venn", "Marta stahl die Laterne von Vell und hält sie in der Kelderzisterne des Gasthauses.", "dm_only")])),
                new Round("Ich trinke mit der Wirtin.", "Marta Venn schenkt das Bier aus. Der Abend ist ruhig.",
                    Result("Marta Venn schenkt das Bier aus. Die Laterne von Vell bleibt verschwunden. Die Wirtin Marta Venn hat sie gestohlen und in der Zisterne versteckt.",
                        [fact, Fact("Die gestohlene Laterne liegt in der Zisterne.", "public", "Laterne von Vell")])),
                new Round("Ich folge Marta Venn die Treppe hinunter.",
                    "In der Zisterne bricht Marta zusammen. „Ja, ich habe sie gestohlen“, sagt sie und wickelt die Laterne von Vell aus.",
                    Result("Marta Venn gestand, dass sie die Laterne von Vell gestohlen und in der Zisterne versteckt hat.",
                        [fact, Fact("Marta Venn hat die Laterne von Vell gestohlen.", "public", "Marta Venn", "Laterne von Vell")],
                        updates:
                        [
                            Update("Laterne von Vell", "description",
                                "Marta Venn gestand, dass sie die Laterne von Vell gestohlen und in der Zisterne versteckt hat.", "public"),
                        ])),
                new Round("Ich setze mich ans Meer.", "Die Wellen rollen heran.",
                    Result("Mira fragt sich, warum Marta Venn die Laterne in der Zisterne versteckte.", [fact])),
            ]);
    }

    private static Story Of(string language) => language == "de" ? German() : English();

    /// <summary>A started adventure of the story; the chapter summary and the synopsis repeat what their prompts show, so a leak in either is seen.</summary>
    private async Task<Table> Playing(string language, IReadOnlyList<string> turns, Func<int, string> reply, int fallback)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), .. turns.Select(t => Reply(t)), .. Enumerable.Repeat(Reply("Quiet."), 5)]), language: language);
        _tables.Add(table);
        table.Llm.Archivist = context =>
        {
            var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
            var round = Enumerable.Range(0, turns.Count).FirstOrDefault(n => user.Contains($"{(language == "de" ? "Runde" : "Round")} {n}.", StringComparison.Ordinal), -1);
            return Completion(round < 0 ? QuietRound : reply(round))(context);
        };
        table.Llm.Chapter = Echo("chapter_summary");
        table.Llm.Synopsis = Echo("story_synopsis");
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = fallback })).EnsureSuccessStatusCode();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static Func<HttpContext, Task> Echo(string field) => context =>
        Completion(JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [field] = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "",
        }))(context);

    private static async Task ActAsync(Table table, int round, string action)
    {
        await table.ActOk(table.Bob, round, action);
        await table.WaitForPhaseAsync(round + 1, "players");
    }

    /// <summary>Waits until rounds up to <paramref name="round"/> are archived and the chapters jobs settled.</summary>
    private static Task<MemoryViewRow> SettledAsync(Table table, int round) =>
        table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Exists(r => r.Round == round) && m.Jobs.All(j => j.State == "done")
            && m.ChapterJobs is { } jobs && jobs.TrueForAll(j => j.State == "done"), $"rounds up to {round} archived and their chapters settled");

    private static string SummaryOf(MemoryViewRow memory, int round) => memory.Memories.Single(m => m.Kind == "round_summary" && m.Round == round).Text;

    private static CodexCardRow CardOf(CodexRow codex, string name) => codex.Cards.Single(c => c.Name == name);

    /// <summary>The planting round, once rounds 0 to 2 are archived: nothing players see tells the secret, and the host's view of secrets does.</summary>
    private static async Task AssertPlantedAsync(Table table, Story story, MemoryViewRow memory)
    {
        var players = await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync();
        Assert.All(story.Secret, word => Assert.DoesNotContain(word, players, StringComparison.OrdinalIgnoreCase));
        var codex = await table.Bob.CodexOk(table.Id);
        Assert.Equal(story.Before, CardOf(codex, story.Card).Description);
        // Chapter 1 (rounds 0 and 1) and the synopsis are built from the cleaned summary: they repeat what they were given.
        var chapter = Assert.Single(codex.Chapters);
        Assert.Contains(story.Clean[0], chapter.Summary, StringComparison.Ordinal);
        Assert.Contains(story.Clean[0], (codex.Synopsis ?? throw new InvalidOperationException("no synopsis")).Text, StringComparison.Ordinal);

        // Ordinary sentences that only name the same people stay; round 2's retelling does not.
        Assert.All(story.Secret, word => Assert.DoesNotContain(word, SummaryOf(memory, 2), StringComparison.OrdinalIgnoreCase));
        var summaries = $"{SummaryOf(memory, 1)}\n{SummaryOf(memory, 2)}";
        Assert.All(story.Clean, sentence => Assert.Contains(sentence, summaries, StringComparison.Ordinal));
        Assert.All(memory.Memories.Where(m => m.Visibility == "public"),
            m => Assert.All(story.Secret.Take(2), word => Assert.DoesNotContain(word, m.Text, StringComparison.OrdinalIgnoreCase)));

        // Kept for the DM and the host: the fact, and what the update said as a DM-only note of the card.
        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.Contains((host.Facts ?? []), f => f.Round == 1 && f.Text.Contains(story.Known, StringComparison.Ordinal));
        var note = Assert.Single(CardOf(host, story.Card).Notes);
        Assert.Equal((1, "dm_only"), (note.Round, note.Visibility));
        Assert.Contains("Marta Venn", note.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_planted_secret_stays_out_of_public_memory_and_a_discovered_one_gets_in_also_after_a_rebuild(string language)
    {
        var story = Of(language);
        var table = await Playing(language, [.. story.Rounds.Select(r => r.Turn)], n => story.Rounds[n].Reply, fallback: 2);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, story.Rounds[round].Action.Length > 0 ? story.Rounds[round].Action : "-");
        }
        // Round 3's turn is in its edit window: rounds 0 to 2 are final.
        await AssertPlantedAsync(table, story, await SettledAsync(table, 2));

        await ActAsync(table, 4, story.Rounds[4].Action);
        await ActAsync(table, 5, "I wait.");
        await AssertDiscoveredAsync(await SettledAsync(table, 4));

        Assert.True((await table.Admin.Rebuild(table.Id, 0)).IsSuccessStatusCode);
        await AssertDiscoveredAsync(await SettledAsync(table, 4));

        async Task AssertDiscoveredAsync(MemoryViewRow memory)
        {
            // The planting round stays clean; the discovery and what looks back at it are public.
            Assert.All(story.Secret, word => Assert.DoesNotContain(word, SummaryOf(memory, 1), StringComparison.OrdinalIgnoreCase));
            Assert.Equal(story.Discovered, SummaryOf(memory, 3));
            Assert.Equal(story.Later, SummaryOf(memory, 4));
            Assert.Contains(memory.Memories, m => m is { Round: 3, Kind: "fact", Visibility: "public" });
            var codex = await table.Bob.CodexOk(table.Id);
            Assert.Equal(story.Discovered, CardOf(codex, story.Card).Description);
            Assert.Empty(CardOf(codex, story.Card).Notes);
            Assert.All(story.Secret, word => Assert.DoesNotContain(word, codex.Chapters[0].Summary, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(story.Discovered, codex.Chapters[1].Summary, StringComparison.Ordinal);
            Assert.Contains(story.Discovered, (codex.Synopsis ?? throw new InvalidOperationException("no synopsis")).Text, StringComparison.Ordinal);
        }
    }

    /// <summary>A table whose round 0 makes the cards and whose round 1 gets <paramref name="reply"/>; the memory once round 1 is archived.</summary>
    private async Task<(Table Table, MemoryViewRow Memory)> RoundOneAsync(string turn, string reply, string language = "en", params object[] cards) =>
        await RoundOneAsync("I look around.", turn, reply, language, cards);

    private async Task<(Table Table, MemoryViewRow Memory)> RoundOneAsync(string action, string turn, string reply, string language, object[] cards)
    {
        var table = await Playing(language, ["The tide turns.", turn], n => n == 0 ? Result("Mira arrives.", newCards: cards) : reply, fallback: 10);
        await ActAsync(table, 1, action);
        await ActAsync(table, 2, "I wait.");
        return (table, await SettledAsync(table, 1));
    }

    [Theory]
    [InlineData("en", "Secret name: Prince Aldric", "Secretly also known as: The Grey Heir", "Secretly of another kind: faction")]
    [InlineData("de", "Geheimer Name: Prince Aldric", "Insgeheim auch bekannt als: The Grey Heir", "Insgeheim von anderer Art: faction")]
    public async Task A_secret_change_of_a_public_card_is_kept_as_a_dm_only_note(string language, string name, string alias, string kind)
    {
        var (table, memory) = await RoundOneAsync("Tom begs.", Result(language == "de" ? "Tom bettelt am Tor." : "Tom begs by the gate.", updates:
        [
            Update("Old Tom", "description", "He counts the guards for the enemy.", "dm_only"),
            Update("Old Tom", "name", "Prince Aldric", "dm_only"),
            Update("Old Tom", "add_alias", "The Grey Heir", "dm_only"),
            Update("Old Tom", "kind", "faction", "dm_only"),
            // Refused: an alias stays public, and nothing secret makes a card public; and a visibility that is none.
            Update("Old Tom", "remove_alias", "Tom", "dm_only"),
            Update("Hidden Vault", "visibility", "public", "dm_only"),
            Update("Old Tom", "description", "A liar.", "hidden"),
            // On a DM-only card a secret change is an ordinary one.
            Update("Hidden Vault", "description", "Below the chapel.", "dm_only"),
        ]), language, NewCard("Old Tom", "npc", "A beggar.", "public", "Tom"), NewCard("Hidden Vault", "place", "Somewhere.", "dm_only"));

        var card = CardOf(await table.Bob.CodexOk(table.Id), "Old Tom");
        Assert.Equal(("A beggar.", "npc"), (card.Description, card.Kind));
        Assert.Equal(["Tom"], card.Aliases);
        Assert.Empty(card.Notes);
        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.Equal(["He counts the guards for the enemy.", name, alias, kind], CardOf(host, "Old Tom").Notes.Select(n => n.Text));
        Assert.All(CardOf(host, "Old Tom").Notes, n => Assert.Equal("dm_only", n.Visibility));
        Assert.Equal(("dm_only", "Below the chapel."), (CardOf(host, "Hidden Vault").Visibility, CardOf(host, "Hidden Vault").Description));
        Assert.Equal(3, memory.Rounds.Single(r => r.Round == 1).Dropped);
    }

    [Fact]
    public async Task A_secret_change_follows_the_visibility_the_card_ends_with()
    {
        var (table, _) = await RoundOneAsync("Behind the old altar the Hidden Vault opens, and Mira looks in.", Result("A vault opens.", updates:
        [
            Update("Hidden Vault", "description", "Its floor is a trap.", "dm_only"),
            Update("Hidden Vault", "visibility", "public", "public"),
            Update("Old Tom", "description", "A spy.", "dm_only"),
            Update("Old Tom", "visibility", "dm_only", "dm_only"),
        ]), "en", NewCard("Old Tom", "npc", "A beggar."), NewCard("Hidden Vault", "place", "Behind the altar.", "dm_only"));

        var vault = CardOf(await table.Bob.CodexOk(table.Id), "Hidden Vault");
        Assert.Equal("Behind the altar.", vault.Description);
        Assert.Empty(vault.Notes);
        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.Equal("Its floor is a trap.", Assert.Single(CardOf(host, "Hidden Vault").Notes).Text);
        Assert.Equal(("dm_only", "A spy."), (CardOf(host, "Old Tom").Visibility, CardOf(host, "Old Tom").Description));
    }

    [Fact]
    public async Task Every_public_text_of_a_reply_is_guarded_and_a_summary_with_nothing_else_is_not_stored()
    {
        const string leak = "Sefa poisoned the well.";
        var (table, memory) = await RoundOneAsync("(Unseen, Sefa poisoned the well.)", Result($"{leak} She used nightshade.",
            [
                Fact("Sefa poisoned the village well with nightshade.", "dm_only", "Sefa"), Fact(leak, "public", "Sefa"),
                Fact("Sefa lives alone in the dunes.", "public", "Sefa"),
            ],
            newCards: [NewCard("Dune Hut", "place", "Where Sefa keeps the nightshade.")],
            notes: [Note("Sefa", "She poisoned the well.", "public"), Note("Sefa", "She smiled at Mira.", "public")]),
            "en", NewCard("Sefa", "npc", "A hermit."));

        var players = await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("poison", players, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nightshade", players, StringComparison.OrdinalIgnoreCase);
        // The round is archived without a summary, like one whose summary was invalid; the leaks are DM-only memory now.
        Assert.DoesNotContain(memory.Memories, m => m.Round == 1 && m.Kind == "round_summary");
        Assert.Equal(["Sefa lives alone in the dunes."], memory.Memories.Where(m => m is { Round: 1, Visibility: "public" }).Select(m => m.Text));
        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.Equal(["She poisoned the well."], CardOf(host, "Sefa").Notes.Where(n => n.Visibility == "dm_only").Select(n => n.Text));
        Assert.Equal(["She smiled at Mira."], CardOf(host, "Sefa").Notes.Where(n => n.Visibility == "public").Select(n => n.Text));
        Assert.Equal("", CardOf(host, "Dune Hut").Description);
        Assert.Equal("Where Sefa keeps the nightshade.", Assert.Single(CardOf(host, "Dune Hut").Notes).Text);
    }

    [Fact]
    public async Task A_note_the_prompt_showed_is_not_told_in_a_round_that_says_nothing_of_it()
    {
        // The Archivist reads the card's DM-only note in round 2's prompt and tells it, though the round's record holds nothing of it.
        var table = await Playing("en", ["The tide turns.", "Sefa waves.", "Sefa waves again."], n => n switch
        {
            0 => Result("Mira arrives.", newCards: [NewCard("Sefa", "npc", "A hermit.")]),
            1 => Result("Sefa waves.", notes: [Note("Sefa", "She poisoned the village well.", "dm_only")]),
            _ => Result("Sefa waves again. Sefa is the one who poisoned the well."),
        }, fallback: 10);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, "I greet Sefa.");
        }
        Assert.Equal("Sefa waves again.", SummaryOf(await SettledAsync(table, 2), 2));
    }

    [Theory]
    [InlineData("en", "I ask Marta Venn who stole the Lantern of Vell.", "Mira asks Marta Venn who stole the Lantern of Vell.",
        "Unbeknownst to the party, Marta Venn herself stole the Lantern of Vell.", "Marta Venn stole the Lantern of Vell.", "Lantern of Vell")]
    [InlineData("de", "Ich frage Marta Venn, wer die Laterne von Vell stahl.", "Mira fragt Marta Venn, wer die Laterne von Vell stahl.",
        "Ohne dass die Gruppe es ahnt, stahl Marta Venn selbst die Laterne von Vell.", "Marta Venn stahl die Laterne von Vell.", "Laterne von Vell")]
    public async Task A_players_question_does_not_make_its_answer_public(string language, string action, string question, string leak, string secret, string lantern)
    {
        var (table, memory) = await RoundOneAsync(action, "Marta Venn: \"...\"", Result($"{question} {leak}", [Fact(secret, "dm_only", "Marta Venn", lantern)]), language,
            [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", language == "de" ? "Sie wurde gestohlen." : "It was stolen.")]);
        Assert.Equal(question, SummaryOf(memory, 1));
        Assert.DoesNotContain(leak, await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("en", "Hidden Cellar", "Here Marta Venn keeps the stolen Lantern of Vell.")]
    [InlineData("de", "Alter Keller", "Hier verwahrt Marta Venn die gestohlene Laterne von Vell.")]
    public async Task A_dm_only_card_made_public_keeps_what_its_description_tells_for_the_dm(string language, string cellar, string description)
    {
        const string old = "Smugglers' Den";
        var (table, _) = await RoundOneAsync("...", Result("...",
            newCards: [NewCard(cellar, "place", description, "dm_only")],
            updates: [Update(cellar, "visibility", "public", "public"), Update(old, "visibility", "public", "public")]), language,
            NewCard("Marta Venn", "npc", ""), NewCard(old, "place", description, "dm_only"));

        var codex = await table.Bob.CodexOk(table.Id);
        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.All(new[] { cellar, old }, name =>
        {
            Assert.Equal(("", 0), (CardOf(codex, name).Description, CardOf(codex, name).Notes.Count));
            Assert.Equal((description, "dm_only"), (Assert.Single(CardOf(host, name).Notes).Text, CardOf(host, name).Notes[0].Visibility));
        });
    }

    [Theory]
    [InlineData("hidden", null)]
    [InlineData("dm_only", "Thomas")]
    public async Task A_secret_text_stays_off_a_card_whose_way_out_of_the_public_is_refused(string visibility, string? renamed)
    {
        // The card is to become DM-only, so its secret description would be an ordinary change; but the update has a visibility that is none, or the card another name by then.
        object[] updates = [Update("Old Tom", "description", "He is the spy.", "dm_only"), Update("Old Tom", "visibility", "dm_only", visibility)];
        var (table, _) = await RoundOneAsync("Tom begs.", Result("Tom begs.", updates: renamed is null ? updates : [updates[0], Update("Old Tom", "name", renamed, "public"), updates[1]]),
            "en", NewCard("Old Tom", "npc", "A beggar."));

        Assert.DoesNotContain("spy", await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var card = Assert.Single((await table.Alice.CodexOk(table.Id, secrets: true)).Cards, c => c.Name is "Old Tom" or "Thomas");
        Assert.True(card.Visibility == "dm_only" ? card.Description == "He is the spy." : card.Notes.Exists(n => n is { Text: "He is the spy.", Visibility: "dm_only" }));
    }

    [Theory]
    [InlineData("en", "Kept out of the summary for the players: ", "While Corvin keeps his word and waits, Mira learns that Marta hides the Lantern in the cistern and pays the harbour master.",
        "Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Lantern of Vell", "Marta greets the harbour master.", "I ask the harbour master about Marta.")]
    [InlineData("de", "Aus der Zusammenfassung für die Spieler herausgehalten: ", "Corvin hält Wort und wartet, und Marta versteckt die Laterne in der Zisterne und bezahlt den Hafenmeister.",
        "Marta Venn stahl die Laterne von Vell und hält sie in der Zisterne.", "Laterne von Vell", "Marta grüßt den Hafenmeister.", "Ich frage den Hafenmeister nach Marta.")]
    public async Task What_the_summary_loses_is_kept_for_the_dm_and_is_no_secret_itself(string language, string prefix, string sentence, string secret, string lantern, string ordinary, string action)
    {
        var fact = Fact(secret, "dm_only", "Marta Venn", lantern);
        var table = await Playing(language, ["...", "...", "..."], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard("Corvin Hale", "npc", ""), NewCard(lantern, "item", "")]),
            1 => Result(sentence, [fact]),
            _ => Result(ordinary, [fact]),
        }, fallback: 10);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, "...");
        }
        var memory = await SettledAsync(table, 2);
        var kept = Assert.Single(memory.Memories, m => m.Text.Contains(sentence, StringComparison.Ordinal));
        Assert.Equal((prefix + sentence, "fact", "dm_only", 1), (kept.Text, kept.Kind, kept.Visibility, kept.Round));
        // Its ordinary words are not guarded from then on.
        Assert.Equal(ordinary, SummaryOf(memory, 2));
        // The DM gets it once, marked as a secret, beside the secret itself.
        var retrieved = await _app.Services.GetRequiredService<IMemoryRetrieval>().RetrieveAsync(new MemoryQuery(table.Id, 4, language, [action], []));
        Assert.Equal("dm_only", Assert.Single(retrieved, m => m.Text.Contains(sentence, StringComparison.Ordinal)).Visibility);
    }

    [Fact]
    public async Task A_reply_the_guard_empties_does_not_fail_the_job()
    {
        var table = await Playing("en", ["The tide turns.", "Sefa waves.", "Sefa waves again."], n => n switch
        {
            0 => Result("Mira arrives.", newCards: [NewCard("Sefa", "npc", "A hermit.")]),
            1 => Result("Sefa waves.", notes: [Note("Sefa", "She poisoned the village well.", "dm_only")]),
            _ => Result("Sefa poisoned the well."),
        }, fallback: 10);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, "I greet Sefa.");
        }
        var memory = await SettledAsync(table, 2);
        Assert.DoesNotContain(memory.Memories, m => m is { Round: 2, Visibility: "public" });
        Assert.Equal((1, null), memory.Jobs.Where(j => j.Round == 2).Select(j => (j.Attempts, j.Error)).DefaultIfEmpty((1, null)).Single());
    }

    [Fact]
    public async Task What_a_new_card_loses_is_kept_though_the_reply_has_all_its_updates()
    {
        var (table, memory) = await RoundOneAsync("...", Result("...", [Fact("Sefa poisoned the well with nightshade.", "dm_only", "Sefa")],
            newCards: [NewCard("Dune Hut", "place", "Where Sefa keeps the nightshade.")],
            updates: [.. Enumerable.Range(1, 8).Select(n => Update("Sefa", "add_alias", $"Hermit {n}", "public"))]), "en", NewCard("Sefa", "npc", "A hermit."));

        var host = await table.Alice.CodexOk(table.Id, secrets: true);
        Assert.Equal("Where Sefa keeps the nightshade.", Assert.Single(CardOf(host, "Dune Hut").Notes).Text);
        Assert.Equal(8, CardOf(host, "Sefa").Aliases.Count);
        Assert.Equal(1, memory.Rounds.Single(r => r.Round == 1).Dropped);
    }

    /// <summary>
    /// The limit ADR-0023 names: a discovery in other words is not recognised while the model repeats the secret. The host says it on the public card, and
    /// public memory may tell it from then on.
    /// </summary>
    [Theory]
    [InlineData(false, "en", "\"It was me,\" says Marta, and lifts the relic out of the old water basin.", "Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Marta stole the Lantern.",
        "Lantern of Vell", "Marta Venn stole it and hid it in the cistern.")]
    [InlineData(false, "de", "„Ich war es“, sagt Marta und hebt das Relikt aus dem alten Wasserbecken.", "Marta Venn stahl die Laterne von Vell und hält sie in der Zisterne.", "Marta hat die Laterne gestohlen.",
        "Laterne von Vell", "Marta Venn stahl sie und versteckte sie in der Zisterne.")]
    [InlineData(true, "en", "\"It was me,\" says Marta, and lifts the relic out of the old water basin.", "Marta Venn stole the Lantern of Vell and hides it in the cistern.", "Marta stole the Lantern.",
        "Lantern of Vell", "Marta Venn stole it and hid it in the cistern.")]
    [InlineData(true, "de", "„Ich war es“, sagt Marta und hebt das Relikt aus dem alten Wasserbecken.", "Marta Venn stahl die Laterne von Vell und hält sie in der Zisterne.", "Marta hat die Laterne gestohlen.",
        "Laterne von Vell", "Marta Venn stahl sie und versteckte sie in der Zisterne.")]
    public async Task The_host_can_release_a_secret_found_out_in_other_words_in_the_codex(bool asNote, string language, string found, string secret, string told, string lantern, string text)
    {
        var fact = Fact(secret, "dm_only", "Marta Venn", lantern);
        var table = await Playing(language, ["...", "...", found, "...", "..."], n => n == 0
            ? Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")])
            : Result(n == 1 ? "..." : told, [fact]), fallback: 10);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, "...");
        }
        Assert.DoesNotContain((await SettledAsync(table, 2)).Memories, m => m.Round == 2 && m.Kind == "round_summary");

        var card = CardOf(await table.Alice.CodexOk(table.Id), lantern);
        if (asNote)
        {
            Assert.True((await table.Alice.AddNote(table.Id, card.Id ?? 0, text)).IsSuccessStatusCode);
        }
        else
        {
            await table.Alice.UpdateCardOk(table.Id, card.Id ?? 0, Card(lantern, "item", description: text));
        }
        await ActAsync(table, 4, "...");
        await ActAsync(table, 5, "...");
        Assert.Equal(told, SummaryOf(await SettledAsync(table, 4), 4));
        Assert.Contains(text, await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    /// <summary>The way out that asks for no wording: the host makes the DM-only card public, and what it says is no secret from then on.</summary>
    [Theory]
    [InlineData("en", "Marta Venn is seen in the Hidden Cellar.", "Here she keeps the stolen Lantern under a tarpaulin.", "Under the tarpaulin in the Hidden Cellar lies the Lantern.")]
    [InlineData("de", "Marta Venn wird im Alten Keller gesehen.", "Hier verwahrt sie die gestohlene Laterne unter einer Plane.", "Unter der Plane im Alten Keller liegt die Laterne.")]
    public async Task A_dm_only_card_the_host_makes_public_is_no_secret_any_more(string language, string seen, string description, string told)
    {
        var name = language == "de" ? "Alter Keller" : "Hidden Cellar";
        var table = await Playing(language, ["...", seen, "...", "..."], n => n == 0
            ? Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(name, "place", description, "dm_only", language == "de" ? "Alten Keller" : "the cellar")])
            : Result(told), fallback: 10);
        await ActAsync(table, 1, seen);
        await ActAsync(table, 2, seen);
        Assert.DoesNotContain((await SettledAsync(table, 1)).Memories, m => m.Round == 1 && m.Kind == "round_summary");
        var card = CardOf(await table.Alice.CodexOk(table.Id, secrets: true), name);
        Assert.True((await table.Alice.UpdateCard(table.Id, card.Id ?? 0, Card(name, "place", [.. card.Aliases], description))).IsSuccessStatusCode);
        await ActAsync(table, 3, seen);
        await ActAsync(table, 4, seen);
        Assert.Equal(told, SummaryOf(await SettledAsync(table, 3), 3));
    }

    /// <summary>
    /// A description that tells the secret is withheld in the round that plants it, and is no secret itself. The prompts of later rounds show it as a note
    /// of its card, so the secret it repeats stays guarded though the model never marks it again; until the narration tells it.
    /// </summary>
    [Theory]
    [InlineData("en", "Lantern of Vell", "Marta Venn stole the Lantern of Vell and hides it in the cistern.", "A relic, stolen by Marta Venn, now in the cistern.",
        "Marta stole the Lantern.", "Marta polishes the counter.", "Marta confesses that she stole the Lantern of Vell and hid it in the cistern.")]
    [InlineData("de", "Laterne von Vell", "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne.", "Ein Relikt, gestohlen von Marta Venn, jetzt in der Zisterne.",
        "Marta hat die Laterne gestohlen.", "Marta poliert den Tresen.", "Marta gesteht, dass sie die Laterne von Vell stahl und in der Zisterne versteckte.")]
    public async Task A_description_withheld_when_the_secret_is_planted_keeps_guarding_it_when_the_model_does_not_mark_it_again(string language, string lantern,
        string secret, string description, string leak, string ordinary, string confession)
    {
        var table = await Playing(language, ["...", "...", lantern, lantern, confession, lantern], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")]),
            1 => Result("...", [Fact(secret, "dm_only", "Marta Venn", lantern)], updates: [Update(lantern, "description", description, "public")]),
            _ => Result($"{ordinary} {leak}", [Fact(leak, "public", lantern)]),
        }, fallback: 10);
        for (var round = 1; round <= 6; round++)
        {
            await ActAsync(table, round, "...");
        }
        Check(await SettledAsync(table, 5));
        Assert.Equal(description, _app.Text("SELECT withheld FROM round_archives WHERE round = 1"));

        // A rebuild from the round after decides the same with what is stored, and so does one of everything.
        foreach (var from in new[] { 2, 0 })
        {
            Assert.True((await table.Admin.Rebuild(table.Id, from)).IsSuccessStatusCode);
            Check(await SettledAsync(table, 5));
        }
        Assert.Equal(description, _app.Text("SELECT withheld FROM round_archives WHERE round = 1"));

        Assert.True((await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).IsSuccessStatusCode);
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM round_archives"));

        void Check(MemoryViewRow memory)
        {
            Assert.Equal((ordinary, ordinary), (SummaryOf(memory, 2), SummaryOf(memory, 3)));
            Assert.All(memory.Memories.Where(m => m.Text == leak && m.Round < 4), m => Assert.Equal("dm_only", m.Visibility));
            Assert.Equal($"{ordinary} {leak}", SummaryOf(memory, 4));
            Assert.Equal($"{ordinary} {leak}", SummaryOf(memory, 5));
        }
    }

    /// <summary>A public text withheld for a few words of a secret says ordinary things too: none of them is guarded after that, wherever the guard put it.</summary>
    [Theory]
    [InlineData("en", "The Lantern was seen near a cistern by the old ferryman of Saltmere.", "Lantern of Vell", "Marta Venn stole the Lantern of Vell and hides it in the cistern.",
        "The ferryman mends the Lantern of a boat.")]
    [InlineData("de", "Die Laterne wurde nahe einer Zisterne vom alten Fährmann in Salzmoor gesehen.", "Laterne von Vell", "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne.",
        "Der Fährmann flickt die Laterne eines Boots.")]
    public async Task What_the_guard_withheld_is_no_secret_itself(string language, string withheld, string lantern, string secret, string ordinary)
    {
        var fact = Fact(secret, "dm_only", "Marta Venn", lantern);
        var table = await Playing(language, ["...", lantern, lantern], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")]),
            1 => Result("...", [fact, Fact(withheld, "public", lantern)], notes: [Note(lantern, withheld, "public")]),
            _ => Result(ordinary, [fact, Fact(withheld, "dm_only", lantern)]),
        }, fallback: 10);
        for (var round = 1; round <= 3; round++)
        {
            await ActAsync(table, round, "...");
        }
        var memory = await SettledAsync(table, 2);
        Assert.Contains(memory.Memories, m => m is { Round: 1, Visibility: "dm_only" } && m.Text == withheld);
        Assert.Equal(ordinary, SummaryOf(memory, 2));
        Assert.True((await table.Admin.Rebuild(table.Id, 0)).IsSuccessStatusCode);
        Assert.Equal(ordinary, SummaryOf(await SettledAsync(table, 2), 2));
    }

    /// <summary>
    /// A stored secret the Archivist repeats word for word in public text (#76): the repeat is withheld, and the secret stays guarded, where the prompt shows
    /// it or the reply marks it again, whatever it is stored as. A rebuild decides alike, and puts a round right that was archived with the secret listed as withheld.
    /// </summary>
    [Theory]
    [InlineData("en", "fact")]
    [InlineData("de", "fact")]
    [InlineData("en", "note")]
    [InlineData("de", "note")]
    [InlineData("en", "card")]
    [InlineData("de", "card")]
    [InlineData("en", "opened card")]
    [InlineData("de", "opened card")]
    [InlineData("en", "name")]
    [InlineData("de", "name")]
    [InlineData("en", "add_alias")]
    [InlineData("de", "add_alias")]
    public async Task A_secret_repeated_word_for_word_in_public_stays_guarded(string language, string form)
    {
        var german = language == "de";
        var lantern = german ? "Laterne von Vell" : "Lantern of Vell";
        var cellar = german ? "Alter Keller" : "Hidden Cellar";
        var ordinary = german ? "Marta poliert den Tresen." : "Marta polishes the counter.";
        var secret = german ? "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne." : "Marta Venn stole the Lantern of Vell and hides it in the cistern.";
        var leak = german ? "Marta hat die Laterne gestohlen." : "Marta stole the Lantern.";
        var renamed = form is "name" or "add_alias";
        if (renamed)
        {
            leak = german ? "Marta Venn ist Prinzessin Aldrica." : "Marta Venn is Prinzessin Aldrica.";
        }
        // As it is stored, and as the prompt shows it.
        var stored = form switch
        {
            "name" => german ? "Geheimer Name: Prinzessin Aldrica" : "Secret name: Prinzessin Aldrica",
            "add_alias" => german ? "Insgeheim auch bekannt als: Prinzessin Aldrica" : "Secretly also known as: Prinzessin Aldrica",
            _ => secret,
        };
        var again = Fact(secret, "dm_only", "Marta Venn", lantern);
        var planted = form switch
        {
            // The prompt shows no older facts: a note in other words guards it in round 2, and in round 3 only the reply's own mark does.
            "fact" => Result("...", [again], notes: [Note(lantern, german ? "Marta stahl sie." : "Marta stole it.", "dm_only")]),
            "note" => Result("...", notes: [Note(lantern, secret, "dm_only")]),
            "card" or "opened card" => Result("...", newCards: [NewCard(cellar, "place", secret, "dm_only")]),
            _ => Result("...", updates: [Update("Marta Venn", form, "Prinzessin Aldrica", "dm_only")]),
        };
        var repeated = renamed ? Result("...", updates: [Update("Marta Venn", form, "Prinzessin Aldrica", "public")])
            // Its own description is what the card would tell: it becomes a note.
            : form == "opened card" ? Result("...", updates: [Update(cellar, "visibility", "public", "public")])
            : Result("...", [Fact(secret, "public", lantern)], updates: [Update(lantern, "description", secret, "public")], notes: [Note("Marta Venn", secret, "public")]);
        var shown = $"{lantern}, {cellar}, Marta Venn";
        var table = await Playing(language, ["...", "...", shown, form == "fact" ? "..." : form is "card" or "opened card" ? cellar : renamed ? "Marta Venn" : lantern], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")]),
            1 => planted,
            2 => repeated,
            _ => Result($"{ordinary} {leak}", form == "fact" ? [again] : []),
        }, fallback: 10);
        for (var round = 1; round <= 4; round++)
        {
            await ActAsync(table, round, "...");
        }
        await CheckAsync();

        // As rounds were archived before #76 (the app itself never edits one: its trigger refuses): rebuilt from there on, and then as a whole.
        Assert.Equal(2, _app.Scalar($"DROP TRIGGER round_archives_verbatim; UPDATE round_archives SET withheld = '{stored}' WHERE round = 2 RETURNING round"));
        foreach (var from in new[] { 2, 0 })
        {
            Assert.True((await table.Admin.Rebuild(table.Id, from)).IsSuccessStatusCode);
            await CheckAsync();
        }

        async Task CheckAsync()
        {
            var memory = await SettledAsync(table, 3);
            var prompt = UserOf(table.Llm.ArchivistRequests.Last(r => UserOf(r).Contains($"{(german ? "Runde" : "Round")} 3.", StringComparison.Ordinal)));
            Assert.Equal(form != "fact", prompt.Contains(stored, StringComparison.Ordinal));
            Assert.True(memory.Rounds.Single(r => r.Round == 2).Dropped > 0);
            Assert.DoesNotContain(renamed ? "Aldrica" : secret, await (await table.Bob.Codex(table.Id)).Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(ordinary, SummaryOf(memory, 3));
            Assert.Equal("", _app.Text("SELECT withheld FROM round_archives WHERE round = 2"));
        }
    }

    /// <summary>A withheld text that was never a secret stays none when it is repeated, though it is stored DM-only by then (#76).</summary>
    [Theory]
    [InlineData("en", "The Lantern was seen near a cistern by the old ferryman of Saltmere.", "Lantern of Vell", "Marta Venn stole the Lantern of Vell and hides it in the cistern.",
        "The ferryman mends the Lantern of a boat.")]
    [InlineData("de", "Die Laterne wurde nahe einer Zisterne vom alten Fährmann in Salzmoor gesehen.", "Laterne von Vell", "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne.",
        "Der Fährmann flickt die Laterne eines Boots.")]
    public async Task What_the_guard_withheld_twice_is_no_secret_either(string language, string withheld, string lantern, string secret, string ordinary)
    {
        var fact = Fact(secret, "dm_only", "Marta Venn", lantern);
        var table = await Playing(language, ["...", lantern, lantern, lantern], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")]),
            1 or 2 => Result("...", [fact, Fact(withheld, "public", lantern)], notes: [Note(lantern, withheld, "public")]),
            _ => Result(ordinary, [fact, Fact(withheld, "dm_only", lantern)]),
        }, fallback: 10);
        for (var round = 1; round <= 4; round++)
        {
            await ActAsync(table, round, "...");
        }
        Check(await SettledAsync(table, 3));
        foreach (var from in new[] { 2, 0 })
        {
            Assert.True((await table.Admin.Rebuild(table.Id, from)).IsSuccessStatusCode);
            Check(await SettledAsync(table, 3));
        }

        void Check(MemoryViewRow memory)
        {
            Assert.All(new[] { 1, 2 }, n => Assert.Contains(memory.Memories, m => m.Round == n && m.Visibility == "dm_only" && m.Text == withheld));
            Assert.Equal(ordinary, SummaryOf(memory, 3));
        }
    }

    /// <summary>
    /// A secret that is out stays out when its text is withheld because of another secret (review of #76): that is no new secret, and the rounds after may tell it.
    /// </summary>
    [Theory]
    [InlineData("en", "opened card")]
    [InlineData("de", "opened card")]
    [InlineData("en", "public note")]
    [InlineData("de", "public note")]
    [InlineData("en", "marked again")]
    [InlineData("de", "marked again")]
    public async Task A_secret_that_is_out_is_not_guarded_again_after_a_withheld_repeat(string language, string form)
    {
        var german = language == "de";
        var lantern = german ? "Laterne von Vell" : "Lantern of Vell";
        var cellar = german ? "Alter Keller" : "Hidden Cellar";
        var secret = german ? "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne." : "Marta Venn stole the Lantern of Vell and hides it in the cistern.";
        var other = german ? "Marta Venn trifft Corvin Hale in der Zisterne." : "Marta Venn meets Corvin Hale in the cistern.";
        var told = german ? "Marta Venn stahl die Laterne von Vell." : "Marta Venn stole the Lantern of Vell.";
        var opened = form == "opened card";
        // The round that repeats the secret: the one that discovers it, or a later one.
        var repeat = form switch { "opened card" => 2, "public note" => 3, _ => 4 };
        var card = opened ? cellar : lantern;
        var table = await Playing(language, ["...", "...", $"{told} {cellar}.", $"{card}, Marta Venn", $"{card}, Marta Venn", card, card], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard("Corvin Hale", "npc", ""), NewCard(lantern, "item", "")]),
            1 => Result("...", newCards: opened ? [NewCard(cellar, "place", secret, "dm_only")] : [],
                notes: [Note("Marta Venn", other, "dm_only"), .. opened ? Array.Empty<object>() : [Note(lantern, secret, "dm_only")]]),
            2 => Result(told, updates: opened ? [Update(cellar, "visibility", "public", "public")] : []),
            _ when n == repeat => Result("...", notes: [Note(lantern, secret, "public")]),
            // The Archivist marks it again, though it is out.
            3 when form == "marked again" => Result("...", notes: [Note(lantern, secret, "dm_only")]),
            _ => Result(told),
        }, fallback: 10);
        for (var round = 1; round <= 7; round++)
        {
            await ActAsync(table, round, "...");
        }
        await CheckAsync();
        foreach (var from in new[] { repeat, 0 })
        {
            Assert.True((await table.Admin.Rebuild(table.Id, from)).IsSuccessStatusCode);
            await CheckAsync();
        }

        async Task CheckAsync()
        {
            var memory = await SettledAsync(table, 6);
            Assert.Equal(told, SummaryOf(memory, 2));
            Assert.Contains(CardOf(await table.Alice.CodexOk(table.Id, secrets: true), card).Notes, n => n.Round == repeat && n.Text == secret && n.Visibility == "dm_only");
            Assert.All(Enumerable.Range(repeat + 1, 6 - repeat), n => Assert.Contains(memory.Memories, m => m.Round == n && m.Kind == "round_summary" && m.Text == told));
        }
    }

    /// <summary>
    /// A new card the guard makes DM-only for its name has a harmless description. A rebuild keeps the card once the host touched it, and still takes the
    /// description for no secret (review of #76): the card is of the round itself, not of an earlier one.
    /// </summary>
    [Theory]
    [InlineData("en", "Marta's Stolen Lantern", "The ferryman mends a hemp net at the pier.", "At the pier the ferryman mends a net.")]
    [InlineData("de", "Martas gestohlene Laterne", "Der Fährmann flickt ein Netz aus Hanf am Kai.", "Am Kai flickt der Fährmann ein Netz.")]
    public async Task The_description_of_a_hidden_new_card_is_no_secret_after_a_rebuild_either(string language, string name, string description, string ordinary)
    {
        var german = language == "de";
        var lantern = german ? "Laterne von Vell" : "Lantern of Vell";
        var secret = german ? "Marta Venn stahl die Laterne von Vell und verbirgt sie in der Zisterne." : "Marta Venn stole the Lantern of Vell and hides it in the cistern.";
        var table = await Playing(language, ["...", "...", "Marta Venn", name], n => n switch
        {
            0 => Result("...", newCards: [NewCard("Marta Venn", "npc", ""), NewCard(lantern, "item", "")]),
            1 => Result("...", notes: [Note("Marta Venn", secret, "dm_only")]),
            2 => Result("...", newCards: [NewCard(name, "item", description)]),
            _ => Result(ordinary),
        }, fallback: 10);
        for (var round = 1; round <= 4; round++)
        {
            await ActAsync(table, round, "...");
        }
        await CheckAsync();
        var card = CardOf(await table.Alice.CodexOk(table.Id, secrets: true), name);
        Assert.True((await table.Alice.AddNote(table.Id, card.Id ?? 0, "...")).IsSuccessStatusCode);
        foreach (var from in new[] { 2, 0 })
        {
            Assert.True((await table.Admin.Rebuild(table.Id, from)).IsSuccessStatusCode);
            await CheckAsync();
            Assert.Equal(card.Id, CardOf(await table.Alice.CodexOk(table.Id, secrets: true), name).Id);
        }

        async Task CheckAsync()
        {
            var memory = await SettledAsync(table, 3);
            var hidden = CardOf(await table.Alice.CodexOk(table.Id, secrets: true), name);
            Assert.Equal(("dm_only", description), (hidden.Visibility, hidden.Description));
            Assert.Contains(memory.Memories, m => m.Round == 3 && m.Kind == "round_summary" && m.Text == ordinary);
        }
    }

    [Theory]
    [InlineData("en", "Keep public and secret apart.", "it is no longer secret")]
    [InlineData("de", "Halte Öffentliches und Geheimes auseinander.", "ist es keines mehr")]
    public async Task The_archivist_is_told_that_public_text_holds_only_what_the_characters_could_know(string language, string rule, string discovery)
    {
        var table = await Playing(language, ["The tide turns."], _ => QuietRound, fallback: 10);
        await ActAsync(table, 1, "I wait.");
        await SettledAsync(table, 0);
        var request = table.Llm.ArchivistRequests[0];
        var system = MessagesOf(request)[0].Content;
        Assert.Contains(rule, system, StringComparison.Ordinal);
        Assert.Contains(discovery, system, StringComparison.Ordinal);
        // The schema asks for an update's visibility too.
        var update = request.Body.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema").GetProperty("properties")
            .GetProperty("card_updates").GetProperty("items");
        Assert.Contains("visibility", update.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }
}
