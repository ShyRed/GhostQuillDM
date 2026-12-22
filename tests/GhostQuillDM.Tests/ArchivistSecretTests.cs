using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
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
    /// A story in one language: round 0 makes the cards; round 1 plants the secret; round 2 is ordinary; round 3 discovers the secret; round 4 only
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
                    Result("Marta Venn pours the ale. The Lantern of Vell is still missing.", [fact])),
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
                    Result("Marta Venn schenkt das Bier aus. Die Laterne von Vell bleibt verschwunden.", [fact])),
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

        // Ordinary sentences that only name the same people stay.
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
    private async Task<(Table Table, MemoryViewRow Memory)> RoundOneAsync(string turn, string reply, string language = "en", params object[] cards)
    {
        var table = await Playing(language, ["The tide turns.", turn], n => n == 0 ? Result("Mira arrives.", newCards: cards) : reply, fallback: 10);
        await ActAsync(table, 1, "I look around.");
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
