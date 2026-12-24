using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;
using static GhostQuillDM.Tests.Infrastructure.MemoryApi;

namespace GhostQuillDM.Tests;

/// <summary>
/// The DM turn's prompt reads memory (#19, spec §6, ADR-0025), end to end: with <c>GhostQuill:DmTurnReadsMemory</c> on by default, a turn waits for
/// the Archivist and its prompt shows the threads, the round summaries, the scene and the triggered cards in spec §6's order; DM-only memory
/// reaches the DM and never the players; the same state gives the same prompt; older rounds are compacted into summaries at once and the prefix
/// stays; rounds the Archivist has not reached stay verbatim; the call log's usage calibrates the model; the utility model has its own context;
/// the admin's provider page warns of a context too small for a usable DM turn.
/// </summary>
public sealed class PromptBudgetTests : IAsyncDisposable
{
    private readonly List<Table> _tables = [];
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:TurnFinalRetryDelay"] = "00:10:00" });

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
        SqliteConnection.ClearAllPools();
    }

    /// <summary>A started adventure in round 1's player phase (bob plays Mira); the DM answers the bible, the opening, then <paramref name="turns"/>.</summary>
    private async Task<Table> Playing(Func<HttpContext, Task> archivist, string? utilityModel = null, params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply("The tide turns."), .. turns]), utilityModel: utilityModel);
        table.Llm.Archivist = archivist;
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    /// <summary>Bob acts in round <paramref name="round"/> (making the turn before final), and the DM turn of that round is written.</summary>
    private static async Task PlayRoundAsync(Table table, int round, string? action = null)
    {
        await table.ActOk(table.Bob, round, action ?? $"Mira acts in round {round}.");
        await table.WaitForPhaseAsync(round + 1, "players");
    }

    /// <summary>Answers each Archivist request with the reply for its round ("Round n." in its record), or <paramref name="otherwise"/>.</summary>
    private static Func<HttpContext, Task> ByRound(Dictionary<int, string> replies, Func<HttpContext, Task>? otherwise = null) => context =>
    {
        var user = BodyOf(context).GetProperty("messages")[1].GetProperty("content").GetString() ?? "";
        foreach (var (round, reply) in replies)
        {
            if (user.Contains($"Round {round}.", StringComparison.Ordinal))
            {
                return Completion(reply)(context);
            }
        }
        return (otherwise ?? Completion(QuietRound))(context);
    };

    /// <summary>A valid Archivist result whose summary names its round.</summary>
    private static string Summary(int round) => Json(new
    {
        round_summary = $"SUMMARY-{round} happened.", summary_importance = 3, facts = Array.Empty<object>(), thread_changes = Array.Empty<object>(),
        scene_ended = false,
    });

    private async Task<ProviderRow> SetProviderAsync(Table table, int contextSize, int? utilityContextSize = null, string? utilityModel = null)
    {
        var response = await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", new
        {
            name = "fake", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b", utilityModel, contextSize, utilityContextSize, maxParallel = 2,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ProviderRow>())!;
    }

    /// <summary>The DM's turn requests (not the bible's or the opening's), in order.</summary>
    private static List<List<(string Role, string Content)>> TurnPrompts(Table table) =>
        [.. table.DmRequests.Skip(2).Select(r => r.Body.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!)).ToList())];

    [Fact]
    public async Task A_turn_reads_the_memory_in_spec_order_and_dm_only_cards_reach_the_dm_but_never_the_players()
    {
        var round0 = Json(new
        {
            round_summary = "The party gathered at the Grey Tower.", summary_importance = 4,
            facts = new[] { new { text = "Vael is the drowned king's killer.", importance = 9, visibility = "dm_only", entities = new[] { "Vael" } } },
            thread_changes = new[] { new { op = "open", thread = "Find the Drowned Bell", note = "Nobody knows where it rang last." } },
            new_cards = new object[]
            {
                new { name = "Drowned Bell", kind = "place", aliases = new[] { "the bell" }, description = "A bell under the waves.", visibility = "public" },
                new { name = "Grey Tower", kind = "place", aliases = Array.Empty<string>(), description = "TOWER-DESC", visibility = "public" },
                new { name = "Vael", kind = "npc", aliases = Array.Empty<string>(), description = "VAEL-SECRET-DESC", visibility = "dm_only" },
                new { name = "Silver Key", kind = "item", aliases = Array.Empty<string>(), description = "KEY-NEVER-MENTIONED", visibility = "public" },
            },
            card_updates = Array.Empty<object>(),
            card_notes = new[] { new { card = "Vael", note = "VAEL-SECRET-NOTE", visibility = "dm_only" } },
            retired_cards = Array.Empty<object>(),
            scene_ended = false,
        });
        var table = await Playing(ByRound(new() { [0] = round0 }), turns: [Reply("Waves crash over the bell.")]);

        await PlayRoundAsync(table, 1, "Mira listens for the bell and asks about Vael.");

        var prompt = TurnPrompts(table)[0];
        var all = string.Join("\n\u0001\n", prompt.Select(m => m.Content));
        string[] order =
        [
            "You are the Dungeon Master", "SECRET-BIBLE", "<character-sheets>", "<open-threads>", "Find the Drowned Bell: Nobody knows", "The tide turns.",
            "<dm-notes>", "### Drowned Bell (place)", "### Vael (person, secret)", "VAEL-SECRET-NOTE (secret)", "Round 1: what the player characters do now",
            "Mira listens for the bell",
        ];
        var positions = order.Select(marker => (marker, at: all.IndexOf(marker, StringComparison.Ordinal))).ToList();
        Assert.All(positions, p => Assert.True(p.at >= 0, $"{p.marker} is missing."));
        Assert.Equal(positions.OrderBy(p => p.at).Select(p => p.marker), order);
        Assert.Contains("VAEL-SECRET-DESC", all);
        Assert.DoesNotContain("KEY-NEVER-MENTIONED", all);
        // Round 0 is still verbatim, so its summary is no scene yet, and the tower only it names brings no card in.
        Assert.DoesNotContain("Current scene", all);
        Assert.DoesNotContain("TOWER-DESC", all);

        // Nothing of the DM's memory reaches a player: not the round, the adventure, the sheets, nor the feed's replay.
        var seen = new List<string>
        {
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/round"),
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}"),
            await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/characters"),
        };
        await using (var stream = await table.Stream(table.Bob))
        {
            var (turn, before) = await stream.UntilAsync("dm_turn");
            while (turn.Data.Contains("\"round\":0", StringComparison.Ordinal))
            {
                seen.AddRange(before.Select(e => e.Data).Append(turn.Data));
                (turn, before) = await stream.UntilAsync("dm_turn");
            }
            seen.AddRange(before.Select(e => e.Data).Append(turn.Data));
        }
        Assert.All(seen, text => Assert.DoesNotContain("VAEL-SECRET", text));
        Assert.All(seen, text => Assert.DoesNotContain("drowned king's killer", text));
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync($"/api/admin/adventures/{table.Id}/memory")).StatusCode);
    }

    [Fact]
    public async Task A_regeneration_from_the_same_state_sends_the_same_prompt_byte_for_byte()
    {
        var table = await Playing(ByRound(new() { [0] = Summary(0), [1] = Summary(1) }), turns:
            [Reply("ROUND-ONE " + new string('o', 900)), Reply("ROUND-TWO"), Reply("ROUND-TWO AGAIN")]);
        await PlayRoundAsync(table, 1, "Mira rings the bell.");
        await PlayRoundAsync(table, 2, "Mira climbs.");

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(2)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(2) == "ROUND-TWO AGAIN", "the regenerated turn");

        var prompts = table.DmRequests.Skip(2).Select(r => r.Body.GetProperty("messages").GetRawText()).ToList();
        Assert.Equal(3, prompts.Count);
        Assert.Equal(prompts[1], prompts[2]);
        // Both attempts read the memory and recorded the same window.
        Assert.Equal(2, table.App.Scalar(
            "SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = 2 AND d.verbatim_from = 0 AND d.summaries_from = 0",
            table.Id));
    }

    [Fact]
    public async Task Older_rounds_are_replaced_by_their_summaries_half_at_once_and_the_prompts_prefix_stays_between_compactions()
    {
        const int Rounds = 14;
        var table = await Playing(ByRound(Enumerable.Range(0, Rounds).ToDictionary(n => n, Summary)),
            turns: [.. Enumerable.Range(1, Rounds).Select(n => Reply($"NARRATION-{n} " + new string('x', 1500)))]);
        await SetProviderAsync(table, 8192);
        // No chapter closes here: this is about the rounds' own summaries (a close changes the prefix once, ChapterTests).
        (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { chapterFallbackRounds = 100 })).EnsureSuccessStatusCode();

        for (var round = 1; round <= Rounds; round++)
        {
            await PlayRoundAsync(table, round);
        }

        var prompts = TurnPrompts(table);
        var windows = Enumerable.Range(1, Rounds)
            .Select(n => table.App.Scalar($"SELECT d.verbatim_from FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = {n} AND d.status = 'done'", table.Id))
            .ToList();
        var compactions = Enumerable.Range(1, Rounds - 1).Where(i => windows[i] != windows[i - 1]).ToList();
        Assert.NotEmpty(compactions);
        foreach (var i in compactions)
        {
            Assert.True(windows[i] - windows[i - 1] >= 2, $"The window moved from {windows[i - 1]} to {windows[i]}.");
            Assert.Contains($"SUMMARY-{windows[i] - 1} happened.", prompts[i][0].Content);
        }
        var stable = Enumerable.Range(1, Rounds - 1).Where(i => windows[i] == windows[i - 1] && windows[i] > 0).ToList();
        Assert.NotEmpty(stable);
        foreach (var i in stable)
        {
            // Between compactions the new prompt starts with the old one, all but its last message: the prefix a server can cache.
            Assert.Equal(prompts[i - 1].Take(prompts[i - 1].Count - 1), prompts[i].Take(prompts[i - 1].Count - 1));
        }
        Assert.All(prompts, p => PlayerPhaseTestsFits(p, 8192));
    }

    /// <summary>The prompt fits the context less the reply's reserve, by the seed estimate.</summary>
    private static void PlayerPhaseTestsFits(List<(string Role, string Content)> messages, int contextSize)
    {
        var used = messages.Sum(m => m.Content.EnumerateRunes().Count()) + (messages.Count * 26);
        Assert.True(used <= (contextSize - Math.Min(2048, contextSize / 4)) * 3.2, $"The prompt of {used} characters does not fit.");
    }

    [Fact]
    public async Task Rounds_the_archivist_has_not_reached_stay_verbatim_while_the_older_ones_are_compacted()
    {
        // The Archivist summarizes rounds 0 to 3, then fails (and waits ten minutes before it tries again).
        var table = await Playing(ByRound(new() { [0] = Summary(0), [1] = Summary(1), [2] = Summary(2), [3] = Summary(3) },
            otherwise: HttpError(500, """{"error":{"message":"down"}}""")),
            turns: [.. Enumerable.Range(1, 8).Select(n => Reply($"NARRATION-{n} " + new string('x', 2500)))]);
        await SetProviderAsync(table, 8192);

        for (var round = 1; round <= 8; round++)
        {
            await PlayRoundAsync(table, round);
        }

        var last = TurnPrompts(table)[^1];
        var system = last[0].Content;
        Assert.Contains("SUMMARY-0 happened.", system);
        Assert.DoesNotContain("SUMMARY-4", system);
        var all = string.Join("\n", last.Select(m => m.Content));
        foreach (var round in Enumerable.Range(4, 4))
        {
            // Never a hole: a round without a summary is shown as it was played.
            Assert.Contains($"NARRATION-{round} ", all);
        }
        Assert.DoesNotContain("NARRATION-1 ", all);
    }

    /// <summary>
    /// A DM reply whose usage a real server would report: the prompt at <paramref name="ratio"/> characters per token plus 8 per message, the
    /// reply at the same ratio plus <paramref name="reasoning"/> thinking tokens.
    /// </summary>
    private static Func<HttpContext, Task> Measured(string text, double ratio, int reasoning = 0) => context =>
    {
        var messages = BodyOf(context).GetProperty("messages").EnumerateArray().ToList();
        var chars = messages.Sum(m => (m.GetProperty("content").GetString() ?? "").EnumerateRunes().Count());
        var prompt = (int)Math.Round(chars / ratio) + (8 * messages.Count);
        var completion = (int)Math.Round(text.EnumerateRunes().Count() / ratio) + reasoning;
        return Stream(Delta(text), Finish(), UsageWithReasoning(prompt, completion, reasoning), "[DONE]")(context);
    };

    [Fact]
    public async Task The_call_logs_usage_calibrates_the_model_reasoning_left_out_and_later_prompts_are_sized_by_it()
    {
        var table = await Playing(Completion(QuietRound), turns: [Measured("The bell rings out over the drowned streets. " + new string('w', 2000), 4.0, reasoning: 300),
            Reply("Fine.")]);
        var before = (await table.Round(table.Bob)).ActionReadLimit!.Value;

        await PlayRoundAsync(table, 1);
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM token_calibrations") > 0, "the calibration");

        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT provider_id, model, language, prompt_ratio, prompt_samples, output_ratio, output_samples FROM token_calibrations";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal((table.ProviderId, "fake-7b", "en"), (reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
            Assert.Equal(4.0, reader.GetDouble(3), 1);
            Assert.Equal(1, reader.GetInt32(4));
            // Without leaving the 300 thinking tokens out, the reply would measure about 2.6.
            Assert.Equal(4.0, reader.GetDouble(5), 1);
            Assert.False(reader.Read());
        }
        // The bible, the opening and the Archivist reported usage that is no measurement (the fake's fixed numbers): ignored, not clamped in.
        var after = (await table.Round(table.Bob)).ActionReadLimit!.Value;
        Assert.True(after > before, $"The read limit stayed at {before} → {after}.");
        var provider = (await table.Admin.GetFromJsonAsync<List<ProviderRow>>("/api/admin/providers"))!.Single();
        var seeded = (await table.Admin.GetFromJsonAsync<JsonElement>("/api/admin/providers/dm-context")).GetProperty("dmContextMinimum").GetInt32();
        Assert.Equal(("fake-7b", "en", 1), (provider.Calibrations![0].Model, provider.Calibrations[0].Language, provider.Calibrations[0].PromptSamples));
        Assert.True(provider.DmContextMinimum <= seeded);
    }

    [Fact]
    public async Task The_bible_the_opening_and_its_regeneration_ask_for_no_longer_a_reply_than_a_dm_turn_at_most_a_quarter_of_the_context()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply("The tide turns."), Reply("The tide turns again.")));
        table.Llm.Archivist = Completion(QuietRound);
        _tables.Add(table);
        // N1 of #19's final review: GhostQuill:DmMaxTokens 2,048 on a 4,096-token context. A DM turn asks for 1,024 tokens, and so does every
        // call of the DM: asking for the whole DmMaxTokens, they could leave the prompt no room (and counted as overflows).
        await SetProviderAsync(table, 4096);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(0)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(0) == "The tide turns again.", "the regenerated opening");

        Assert.Equal([1024, 1024, 1024], table.DmRequests.Select(r => r.Body.GetProperty("max_tokens").GetInt32()));
    }

    [Fact]
    public async Task The_utility_model_has_its_own_context_size_which_the_archivist_and_condensing_use()
    {
        var table = await Playing(Completion(QuietRound), utilityModel: "fake-utility", turns: [Reply("Round one.")]);
        var provider = await SetProviderAsync(table, 8192, utilityContextSize: 2048, utilityModel: "fake-utility");
        Assert.Equal(2048, provider.UtilityContextSize);

        await PlayRoundAsync(table, 1);
        await PlayEvents.WaitUntilAsync(() => table.Llm.ArchivistRequests.Count > 0, "the Archivist's request");

        // The Archivist's reply cap is at most half the utility model's context; the DM's turn keeps the narration model's.
        Assert.Equal(1024, table.Llm.ArchivistRequests[0].Body.GetProperty("max_tokens").GetInt32());
        Assert.Equal("fake-utility", table.Llm.ArchivistRequests[0].Body.GetProperty("model").GetString());
        Assert.Equal(2048, table.DmRequests[^1].Body.GetProperty("max_tokens").GetInt32());
        // Saved without it, the utility model has the provider's context again.
        Assert.Null((await SetProviderAsync(table, 8192, utilityModel: "fake-utility")).UtilityContextSize);
        var invalid = await table.Admin.PutAsJsonAsync($"/api/admin/providers/{table.ProviderId}", new
        {
            name = "fake", baseUrl = table.Llm.BaseUrl, narrationModel = "fake-7b", contextSize = 8192, utilityContextSize = 100,
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Condensing_sizes_its_parts_by_the_utility_models_context()
    {
        Func<HttpContext, Task> condense = context => Reply("Mira runs.")(context);
        var table = await Table.CreateAsync(_app, Route(Table.IsCondensing, condense, Sequence(Reply("SECRET-BIBLE"), Reply("The tide turns."))),
            utilityModel: "fake-utility");
        _tables.Add(table);
        // The host plays too, so Mira's action does not end the round while it is condensed.
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await SetProviderAsync(table, 8192, utilityContextSize: 2048, utilityModel: "fake-utility");
        var limit = (await table.Round(table.Bob)).ActionReadLimit!.Value;
        var paragraphs = string.Join("\n\n", Enumerable.Range(1, 60).Select(n => $"Paragraph {n}. " + string.Concat(Enumerable.Repeat("Mira runs on. ", 10))));
        Assert.True(paragraphs.Length > limit);

        await table.ActOk(table.Bob, 1, paragraphs);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        CondensedRow? condensed;
        while ((condensed = (await table.Round(table.Bob)).MyAction?.Condensed) is null or { State: "pending" } && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }
        Assert.Equal(("done", null), (condensed?.State, condensed?.Error));

        // The narration model's 8,192 tokens would hold the action in one condense prompt; the utility model's 2,048 do not, so it is condensed
        // in parts.
        Assert.True(table.CondenseRequests.Count > 1, $"{table.CondenseRequests.Count} condense calls.");
    }

    [Fact]
    public async Task The_providers_page_learns_the_smallest_context_with_room_for_a_usable_dm_turn()
    {
        var (admin, _) = await _app.Admin();
        async Task<ProviderRow> Create(int contextSize)
        {
            var response = await admin.PostAsJsonAsync("/api/admin/providers", new { name = $"p{contextSize}", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "m", contextSize });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<ProviderRow>())!;
        }

        var small = await Create(2048);
        var usual = await Create(8192);
        var seeded = await admin.GetFromJsonAsync<JsonElement>("/api/admin/providers/dm-context");

        Assert.True(small.ContextSize < small.DmContextMinimum, $"{small.DmContextMinimum}");
        Assert.True(usual.ContextSize >= usual.DmContextMinimum, $"{usual.DmContextMinimum}");
        Assert.Equal(usual.DmContextMinimum, seeded.GetProperty("dmContextMinimum").GetInt32());
        Assert.Equal(2048, seeded.GetProperty("dmMaxTokens").GetInt32());
        Assert.Equal(2048, small.DmMaxTokens);
        Assert.Empty(small.Calibrations!);
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.GetAsync("/api/admin/providers/dm-context")).StatusCode);
    }

    [Fact]
    public async Task The_card_automaton_is_built_once_per_adventure_and_again_only_when_its_cards_change()
    {
        var round0 = Json(new
        {
            round_summary = "Quiet.", summary_importance = 2, facts = Array.Empty<object>(), thread_changes = Array.Empty<object>(),
            new_cards = new[] { new { name = "Drowned Bell", kind = "place", aliases = Array.Empty<string>(), description = "", visibility = "public" } },
            card_updates = Array.Empty<object>(), card_notes = Array.Empty<object>(), retired_cards = Array.Empty<object>(), scene_ended = false,
        });
        var table = await Playing(ByRound(new() { [0] = round0 }), turns: [Reply("Round one.")]);
        await PlayRoundAsync(table, 1, "Mira rings the Drowned Bell.");
        var index = _app.Services.GetRequiredService<CardIndex>();
        var builds = index.Builds;

        var (_, first) = await index.GetAsync(table.Id, ["Mira"]);
        var (_, again) = await index.GetAsync(table.Id, ["Mira"]);
        Assert.Same(first, again);
        Assert.Equal(builds, index.Builds);
        Assert.Single(first.Find("the Drowned Bell tolls"));

        // A new value (here an alias, as the Archivist or the host would add one) is a change: the automaton is built again.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO card_values (card_id, round, field, value, source, created_at)
                SELECT id, 1, 'aliases', 'the bell', 'archivist', '2026-12-21T00:00:00Z' FROM entity_cards WHERE adventure_id = $id
                """;
            command.Parameters.AddWithValue("$id", table.Id);
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        var (cards, rebuilt) = await index.GetAsync(table.Id, ["Mira"]);
        Assert.NotSame(first, rebuilt);
        Assert.Equal(builds + 1, index.Builds);
        Assert.Equal(["the bell"], cards.Single().Aliases);
        Assert.Single(rebuilt.Find("the bell tolls"));
        // A character link set in place (an NPC's card) bumps the version too.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE entity_cards SET linked_round = 1, character_id = (SELECT MIN(id) FROM characters) WHERE adventure_id = $id";
            command.Parameters.AddWithValue("$id", table.Id);
            command.ExecuteNonQuery();
        }
        var (linkedCards, linked) = await index.GetAsync(table.Id, ["Mira"]);
        Assert.NotSame(rebuilt, linked);
        Assert.NotNull(linkedCards.Single().CharacterId);
        // Other player characters change which terms trigger: also a new automaton.
        Assert.NotSame(linked, (await index.GetAsync(table.Id, ["Mira", "Bell"])).Matcher);
    }

    /// <summary>A call log entry as the writer hands it to the calibration: a finished call of the table's adventure on <c>fake-7b</c>.</summary>
    private static CallRecord Call(Table table, string prompt, int promptTokens, string outcome = CallOutcomes.Ok, int? status = null, string? error = null,
        string response = "", int completionTokens = 0, int maxTokens = 2048, string purpose = LlmPurposes.DmTurn) =>
        new(DateTimeOffset.UtcNow, table.ProviderId, "fake", new LlmCallInfo(purpose, table.Id, 1, 1), null, "fake-7b", "fake-7b",
            [new ChatMessage("user", prompt)], maxTokens, response, null, "stop", promptTokens, completionTokens, 0, false, 10, 1, 0, outcome, status, error);

    [Fact]
    public async Task A_server_reporting_a_fraction_of_its_tokens_cannot_inflate_the_budgets_and_a_context_overflow_resets_the_estimate()
    {
        var table = await Playing(Completion(QuietRound));
        var calibration = _app.Services.GetRequiredService<TokenCalibrationStore>();
        var prompt = new string('x', 4000);

        // 40% of the real tokens (the server counts only those it did not cache): 8 characters per token is no measurement.
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, (4000 / 8) + 8, response: new string('r', 400), completionTokens: 100)));
        Assert.Equal(3.2, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"));
        var row = Assert.Single(await calibration.ListAsync(table.ProviderId));
        Assert.Equal((null, 0, 1), (row.PromptCharsPerToken, row.PromptSamples, row.OutputSamples));
        // Real samples stay within 0.6 to 1.3 times the seed, and are used less the margin.
        for (var n = 0; n < 5; n++)
        {
            await calibration.ObserveAsync(Call(table, prompt, (4000 / 4) + 8));
        }
        Assert.Equal(3.6, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);

        // The server refuses a prompt sized by it as too long: back to the seed; once more, the seed less the margin.
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.ContextOverflow)));
        Assert.Equal(3.2, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"));
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.HttpError, 400, "the request exceeds the available context size")));
        Assert.Equal(2.85, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);
        Assert.Equal(2, (await calibration.ListAsync(table.ProviderId)).Single().Overflows);
        // Another HTTP 400 is not about the context.
        Assert.False(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.HttpError, 400, "bad request")));
    }

    [Fact]
    public async Task The_host_learns_when_the_adventure_as_it_is_needs_more_context_than_its_provider_has()
    {
        var table = await Playing(Completion(QuietRound));
        var fits = await table.Alice.GetFromJsonAsync<JsonElement>($"/api/adventures/{table.Id}/dm-context");
        Assert.False(fits.GetProperty("tooSmall").GetBoolean());
        Assert.Equal(8192, fits.GetProperty("contextSize").GetInt32());
        // One English player at 8k: the DM reads plenty of each action, no need for more.
        Assert.InRange(fits.GetProperty("readLimit").GetInt32(), 500, 20_000);
        Assert.False(fits.GetProperty("cramped").GetBoolean());

        await SetProviderAsync(table, 2048);
        var small = await table.Alice.GetFromJsonAsync<JsonElement>($"/api/adventures/{table.Id}/dm-context");

        Assert.True(small.GetProperty("tooSmall").GetBoolean());
        Assert.InRange(small.GetProperty("minimum").GetInt32(), 2049, 8192);
        // Players do not see it (the host's), outsiders do not learn that the adventure exists.
        Assert.Equal(HttpStatusCode.Forbidden, (await table.Bob.GetAsync($"/api/adventures/{table.Id}/dm-context")).StatusCode);
        var (stranger, _) = await _app.ActiveUser(table.Admin, "carol");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/adventures/{table.Id}/dm-context")).StatusCode);
    }

    [Fact]
    public async Task On_a_small_context_the_next_turn_still_reads_what_the_player_did_the_round_before()
    {
        // #110: the DM was told that Mira acted, but with nothing in it.
        var table = await Playing(Completion(QuietRound), turns: [Reply("The gate opens."), Reply("The hall is dark.")]);
        await SetProviderAsync(table, 3000);

        await PlayRoundAsync(table, 1, "Mira opens the gate " + new string('a', 600));
        await PlayRoundAsync(table, 2, "Mira goes in.");

        var prompt = TurnPrompts(table)[1];
        var before = prompt.Single(m => m.Role == "user" && m.Content.StartsWith("Round 1: what the player characters did.", StringComparison.Ordinal)).Content;
        Assert.Matches("<action character=\"Mira\">\nMira opens the gate a+ \\[…shortened\\]\n</action>", before);
        PlayerPhaseTestsFits(prompt, 3000);
    }

    [Fact]
    public async Task The_card_index_forgets_a_finished_adventure_and_keeps_only_the_most_recently_used_ones()
    {
        var table = await Playing(Completion(QuietRound), turns: [Reply("Round one.")]);
        var index = _app.Services.GetRequiredService<CardIndex>();
        await PlayRoundAsync(table, 1);
        await index.GetAsync(table.Id, ["Mira"]);
        Assert.True(index.Holds(table.Id));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        Assert.False(index.Holds(table.Id));

        await index.GetAsync(table.Id, ["Mira"]);
        foreach (var other in Enumerable.Range(10_000, CardIndex.Capacity))
        {
            await index.GetAsync(other, []);
        }
        Assert.False(index.Holds(table.Id));
        Assert.True(index.Holds(10_000 + CardIndex.Capacity - 1));
    }

    [Fact]
    public async Task A_server_reporting_three_quarters_of_its_tokens_is_ignored_and_a_call_that_fills_the_context_steps_down_like_an_overflow()
    {
        var table = await Playing(Completion(QuietRound));
        var calibration = _app.Services.GetRequiredService<TokenCalibrationStore>();
        var prompt = new string('x', 4000);

        // R4 of #19's re-review: the model really packs 3.2 characters per token, the server reports 75% of them (the rest from its cache).
        for (var n = 0; n < 5; n++)
        {
            await calibration.ObserveAsync(Call(table, prompt, (int)(4000 / 3.2 * 0.75) + 8));
        }
        Assert.Equal(3.2, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"));

        // Honest samples raise the estimate; then a call whose prompt and reply reach the provider's 8,192 tokens resets it, a second steps down.
        for (var n = 0; n < 5; n++)
        {
            await calibration.ObserveAsync(Call(table, prompt, (4000 / 4) + 8));
        }
        Assert.Equal(3.6, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);
        // A call that only asked for a reply that would have filled the context (GhostQuill:DmMaxTokens 7,500 on 8,192) and got a short one
        // filled nothing: an ordinary sample, no overflow (N1 of #19's final review).
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, (4000 / 4) + 8, completionTokens: 300, maxTokens: 7500)));
        Assert.Equal(0, (await calibration.ListAsync(table.ProviderId)).Single().Overflows);
        Assert.Equal(3.6, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, 8192 - 2048, completionTokens: 2048)));
        Assert.Equal(3.2, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"));
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, 8192 - 2000, completionTokens: 2000)));
        Assert.Equal(2.85, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);
        // A prompt with room to spare is an ordinary sample.
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, (4000 / 3) + 8)));
        Assert.Equal(2, (await calibration.ListAsync(table.ProviderId)).Single().Overflows);
    }

    [Fact]
    public async Task A_call_whose_prompt_the_server_did_not_size_neither_calibrates_nor_resets_the_calibration()
    {
        var table = await Playing(Completion(QuietRound));
        var calibration = _app.Services.GetRequiredService<TokenCalibrationStore>();
        var prompt = new string('x', 4000);
        for (var n = 0; n < 5; n++)
        {
            await calibration.ObserveAsync(Call(table, prompt, (4000 / 4) + 8));
        }
        Assert.Equal(3.6, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);

        // The memory test harness's probe (#25) is the DM turn's prompt with a question after it: its overflow, refusal or full context is no sign that
        // the estimate was too high, and its usage is no sample.
        Assert.False(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.ContextOverflow, purpose: LlmPurposes.MemoryProbe)));
        Assert.False(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.HttpError, 400, "the request exceeds the available context size",
            purpose: LlmPurposes.MemoryProbe)));
        Assert.False(await calibration.ObserveAsync(Call(table, prompt, 8192 - 2048, completionTokens: 2048, purpose: LlmPurposes.MemoryProbe)));
        Assert.False(await calibration.ObserveAsync(Call(table, prompt, (4000 / 3) + 8, purpose: LlmPurposes.MemoryProbe)));

        var row = Assert.Single(await calibration.ListAsync(table.ProviderId));
        Assert.Equal((5, 0), (row.PromptSamples, row.Overflows));
        Assert.Equal(3.6, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"), 6);
        // Condensing is sized by the estimate: its overflow still resets it.
        Assert.True(await calibration.ObserveAsync(Call(table, prompt, 0, LlmErrors.ContextOverflow, purpose: LlmPurposes.Condense)));
        Assert.Equal(3.2, await calibration.CharsPerTokenAsync(table.ProviderId, "fake-7b", "en"));
    }
}
