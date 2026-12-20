using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record MechanicsChangeRow(long? CharacterId, string CharacterName, string Kind, int? Amount, string? Text, string? Attribute, int? Difficulty,
    int Hp, int MaxHp, bool Down, bool Dead);
public sealed record MechanicsAppliedRow(long RoundId, int Round, List<MechanicsChangeRow> Changes);

/// <summary>
/// Mechanical tags and server dice (#13, spec §4, ADR-0004, ADR-0019): the DM ends a turn with tag lines, which never reach players; they
/// apply to the character sheets once the turn is final; a check request gives its player a Roll, which the server rolls.
/// </summary>
public sealed class MechanicsTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly List<Table> _tables = [];
    private readonly TestApp _app = new();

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
        // A Down character may still act (heroic: out of action, never dead without the player's consent); the DM reads the state.
        await table.ActOk(table.Bob, 3, "Mira crawls.");
        await PlayEvents.WaitUntilAsync(() => table.DmRequests.Count >= 5, "round 3's DM request");
        var prompt = string.Join("\n", table.DmMessages(4).Select(m => m.Content));
        Assert.Contains($"HP: {hp} of 10", prompt);
        Assert.Equal(down, prompt.Contains("Status: Down", StringComparison.Ordinal));
    }
}
