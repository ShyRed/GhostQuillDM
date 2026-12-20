using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The host pauses and resumes an adventure (Active ⇄ Paused) and finishes it; a finished adventure is read-only (spec §3), and the
/// campaign bible is the host's alone (DM-only, spec §3).
/// </summary>
public sealed class LifecycleTests : IAsyncDisposable
{
    private const string BibleText = "**Secrets**: SECRET-BIBLE, the harbourmaster is the drowned king.";
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:OocMessagesPerMinute"] = "1000" });
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    /// <summary>A started adventure whose opening narration has been stored.</summary>
    private async Task<Table> Started()
    {
        _table = await Table.CreateAsync(_app, Sequence(Reply(BibleText), Reply("The tide turns.")));
        await _table.StartOk();
        Assert.Equal("active", (await _table.WaitForOpeningAsync()).State);
        return _table;
    }

    private static async Task<(HttpStatusCode, string)> Refusal(Task<HttpResponseMessage> request)
    {
        var response = await request;
        return (response.StatusCode, await response.ErrorCode());
    }

    [Fact]
    public async Task The_host_pauses_and_resumes_and_every_participant_sees_it_on_the_feed()
    {
        var table = await Started();
        await using var bob = await table.Stream(table.Bob);
        await bob.UntilAsync("dm_turn");

        var paused = await table.Lifecycle("pause");
        Assert.Equal("paused", (await paused.Content.ReadFromJsonAsync<StartedAdventure>())!.State);
        Assert.Equal("paused", (await bob.UntilAsync("adventure_state")).Event.Data<AdventureStateRow>().State);
        Assert.Equal((HttpStatusCode.Conflict, "not_active"), await Refusal(table.Lifecycle("pause")));

        var resumed = await table.Lifecycle("resume");
        Assert.Equal("active", (await resumed.Content.ReadFromJsonAsync<StartedAdventure>())!.State);
        Assert.Equal("active", (await bob.UntilAsync("adventure_state")).Event.Data<AdventureStateRow>().State);
        Assert.Equal((HttpStatusCode.Conflict, "not_paused"), await Refusal(table.Lifecycle("resume")));
        // OOC chat goes on while paused or not.
        Assert.Equal(HttpStatusCode.Created, (await table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "brb" })).StatusCode);
    }

    [Fact]
    public async Task Only_the_host_controls_the_lifecycle_and_nothing_before_the_start()
    {
        _table = await Table.CreateAsync(_app, Reply("unused"));
        var outsider = (await _app.ActiveUser(_table.Admin, "carol")).Client;

        Assert.Equal((HttpStatusCode.Conflict, "not_active"), await Refusal(_table.Lifecycle("pause")));
        Assert.Equal((HttpStatusCode.Conflict, "not_paused"), await Refusal(_table.Lifecycle("resume")));
        Assert.Equal((HttpStatusCode.Conflict, "not_started"), await Refusal(_table.Lifecycle("finish")));
        foreach (var action in new[] { "pause", "resume", "finish", "start" })
        {
            Assert.Equal((HttpStatusCode.Forbidden, "not_host"), await Refusal(_table.Lifecycle(action, _table.Bob)));
            Assert.Equal(HttpStatusCode.NotFound, (await _table.Lifecycle(action, outsider)).StatusCode);
        }
        Assert.Equal("setup", (await _table.Adventure()).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_finished_adventure_is_read_only(bool fromPaused)
    {
        var table = await Started();
        var carol = await _app.ActiveUser(table.Admin, "carol");
        var dave = await _app.ActiveUser(table.Admin, "dave");
        var code = (await table.Alice.GetAdventure(table.Id)).InviteCode;
        (await carol.Client.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();
        if (fromPaused)
        {
            Assert.Equal(HttpStatusCode.OK, (await table.Lifecycle("pause")).StatusCode);
        }
        await using var bob = await table.Stream(table.Bob);

        var finished = await table.Lifecycle("finish");

        Assert.Equal("finished", (await finished.Content.ReadFromJsonAsync<StartedAdventure>())!.State);
        var (state, _) = await bob.UntilAsync("adventure_state");
        while (state.Data<AdventureStateRow>().State != "finished")
        {
            (state, _) = await bob.UntilAsync("adventure_state");
        }
        var sheet = (await table.Bob.Characters(table.Id)).Single();
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), await Refusal(table.Lifecycle("finish")));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), await Refusal(table.Lifecycle("pause")));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), await Refusal(table.Lifecycle("resume")));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"), await Refusal(table.Start()));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"),
            await Refusal(table.Bob.PostAsJsonAsync($"/api/adventures/{table.Id}/ooc", new { text = "hello?" })));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"),
            await Refusal(table.Bob.PutAsJsonAsync($"/api/adventures/{table.Id}/characters/{sheet.Id}", new { name = "Mira II" })));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"),
            await Refusal(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = "New plan" })));
        Assert.Equal((HttpStatusCode.Conflict, "not_in_setup"),
            await Refusal(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}", new { title = "Renamed", deathMode = "heroic" })));
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"),
            await Refusal(table.Alice.PostAsync($"/api/adventures/{table.Id}/invite-code", null)));
        // Nobody joins any more: carol's waiting request is gone, and dave cannot ask.
        Assert.Equal((HttpStatusCode.Conflict, "adventure_finished"),
            await Refusal(dave.Client.PostAsJsonAsync("/api/adventures/join", new { code })));
        Assert.Empty((await table.Alice.GetAdventure(table.Id)).JoinRequests!);
        Assert.Empty(await carol.Client.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures") ?? []);
        // What happened stays readable: the story replays, the bible is still the host's to read.
        await using var replay = await table.Stream(table.Bob);
        Assert.Equal("The tide turns.", (await replay.UntilAsync("dm_turn")).Event.Data<DmTurnRow>().Text);
        Assert.Equal(HttpStatusCode.OK, (await table.Alice.GetAsync($"/api/adventures/{table.Id}/bible")).StatusCode);
    }

    [Fact]
    public async Task The_campaign_bible_is_dm_only_the_host_reads_and_edits_it_and_players_never_get_it()
    {
        var table = await Started();
        var outsider = (await _app.ActiveUser(table.Admin, "carol")).Client;

        var bible = await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible");
        var byPlayer = await table.Bob.GetAsync($"/api/adventures/{table.Id}/bible");
        var byOutsider = await outsider.GetAsync($"/api/adventures/{table.Id}/bible");
        var editByPlayer = await table.Bob.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = "Mine now" });

        Assert.Equal(("done", BibleText, null), (bible!.Status, bible.Text, bible.EditedAt));
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (byPlayer.StatusCode, await byPlayer.ErrorCode()));
        Assert.Equal(HttpStatusCode.NotFound, byOutsider.StatusCode);
        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (editByPlayer.StatusCode, await editByPlayer.ErrorCode()));
        // Nothing a player can read carries it: the adventure, the characters, the whole feed.
        Assert.DoesNotContain("SECRET-BIBLE", await table.Bob.GetStringAsync($"/api/adventures/{table.Id}"));
        Assert.DoesNotContain("SECRET-BIBLE", await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/characters"));
        await using (var feed = await table.Stream(table.Bob))
        {
            var (_, before) = await feed.UntilAsync("dm_turn");
            Assert.All(before, e => Assert.DoesNotContain("SECRET-BIBLE", e.Data));
        }

        var edited = await table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/bible", new { text = "  **Setting**: a new plan.  " });
        var saved = await edited.Content.ReadFromJsonAsync<BibleRow>();

        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal("**Setting**: a new plan.", saved!.Text);
        Assert.NotNull(saved.EditedAt);
        Assert.Equal("**Setting**: a new plan.", (await table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{table.Id}/bible"))!.Text);
    }

    [Fact]
    public async Task Editing_the_bible_is_checked_and_waits_until_one_was_generated()
    {
        _table = await Table.CreateAsync(_app, Reply("unused"));
        var none = await _table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{_table.Id}/bible");
        var early = await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/bible", new { text = "Too early" });
        var blank = await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/bible", new { text = "   " });
        var huge = await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/bible", new { text = new string('x', 20_001) });
        var control = await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/bible", new { text = "bell\u0007" });

        Assert.Equal("none", none!.Status);
        Assert.Equal((HttpStatusCode.Conflict, "bible_not_ready"), (early.StatusCode, await early.ErrorCode()));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_bible"), (blank.StatusCode, await blank.ErrorCode()));
        Assert.Equal((HttpStatusCode.BadRequest, "bible_too_long"), (huge.StatusCode, await huge.ErrorCode()));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_characters"), (control.StatusCode, await control.ErrorCode()));
    }

    [Fact]
    public async Task Pausing_while_the_opening_is_written_lets_it_finish_and_records_it()
    {
        var gate = new TaskCompletionSource();
        _table = await Table.CreateAsync(_app, Sequence(Reply(BibleText), Stream(Delta("The tide "), gate.Task, Delta("turns."), Finish(), "[DONE]")));
        await using var bob = await _table.Stream(_table.Bob);
        await _table.StartOk();
        await bob.UntilAsync("dm_turn_delta");

        Assert.Equal(HttpStatusCode.OK, (await _table.Lifecycle("pause")).StatusCode);
        gate.SetResult();
        var (turn, _) = await bob.UntilAsync("dm_turn");

        Assert.Equal("The tide turns.", turn.Data<DmTurnRow>().Text);
        Assert.Equal("paused", (await _table.Adventure()).State);
        Assert.Equal("done", _app.Text("SELECT status FROM dm_turns"));
    }

    [Fact]
    public async Task Finishing_while_the_bible_is_written_cancels_it_and_no_opening_follows()
    {
        var aborted = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        _table = await Table.CreateAsync(_app, Sequence(NoticeAbort(aborted, Stream(never.Task, Delta(BibleText), Finish(), "[DONE]")), Reply("Never.")));
        await _table.StartOk();
        await PlayEvents.WaitUntilAsync(() => _table.Llm.Requests.Count > 0, "the bible's request");

        Assert.Equal(HttpStatusCode.OK, (await _table.Lifecycle("finish")).StatusCode);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var bible = await _table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{_table.Id}/bible");
        Assert.Equal(("failed", "adventure_finished"), (bible!.Status, bible.Error));
        Assert.Single(_table.Llm.Requests);
        Assert.Equal(0, _app.Count("rounds"));
    }

    [Fact]
    public async Task Finishing_while_the_opening_is_written_drops_the_turn_and_cancels_the_call()
    {
        var gate = new TaskCompletionSource();
        var aborted = new TaskCompletionSource();
        _table = await Table.CreateAsync(_app,
            Sequence(Reply(BibleText), NoticeAbort(aborted, Stream(Delta("The tide "), gate.Task, Delta("turns."), Finish(), "[DONE]"))));
        await using var bob = await _table.Stream(_table.Bob);
        await _table.StartOk();
        await bob.UntilAsync("dm_turn_delta");

        Assert.Equal(HttpStatusCode.OK, (await _table.Lifecycle("finish")).StatusCode);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult();
        var (finished, _) = await bob.UntilAsync("adventure_state");
        while (finished.Data<AdventureStateRow>().State != "finished")
        {
            (finished, _) = await bob.UntilAsync("adventure_state");
        }

        Assert.True(await bob.QuietForAsync(TimeSpan.FromMilliseconds(500)));
        Assert.Equal("adventure_finished", _app.Text("SELECT error FROM dm_turns"));
        Assert.Equal("finished", (await _table.Adventure()).State);
    }
}
