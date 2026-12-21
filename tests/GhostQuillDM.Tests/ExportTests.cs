using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GhostQuillDM.Export;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.CodexApi;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// Exporting an adventure (#26, spec §11, ADR-0031): the Markdown story (the DM turns and actions in order under chapter headings, in the adventure
/// language) holds nothing a player never saw; the JSON holds the whole adventure (settings, characters, the event log, memory, cards with their
/// history, chapters and synopses, the feed with the OOC chat) and round-trips through its source-generated context, but never credentials, password
/// hashes, invite codes, other users' data or the derived index and vectors; only the host (and admins, by their own route) may export, in every state.
/// </summary>
public sealed class ExportTests : IAsyncDisposable
{
    /// <summary>In every DM-only text of these tests, so a scan of the Markdown finds any secret that leaked.</summary>
    private const string Marker = "ZQX-SECRET";

    private const string ApiKey = "sk-EXPORT-KEY-4711";

    private readonly List<Table> _tables = [];
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TestApp _app;

    public ExportTests() => _app = new TestApp(dataDirectory: _directory, settings: new Dictionary<string, string>
    {
        ["GhostQuill:TurnFinalRetryDelay"] = "00:00:00.050",
        ["GhostQuill:DmTurnReadsMemory"] = "false",
    }, services: s => s.AddSingleton<IDice>(new ScriptedDice(12)));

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

    private static Task<HttpResponseMessage> Export(HttpClient who, long id, string format) => who.GetAsync($"/api/adventures/{id}/export/{format}");

    private static Task<HttpResponseMessage> AdminExport(HttpClient who, long id, string format) => who.GetAsync($"/api/admin/adventures/{id}/export/{format}");

    private static async Task<string> ExportOk(HttpClient who, long id, string format)
    {
        var response = await Export(who, id, format);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>Answers each Archivist request with the reply for its round ("Round n." or "Runde n." in its record), or the quiet result.</summary>
    private static Func<HttpContext, Task> ByRound(Dictionary<int, string> replies) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        var reply = replies.FirstOrDefault(r => user.Contains($"Round {r.Key}.", StringComparison.Ordinal) || user.Contains($"Runde {r.Key}.", StringComparison.Ordinal))
            .Value ?? QuietRound;
        return Completion(reply)(context);
    };

    private static string Result(string summary, object[]? facts = null, object[]? newCards = null, object[]? notes = null, object[]? threads = null) => Json(new
    {
        round_summary = summary,
        summary_importance = 3,
        facts = facts ?? [],
        thread_changes = threads ?? [],
        new_cards = newCards ?? [],
        card_updates = Array.Empty<object>(),
        card_notes = notes ?? [],
        retired_cards = Array.Empty<object>(),
        scene_ended = false,
    });

    /// <summary>
    /// The story every test of the two formats reads, with a secret in every DM-only place:
    /// <list type="bullet">
    /// <item>the campaign bible, a DM-only card, a DM-only note on a public card, a DM-only fact and a thread (the Archivist's of round 0), and the host's
    /// own DM-only card and note in the Codex;</item>
    /// <item>a mechanical tag line naming nobody, hidden from players, and a check that Mira rolls in round 2;</item>
    /// <item>round 2's turn edited by the host (the first version superseded), the host's Corin holding back every round;</item>
    /// <item>bob's action in round 4, whose DM turn has not started: only bob has seen it;</item>
    /// <item>an OOC message and a requester (carol) who never joined.</item>
    /// </list>
    /// With a chapter fallback of 2, chapter 1 is rounds 0 and 1 and chapter 2 rounds 2 and 3.
    /// </summary>
    private async Task<Table> StoryAsync(string language = "en")
    {
        var table = await Table.CreateAsync(_app, Sequence([
            Reply($"SECRET-BIBLE {Marker}"),
            Reply("OPENING-TEXT The tide turns."),
            Reply($"NARRATION-1 Mira finds a door <b>bold</b>.\n\n[[check: Mira | Agility | 13]]\n[[hp: Nobody {Marker} | -1]]"),
            Reply("NARRATION-2 Mira lands."),
            Reply("NARRATION-3 Night falls."),
            .. Enumerable.Range(4, 10).Select(n => Reply($"NARRATION-{n}.")),
        ]), language: language);
        _tables.Add(table);
        table.Llm.Archivist = ByRound(new Dictionary<int, string>
        {
            [0] = Result("Mira arrives at the Drowned Bell.",
                facts:
                [
                    new { text = "Mira reached Eldmoor.", importance = 4, visibility = "public", entities = new[] { "Eldmoor" } },
                    new { text = $"{Marker}: the wine is poisoned.", importance = 8, visibility = "dm_only", entities = new[] { "Jörg" } },
                ],
                newCards:
                [
                    new { name = "Jörg", kind = "npc", aliases = new[] { "the innkeeper" }, description = "The innkeeper.", visibility = "public" },
                    new { name = "Cult of the Tide", kind = "faction", aliases = Array.Empty<string>(), description = $"{Marker} plans", visibility = "dm_only" },
                ],
                notes: [new { card = "Jörg", note = "He waves at Mira.", visibility = "public" }, new { card = "Jörg", note = $"{Marker}: he poisons the wine.", visibility = "dm_only" }],
                threads: [new { op = "open", thread = "The poisoned wine", note = $"{Marker}: who poisoned it?" }]),
        });
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = 2 })).EnsureSuccessStatusCode();
        (await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", new
        {
            name = "fake", baseUrl = table.Llm.BaseUrl, apiKey = ApiKey, narrationModel = "fake-7b", maxParallel = 2,
        })).EnsureSuccessStatusCode();
        await table.HostPlaysAsync();
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code = (await table.Alice.GetAdventure(table.Id)).InviteCode })).EnsureSuccessStatusCode();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");

        await table.ActOk(table.Bob, 1, "Mira opens the door.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 1)).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        // Round 0 is archived once round 1's DM turn made it final: the host adds a secret card and a secret note to Jörg in the Codex.
        await table.Admin.WaitForArchivedAsync(table.Id, 0);
        var joerg = (await table.Alice.CodexOk(table.Id, secrets: true)).Cards.Single(c => c.Name == "Jörg").Id!.Value;
        await table.Alice.CreateCardOk(table.Id, Card("Hidden Spy", description: $"{Marker} watches", visibility: "dm_only"));
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.AddNote(table.Id, joerg, $"{Marker}: the host knows.", "dm_only")).StatusCode);

        var check = Assert.Single((await table.Round(table.Bob)).MyChecks!);
        (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/roll", new { round = 2, check = check.Id })).EnsureSuccessStatusCode();
        await table.ActOk(table.Bob, 2, "Mira leaps.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 2)).StatusCode);
        await table.WaitForPhaseAsync(3, "players");
        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(2, "EDITED-2 Mira lands softly.")).StatusCode);

        await table.ActOk(table.Bob, 3, "Mira rests.\nShe dreams.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 3)).StatusCode);
        await table.WaitForPhaseAsync(4, "players");
        await table.ActOk(table.Bob, 4, $"UNREVEALED {Marker} Mira sneaks away.");
        (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "OOC-HELLO see you tomorrow" })).EnsureSuccessStatusCode();

        await table.Admin.WaitForMemoryAsync(table.Id, m => m.Rounds.Exists(r => r.Round == 3) && m.Chapters!.Count == 2
            && m.ChapterJobs!.All(j => j.State is "done" or "skipped"), "rounds up to 3 archived and chapter 2 closed");
        return table;
    }

    /// <summary>Asserts that <paramref name="parts"/> appear in <paramref name="text"/> in this order.</summary>
    private static void InOrder(string text, params string[] parts)
    {
        var at = 0;
        foreach (var part in parts)
        {
            var found = text.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"\"{part}\" is missing after position {at} in:\n{text}");
            at = found + part.Length;
        }
    }

    [Fact]
    public async Task The_markdown_tells_the_story_in_order_under_chapter_headings_and_holds_nothing_a_player_never_saw()
    {
        var table = await StoryAsync();

        var response = await Export(table.Alice, table.Id, "markdown");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/markdown", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("the-sunken-crown.md", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.True(response.Headers.CacheControl?.NoStore);
        var markdown = await response.Content.ReadAsStringAsync();
        InOrder(markdown,
            "# The Sunken Crown\n", "*Fantasy · Wistful*", Table.Premise,
            "## Characters\n", "- **Mira** (bob): Exiled cartographer", "- **Corin** (alice): Exiled cartographer",
            "## Chapter 1\n", "### Opening\n", "OPENING-TEXT The tide turns.",
            "### Round 1\n", "> **Mira:** Mira opens the door.", "*Corin holds back.*", "NARRATION-1 Mira finds a door \\<b>bold\\</b>.",
            "## Chapter 2\n", "### Round 2\n", "> **Mira:** Mira leaps.", "*Corin holds back.*", "*Mira rolled Agility: 12 +2 = 14 against 13, success.*",
            "EDITED-2 Mira lands softly.",
            "### Round 3\n", "> **Mira:** Mira rests.\\\n> She dreams.", "NARRATION-3 Night falls.");
        // Nothing DM-only: no bible, card, note, fact or thread, no mechanical tag, no superseded version, no unrevealed action, no OOC chat, nobody
        // who only asked to join, no invite code.
        Assert.DoesNotContain(Marker, markdown);
        Assert.DoesNotContain("SECRET-BIBLE", markdown);
        Assert.DoesNotContain("[[", markdown);
        Assert.DoesNotContain("Cult of the Tide", markdown);
        Assert.DoesNotContain("Hidden Spy", markdown);
        Assert.DoesNotContain("poisoned wine", markdown);
        Assert.DoesNotContain("NARRATION-2", markdown);
        Assert.DoesNotContain("UNREVEALED", markdown);
        Assert.DoesNotContain("Round 4", markdown);
        Assert.DoesNotContain("OOC-HELLO", markdown);
        Assert.DoesNotContain("carol", markdown);
        Assert.DoesNotContain(_app.Text("SELECT invite_code FROM adventures WHERE id = $id", table.Id)!, markdown);
        Assert.DoesNotContain(ApiKey, markdown);
    }

    [Fact]
    public async Task A_german_adventure_is_told_in_german()
    {
        var table = await StoryAsync("de");

        var markdown = await ExportOk(table.Alice, table.Id, "markdown");

        InOrder(markdown, "## Charaktere\n", "## Kapitel 1\n", "### Eröffnung\n", "### Runde 1\n", "*Corin hält sich zurück.*", "## Kapitel 2\n",
            "### Runde 2\n", "*Mira würfelt auf Agility: 12 +2 = 14 gegen 13, Erfolg.*");
        Assert.DoesNotContain(Marker, markdown);
    }

    [Fact]
    public async Task The_json_holds_the_whole_adventure_and_round_trips_through_its_source_generated_context()
    {
        var table = await StoryAsync();
        // The call log is written in the background; the adventure's token totals grow with it.
        await table.Admin.WaitForCallsAsync(table.Id, 2);

        var response = await Export(table.Alice, table.Id, "json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("the-sunken-crown.json", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.True(response.Headers.CacheControl?.NoStore);
        var text = await response.Content.ReadAsStringAsync();
        // The server's own types read it back and write it again byte for byte.
        var export = JsonSerializer.Deserialize(text, ExportJson.Export) ?? throw new InvalidOperationException("No export.");
        Assert.Equal(text, Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(export, ExportJson.Export)));

        Assert.Equal(("ghostquill-adventure", 1), (export.Format, export.Version));
        var adventure = export.Adventure;
        Assert.Equal((table.Id, "The Sunken Crown", "active", "en", "alice"), (adventure.Id, adventure.Title, adventure.State, adventure.Language, adventure.Host));
        Assert.Equal((Table.Premise, "Fantasy", "Wistful", Table.Lines, Table.Veils), (adventure.Premise, adventure.Genre, adventure.Tone, adventure.Lines, adventure.Veils));
        Assert.Equal(["Strength", "Agility", "Wits", "Charm"], adventure.Attributes);
        Assert.Equal((-2, 3, 10, 4, "heroic", "fake"), (adventure.AttributeMin, adventure.AttributeMax, adventure.MaxHp, adventure.MaxPlayers, adventure.DeathMode,
            adventure.Provider));
        Assert.Equal(["bob", "alice"], export.Players.Select(p => p.Username));
        var mira = export.Characters.Single(c => c.Name == "Mira");
        Assert.Equal(("bob", "playing", "Exiled cartographer"), (mira.Player, mira.Status, mira.Concept));
        Assert.Equal("Mapped the drowned coast\nand lost her guild for it.", mira.Background);
        Assert.Equal([("Strength", -1), ("Agility", 2), ("Wits", 3), ("Charm", 0)], mira.Attributes.Select(a => (a.Name, a.Value)));
        Assert.Equal("alice", export.Characters.Single(c => c.Name == "Corin").Player);
        // The campaign bible is the host's: it is in the data.
        Assert.Equal(("done", $"SECRET-BIBLE {Marker}"), (export.Bible?.Status, export.Bible?.Text));

        // The event log: every round, every attempt (the superseded one too), every revealed action and roll, the tags with their attempt.
        Assert.Equal([0, 1, 2, 3, 4], export.Rounds.Select(r => r.Number));
        Assert.Equal("OPENING-TEXT The tide turns.", Assert.Single(export.Rounds[0].Attempts).Text);
        var first = export.Rounds[1];
        Assert.Equal([("Mira", "action", "Mira opens the door."), ("Corin", "holding_back", "")],
            first.Actions.Select(a => (a.CharacterName, a.Kind, a.Text)));
        var tags = Assert.Single(first.Attempts).Mechanics;
        Assert.Equal([("check", "Mira", "Agility", (int?)13), ("hp", $"Nobody {Marker}", null, null)], tags.Select(t => (t.Kind, t.Character, t.Attribute, t.Difficulty)));
        Assert.Equal(1, first.FinalAttempt);
        var second = export.Rounds[2];
        Assert.Equal([("generated", "done", "NARRATION-2 Mira lands."), ("edited", "done", "EDITED-2 Mira lands softly.")],
            second.Attempts.Select(a => (a.Kind, a.Status, a.Text)));
        Assert.Equal(2, second.FinalAttempt);
        var roll = Assert.Single(second.Rolls);
        Assert.Equal(("Mira", "Agility", 13, 12, 2, 14, true, 1), (roll.CharacterName, roll.Attribute, roll.Difficulty, roll.Die, roll.Modifier, roll.Total, roll.Success,
            roll.CheckAttempt));
        // Round 4's player phase is open: bob's action is his alone until its DM turn starts, so not even the host's export holds it.
        Assert.Empty(export.Rounds[4].Actions);
        Assert.Empty(export.Rounds[4].Attempts);
        Assert.DoesNotContain("UNREVEALED", text);

        // Memory: the Archivist's rounds, memories (DM-only ones too), threads with their history, the cards with every value and note.
        var memory = export.Memory;
        Assert.Equal([0, 1, 2, 3], memory.ArchivedRounds.Select(r => r.Round));
        Assert.Contains(memory.Memories, m => m is { Kind: "fact", Visibility: "dm_only", Text: $"{Marker}: the wine is poisoned." } && m.Entities.SequenceEqual(["Jörg"]));
        Assert.Equal(4, memory.Memories.Count(m => m.Kind == "round_summary"));
        var thread = Assert.Single(memory.Threads);
        Assert.Equal(("The poisoned wine", "open"), (thread.Title, thread.Status));
        Assert.Equal(("open", $"{Marker}: who poisoned it?"), (thread.History[0].Change, thread.History[0].Note));
        Assert.Equal(["Jörg", "Cult of the Tide", "Hidden Spy"], memory.Cards.Select(c => c.Name));
        var joerg = memory.Cards[0];
        Assert.Equal(("npc", "public", "archivist"), (joerg.Kind, joerg.Visibility, joerg.Origin));
        Assert.Equal(["the innkeeper"], joerg.Aliases);
        Assert.Contains(joerg.Values, v => v is { Field: "description", Value: "The innkeeper.", Round: 0, Source: "archivist", Pinned: false });
        Assert.Equal([("He waves at Mira.", "public", "archivist"), ($"{Marker}: he poisons the wine.", "dm_only", "archivist"), ($"{Marker}: the host knows.", "dm_only", "host")],
            joerg.Notes.Select(n => (n.Text, n.Visibility, n.Source)));
        var spy = memory.Cards[2];
        Assert.Equal(("host", "dm_only", $"{Marker} watches"), (spy.Origin, spy.Visibility, spy.Description));
        Assert.Equal(6, spy.Pinned.Count);
        Assert.Equal([(1, 0, 1), (2, 2, 3)], memory.Chapters.Select(c => (c.Number, c.FirstRound, c.LastRound)));
        Assert.All(memory.Chapters, c => Assert.Equal(("fallback", "A quiet chapter passed."), (c.ClosedBy, c.Summary)));
        Assert.Equal([1, 3], memory.Synopses.Select(s => s.ThroughRound));
        Assert.Equal("The story so far, in brief.", memory.Synopses[^1].Text);
        Assert.Empty(memory.ChapterEnds);

        // The feed, OOC chat included, each payload as the table saw it.
        var ooc = Assert.Single(export.Feed, e => e.Type == "ooc");
        Assert.Equal(("bob", "OOC-HELLO see you tomorrow"), (ooc.Data.GetProperty("author").GetString(), ooc.Data.GetProperty("text").GetString()));
        Assert.Contains(export.Feed, e => e.Type == "dm_turn_started");
        Assert.Contains(export.Feed, e => e.Type == "codex_changed");
        Assert.True(export.Usage.Calls > 0);
    }

    [Fact]
    public async Task The_json_never_holds_credentials_password_hashes_invite_codes_other_users_or_what_is_derived_and_rebuilt()
    {
        var table = await StoryAsync();

        var text = await ExportOk(table.Alice, table.Id, "json");

        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        // Exactly these sections: no call log, no turn final jobs, no join requests or blocks, no memory index, no vectors.
        Assert.Equal(["format", "version", "exportedAt", "adventure", "players", "characters", "bible", "rounds", "memory", "feed", "usage"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["archivedRounds", "memories", "threads", "cards", "chapters", "chapterEnds", "synopses"],
            root.GetProperty("memory").EnumerateObject().Select(p => p.Name));
        Assert.DoesNotContain(ApiKey, text);
        Assert.DoesNotContain(_app.Text("SELECT api_key_protected FROM providers WHERE id = $id", table.ProviderId)!, text);
        Assert.DoesNotContain(table.Llm.BaseUrl, text);
        foreach (var hash in Column("SELECT password_hash FROM users").Concat(Column("SELECT security_stamp FROM users")))
        {
            Assert.DoesNotContain(hash, text);
        }
        Assert.DoesNotContain(_app.Text("SELECT invite_code FROM adventures WHERE id = $id", table.Id)!, text);
        Assert.DoesNotContain("carol", text);
        Assert.DoesNotContain("inviteCode", text);
        Assert.DoesNotContain("joinRequests", text);
        Assert.DoesNotContain("passwordHash", text);
        Assert.DoesNotContain("vector", text, StringComparison.OrdinalIgnoreCase);
        // No prompt of the call log: the DM's instructions never reach the export.
        Assert.DoesNotContain("<player-actions>", text);
        Assert.DoesNotContain("<character-sheets>", text);
    }

    private List<string> Column(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }
        return values;
    }

    [Fact]
    public async Task Only_the_host_and_admins_export_a_player_gets_403_a_requester_or_an_outsider_404_and_nobody_401()
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns.")]));
        _tables.Add(table);
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code = (await table.Alice.GetAdventure(table.Id)).InviteCode })).EnsureSuccessStatusCode();
        var (dave, _) = await _app.ActiveUser(table.Admin, "dave");
        var anonymous = _app.CreateClient();

        foreach (var format in new[] { "markdown", "json" })
        {
            Assert.Equal(HttpStatusCode.OK, (await Export(table.Alice, table.Id, format)).StatusCode);
            var player = await Export(table.Bob, table.Id, format);
            Assert.Equal(HttpStatusCode.Forbidden, player.StatusCode);
            Assert.Equal("not_host", await player.ErrorCode());
            Assert.Equal(HttpStatusCode.NotFound, (await Export(carol, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Export(dave, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await Export(anonymous, table.Id, format)).StatusCode);
            // An admin who takes no part learns nothing on the adventure's own route, as everywhere (spec §3), and exports by the admins' route.
            Assert.Equal(HttpStatusCode.NotFound, (await Export(table.Admin, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await AdminExport(table.Admin, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await AdminExport(table.Admin, table.Id + 1000, format)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminExport(table.Alice, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await AdminExport(table.Bob, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await AdminExport(anonymous, table.Id, format)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await Export(table.Alice, table.Id + 1000, format)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await Export(table.Alice, table.Id, "pdf")).StatusCode);
    }

    [Fact]
    public async Task A_title_in_other_letters_names_the_download_in_ascii_and_in_its_own_letters()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var adventure = await alice.CreateAdventureOk("Die Höhle des Drachen", "de");

        foreach (var (format, extension) in new[] { ("markdown", "md"), ("json", "json") })
        {
            var disposition = (await Export(alice, adventure.Id, format)).Content.Headers.ContentDisposition
                ?? throw new InvalidOperationException("No Content-Disposition.");
            Assert.Equal("attachment", disposition.DispositionType);
            Assert.Equal($"die-hoehle-des-drachen.{extension}", disposition.FileName?.Trim('"'));
            Assert.Equal($"die-höhle-des-drachen.{extension}", disposition.FileNameStar);
        }
    }

    [Fact]
    public async Task Every_state_exports_from_setup_to_finished()
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("OPENING-TEXT The tide turns."), Reply("NARRATION-1.")]));
        _tables.Add(table);

        async Task ExportsAs(string state)
        {
            var json = JsonSerializer.Deserialize(await ExportOk(table.Alice, table.Id, "json"), ExportJson.Export)!;
            Assert.Equal(state, json.Adventure.State);
            Assert.StartsWith("# The Sunken Crown\n", await ExportOk(table.Alice, table.Id, "markdown"));
            Assert.Equal(HttpStatusCode.OK, (await AdminExport(table.Admin, table.Id, "json")).StatusCode);
        }

        await ExportsAs("setup");
        var setup = JsonSerializer.Deserialize(await ExportOk(table.Alice, table.Id, "json"), ExportJson.Export)!;
        Assert.Empty(setup.Rounds);
        Assert.Null(setup.Bible);
        Assert.Equal("Mira", Assert.Single(setup.Characters).Name);
        Assert.DoesNotContain("## Chapter", await ExportOk(table.Alice, table.Id, "markdown"));

        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await ExportsAs("active");
        Assert.Contains("OPENING-TEXT", await ExportOk(table.Alice, table.Id, "markdown"));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        await ExportsAs("paused");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        await ExportsAs("finished");
        var finished = await ExportOk(table.Alice, table.Id, "markdown");
        InOrder(finished, "## Chapter 1\n", "### Opening\n", "OPENING-TEXT The tide turns.");
    }
}
