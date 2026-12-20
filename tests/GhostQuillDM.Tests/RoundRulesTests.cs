using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The edges of the round loop (#9, ADR-0015): forcing names its round, a failure after the turn started never leaves it pending, the
/// host can replace a deleted provider, the cap counts characters, and players coming, going or finishing mid-round break nothing.
/// </summary>
public sealed class RoundRulesTests : IAsyncDisposable
{
    private readonly TestApp _app = new();
    private readonly List<Table> _tables = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var table in _tables)
        {
            await table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>A started adventure in round 1's player phase: bob plays Mira, alice hosts and plays Corin.</summary>
    private async Task<Table> Playing(params Func<HttpContext, Task>[] turns)
    {
        var table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply("The opening."), .. turns]));
        _tables.Add(table);
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static async Task Refused(Task<HttpResponseMessage> request, HttpStatusCode status, string code)
    {
        var response = await request;
        Assert.Equal((status, code), (response.StatusCode, await response.ErrorCode()));
    }

    private async Task<(HttpClient Client, Me Me)> JoinAsync(Table table, string name, bool withCharacter = true)
    {
        var (client, me) = await _app.ActiveUser(table.Admin, name);
        await client.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), me);
        if (withCharacter)
        {
            await client.CreateCharacterOk(table.Id, CharacterApi.Mira(name));
        }
        return (client, me);
    }

    [Fact]
    public async Task Forcing_names_its_round_so_a_stale_page_cannot_start_a_round_nobody_could_act_in_yet()
    {
        var table = await Playing(Reply("Round one."));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.ActOk(table.Alice, 1, "Corin acts.");
        await table.WaitForPhaseAsync(2, "players");

        await Refused(table.ForceTurn(round: 1), HttpStatusCode.Conflict, "dm_turn_started");
        await Refused(table.ForceTurn(round: 3), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.ForceTurn(round: null), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.ForceTurn(round: 99_999_999_999), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Alice.PostAsync($"/api/adventures/{table.Id}/turn", null), HttpStatusCode.BadRequest, "invalid_round");
        await Refused(table.Act(table.Bob, 99_999_999_999, "Far ahead."), HttpStatusCode.BadRequest, "invalid_round");

        var view = await table.Round();
        Assert.Equal((2, "players"), (view.Round, view.Phase));
        Assert.Equal(1, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 1"));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.number = 2"));
    }

    [Fact]
    public async Task A_failure_after_the_turn_started_records_the_attempt_as_failed_and_the_host_can_start_it_again()
    {
        var table = await Playing(Reply("After the repair."));
        await using var bob = await table.Stream(table.Bob);
        await table.ActOk(table.Bob, 1, "Mira acts.");
        // Break what the command reads after it committed the attempt: the provider's context size.
        _app.Scalar("ALTER TABLE providers RENAME COLUMN context_size TO broken; SELECT 0");

        // The error goes on to the caller (a 500 in production; the test server hands over the exception itself).
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => table.ForceTurn());

        var (failed, _) = await bob.UntilAsync("dm_turn_failed");
        Assert.Equal((1, 1, "server_error"), (failed.Data<DmTurnFailedRow>().Round, failed.Data<DmTurnFailedRow>().Attempt, failed.Data<DmTurnFailedRow>().Error));
        Assert.Equal(0, _app.Scalar("SELECT COUNT(*) FROM dm_turns WHERE status = 'pending'"));
        Assert.Equal(2, table.Llm.Requests.Count);

        _app.Scalar("ALTER TABLE providers RENAME COLUMN broken TO context_size; SELECT 0");
        Assert.Equal("failed", (await table.Round()).Phase);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((1, 2, "After the repair."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
    }

    [Fact]
    public async Task The_host_can_change_the_provider_after_the_start_so_an_adventure_whose_provider_was_deleted_goes_on()
    {
        var table = await Playing();
        await using var other = await FakeLlmServer.StartAsync(Reply("The new provider speaks."));
        var created = await table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "other", baseUrl = other.BaseUrl, narrationModel = "fake-7b" });
        var otherId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/providers/{table.ProviderId}")).StatusCode);
        await table.ActOk(table.Bob, 1, "Mira acts.");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        Assert.Equal("no_provider", (await table.WaitForPhaseAsync(1, "failed")).Error);

        await Refused(table.Bob.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = otherId }), HttpStatusCode.Forbidden, "not_host");
        await Refused(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = 999 }), HttpStatusCode.BadRequest,
            "unknown_provider");
        await Refused(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new Dictionary<string, object?> { ["providerId"] = null }), HttpStatusCode.BadRequest,
            "unknown_provider");
        // The other settings stay fixed after the start.
        await Refused(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}", new
        {
            title = "Changed", providerId = otherId, deathMode = "heroic", attributes = new[] { "Strength" }, attributeMin = -2, attributeMax = 3,
            maxPlayers = 4, maxHp = 10,
        }), HttpStatusCode.Conflict, "not_in_setup");
        var changed = await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = otherId });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(otherId, (await changed.Content.ReadFromJsonAsync<AdventureView>())!.ProviderId);

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Single(other.Requests);

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);
        await Refused(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/provider", new { providerId = otherId }), HttpStatusCode.Conflict,
            "adventure_finished");
    }

    [Fact]
    public async Task A_huge_campaign_bible_is_cut_in_the_prompt_and_the_turn_still_reads_every_action()
    {
        var table = await Playing(Reply("The bible was long."));
        var bible = "BIBLE-START " + new string('b', 19_970) + " BIBLE-END";
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = bible })).StatusCode);
        await PlayerPhaseTests.SetContextSize(table, 4096);
        await table.ActOk(table.Bob, 1, "Mira draws her sword.");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        await table.WaitForPhaseAsync(2, "players");

        PlayerPhaseTests.AssertFits(table, 2, 4096);
        var messages = table.Messages(2);
        Assert.Contains("BIBLE-START", messages[0].Content);
        Assert.DoesNotContain("BIBLE-END", messages[0].Content);
        Assert.Contains("Mira draws her sword.", messages[^1].Content);
        Assert.Equal("The opening.", messages[^2].Content);
        // The bible itself stays whole.
        Assert.Equal(bible, (await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible"))!.Text);
    }

    [Fact]
    public async Task A_context_too_small_for_a_usable_prompt_fails_the_turn_before_any_call_and_a_bigger_one_lets_it_go_on()
    {
        var table = await Playing(Reply("Room at last."));
        await using var bob = await table.Stream(table.Bob);
        await PlayerPhaseTests.SetContextSize(table, 1024);
        Assert.Null((await table.Round(table.Bob)).ActionReadLimit);
        await table.ActOk(table.Bob, 1, "Mira acts.");

        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);

        var (failed, _) = await bob.UntilAsync("dm_turn_failed");
        Assert.Equal("context_too_small", failed.Data<DmTurnFailedRow>().Error);
        Assert.Equal(("failed", "context_too_small"), ((await table.Round()).Phase, (await table.Round()).Error));
        Assert.Equal(2, table.Llm.Requests.Count);

        await PlayerPhaseTests.SetContextSize(table, 8192);
        Assert.Equal(HttpStatusCode.OK, (await table.ForceTurn()).StatusCode);
        var (turn, _) = await bob.UntilAsync("dm_turn");
        Assert.Equal((1, 2, "Room at last."), (turn.Data<DmTurnRow>().Round, turn.Data<DmTurnRow>().Attempt, turn.Data<DmTurnRow>().Text));
    }

    [Fact]
    public async Task The_read_limit_players_see_says_nothing_about_the_secret_bible()
    {
        var table = await Playing();
        var before = (await table.Round(table.Bob)).ActionReadLimit;

        Assert.Equal(HttpStatusCode.OK, (await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = new string('x', 9000) })).StatusCode);
        var after = (await table.Round(table.Bob)).ActionReadLimit;

        Assert.NotNull(before);
        Assert.Equal(before, after);
        Assert.Equal(0, before % 100);
    }

    [Fact]
    public async Task The_safety_cap_counts_unicode_code_points_so_an_emoji_counts_once()
    {
        var table = await Playing();
        Assert.Equal(HttpStatusCode.OK, (await table.Admin.PutAsJsonAsync("/api/admin/settings", new { actionMaxLength = 1000 })).StatusCode);
        var emoji = string.Concat(Enumerable.Repeat("😀", 1000));
        var combining = string.Concat(Enumerable.Repeat("e\u0301", 500));

        Assert.Equal(2000, emoji.Length);
        await table.ActOk(table.Bob, 1, emoji);
        await Refused(table.Act(table.Bob, 1, emoji + "😀"), HttpStatusCode.BadRequest, "action_too_long");
        // A combining accent is a code point of its own: 500 accented letters are 1,000 characters.
        await table.ActOk(table.Bob, 1, combining);
        await Refused(table.Act(table.Bob, 1, combining + "e\u0301"), HttpStatusCode.BadRequest, "action_too_long");
    }

    [Fact]
    public async Task A_user_without_a_character_gets_no_character_id_in_the_round_which_the_ui_reads_as_not_acting()
    {
        var table = await Playing();
        var (dave, _) = await JoinAsync(table, "dave", withCharacter: false);

        var raw = await dave.GetStringAsync($"/api/adventures/{table.Id}/round");

        // Null fields are left out of the JSON: the UI must treat a missing myCharacterId (undefined) like null.
        Assert.DoesNotContain("myCharacterId", raw);
        Assert.Contains("\"phase\":\"players\"", raw);
        await Refused(table.Act(dave, 1, "I act."), HttpStatusCode.Forbidden, "no_character");
    }

    [Fact]
    public async Task A_character_built_mid_round_is_waited_for_and_its_action_starts_the_turn()
    {
        var table = await Playing(Reply("All three."));
        await table.ActOk(table.Bob, 1, "Mira acts.");
        var (carol, _) = await JoinAsync(table, "carol");

        var hostActs = await table.ActOk(table.Alice, 1, "Corin acts.");
        Assert.Equal("players", hostActs.Phase);
        Assert.Contains(hostActs.Characters, c => c is { Name: "carol", Acted: false });

        Assert.Equal("writing", (await table.ActOk(carol, 1, "Carol acts.")).Phase);
        await table.WaitForPhaseAsync(2, "players");
        Assert.Equal(3, _app.Scalar("SELECT COUNT(*) FROM actions WHERE kind = 'action'"));
    }

    [Fact]
    public async Task A_player_deleted_mid_round_no_longer_counts_and_the_next_submit_or_edit_starts_the_turn()
    {
        var table = await Playing(Reply("Two remain."));
        var (_, carolMe) = await JoinAsync(table, "carol");
        await table.ActOk(table.Bob, 1, "Mira acts.");
        await table.ActOk(table.Alice, 1, "Corin acts.");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{carolMe.Id}")).StatusCode);
        Assert.Equal("players", (await table.Round()).Phase);
        Assert.DoesNotContain((await table.Round()).Characters, c => c.Name == "carol");

        // Everyone left has acted: an edit re-checks and starts the turn.
        Assert.Equal("writing", (await table.ActOk(table.Bob, 1, "Mira acts, edited.")).Phase);
        await table.WaitForPhaseAsync(2, "players");
        Assert.DoesNotContain("carol", table.Messages(2)[^1].Content);
    }

    [Fact]
    public async Task Finishing_during_the_player_phase_never_reveals_the_rounds_actions()
    {
        var table = await Playing();
        await table.ActOk(table.Bob, 1, "SECRET-UNREVEALED plan.");

        Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("finish")).StatusCode);

        var hostView = await table.Round(table.Alice);
        var bobView = await table.Round(table.Bob);
        Assert.Equal(("finished", "finished"), (hostView.Phase, bobView.Phase));
        Assert.Null(hostView.MyAction);
        Assert.Equal("SECRET-UNREVEALED plan.", bobView.MyAction!.Text);
        await using var feed = await table.Stream(table.Alice);
        var (state, before) = await feed.UntilAsync("adventure_state");
        while (state.Data<AdventureStateRow>().State != "finished")
        {
            (state, var more) = await feed.UntilAsync("adventure_state");
            before.AddRange(more);
        }
        Assert.DoesNotContain(before, e => e.Type == "dm_turn_started" || e.Data.Contains("SECRET-UNREVEALED", StringComparison.Ordinal));
        Assert.Equal(2, table.Llm.Requests.Count);
    }
}

/// <summary>Submitting and editing actions is rate-limited per user, like OOC chat (spec §5).</summary>
public sealed class ActionRateLimitTests : IAsyncDisposable
{
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:ActionsPerMinute"] = "3" });
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    [Fact]
    public async Task A_user_who_edits_too_often_is_refused_for_the_rest_of_the_minute()
    {
        var table = _table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The opening.")));
        await table.HostPlaysAsync();
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");

        var statuses = new List<HttpStatusCode>();
        foreach (var n in Enumerable.Range(1, 4))
        {
            statuses.Add((await table.Act(table.Bob, 1, $"Edit {n}")).StatusCode);
        }

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests], statuses);
        var refused = await table.Act(table.Bob, 1, "Edit 5");
        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_requests"), (refused.StatusCode, await refused.ErrorCode()));
        // Another user has their own allowance.
        Assert.Equal(HttpStatusCode.OK, (await table.Act(table.Alice, 1, "Corin acts.")).StatusCode);
    }
}
