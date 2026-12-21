using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record PlayerLeftRow(long UserId, string Username, bool Kicked, long? CharacterId, string? CharacterName, string? Status);
public sealed record CharacterJoinedRow(long CharacterId, string Name, string Player, int? Round);
public sealed record CharacterStatusRow(long CharacterId, string Name, string Status);
public sealed record CharacterDiedRow(long CharacterId, string Name);
public sealed record DepartedSheet(long Id, string Name, UserRef? Player, UserRef? FormerPlayer, string Status, string? Departure, bool DepartureOpen,
    bool Dead = false, bool Down = false);
public sealed record BlockedAdventure(long Id, List<UserRef> Players, List<UserRef>? Blocked);

/// <summary>
/// Leaving, kicking and joining mid-adventure (#14, spec §3 and §4, ADR-0022): a departed player loses access at once and takes their unrevealed
/// part of the round with them; their character is written out or becomes an NPC, which the DM's next turn is told; a player may join or rejoin
/// with a new character, which the DM introduces; a dead character's player builds a new one, and a Down character's player may let it die.
/// </summary>
public sealed class MembershipTests : IAsyncDisposable
{
    private const string Opening = "The tide turns.";
    private readonly List<Table> _tables = [];
    private readonly ScriptedDice _dice = new(12, 3);
    private readonly CapturedLogs _logs = new();
    private readonly TestApp _app;

    public MembershipTests() => _app = new TestApp(services: s =>
    {
        s.AddSingleton<IDice>(_dice);
        s.AddSingleton<ILoggerProvider>(_logs);
    });

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>
    /// A started adventure in round 1's player phase: bob plays Mira, carol plays Ivo. The DM answers with the bible, the opening (which may carry
    /// tag lines), then <paramref name="turns"/>.
    /// </summary>
    private async Task<(Table Table, HttpClient Carol, Me CarolMe)> Playing(string opening = Opening, string deathMode = "heroic",
        params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("SECRET-BIBLE"), Reply(opening), .. turns]), deathMode: deathMode);
        _tables.Add(table);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Ivo"));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return (table, carol, carolMe);
    }

    private static Task<HttpResponseMessage> Leave(Table table, HttpClient who) => who.PostAsync($"/api/adventures/{table.Id}/leave", null);

    private static Task<HttpResponseMessage> Kick(Table table, long userId, bool npc = false, bool block = false, HttpClient? who = null) =>
        (who ?? table.Alice).PostAsJsonAsync($"/api/adventures/{table.Id}/players/{userId}/kick", new { npc, block });

    private static Task<HttpResponseMessage> SetStatus(Table table, long characterId, string status, HttpClient? who = null) =>
        (who ?? table.Alice).PutAsJsonAsync($"/api/adventures/{table.Id}/characters/{characterId}/status", new { status });

    private static Task<HttpResponseMessage> LetDie(Table table, HttpClient who, long characterId, bool confirm = true) =>
        who.PostAsJsonAsync($"/api/adventures/{table.Id}/characters/{characterId}/die", new { confirm });

    private static async Task<DepartedSheet> Sheet(Table table, string name) =>
        (await table.Alice.GetFromJsonAsync<List<DepartedSheet>>($"/api/adventures/{table.Id}/characters"))!.Single(c => c.Name == name);

    private static async Task<string> Expect(Task<HttpResponseMessage> request, HttpStatusCode status)
    {
        var response = await request;
        Assert.Equal(status, response.StatusCode);
        return response.IsSuccessStatusCode ? "" : await response.ErrorCode();
    }

    /// <summary>Reads events until one of <paramref name="type"/> that matches <paramref name="match"/> arrives.</summary>
    private static async Task<SseEvent> Until(FeedStream stream, string type, Func<SseEvent, bool> match)
    {
        while (true)
        {
            var (next, _) = await stream.UntilAsync(type);
            if (match(next))
            {
                return next;
            }
        }
    }

    /// <summary>The whole prompt of the <paramref name="index"/>th DM request, its messages joined.</summary>
    private static string Prompt(Table table, int index) => string.Join("\n", table.DmMessages(index).Select(m => m.Content));

    /// <summary>The DM request's instruction (its last message) and system message.</summary>
    private static (string System, string Instruction) Parts(Table table, int index)
    {
        var messages = table.DmMessages(index);
        return (messages[0].Content, messages[^1].Content);
    }

    [Fact]
    public async Task A_player_who_leaves_loses_access_at_once_their_stream_closes_and_their_unrevealed_action_and_roll_are_never_revealed()
    {
        var (table, carol, _) = await Playing("The tide turns.\n[[check: Mira | Agility | 13]]", turns: Reply("The sea answers."));
        await using var hostStream = await table.Stream(table.Alice);
        await using var bobStream = await table.Stream(table.Bob);
        var check = Assert.Single((await table.Round(table.Bob)).MyChecks!);
        Assert.Equal(HttpStatusCode.OK, (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/roll", new { round = 1, check = check.Id })).StatusCode);
        await table.ActOk(table.Bob, 1, "SECRET-PLAN: Mira steals the crown.");

        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, table.Bob)).StatusCode);

        // At once, not at the next keep-alive check: the stream ends (after the events it still had), and every endpoint is 404 as for outsiders.
        Assert.True(await bobStream.DrainUntilEndAsync(TimeSpan.FromSeconds(3)));
        foreach (var url in new[] { "", "/round", "/characters", "/events" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await table.Bob.GetAsync($"/api/adventures/{table.Id}{url}")).StatusCode);
        }
        Assert.Equal("not_found", await Expect(table.Act(table.Bob, 1, "Mira comes back."), HttpStatusCode.NotFound));
        var miraId = (await Sheet(table, "Mira")).Id;
        var gone = new Func<Task<HttpResponseMessage>>[]
        {
            () => table.Bob.GetAsync($"/api/adventures/{table.Id}/usage"),
            () => table.Bob.GetAsync($"/api/adventures/{table.Id}/bible"),
            () => table.Bob.GetAsync($"/api/adventures/{table.Id}/rounds/0/condensed"),
            () => table.Bob.GetAsync($"/api/adventures/{table.Id}/characters/{miraId}"),
            () => table.Bob.PutAsJsonAsync($"/api/adventures/{table.Id}/characters/{miraId}", CharacterApi.Mira()),
            () => table.Bob.PutAsJsonAsync($"/api/adventures/{table.Id}/action/condensed", new { round = 1, text = "Short." }),
            () => table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/roll", new { round = 1, check = check.Id }),
            () => table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "Hello?" }),
            () => SetStatus(table, miraId, "npc", table.Bob),
            () => LetDie(table, table.Bob, miraId),
            () => Leave(table, table.Bob),
        };
        foreach (var call in gone)
        {
            Assert.Equal("not_found", await Expect(call(), HttpStatusCode.NotFound));
        }
        await using (var reconnect = await FeedStream.OpenAsync(table.Bob, table.Id, lastEventId: "1"))
        {
            Assert.Equal(HttpStatusCode.NotFound, reconnect.StatusCode);
        }
        Assert.DoesNotContain(await table.Bob.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures") ?? [], a => a.Id == table.Id);
        var (left, _) = await hostStream.UntilAsync("player_left");
        Assert.Equal(new PlayerLeftRow(table.BobMe.Id, "bob", false, (await Sheet(table, "Mira")).Id, "Mira", "written_out"), left.Data<PlayerLeftRow>());
        var mira = await Sheet(table, "Mira");
        Assert.Equal((null, "bob", "written_out", "left"), (mira.Player, mira.FormerPlayer?.Username, mira.Status, mira.Departure));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM rolls"));

        // The round no longer waits for Mira: Ivo's action starts the turn, and Mira's action and roll appear nowhere.
        await table.ActOk(carol, 1, "Ivo watches the water.");
        var (started, _) = await hostStream.UntilAsync("dm_turn_started");
        Assert.Equal(["Ivo"], started.Data<DmTurnStartedRow>().Actions.Select(a => a.CharacterName));
        Assert.DoesNotContain("SECRET-PLAN", started.Data);
        Assert.DoesNotContain("\"roll\"", started.Data);
        await table.WaitForPhaseAsync(2, "players");
        Assert.DoesNotContain("SECRET-PLAN", Prompt(table, 2));
        Assert.DoesNotContain("Agility against difficulty 13", Prompt(table, 2));
        // Nor does the Archivist (#17), which reads a round's full actions once its DM turn is final: round 1's has only Ivo's.
        await table.ActOk(carol, 2, "Ivo dives.");
        await table.Admin.WaitForArchivedAsync(table.Id, 1);
        var archived = table.Llm.ArchivistRequests.Select(MemoryApi.UserOf).ToList();
        Assert.Contains(archived, text => text.Contains("Ivo watches the water.", StringComparison.Ordinal));
        Assert.DoesNotContain(archived, text => text.Contains("SECRET-PLAN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task When_the_leaver_was_the_last_to_act_the_turn_starts_by_itself_and_the_host_may_not_leave_but_finish()
    {
        var (table, carol, _) = await Playing(turns: Reply("The sea answers."));
        await using var stream = await table.Stream(table.Alice);
        await table.ActOk(carol, 1, "Ivo watches the water.");

        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, table.Bob)).StatusCode);

        var (started, _) = await stream.UntilAsync("dm_turn_started");
        Assert.Equal((1, false), (started.Data<DmTurnStartedRow>().Round, started.Data<DmTurnStartedRow>().Forced));
        Assert.Equal("host_cannot_leave", await Expect(Leave(table, table.Alice), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Only_the_host_kicks_never_themself_and_only_players_and_a_finished_adventure_takes_no_leaving()
    {
        var (table, carol, carolMe) = await Playing();
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");

        Assert.Equal("not_host", await Expect(Kick(table, carolMe.Id, who: table.Bob), HttpStatusCode.Forbidden));
        Assert.Equal("not_found", await Expect(Kick(table, carolMe.Id, who: dave), HttpStatusCode.NotFound));
        Assert.Equal("not_found", await Expect(Leave(table, dave), HttpStatusCode.NotFound));
        Assert.Equal("cannot_kick_host", await Expect(Kick(table, table.AliceMe.Id), HttpStatusCode.Conflict));
        Assert.Equal("not_found", await Expect(Kick(table, daveMe.Id), HttpStatusCode.NotFound));
        // A user who only asked to join is rejected, not kicked.
        (await dave.PostAsJsonAsync("/api/adventures/join", new { code = (await table.Alice.GetAdventure(table.Id)).InviteCode })).EnsureSuccessStatusCode();
        Assert.Equal("not_found", await Expect(Kick(table, daveMe.Id), HttpStatusCode.NotFound));

        // Without a body a kick writes the character out and blocks nobody.
        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.PostAsync($"/api/adventures/{table.Id}/players/{carolMe.Id}/kick", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await carol.GetAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Equal(("written_out", "kicked"), ((await Sheet(table, "Ivo")).Status, (await Sheet(table, "Ivo")).Departure));
        Assert.Empty((await table.Alice.GetFromJsonAsync<BlockedAdventure>($"/api/adventures/{table.Id}"))!.Blocked!);
        Assert.Equal("not_found", await Expect(Kick(table, carolMe.Id), HttpStatusCode.NotFound));

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        Assert.Equal("adventure_finished", await Expect(Leave(table, table.Bob), HttpStatusCode.Conflict));
        Assert.Equal("adventure_finished", await Expect(Kick(table, table.BobMe.Id), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_kicked_player_kept_as_an_npc_and_a_written_out_one_reach_the_next_prompt_as_such_and_only_once()
    {
        var (table, carol, carolMe) = await Playing(turns: [Reply("The sea answers."), Reply("Calm.")]);
        var corin = await table.HostPlaysAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, carolMe.Id, npc: true)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, table.Bob)).StatusCode);
        var ivo = await Sheet(table, "Ivo");
        Assert.Equal(("npc", "kicked", "carol"), (ivo.Status, ivo.Departure, ivo.FormerPlayer?.Username));
        Assert.Equal(HttpStatusCode.NotFound, (await carol.GetAsync($"/api/adventures/{table.Id}/round")).StatusCode);

        await table.ActOk(table.Alice, 1, "Corin rows on.");
        await table.WaitForPhaseAsync(2, "players");

        var (system, instruction) = Parts(table, 2);
        Assert.Contains("Mira has left the group", instruction);
        Assert.Contains("Ivo is no longer a player character", instruction);
        // Ivo is an NPC now: listed among the NPCs with its sheet, no longer among the player characters or in the state block.
        var players = system[system.IndexOf("<character-sheets>\n", StringComparison.Ordinal)..system.IndexOf("\n</character-sheets>", StringComparison.Ordinal)];
        Assert.Contains("### Corin", players);
        Assert.DoesNotContain("Ivo", players);
        Assert.DoesNotContain("Mira", players);
        Assert.Contains("<npc-sheets>\n### Ivo\nConcept: Exiled cartographer", system);
        Assert.DoesNotContain("- Ivo: HP", instruction);

        await table.ActOk(table.Alice, 2, "Corin rests.");
        await table.WaitForPhaseAsync(3, "players");
        var (laterSystem, laterInstruction) = Parts(table, 3);
        Assert.DoesNotContain("has left the group", laterInstruction);
        Assert.DoesNotContain("no longer a player character", laterInstruction);
        Assert.Contains("### Ivo", laterSystem);
        Assert.Equal(corin.Id, (await table.Round()).MyCharacterId);
    }

    [Fact]
    public async Task The_host_switches_a_leavers_character_between_written_out_and_npc_until_the_next_dm_turn_starts()
    {
        var (table, carol, _) = await Playing(turns: [Reply("The sea answers."), Reply("Calm.")]);
        await using var stream = await table.Stream(table.Bob);
        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, carol)).StatusCode);
        var ivo = await Sheet(table, "Ivo");
        Assert.Equal(("written_out", true), (ivo.Status, ivo.DepartureOpen));

        Assert.Equal("not_host", await Expect(SetStatus(table, ivo.Id, "npc", table.Bob), HttpStatusCode.Forbidden));
        Assert.Equal("invalid_character_status", await Expect(SetStatus(table, ivo.Id, "playing"), HttpStatusCode.BadRequest));
        Assert.Equal("not_departed", await Expect(SetStatus(table, (await Sheet(table, "Mira")).Id, "npc"), HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.OK, (await SetStatus(table, ivo.Id, "npc")).StatusCode);
        var (changed, _) = await stream.UntilAsync("character_status");
        Assert.Equal(new CharacterStatusRow(ivo.Id, "Ivo", "npc"), changed.Data<CharacterStatusRow>());

        await table.ActOk(table.Bob, 1, "Mira rows on.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Contains("Ivo is no longer a player character", Parts(table, 2).Instruction);
        Assert.False((await Sheet(table, "Ivo")).DepartureOpen);
        Assert.Equal("departure_settled", await Expect(SetStatus(table, ivo.Id, "written_out"), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_kicked_and_blocked_player_cannot_ask_again_until_the_host_clears_it_then_rejoins_with_a_new_character()
    {
        var (table, carol, carolMe) = await Playing(turns: [Reply("The sea answers."), Reply("Calm.")]);
        var code = (await table.Alice.GetAdventure(table.Id)).InviteCode;
        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, carolMe.Id, block: true)).StatusCode);
        Assert.Equal([new UserRef(carolMe.Id, "carol")], (await table.Alice.GetFromJsonAsync<BlockedAdventure>($"/api/adventures/{table.Id}"))!.Blocked);
        Assert.Null((await table.Bob.GetFromJsonAsync<BlockedAdventure>($"/api/adventures/{table.Id}"))!.Blocked);

        Assert.Equal("join_blocked", await Expect(carol.PostAsJsonAsync("/api/adventures/join", new { code }), HttpStatusCode.Forbidden));
        Assert.Equal("not_host", await Expect(table.Bob.DeleteAsync($"/api/adventures/{table.Id}/blocks/{carolMe.Id}"), HttpStatusCode.Forbidden));
        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}/blocks/{carolMe.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}/blocks/{carolMe.Id}")).StatusCode);

        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        // Names stay unique, the written-out Ivo's too; a new name builds a new character, which joins mid-round.
        Assert.Equal("character_name_taken", await Expect(carol.CreateCharacter(table.Id, CharacterApi.Mira("Ivo")), HttpStatusCode.Conflict));
        var vera = await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Vera"));
        Assert.Equal("carol", vera.Player!.Username);
        Assert.Equal("written_out", (await Sheet(table, "Ivo")).Status);
        Assert.Equal(vera.Id, (await table.Round(carol)).MyCharacterId);
    }

    [Fact]
    public async Task A_player_who_left_may_ask_again_and_max_players_counts_only_current_players()
    {
        var (table, carol, _) = await Playing();
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");
        var adventure = await table.Alice.GetAdventure(table.Id);
        // Max players is fixed after Setup: 4 with bob and carol in, so fill it with dave and erin.
        await dave.JoinOk(table.Alice, adventure, daveMe);
        var (erin, erinMe) = await _app.ActiveUser(table.Admin, "erin");
        await erin.JoinOk(table.Alice, adventure, erinMe);
        var (frank, frankMe) = await _app.ActiveUser(table.Admin, "frank");
        Assert.Equal("adventure_full", await Expect(frank.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode }), HttpStatusCode.Conflict));

        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, carol)).StatusCode);

        Assert.Equal(3, (await table.Alice.GetAdventure(table.Id)).Players.Count);
        await frank.JoinOk(table.Alice, adventure, frankMe);
        Assert.Equal("adventure_full", await Expect(carol.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode }), HttpStatusCode.Conflict));
        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, dave)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await carol.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode })).StatusCode);
    }

    [Fact]
    public async Task A_character_built_mid_round_acts_in_it_the_round_waits_for_it_and_the_dm_introduces_it_once()
    {
        var (table, _, _) = await Playing(turns: [Reply("The sea answers."), Reply("Calm.")]);
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");
        await using var stream = await table.Stream(table.Alice);
        await dave.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), daveMe);
        // The stream replays the feed from its start, bob's and carol's joining included.
        await Until(stream, "player_joined", e => e.Data.Contains("\"dave\"", StringComparison.Ordinal));

        var kael = await dave.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));

        var built = await Until(stream, "character_joined", e => e.Data<CharacterJoinedRow>().Name == "Kael");
        Assert.Equal(new CharacterJoinedRow(kael.Id, "Kael", "dave", 1), built.Data<CharacterJoinedRow>());
        await table.ActOk(table.Bob, 1, "Mira rows on.");
        Assert.Contains((await table.Round()).Characters, c => c.Name == "Kael" && !c.Acted);
        Assert.Equal("players", (await table.Round()).Phase);
        await table.ForceTurn();
        await table.WaitForPhaseAsync(2, "players");
        var (system, instruction) = Parts(table, 2);
        Assert.Contains("Kael joins the group", instruction);
        Assert.Contains("### Kael", system);
        Assert.Contains("- Kael: HP 10 of 10", instruction);

        await table.ActOk(dave, 2, "Kael introduces himself.");
        await table.ForceTurn(round: 2);
        await table.WaitForPhaseAsync(3, "players");
        Assert.DoesNotContain("joins the group", Parts(table, 3).Instruction);
    }

    [Fact]
    public async Task A_dead_characters_player_builds_a_new_one_the_dead_one_is_written_out_and_the_dm_is_told_both()
    {
        var (table, carol, _) = await Playing(deathMode: "deadly", turns: [Reply("A wave.\n[[hp: Mira | -10]]"), Reply("Silence."), Reply("Calm.")]);
        await table.ActOk(table.Bob, 1, "Mira swims.");
        await table.ActOk(carol, 1, "Ivo swims.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(carol, 2, "Ivo searches.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM characters WHERE name = 'Mira' AND dead = 1") == 1, "Mira's death");
        Assert.Equal("character_exists", await Expect(carol.CreateCharacter(table.Id, CharacterApi.Mira("Nobody")), HttpStatusCode.Conflict));

        // Ivo had acted and dead Mira is not waited for: round 2's turn started by itself. Nell joins in round 3.
        await table.WaitForPhaseAsync(3, "players");

        var nell = await table.Bob.CreateCharacterOk(table.Id, CharacterApi.Mira("Nell"));

        var mira = await Sheet(table, "Mira");
        Assert.Equal((null, "bob", "written_out", "dead", true), (mira.Player, mira.FormerPlayer?.Username, mira.Status, mira.Departure, mira.Dead));
        Assert.Equal(nell.Id, (await table.Round(table.Bob)).MyCharacterId);
        Assert.False((await table.Round(table.Bob)).MyCharacterDead);
        // Nell may act in round 3, and the round waits for her.
        await table.ActOk(carol, 3, "Ivo waves.");
        Assert.Equal("players", (await table.Round()).Phase);
        await table.ActOk(table.Bob, 3, "Nell climbs aboard.");
        await table.WaitForPhaseAsync(4, "players");
        var (system, instruction) = Parts(table, 4);
        Assert.Contains("Mira is dead and leaves the story", instruction);
        Assert.Contains("Nell joins the group", instruction);
        Assert.DoesNotContain("Mira", system[system.IndexOf("<character-sheets>\n", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task Only_a_down_characters_own_player_may_let_it_die_with_confirmation_then_the_dm_narrates_it_and_a_new_one_may_be_built()
    {
        var (table, carol, _) = await Playing(turns: [Reply("A wave.\n[[hp: Mira | -10]]"), Reply("Silence."), Reply("Calm.")]);
        var miraId = (await Sheet(table, "Mira")).Id;
        Assert.Equal("character_not_down", await Expect(LetDie(table, table.Bob, miraId), HttpStatusCode.Conflict));
        await table.ActOk(table.Bob, 1, "Mira swims.");
        await table.ActOk(carol, 1, "Ivo swims.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(carol, 2, "Ivo searches.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM characters WHERE name = 'Mira' AND hp = 0") == 1, "Mira going Down");
        Assert.True((await Sheet(table, "Mira")).Down);
        // Heroic: a Down character is never dead without its player's consent, and dying needs no new character.
        Assert.Equal("character_exists", await Expect(table.Bob.CreateCharacter(table.Id, CharacterApi.Mira("Nell")), HttpStatusCode.Conflict));
        await using var stream = await table.Stream(table.Alice);

        Assert.Equal("not_your_character", await Expect(LetDie(table, table.Alice, miraId), HttpStatusCode.Forbidden));
        Assert.Equal("not_your_character", await Expect(LetDie(table, carol, miraId), HttpStatusCode.Forbidden));
        Assert.Equal("confirmation_required", await Expect(LetDie(table, table.Bob, miraId, confirm: false), HttpStatusCode.BadRequest));
        Assert.Equal("confirmation_required", await Expect(table.Bob.PostAsync($"/api/adventures/{table.Id}/characters/{miraId}/die", null),
            HttpStatusCode.BadRequest));
        Assert.Equal(HttpStatusCode.OK, (await LetDie(table, table.Bob, miraId)).StatusCode);

        var (died, _) = await stream.UntilAsync("character_died");
        Assert.Equal(new CharacterDiedRow(miraId, "Mira"), died.Data<CharacterDiedRow>());
        var mira = await Sheet(table, "Mira");
        Assert.Equal((true, false, "playing"), (mira.Dead, mira.Down, mira.Status));
        Assert.True((await table.Round(table.Bob)).MyCharacterDead);
        Assert.Equal("character_not_down", await Expect(LetDie(table, table.Bob, miraId), HttpStatusCode.Conflict));
        // The round no longer waited for Mira anyway (Down): carol's action started round 2's turn, so the death is told in round 3's.
        await table.WaitForPhaseAsync(3, "players");
        Assert.DoesNotContain("agreed to", Parts(table, 3).Instruction);
        await table.ActOk(carol, 3, "Ivo mourns.");
        await table.WaitForPhaseAsync(4, "players");
        Assert.Contains("Mira's player has agreed to Mira's death", Parts(table, 4).Instruction);
        Assert.Equal(HttpStatusCode.Created, (await table.Bob.CreateCharacter(table.Id, CharacterApi.Mira("Nell"))).StatusCode);
    }

    [Fact]
    public async Task A_deleted_users_character_is_written_out_like_a_leavers_the_dm_is_told_and_the_host_may_keep_it_as_an_npc()
    {
        var (table, _, carolMe) = await Playing(turns: [Reply("The sea answers."), Reply("Calm.")]);

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{carolMe.Id}")).StatusCode);

        var ivo = await Sheet(table, "Ivo");
        Assert.Equal((null, null, "written_out", "deleted", true), (ivo.Player, ivo.FormerPlayer, ivo.Status, ivo.Departure, ivo.DepartureOpen));
        await table.ActOk(table.Bob, 1, "Mira rows on.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.Contains("Ivo has left the group", Parts(table, 2).Instruction);
    }

    [Fact]
    public async Task A_player_kicked_in_setup_as_an_npc_is_an_npc_in_the_opening_which_is_told_no_changes()
    {
        var table = await Table.CreateAsync(_app, Sequence(Reply("SECRET-BIBLE"), Reply(Opening)));
        _tables.Add(table);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Ivo"));

        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, carolMe.Id, npc: true)).StatusCode);
        Assert.True((await Sheet(table, "Ivo")).DepartureOpen);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");

        var opening = table.DmMessages(1)[0].Content;
        Assert.Contains("<npc-sheets>\n### Ivo", opening);
        Assert.DoesNotContain("### Ivo\nConcept: Exiled cartographer\nAttributes", opening);
        Assert.DoesNotContain("Changes at the table", Prompt(table, 1));
        Assert.False((await Sheet(table, "Ivo")).DepartureOpen);
    }

    [Fact]
    public async Task When_the_last_player_to_act_leaves_while_paused_the_turn_starts_on_resume()
    {
        var (table, carol, _) = await Playing(turns: Reply("The sea answers."));
        await table.ActOk(carol, 1, "Ivo watches the water.");
        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, table.Bob)).StatusCode);
        Assert.Equal("players", (await table.Round()).Phase);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("resume")).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
    }

    /// <summary>A start whose campaign bible waits for <paramref name="gate"/>, then fails twice (the call and its automatic retry), so the adventure returns to Setup.</summary>
    private static Func<HttpContext, Task> FailedStartThen(Task gate, params Func<HttpContext, Task>[] after) =>
        Sequence([async context => { await gate; await HttpError(500, "{}")(context); }, HttpError(500, "{}"), .. after]);

    [Fact]
    public async Task Cast_changes_during_a_start_that_fails_belong_to_the_next_opening_and_round_one_is_not_told_them_again()
    {
        var gate = new TaskCompletionSource();
        var table = await Table.CreateAsync(_app, FailedStartThen(gate.Task, Reply("SECRET-BIBLE"), Reply(Opening), Reply("The sea answers.")));
        _tables.Add(table);
        var adventure = await table.Alice.GetAdventure(table.Id);
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, adventure, carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Ivo"));
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");
        await dave.JoinOk(table.Alice, adventure, daveMe);
        await table.StartOk();

        // While the bible is being written: dave builds Kael, and carol leaves.
        await dave.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));
        Assert.Equal(HttpStatusCode.NoContent, (await Leave(table, carol)).StatusCode);
        gate.SetResult();
        Assert.Equal("setup", (await table.WaitForOpeningAsync()).State);

        // Back in Setup the host may still keep Ivo as an NPC; the next opening shows Kael and the NPC, and round 1 is told nothing.
        Assert.True((await Sheet(table, "Ivo")).DepartureOpen);
        Assert.Equal(HttpStatusCode.OK, (await SetStatus(table, (await Sheet(table, "Ivo")).Id, "npc")).StatusCode);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        var opening = table.DmMessages(3)[0].Content;
        Assert.Contains("### Kael", opening);
        Assert.Contains("<npc-sheets>\n### Ivo", opening);
        await table.ActOk(table.Bob, 1, "Mira rows.");
        await table.ActOk(dave, 1, "Kael rows.");
        await table.WaitForPhaseAsync(2, "players");
        Assert.DoesNotContain("Changes at the table", Parts(table, 4).Instruction);
    }

    [Fact]
    public async Task A_dead_character_whose_player_is_kicked_is_written_out_for_good_and_offers_no_npc_switch()
    {
        var (table, carol, carolMe) = await Playing(turns: [Reply("A wave.\n[[hp: Ivo | -10]]"), Reply("Silence."), Reply("Calm.")]);
        await table.ActOk(table.Bob, 1, "Mira swims.");
        await table.ActOk(carol, 1, "Ivo swims.");
        await table.WaitForPhaseAsync(2, "players");
        await table.ActOk(table.Bob, 2, "Mira searches.");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM characters WHERE name = 'Ivo' AND hp = 0") == 1, "Ivo going Down");
        Assert.Equal(HttpStatusCode.OK, (await LetDie(table, carol, (await Sheet(table, "Ivo")).Id)).StatusCode);
        await table.WaitForPhaseAsync(3, "players");
        await table.ActOk(table.Bob, 3, "Mira mourns.");
        await table.WaitForPhaseAsync(4, "players");
        Assert.Contains("Ivo's player has agreed to Ivo's death", Parts(table, 4).Instruction);

        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, carolMe.Id, npc: true)).StatusCode);

        var ivo = await Sheet(table, "Ivo");
        Assert.Equal(("written_out", "kicked", true, false), (ivo.Status, ivo.Departure, ivo.Dead, ivo.DepartureOpen));
        Assert.Equal("not_departed", await Expect(SetStatus(table, ivo.Id, "npc"), HttpStatusCode.Conflict));
        await table.ActOk(table.Bob, 4, "Mira walks on.");
        await table.WaitForPhaseAsync(5, "players");
        var instruction = Parts(table, 5).Instruction;
        Assert.Contains("Ivo is dead, and nobody plays Ivo any more", instruction);
        Assert.DoesNotContain("goes on with a new character", instruction);
    }

    [Fact]
    public async Task A_character_that_joins_and_becomes_an_npc_in_the_same_round_is_introduced_as_an_npc()
    {
        var (table, carol, _) = await Playing(turns: Reply("The sea answers."));
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");
        await dave.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), daveMe);
        await dave.CreateCharacterOk(table.Id, CharacterApi.Mira("Kael"));
        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, daveMe.Id, npc: true)).StatusCode);

        await table.ActOk(table.Bob, 1, "Mira rows.");
        await table.ActOk(carol, 1, "Ivo rows.");
        await table.WaitForPhaseAsync(2, "players");

        var instruction = Parts(table, 2).Instruction;
        Assert.Contains("Kael joins the story as a non-player character", instruction);
        Assert.DoesNotContain("Kael is no longer a player character", instruction);
        Assert.DoesNotContain("Kael joins the group", instruction);
    }

    [Fact]
    public async Task A_kicked_stream_still_replaying_a_long_feed_stops_and_gets_nothing_committed_after_the_kick()
    {
        var (table, _, _) = await Playing();
        // A long feed of big events: bob's replay pages through it slowly, as over a slow link, while he reads nothing.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 600)
                INSERT INTO feed_events (adventure_id, type, data, created_at)
                SELECT $id, 'filler', '{"pad":"' || printf('%.20000c', 'x') || '"}', '2026-12-20T00:00:00Z' FROM n
                """;
            insert.Parameters.AddWithValue("$id", table.Id);
            insert.ExecuteNonQuery();
        }
        await using var bobStream = await table.Stream(table.Bob);
        Assert.NotNull(await bobStream.NextAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await Kick(table, table.BobMe.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "AFTER-KICK" })).StatusCode);

        var received = new List<SseEvent>();
        for (var next = await bobStream.NextAsync(TimeSpan.FromSeconds(20)); next is not null; next = await bobStream.NextAsync(TimeSpan.FromSeconds(20)))
        {
            received.Add(next);
        }
        Assert.DoesNotContain(received, e => e.Type is "ooc" or "player_left");
        Assert.True(received.Count < 600, $"the replay went on after the kick ({received.Count} events)");
    }

    [Fact]
    public async Task Deleting_a_user_is_like_leaving_in_an_adventure_under_way_and_quietly_writes_out_their_character_in_a_finished_one()
    {
        var (table, carol, carolMe) = await Playing(turns: Reply("The sea answers."));
        var finished = await table.Alice.CreateAdventureOk("Long Ago");
        await carol.JoinOk(table.Alice, finished, carolMe);
        await carol.CreateCharacterOk(finished.Id, CharacterApi.Mira("Ivo"));
        _app.SetState(finished.Id, "finished");
        await using var hostStream = await table.Stream(table.Alice);
        await using var carolStream = await table.Stream(carol);
        await table.ActOk(table.Bob, 1, "Mira rows.");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{carolMe.Id}")).StatusCode);

        // At once: carol's stream ends, everyone is told, and the round, which waited only for Ivo, starts.
        Assert.True(await carolStream.DrainUntilEndAsync(TimeSpan.FromSeconds(3)));
        var (left, _) = await hostStream.UntilAsync("player_left");
        var payload = left.Data<PlayerLeftRow>();
        Assert.Equal(("carol", false, "Ivo", "written_out"), (payload.Username, payload.Kicked, payload.CharacterName, payload.Status));
        Assert.Contains("\"deleted\":true", left.Data);
        await hostStream.UntilAsync("dm_turn_started");
        Assert.Equal(("written_out", "deleted"), ((await Sheet(table, "Ivo")).Status, (await Sheet(table, "Ivo")).Departure));
        // The finished adventure's story is over: its character is written out as deleted, as migration 0015 did for older rows, but no DM turn
        // is told (no left_round) and its feed gets nothing.
        Assert.Equal(1, _app.Scalar(
            "SELECT COUNT(*) FROM characters WHERE adventure_id = $id AND user_id IS NULL AND status = 'written_out' AND departure = 'deleted' AND left_round IS NULL",
            finished.Id));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE adventure_id = $id AND type = 'player_left'", finished.Id));
    }

    [Fact]
    public async Task Deleting_a_user_finishes_their_leaving_everywhere_even_when_a_follow_up_in_one_adventure_fails()
    {
        var (table, carol, carolMe) = await Playing(turns: Reply("The sea answers."));
        var second = await table.Alice.CreateAdventureOk("Second");
        await carol.JoinOk(table.Alice, second, carolMe);
        await carol.CreateCharacterOk(second.Id, CharacterApi.Mira("Ivo"));
        // Telling the first adventure fails after the deletion committed (a disk error, say); its message must not reach the log.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TRIGGER test_player_left_fails BEFORE INSERT ON feed_events
                WHEN NEW.adventure_id = {table.Id} AND NEW.type = 'player_left'
                BEGIN SELECT RAISE(ABORT, 'SECRET-DISK-TROUBLE'); END;
                """;
            command.ExecuteNonQuery();
        }
        await using var hostStream = await table.Stream(table.Alice);
        await using var carolStream = await table.Stream(carol);
        await table.ActOk(table.Bob, 1, "Mira rows.");

        var deleted = await table.Admin.DeleteAsync($"/api/admin/users/{carolMe.Id}");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        // In the first adventure the other follow-ups still ran: carol's stream ends, and the round, which waited only for Ivo, starts.
        Assert.True(await carolStream.DrainUntilEndAsync(TimeSpan.FromSeconds(3)));
        await hostStream.UntilAsync("dm_turn_started");
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE adventure_id = $id AND type = 'player_left'", table.Id));
        // The second adventure is told as usual.
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM feed_events WHERE adventure_id = $id AND type = 'player_left'", second.Id));
        Assert.Contains(_logs.Messages, m => m.Contains("SqliteException", StringComparison.Ordinal) && m.Contains($"adventure {table.Id}", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs.Messages, m => m.Contains("SECRET-DISK-TROUBLE", StringComparison.Ordinal));
    }
}
