using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Starting an adventure (#8): the host starts it from Setup, the campaign bible is generated through the provider's job queue, then
/// the round-0 DM turn streams to everyone on the adventure stream and is stored in the event log (spec §3, §5; ADR-0013, ADR-0014).
/// </summary>
public sealed class StartTests : IAsyncDisposable
{
    private const string BibleText = "**Setting**: SECRET-BIBLE, the king never drowned.";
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

    private async Task<Table> Table(Func<Microsoft.AspNetCore.Http.HttpContext, Task> opening, string language = "en")
    {
        var table = await Infrastructure.Table.CreateAsync(_app, Sequence(Reply(BibleText), opening), language);
        _tables.Add(table);
        return table;
    }

    [Fact]
    public async Task Starting_moves_the_adventure_to_active_generates_the_bible_then_streams_the_opening_to_everyone()
    {
        var table = await Table(Reply("The tide ", "turns."));
        await using var alice = await table.Stream(table.Alice);
        await using var bob = await table.Stream(table.Bob);

        await table.StartOk();

        foreach (var stream in new[] { alice, bob })
        {
            var (state, _) = await stream.UntilAsync("adventure_state");
            Assert.Equal("active", state.Data<AdventureStateRow>().State);
            Assert.NotNull(state.Id);
            var (turn, before) = await stream.UntilAsync("dm_turn");
            var final = turn.Data<DmTurnRow>();
            Assert.Equal((0, 1, "The tide turns."), (final.Round, final.Attempt, final.Text));
            Assert.NotNull(turn.Id);
            // Streamed token by token before the final text, as live-only events without an id.
            var deltas = before.Where(e => e.Type == "dm_turn_delta").ToList();
            Assert.NotEmpty(deltas);
            Assert.All(deltas, d => Assert.Null(d.Id));
            Assert.Equal("The tide turns.", string.Concat(deltas.Select(d => d.Data<DmTurnRow>().Text)));
            Assert.All(deltas, d => Assert.Equal(final.RoundId, d.Data<DmTurnRow>().RoundId));
        }
        Assert.Equal("active", (await table.Adventure(table.Bob)).State);
    }

    [Fact]
    public async Task The_bible_is_generated_first_in_the_adventure_language_and_the_opening_prompt_builds_on_it()
    {
        var table = await Table(Reply("Willkommen."), language: "de");

        await table.StartOk();
        await table.WaitForOpeningAsync();

        var requests = table.Llm.Requests;
        Assert.Equal(2, requests.Count);
        var bibleRequest = requests[0].Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
        Assert.Contains("Kampagnenbibel", bibleRequest[0]);
        Assert.Contains(Infrastructure.Table.Premise, bibleRequest[1]);
        Assert.Contains("### Mira", bibleRequest[1]);
        var opening = requests[1].Body.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
        Assert.Contains("SECRET-BIBLE", opening[0]);
        Assert.Contains(Infrastructure.Table.Premise, opening[0]);
        Assert.Contains(Infrastructure.Table.Lines, opening[0]);
        Assert.Contains(Infrastructure.Table.Veils, opening[0]);
        Assert.Contains("### Mira", opening[0]);
        Assert.Contains("Exiled cartographer", opening[0]);
        Assert.Contains("ausschließlich auf Deutsch", opening[0]);
        Assert.Contains("Runde 0", opening[1]);
        // Both calls use the adventure's provider and its narration model, streamed, with a cap on the reply's length.
        Assert.All(requests, r => Assert.Equal("fake-7b", r.Body.GetProperty("model").GetString()));
        Assert.All(requests, r => Assert.Equal(2048, r.Body.GetProperty("max_tokens").GetInt32()));
    }

    [Fact]
    public async Task A_late_joiner_gets_the_text_so_far_then_the_rest_and_a_reconnect_after_the_turn_replays_the_full_text()
    {
        var gate = new TaskCompletionSource();
        var table = await Table(Stream(Delta("The tide "), gate.Task, Delta("turns."), Finish(), "[DONE]"));
        await using var alice = await table.Stream(table.Alice);
        await table.StartOk();
        await alice.UntilAsync("dm_turn_delta");

        string? lastId;
        await using (var bob = await table.Stream(table.Bob))
        {
            var (snapshot, replayed) = await bob.UntilAsync("dm_turn_snapshot");
            Assert.Equal("The tide ", snapshot.Data<DmTurnRow>().Text);
            Assert.Null(snapshot.Id);
            Assert.Contains(replayed, e => e.Type == "adventure_state");
            gate.SetResult();
            var (turn, between) = await bob.UntilAsync("dm_turn");
            Assert.Equal("turns.", string.Concat(between.Where(e => e.Type == "dm_turn_delta").Select(e => e.Data<DmTurnRow>().Text)));
            Assert.Equal("The tide turns.", turn.Data<DmTurnRow>().Text);
            lastId = replayed.First(e => e.Type == "adventure_state").Id;
        }

        // A browser reconnecting with its last id gets the finished turn by replay, and no live text.
        await using var again = await table.Stream(table.Bob, lastId);
        var (final, skipped) = await again.UntilAsync("dm_turn");
        Assert.Equal("The tide turns.", final.Data<DmTurnRow>().Text);
        Assert.DoesNotContain(skipped, e => e.Type.StartsWith("dm_turn_", StringComparison.Ordinal));
        Assert.True(await again.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task The_event_log_stores_round_zero_and_its_dm_turn_verbatim_and_never_deletes_them()
    {
        const string Narration = "**Bold** <script>alert(1)</script> ![x](http://evil/x.png)\n\n- one\n> quote";
        var table = await Table(Reply(Narration[..10], Narration[10..]));

        await table.StartOk();
        await table.WaitForOpeningAsync();

        Assert.Equal(0, _app.Scalar("SELECT number FROM rounds WHERE adventure_id = $id", table.Id));
        Assert.Equal(Narration, _app.Text(
            "SELECT d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND d.status = 'done'", table.Id));
        Assert.Equal(120, _app.Scalar(
            "SELECT d.prompt_tokens + d.completion_tokens FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id", table.Id));
        var deleteRound = Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("DELETE FROM rounds RETURNING 0"));
        Assert.Contains("never deleted", deleteRound.Message);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("DELETE FROM dm_turns RETURNING 0"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("UPDATE dm_turns SET text = 'changed' RETURNING 0"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("UPDATE dm_turns SET status = 'pending' RETURNING 0"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => _app.Scalar("UPDATE rounds SET number = 5 RETURNING 0"));

        // Deleting the whole adventure is the one thing that removes its event log (ADR-0001).
        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Equal(0, _app.Count("rounds") + _app.Count("dm_turns"));
    }

    [Fact]
    public async Task Only_the_host_can_start_and_only_from_setup()
    {
        var table = await Table(Reply("Hello."));
        var outsider = (await _app.ActiveUser(table.Admin, "carol")).Client;

        var byPlayer = await table.Start(table.Bob);
        var byOutsider = await table.Start(outsider);
        await table.StartOk();
        var again = await table.Start();

        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (byPlayer.StatusCode, await byPlayer.ErrorCode()));
        Assert.Equal(HttpStatusCode.NotFound, byOutsider.StatusCode);
        Assert.Equal((HttpStatusCode.Conflict, "not_in_setup"), (again.StatusCode, await again.ErrorCode()));
        await table.WaitForOpeningAsync();
        Assert.Equal(2, table.Llm.Requests.Count);
    }

    [Fact]
    public async Task Starting_is_refused_without_a_provider_without_a_character_or_while_a_character_needs_updating()
    {
        var table = await Table(Reply("Hello."));
        async Task Save(long id, long? providerId, string[] attributes) =>
            Assert.Equal(HttpStatusCode.OK, (await table.Alice.PutAsJsonAsync($"/api/adventures/{id}", new
            {
                title = "The Sunken Crown", providerId, deathMode = "heroic", attributes, attributeMin = -2, attributeMax = 3, maxPlayers = 4, maxHp = 10,
            })).StatusCode);
        string[] standard = ["Strength", "Agility", "Wits", "Charm"];

        await Save(table.Id, null, standard);
        var noProvider = await table.Start();
        await Save(table.Id, table.ProviderId, ["Strength", "Agility", "Wits", "Luck"]);
        var needsUpdating = await table.Start();
        var empty = await table.Alice.CreateAdventureOk("Empty");
        await Save(empty.Id, table.ProviderId, standard);
        var noCharacter = await table.Alice.PostAsync($"/api/adventures/{empty.Id}/start", null);

        Assert.Equal((HttpStatusCode.Conflict, "no_provider"), (noProvider.StatusCode, await noProvider.ErrorCode()));
        Assert.Equal((HttpStatusCode.Conflict, "attributes_need_updating"), (needsUpdating.StatusCode, await needsUpdating.ErrorCode()));
        Assert.Equal((HttpStatusCode.Conflict, "no_characters"), (noCharacter.StatusCode, await noCharacter.ErrorCode()));
        Assert.Equal("setup", (await table.Adventure()).State);
        Assert.Empty(table.Llm.Requests);
    }

    [Fact]
    public async Task A_host_whose_only_character_has_no_player_left_cannot_start()
    {
        var table = await Table(Reply("Hello."));
        // Deleting bob leaves Mira in the story without a player (spec §4).
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{table.BobMe.Id}")).StatusCode);

        var response = await table.Start();

        Assert.Equal((HttpStatusCode.Conflict, "no_characters"), (response.StatusCode, await response.ErrorCode()));
    }

    [Fact]
    public async Task Deleting_the_adventure_while_it_starts_cancels_the_call()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var table = await Infrastructure.Table.CreateAsync(_app,
            Sequence(NoticeAbort(aborted, Stream(never.Task, Delta("The bible."), Finish(), "[DONE]")), Reply("Never.")));
        _tables.Add(table);
        await table.StartOk();
        await PlayEvents.WaitUntilAsync(() => table.Llm.Requests.Count > 0, "the bible's request");

        Assert.Equal(HttpStatusCode.NoContent, (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).StatusCode);

        // The provider sees the call given up, long before the stream's own 10 s gate would have let it go on.
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.GetAsync($"/api/adventures/{table.Id}")).StatusCode);
        Assert.Single(table.Llm.Requests);
        Assert.Equal(0, _app.Count("rounds") + _app.Count("campaign_bibles"));
    }

    [Fact]
    public async Task A_character_whose_player_was_deleted_is_left_out_of_the_prompts()
    {
        var table = await Table(Reply("Hello."));
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await carol.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), carolMe);
        await carol.CreateCharacterOk(table.Id, CharacterApi.Mira("Orphaned Oswin"));
        Assert.Equal(HttpStatusCode.NoContent, (await table.Admin.DeleteAsync($"/api/admin/users/{carolMe.Id}")).StatusCode);

        await table.StartOk();
        await table.WaitForOpeningAsync();

        Assert.Equal(2, table.Llm.Requests.Count);
        Assert.All(table.Llm.Requests, r => Assert.DoesNotContain("Oswin", r.Body.GetRawText()));
        Assert.All(table.Llm.Requests, r => Assert.Contains("### Mira", r.Body.GetRawText()));
    }

    [Fact]
    public async Task Starts_at_the_same_moment_start_the_adventure_once()
    {
        var table = await Table(Reply("Hello."));

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => table.Start()));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            Assert.Equal((HttpStatusCode.Conflict, "not_in_setup"), (refused.StatusCode, await refused.ErrorCode()));
        }
        await table.WaitForOpeningAsync();
        Assert.Equal(2, table.Llm.Requests.Count);
        Assert.Equal(1, _app.Count("dm_turns"));
    }
}
