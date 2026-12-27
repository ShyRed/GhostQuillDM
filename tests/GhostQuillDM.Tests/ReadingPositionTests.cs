using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Data;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record ReadRow(int Round, int Attempt, int? FirstUnread = null);
public sealed record ReadSliceRow(int FirstRound, int LastRound, int NewestRound, List<StoryEventRow> Events, ReadRow? Read = null);

/// <summary>
/// The reading position (#146, spec §8, ADR-0032): how far a user has read in an adventure, kept by the server for them alone. Here its rules on the
/// server; what the pages make of it is in <see cref="ReadingPositionUiTests"/>.
/// </summary>
public sealed class ReadingPositionTests : IAsyncDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));
    private readonly TaskCompletionSource _written = new();
    private TestApp _app;
    private Table? _table;

    public ReadingPositionTests() => _app = new(dataDirectory: _directory);

    public async ValueTask DisposeAsync()
    {
        _written.TrySetResult();
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    /// <summary>A started adventure in round 1's player phase, whose DM answers with <paramref name="turns"/> after the opening.</summary>
    private async Task<Table> Playing(params Func<Microsoft.AspNetCore.Http.HttpContext, Task>[] turns)
    {
        var table = _table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply("The opening."), .. turns]));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private Task<HttpResponseMessage> Put(HttpClient who, int? round, int? attempt = 1, long? adventure = null) =>
        who.PutAsJsonAsync($"/api/adventures/{adventure ?? _table!.Id}/read", new { round, attempt });

    /// <summary>The user has read this far; answers with the position the server has then.</summary>
    private async Task<(int Round, int Attempt)> Read(HttpClient who, int round, int attempt = 1)
    {
        var response = await Put(who, round, attempt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var read = (await response.Content.ReadFromJsonAsync<ReadRow>())!;
        return (read.Round, read.Attempt);
    }

    private async Task<ReadSliceRow> Slice(HttpClient who, string query = "last=3") =>
        (await who.GetFromJsonAsync<ReadSliceRow>($"/api/adventures/{_table!.Id}/story?{query}"))!;

    [Fact]
    public async Task What_a_user_has_read_is_there_on_every_device_and_the_later_round_stays()
    {
        var table = await Playing();
        ToldStory.Write(table, 1, 30, [(0, 11)]);
        var phone = _app.Browser();
        (await phone.Login("bob")).EnsureSuccessStatusCode();
        // Nothing is known of them yet.
        Assert.Null((await Slice(table.Bob)).Read);
        Assert.Null((await Slice(phone, "chapterOf=3")).Read);

        Assert.Equal((20, 1), await Read(table.Bob, 20));
        Assert.Equal((25, 1), await Read(phone, 25));

        // The other device was further already.
        Assert.Equal((25, 1), await Read(table.Bob, 21));
        foreach (var device in new[] { table.Bob, phone })
        {
            Assert.Equal(new ReadRow(25, 1, 26), (await Slice(device)).Read);
            Assert.Equal(new ReadRow(25, 1, 26), (await Slice(device, "chapterOf=3")).Read);
        }
        Assert.Equal((30, 1), await Read(phone, 30));
        Assert.Equal(new ReadRow(30, 1), (await Slice(table.Bob)).Read);
    }

    [Theory]
    // The newest 3 while the unread ones are among them, all unread ones while there are up to 10 of them, and never more.
    [InlineData(300, 298, 300, null)]
    [InlineData(299, 298, 300, 300)]
    [InlineData(297, 298, 300, 298)]
    [InlineData(296, 297, 300, 297)]
    [InlineData(290, 291, 300, 291)]
    [InlineData(289, 291, 300, 290)]
    [InlineData(0, 291, 300, 1)]
    public async Task The_newest_rounds_come_with_the_unread_ones_up_to_ten(int read, int first, int last, int? firstUnread)
    {
        var table = await Playing();
        ToldStory.Write(table, 1, 300, [(0, 11)]);
        await Read(table.Bob, read);

        var slice = await Slice(table.Bob, "last=3&unread=10");

        Assert.Equal((first, last, firstUnread), (slice.FirstRound, slice.LastRound, slice.Read?.FirstUnread));
        // For somebody nothing is known of it is the newest three.
        Assert.Equal(298, (await Slice(table.Alice, "last=3&unread=10")).FirstRound);
    }

    [Theory]
    [InlineData("last=3&unread=0")]
    [InlineData("last=3&unread=11")]
    [InlineData("last=3&unread=many")]
    [InlineData("unread=10")]
    [InlineData("before=1&unread=10")]
    [InlineData("chapterOf=0&unread=10")]
    public async Task Other_combinations_and_numbers_are_refused(string query)
    {
        var table = await Playing();

        var response = await table.Bob.GetAsync($"/api/adventures/{table.Id}/story?{query}");

        Assert.Equal((HttpStatusCode.BadRequest, "invalid_request"), (response.StatusCode, await response.ErrorCode()));
    }

    [Fact]
    public async Task A_turn_written_again_or_edited_after_it_was_read_is_unread_until_the_new_version_was_seen()
    {
        var table = await Playing(Reply("Round one."), Reply("Round one, again."), Reply("Round two."));
        await table.ActOk(table.Bob, 1, "Mira looks around.");
        await table.WaitForPhaseAsync(2, "players");
        await Read(table.Bob, 1);
        Assert.Null((await Slice(table.Bob)).Read!.FirstUnread);

        Assert.True((await table.Regenerate(1)).IsSuccessStatusCode);
        await PlayEvents.WaitUntilAsync(() => table.TurnText(1) == "Round one, again.", "the new version");

        Assert.Equal(new ReadRow(1, 1, 1), (await Slice(table.Bob)).Read);
        Assert.Equal((1, 2), await Read(table.Bob, 1, 2));
        // The other device still shows the version before.
        Assert.Equal((1, 2), await Read(table.Bob, 1, 1));
        Assert.Equal(new ReadRow(1, 2), (await Slice(table.Bob)).Read);

        Assert.True((await table.EditTurn(1, "Round one, as the host tells it.")).IsSuccessStatusCode);
        await table.ActOk(table.Bob, 2, "Mira goes on.");
        await table.WaitForPhaseAsync(3, "players");
        // It stays the first unread one when the story has gone on.
        Assert.Equal(new ReadRow(1, 2, 1), (await Slice(table.Bob)).Read);
        // Whoever has read the round after it has gone on too.
        await Read(table.Bob, 2);
        Assert.Equal(new ReadRow(2, 1), (await Slice(table.Bob)).Read);
    }

    [Fact]
    public async Task Only_what_is_told_can_be_read()
    {
        var table = await Playing(Stream(Delta("Half a "), _written.Task, Delta("turn."), Finish(), "[DONE]"));
        await Expect("invalid_round", Put(table.Bob, 1));

        // Being written: its actions are there, but not the end of its DM turn.
        await table.ActOk(table.Bob, 1, "Mira looks around.");
        Assert.Equal(1, (await Slice(table.Bob)).NewestRound);
        await Expect("invalid_round", Put(table.Bob, 1));
        await Read(table.Bob, 0);
        Assert.Equal(new ReadRow(0, 1), (await Slice(table.Bob)).Read);

        _written.SetResult();
        await table.WaitForPhaseAsync(2, "players");
        // A version there is not (yet), a round there is not, and no numbers at all.
        await Expect("invalid_round", Put(table.Bob, 1, 2));
        await Expect("invalid_round", Put(table.Bob, 2));
        foreach (var (round, attempt) in new (int?, int?)[] { (-1, 1), (1, 0), (null, 1), (1, null) })
        {
            await Expect("invalid_request", Put(table.Bob, round, attempt));
        }
        Assert.Equal(new ReadRow(0, 1, 1), (await Slice(table.Bob)).Read);

        // Before the opening there is nothing to read.
        var waiting = await table.Alice.CreateAdventureOk();
        await Expect("invalid_round", Put(table.Alice, 0, adventure: waiting.Id));

        async Task Expect(string error, Task<HttpResponseMessage> request)
        {
            var response = await request;
            Assert.Equal((HttpStatusCode.BadRequest, error), (response.StatusCode, await response.ErrorCode()));
        }
    }

    [Fact]
    public async Task Nobody_else_gets_or_sets_a_users_position()
    {
        var table = await Playing(Reply("Round one."));
        await table.ActOk(table.Bob, 1, "Mira looks around.");
        await table.WaitForPhaseAsync(2, "players");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE state <> 'done'") == 0, "the background work");
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        var (dave, _) = await _app.ActiveUser(table.Admin, "dave");
        (await dave.PostAsJsonAsync("/api/adventures/join", new { code = (await table.Alice.GetAdventure(table.Id)).InviteCode })).EnsureSuccessStatusCode();
        var adventure = $"/api/adventures/{table.Id}";
        var admin = $"/api/admin/adventures/{table.Id}";
        (HttpClient Who, string Url)[] others =
        [
            .. new[] { adventure, "/api/adventures", $"{adventure}/story?last=3&unread=10", $"{adventure}/story?chapterOf=0", $"{adventure}/round", $"{adventure}/characters",
                $"{adventure}/codex", $"{adventure}/export/markdown", $"{adventure}/export/json" }.Select(url => (table.Alice, url)),
            .. new[] { "/api/admin/users", "/api/admin/adventures", $"{admin}/memory", $"{admin}/export/markdown", $"{admin}/export/json" }.Select(url => (table.Admin, url)),
        ];
        var before = await Answers();

        await Read(table.Bob, 1);

        // To the letter what they got before he had read anything.
        Assert.Equal(before, await Answers());
        await Read(table.Alice, 0);
        Assert.Equal((new ReadRow(1, 1), new ReadRow(0, 1, 1)), ((await Slice(table.Bob)).Read, (await Slice(table.Alice)).Read));
        // An admin who takes no part, a stranger, and somebody who only asked to join.
        foreach (var outsider in new[] { table.Admin, carol, dave })
        {
            var response = await Put(outsider, 0);
            Assert.Equal((HttpStatusCode.NotFound, "not_found"), (response.StatusCode, await response.ErrorCode()));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await Put(_app.Browser(), 0)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Put(table.Bob, 0, adventure: table.Id + 1000)).StatusCode);
        Assert.Equal(2, _app.Count("reading_positions"));

        async Task<string> Answers()
        {
            var answers = new List<string>();
            foreach (var (who, url) in others)
            {
                var response = await who.GetAsync(url);
                Assert.Equal((url, HttpStatusCode.OK), (url, response.StatusCode));
                answers.Add(System.Text.RegularExpressions.Regex.Replace(await response.Content.ReadAsStringAsync(), "\"exportedAt\": \"[^\"]*\"", ""));
            }
            return string.Join('\n', answers);
        }
    }

    [Fact]
    public async Task Another_sites_page_cannot_set_it()
    {
        var table = await Playing();
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/adventures/{table.Id}/read") { Content = JsonContent.Create(new { round = 0, attempt = 1 }) };
        request.Headers.Add("Sec-Fetch-Site", "same-site");

        var response = await table.Bob.SendAsync(request);

        Assert.Equal((HttpStatusCode.Forbidden, "cross_origin_request"), (response.StatusCode, await response.ErrorCode()));
        Assert.Null((await Slice(table.Bob)).Read);
    }

    [Theory]
    [InlineData("leaves")]
    [InlineData("is kicked")]
    public async Task Who_leaves_or_is_kicked_starts_from_nothing_when_they_join_again(string how)
    {
        var table = await Playing();
        await Read(table.Bob, 0);
        await Read(table.Alice, 0);

        (await (how == "leaves" ? table.Bob.PostAsync($"/api/adventures/{table.Id}/leave", null)
            : table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = false, block = false }))).EnsureSuccessStatusCode();

        Assert.Equal(1, _app.Count("reading_positions"));
        // What a page left open still sends does not bring it back.
        Assert.Equal(HttpStatusCode.NotFound, (await Put(table.Bob, 0)).StatusCode);
        await table.Bob.JoinOk(table.Alice, await table.Alice.GetAdventure(table.Id), table.BobMe);
        Assert.Null((await Slice(table.Bob)).Read);
        Assert.Equal(new ReadRow(0, 1), (await Slice(table.Alice)).Read);
    }

    [Fact]
    public async Task It_goes_with_its_user_and_with_its_adventure()
    {
        var table = await Playing();
        await Read(table.Bob, 0);
        await Read(table.Alice, 0);

        (await table.Admin.DeleteAsync($"/api/admin/users/{table.BobMe.Id}")).EnsureSuccessStatusCode();
        Assert.Equal(1, _app.Count("reading_positions"));

        (await table.Alice.DeleteAsync($"/api/adventures/{table.Id}")).EnsureSuccessStatusCode();
        Assert.Equal(0, _app.Count("reading_positions"));
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("finished")]
    public async Task It_moves_in_an_adventure_that_is_paused_or_has_ended_too(string state)
    {
        var table = await Playing();
        _app.SetState(table.Id, state);

        Assert.Equal((0, 1), await Read(table.Bob, 0));
    }

    [Fact]
    public async Task An_adventure_from_before_the_update_goes_on_and_nothing_is_known_of_its_readers()
    {
        var table = await Playing(Reply("Round one."));
        await table.ActOk(table.Bob, 1, "Mira looks around.");
        await table.WaitForPhaseAsync(2, "players");
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE state <> 'done'") == 0, "the background work");
        var story = await table.Bob.GetStringAsync($"/api/adventures/{table.Id}/story?last=3");
        // The database as 0.3.0 leaves it: this table is all that has changed since.
        await _app.DisposeAsync();
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, "ghostquill.db")}"))
        {
            connection.Open();
            using var back = connection.CreateCommand();
            back.CommandText = "DROP TABLE reading_positions; PRAGMA user_version = 22;";
            back.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();

        _app = new TestApp(dataDirectory: _directory);
        var bob = _app.Browser();
        (await bob.Login("bob")).EnsureSuccessStatusCode();

        Assert.Equal(story, await bob.GetStringAsync($"/api/adventures/{table.Id}/story?last=3&unread=10"));
        Assert.Equal(Migrator.Scripts().Max(s => s.Number), _app.Scalar("PRAGMA user_version"));
        Assert.Equal((0, 1), await Read(bob, 0));
        Assert.Equal(new ReadRow(0, 1, 1), (await Slice(bob)).Read);
    }
}
