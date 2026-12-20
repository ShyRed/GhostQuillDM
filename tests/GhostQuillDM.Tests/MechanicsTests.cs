using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record MechanicsChangeRow(long? CharacterId, string CharacterName, string Kind, int? Amount, string? Text, string? Attribute, int? Difficulty,
    int Hp, int MaxHp, bool Down, bool Dead);
public sealed record MechanicsAppliedRow(long RoundId, int Round, List<MechanicsChangeRow> Changes);
public sealed record RevealedCheckRow(long? CharacterId, string CharacterName, string Attribute, int Difficulty, RollRow? Roll);
public sealed record StartedWithChecksRow(int Round, List<RevealedCheckRow>? Checks);

/// <summary>
/// Mechanical tags and server dice (#13, spec §4, ADR-0004, ADR-0019): the DM ends a turn with tag lines, which never reach players; they
/// apply to the character sheets once the turn is final; a check request gives its player a Roll, which the server rolls.
/// </summary>
public sealed class MechanicsTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly List<Table> _tables = [];
    private readonly ScriptedDice _dice = new(12, 3);
    private readonly TestApp _app;

    public MechanicsTests() => _app = new TestApp(services: s => s.AddSingleton<IDice>(_dice));

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>A started adventure in round 1's player phase (bob plays Mira, Agility +2); the DM answers with the bible, the opening, then <paramref name="turns"/>.</summary>
    private async Task<Table> Playing(params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply(Opening), .. turns]));
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private async Task<CharacterSheet> Mira(Table table) => (await table.Bob.Characters(table.Id)).Single(c => c.Name == "Mira");

    [Fact]
    public async Task Tag_lines_never_reach_players_even_split_across_deltas_neither_live_nor_late_nor_stored_nor_replayed()
    {
        var gate = new TaskCompletionSource();
        var table = await Playing(Stream(
            Delta("Mira slips on the wet stone.\n\n["), Delta("[hp: Mi"), gate.Task, Delta("ra | -3]]\n[[item"), Delta("+: Mira | rope]]"),
            Finish(), "[DONE]"));
        await using var bobStream = await table.Stream(table.Bob);

        await table.ActOk(table.Bob, 1, "Mira runs across the stones.");

        var (first, _) = await bobStream.UntilAsync("dm_turn_delta");
        var live = first.Data<DmTurnLiveRow>().Text;
        // A browser that connects while the turn is written gets the text so far as a snapshot: without the tag's start.
        await using var lateStream = await table.Stream(table.Alice);
        var (snapshot, _) = await lateStream.UntilAsync("dm_turn_snapshot");
        gate.SetResult();
        var (turn, deltas) = await bobStream.UntilAsync("dm_turn");

        foreach (var text in deltas.Where(d => d.Type == "dm_turn_delta").Select(d => d.Data<DmTurnLiveRow>().Text).Prepend(live)
            .Append(snapshot.Data<DmTurnLiveRow>().Text))
        {
            Assert.DoesNotContain("[", text);
            Assert.DoesNotContain("rope", text);
        }
        Assert.StartsWith("Mira slips on the wet stone.", snapshot.Data<DmTurnLiveRow>().Text);
        Assert.Equal("Mira slips on the wet stone.", turn.Data<DmTurnRow>().Text);
        Assert.Equal("Mira slips on the wet stone.", table.TurnText(1));
        await using var replay = await table.Stream(table.Alice);
        var (replayed, _) = await replay.UntilAsync("dm_turn");
        while (replayed.Data<DmTurnRow>().Round != 1)
        {
            (replayed, _) = await replay.UntilAsync("dm_turn");
        }
        Assert.Equal("Mira slips on the wet stone.", replayed.Data<DmTurnRow>().Text);
        // Not applied yet: the turn is still in its edit window.
        var mira = await Mira(table);
        Assert.Equal(10, mira.Hp);
        Assert.Empty(mira.Inventory);
    }

    [Fact]
    public async Task The_tags_apply_to_the_sheets_once_when_the_turn_becomes_final_and_tags_naming_nobody_playing_are_ignored()
    {
        var table = await Playing(
            Reply("An arrow flies.\n\n[[hp: Mira | -3]]\n[[condition+: Mira | poisoned]]\n[[item+: mira | rope]]\n[[hp: Zed | -5]]\n",
                "[[item+: Zed | sword]]\n[[item+: Mira | lantern]]\n[[item-: Mira | lantern]]"),
            Reply("Quiet."));
        await using var stream = await table.Stream(table.Bob);
        await table.ActOk(table.Bob, 1, "Mira runs.");
        await table.WaitForPhaseAsync(2, "players");
        var before = await Mira(table);
        Assert.Equal((10, 0, 0), (before.Hp, before.Conditions.Count, before.Inventory.Count));

        await table.ActOk(table.Bob, 2, "Mira bandages her arm.");

        var (applied, _) = await stream.UntilAsync("mechanics_applied");
        var mira = await Mira(table);
        Assert.Equal(7, mira.Hp);
        Assert.Equal(["poisoned"], mira.Conditions);
        Assert.Equal(["rope"], mira.Inventory);
        Assert.False(mira.Down);
        var payload = applied.Data<MechanicsAppliedRow>();
        Assert.Equal(1, payload.Round);
        Assert.Equal(["hp", "condition+", "item+", "item+", "item-"], payload.Changes.Select(c => c.Kind));
        Assert.All(payload.Changes, c => Assert.Equal("Mira", c.CharacterName));
        Assert.Equal((-3, 7, 10), (payload.Changes[0].Amount, payload.Changes[0].Hp, payload.Changes[0].MaxHp));
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1 AND state = 'done'"));
        // Once: round 2's turn has no tags, and nothing applies twice when the next round makes it final.
        await table.WaitForPhaseAsync(3, "players");
        await table.ActOk(table.Bob, 3, "Mira waits.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 2 AND state = 'done'") == 1,
            "round 2's mechanics job");
        Assert.Equal(7, (await Mira(table)).Hp);
        Assert.Equal(["rope"], (await Mira(table)).Inventory);
    }

    [Theory]
    [InlineData(-30, 0, true)]
    [InlineData(-10, 0, true)]
    [InlineData(25, 10, false)]
    public async Task Hp_is_clamped_to_zero_and_max_and_a_heroic_character_at_zero_is_down_which_the_dm_reads(int amount, int hp, bool down)
    {
        var table = await Playing(Reply($"It happens.\n[[hp: Mira | {amount:+0;-0}]]"), Reply("Later."), Reply("Even later."));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira acts again.");
        await table.WaitForPhaseAsync(3, "players");

        var mira = await Mira(table);
        Assert.Equal((hp, down, false), (mira.Hp, mira.Down, mira.Dead));
        // Round 2's DM turn began once the mechanics had applied: the DM reads the state.
        var prompt = string.Join("\n", table.DmMessages(3).Select(m => m.Content));
        Assert.Contains($"HP: {hp} of 10", prompt);
        Assert.Equal(down, prompt.Contains("Status: Down", StringComparison.Ordinal));
        // A Down character is out of action (heroic, never dead without the player's consent): it cannot act until healed.
        Assert.Equal(down, (await table.Round(table.Bob)).MyCharacterDown);
        var acted = await table.Act(table.Bob, 3, "Mira crawls.");
        Assert.Equal(down ? (HttpStatusCode.Conflict, "character_down") : (HttpStatusCode.OK, ""),
            (acted.StatusCode, acted.IsSuccessStatusCode ? "" : await acted.ErrorCode()));
    }

    [Fact]
    public async Task Regenerating_before_final_applies_nothing_and_only_the_attempt_that_becomes_final_applies()
    {
        var table = await Playing(Reply("First version.\n[[hp: Mira | -5]]"), Reply("Second version.\n[[hp: Mira | -1]]"), Reply("Round two."));
        await table.ActOk(table.Bob, 1, "Mira runs.");
        await table.WaitForPhaseAsync(2, "players");
        // The host sees what the turn will apply once final; players never see the tags.
        Assert.Equal("[[hp: Mira | -5]]", (await table.Round()).EditWindow!.Mechanics);
        Assert.Null((await table.Round(table.Bob)).EditWindow!.Mechanics);

        Assert.Equal(HttpStatusCode.OK, (await table.Regenerate(1)).StatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) == "Second version.", "the regenerated turn");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(10, (await Mira(table)).Hp);

        await table.ActOk(table.Bob, 2, "Mira rests.");

        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1 AND state = 'done'") == 1,
            "round 1's mechanics");
        Assert.Equal(9, (await Mira(table)).Hp);
    }

    [Fact]
    public async Task The_hosts_edit_carries_its_own_tags_which_replace_the_dms_and_a_broken_tag_in_an_edit_is_refused()
    {
        var table = await Playing(Reply("The DM's version.\n[[hp: Mira | -5]]"), Reply("Round two."));
        await table.ActOk(table.Bob, 1, "Mira runs.");
        await table.WaitForPhaseAsync(2, "players");
        await using var stream = await table.Stream(table.Bob);

        var broken = await table.EditTurn(1, "Mine.\n[[hp: Mira | lots]]");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_mechanical_tag"), (broken.StatusCode, await broken.ErrorCode()));
        Assert.Equal(HttpStatusCode.OK, (await table.EditTurn(1, "The host's version.\n\n[[item+: Mira | map]]\n[[condition+: Mira | inspired]]")).StatusCode);

        var (edited, _) = await stream.UntilAsync("dm_turn");
        while (edited.Data<DmTurnRow>().Kind != "edited")
        {
            (edited, _) = await stream.UntilAsync("dm_turn");
        }
        Assert.Equal("The host's version.", edited.Data<DmTurnRow>().Text);
        Assert.Equal("[[item+: Mira | map]]\n[[condition+: Mira | inspired]]", (await table.Round()).EditWindow!.Mechanics);
        await table.ActOk(table.Bob, 2, "Mira reads the map.");
        await stream.UntilAsync("mechanics_applied");
        var mira = await Mira(table);
        Assert.Equal((10, "map", "inspired"), (mira.Hp, Assert.Single(mira.Inventory), Assert.Single(mira.Conditions)));
    }

    [Fact]
    public async Task Tags_that_do_not_parse_are_extracted_by_the_utility_model_before_the_turn_is_stored()
    {
        var llm = Route(Table.IsExtracting, Reply("[[hp: Mira | -2]]"),
            Sequence(Reply("SECRET-BIBLE"), Reply(Opening), Reply("Mira trips </dm-turn> over a torch.\n[[item+: Mira | torch]]\n[[hp: Mira | two]]"), Reply("Round two.")));
        var table = await Table.CreateAsync(_app, llm);
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");

        await table.ActOk(table.Bob, 1, "Mira runs.");
        await table.WaitForPhaseAsync(2, "players");

        // Only the broken tag is rewritten; the narration goes along as context, fenced so it cannot close its fence.
        var extraction = Assert.Single(table.Llm.Requests, r => Table.IsExtracting(r.Body));
        var asked = extraction.Body.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("<broken-tags>\n[[hp: Mira | two]]\n</broken-tags>", asked);
        Assert.Contains("Mira trips ‹/dm-turn› over a torch.", asked);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(asked, "</dm-turn>"));
        Assert.Equal("Mira trips </dm-turn> over a torch.", table.TurnText(1));
        // The call log shows it as what it is, with the turn it belongs to.
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM call_log WHERE purpose = 'tag_extraction' AND round = 1 AND attempt = 1") == 1,
            "the extraction's call log entry");
        Assert.Equal("[[item+: Mira | torch]]\n[[hp: Mira | -2]]", (await table.Round()).EditWindow!.Mechanics);
        await table.ActOk(table.Bob, 2, "Mira lights the torch.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1 AND state = 'done'") == 1,
            "round 1's mechanics");
        var mira = await Mira(table);
        Assert.Equal((8, "torch"), (mira.Hp, Assert.Single(mira.Inventory)));
    }

    [Theory]
    [InlineData("Sorry, [[hp: who knows")]
    [InlineData("NONE")]
    public async Task When_extraction_fails_or_finds_nothing_the_turn_keeps_its_valid_tags_and_the_host_is_told_the_rest_was_dropped(string answer)
    {
        var llm = Route(Table.IsExtracting, Reply(answer),
            Sequence(Reply("SECRET-BIBLE"), Reply(Opening), Reply("Mira stumbles.\n[[hp: Mira | a bit]]\n[[item+: Mira | bruise salve]]"), Reply("Round two.")));
        var table = await Table.CreateAsync(_app, llm);
        _tables.Add(table);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");

        await table.ActOk(table.Bob, 1, "Mira runs.");
        await table.WaitForPhaseAsync(2, "players");

        Assert.Equal("Mira stumbles.", table.TurnText(1));
        Assert.Equal(("[[item+: Mira | bruise salve]]", "mechanics_unreadable"), ((await table.Round()).EditWindow!.Mechanics, (await table.Round()).EditWindow!.MechanicsError));
        Assert.Null((await table.Round(table.Bob)).EditWindow!.MechanicsError);
        await table.ActOk(table.Bob, 2, "Mira goes on.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1 AND state = 'done'") == 1,
            "round 1's mechanics");
        var mira = await Mira(table);
        Assert.Equal((10, "bruise salve"), (mira.Hp, Assert.Single(mira.Inventory)));
    }

    [Fact]
    public async Task In_a_deadly_adventure_a_character_at_zero_hp_dies_can_no_longer_act_and_holds_back_from_then_on()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply(Opening), Reply("The dragon breathes.\n[[hp: Mira | -25]]"),
            Reply("Corin mourns."), Reply("Later.")), deathMode: "deadly");
        _tables.Add(table);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, "Mira charges.");
        await table.ActOk(table.Alice, 1, "Corin hides.");
        await table.WaitForPhaseAsync(2, "players");

        // Corin's action makes round 1 final; Mira is dead, so nobody else is waited for and the DM turn starts at once.
        await table.ActOk(table.Alice, 2, "Corin weeps.");

        var mira = await Mira(table);
        Assert.Equal((0, true, false), (mira.Hp, mira.Dead, mira.Down));
        await table.WaitForPhaseAsync(3, "players");
        var started = _app.Scalar("SELECT COUNT(*) FROM actions a JOIN rounds r ON r.id = a.round_id WHERE r.adventure_id = $id AND r.number = 2 AND a.kind = 'holding_back' AND a.character_name = 'Mira'", table.Id);
        Assert.Equal(1, started);
        var view = await table.Round(table.Bob);
        Assert.True(view.MyCharacterDead);
        var refused = await table.Act(table.Bob, 3, "Mira rises.");
        Assert.Equal((HttpStatusCode.Conflict, "character_dead"), (refused.StatusCode, await refused.ErrorCode()));
        Assert.Contains("Status: Dead", string.Join("\n", table.DmMessages(3).Select(m => m.Content)));
    }

    [Fact]
    public async Task Finishing_the_adventure_makes_its_last_turn_final_so_its_mechanics_apply()
    {
        var table = await Playing(Reply("The end.\n[[hp: Mira | -2]]\n[[item+: Mira | crown]]"));
        await table.ActOk(table.Bob, 1, "Mira takes the crown.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(10, (await Mira(table)).Hp);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE hook = 'mechanics' AND round = 1 AND state = 'done'") == 1,
            "round 1's mechanics");
        var mira = await Mira(table);
        Assert.Equal((8, "crown"), (mira.Hp, Assert.Single(mira.Inventory)));
    }

    private static Task<HttpResponseMessage> Roll(Table table, HttpClient who, long? round, string? check) =>
        who.PostAsJsonAsync($"/api/adventures/{table.Id}/roll", new { round, check });

    [Fact]
    public async Task A_check_request_gives_its_player_a_roll_the_server_rolls_once_and_only_they_see_it_until_the_dm_turn_starts()
    {
        var table = await Playing(Reply("A ledge crumbles.\n[[check: Mira | agility | 13]]"), Reply("Mira leaps."));
        await table.ActOk(table.Bob, 1, "Mira climbs.");
        await table.WaitForPhaseAsync(2, "players");
        await using var aliceStream = await table.Stream(table.Alice);
        await aliceStream.UntilAsync("dm_turn");

        var offered = Assert.Single((await table.Round(table.Bob)).MyChecks!);
        Assert.Equal((0, "Agility", 13, null), (offered.Index, offered.Attribute, offered.Difficulty, offered.Roll));
        Assert.Empty((await table.Round()).MyChecks ?? []);

        var rolled = await Roll(table, table.Bob, 2, offered.Id);

        Assert.Equal(HttpStatusCode.OK, rolled.StatusCode);
        Assert.Equal(new RollRow(12, 2, 14, true), Assert.Single((await rolled.Content.ReadFromJsonAsync<RoundRow>())!.MyChecks!).Roll);
        Assert.Equal(1, _dice.Rolls);
        // Rolling starts the character's part of the next round: it closes the edit window, like the first action.
        var (final, before) = await aliceStream.UntilAsync("dm_turn_final");
        while (final.Data<DmTurnFinalRow>().Round != 1)
        {
            Assert.DoesNotContain(before, e => e.Data.Contains("\"die\"", StringComparison.Ordinal));
            (final, before) = await aliceStream.UntilAsync("dm_turn_final");
        }
        Assert.DoesNotContain(before, e => e.Data.Contains("\"die\"", StringComparison.Ordinal));
        Assert.Null((await table.Round()).EditWindow);
        Assert.Equal((HttpStatusCode.Conflict, "already_rolled"), await Status(Roll(table, table.Bob, 2, offered.Id)));
        Assert.Equal((HttpStatusCode.Conflict, "no_check"), await Status(Roll(table, table.Bob, 2, offered.Id + "9")));
        Assert.Equal(1, _dice.Rolls);
        Assert.NotNull(Assert.Single((await table.Round(table.Bob)).MyChecks!).Roll);
        Assert.Empty((await table.Round()).MyChecks ?? []);

        await table.ActOk(table.Bob, 2, "Mira jumps.");

        var (started, others) = await aliceStream.UntilAsync("dm_turn_started");
        while (started.Data<StartedWithChecksRow>().Round != 2)
        {
            Assert.DoesNotContain(others, e => e.Data.Contains("\"die\"", StringComparison.Ordinal));
            (started, others) = await aliceStream.UntilAsync("dm_turn_started");
        }
        Assert.DoesNotContain(others, e => e.Data.Contains("\"die\"", StringComparison.Ordinal));
        var check = Assert.Single(started.Data<StartedWithChecksRow>().Checks!);
        Assert.Equal(("Mira", "Agility", 13, new RollRow(12, 2, 14, true)), (check.CharacterName, check.Attribute, check.Difficulty, check.Roll));
        await PlayEvents.WaitUntilAsync(() => table.DmRequests.Count >= 4, "round 2's DM request");
        Assert.Contains("- Mira: Agility against difficulty 13: rolled 12, +2 = 14: success", table.DmMessages(3)[^1].Content);
    }

    [Fact]
    public async Task A_check_whose_player_holds_back_stays_unrolled_the_dm_is_told_so_and_nobody_else_can_roll_it()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply(Opening),
            Reply("The bridge sways.\n[[check: Mira | Agility | 15]]\n[[check: Corin | Cooking | 10]]"), Reply("Round two.")));
        _tables.Add(table);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, "Mira crosses.");
        await table.ActOk(table.Alice, 1, "Corin follows.");
        await table.WaitForPhaseAsync(2, "players");

        // Corin has no check of his own (it names no attribute of his sheet), and cannot roll Mira's.
        Assert.Empty((await table.Round()).MyChecks ?? []);
        var mirasCheck = Assert.Single((await table.Round(table.Bob)).MyChecks!).Id;
        Assert.Equal((HttpStatusCode.Conflict, "no_check"), await Status(Roll(table, table.Alice, 2, mirasCheck)));
        await table.ActOk(table.Alice, 2, "Corin waits.");
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn(round: 2)).StatusCode);

        await PlayEvents.WaitUntilAsync(() => table.DmRequests.Count >= 4, "round 2's DM request");
        Assert.Contains("- Mira: Agility against difficulty 15: not rolled", table.DmMessages(3)[^1].Content);
        Assert.Equal(0, _dice.Rolls);
        Assert.Equal((HttpStatusCode.Conflict, "dm_turn_started"), await Status(Roll(table, table.Bob, 2, mirasCheck)));
    }

    [Fact]
    public void The_servers_dice_are_a_cryptographically_sound_d20()
    {
        var dice = new CryptoDice();

        var rolls = Enumerable.Range(0, 2000).Select(_ => dice.D20()).ToList();

        Assert.All(rolls, r => Assert.InRange(r, 1, 20));
        Assert.Equal(20, rolls.Distinct().Count());
    }

    private static async Task<(HttpStatusCode, string)> Status(Task<HttpResponseMessage> request)
    {
        var response = await request;
        return (response.StatusCode, await response.ErrorCode());
    }
}
