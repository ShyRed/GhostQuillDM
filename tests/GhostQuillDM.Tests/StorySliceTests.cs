using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Tests.Infrastructure;
using Jint;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

public sealed record StoryEventRow(long Id, string Type, JsonElement Data);
public sealed record StoryChapterRow(int? Number, int FirstRound, int LastRound, bool Closed);
public sealed record OocPageRow(List<StoryEventRow> Messages, bool More);
public sealed record StorySliceRow(int FirstRound, int LastRound, int NewestRound, List<StoryChapterRow> Chapters, List<StoryEventRow> Events, long Through,
    OocPageRow? Ooc = null);

/// <summary>
/// Slices of the story and the OOC chat (ADR-0032): a slice and the stream after it read as the full replay, wherever the feed stands; nothing
/// nobody may see yet is ever in one; who may read them, and their limits.
/// </summary>
public sealed class StorySliceTests : IAsyncDisposable
{
    private readonly TestApp _app = new(settings: new Dictionary<string, string>
    {
        ["GhostQuill:LlmRetryDelay"] = "00:00:00.050",
        ["GhostQuill:MaxStreamsPerUser"] = "1000",
        ["GhostQuill:OocMessagesPerMinute"] = "100000",
        ["GhostQuill:TurnDeadlineMinimum"] = "00:00:01",
    });
    private Table? _table;

    public async ValueTask DisposeAsync()
    {
        if (_table is not null)
        {
            await _table.DisposeAsync();
        }
        _app.Dispose();
    }

    private static string Url(long id, string query) => $"/api/adventures/{id}/story?{query}";

    private static async Task<StorySliceRow> Slice(HttpClient who, long id, string query)
    {
        var response = await who.GetAsync(Url(id, query));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<StorySliceRow>())!;
    }

    private static async Task<OocPageRow> OlderOoc(HttpClient who, long id, long before)
    {
        var response = await who.GetAsync($"/api/adventures/{id}/ooc?before={before}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OocPageRow>())!;
    }

    private static async Task Ooc(HttpClient who, long id, string text) =>
        (await who.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text })).EnsureSuccessStatusCode();

    /// <summary>A started adventure in round 1's player phase, whose DM answers with <paramref name="turns"/> after the opening.</summary>
    private async Task<Table> Playing(params Func<HttpContext, Task>[] turns)
    {
        var table = _table = await Table.CreateAsync(_app, Sequence([Reply("The bible."), Reply("The opening."), .. turns]));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        return table;
    }

    private static async Task Ok(Task<HttpResponseMessage> request) => Assert.True((await request).IsSuccessStatusCode);

    /// <summary>
    /// An adventure in which nearly everything happens that the feed can hold: a start that failed after the DM's own retry, a player joining
    /// before the opening is rewritten, OOC chat, regenerated and edited turns, a turn the DM retried by itself, one the host retried, a regeneration that failed, mechanics, a deadline, a pause, a player coming and going, a
    /// Codex edit, and the end.
    /// </summary>
    private async Task<Table> EventfulAdventure()
    {
        const string hurt = "\n\n[[hp: Mira | -1]]";
        var table = _table = await Table.CreateAsync(_app, Sequence(
            Reply("The bible."), Failing("http_500"), Failing("http_500"), Reply("OPENING-ONE"), Reply("OPENING-TWO" + hurt),
            Reply("ROUND-ONE" + hurt), Failing("http_500"), Reply("ROUND-TWO" + hurt),
            Failing("http_400"), Reply("ROUND-THREE" + hurt), Failing("http_400"), Failing("http_500"), Reply("ROUND-THREE-AGAIN" + hurt),
            Reply("ROUND-FOUR"), Reply("ROUND-FIVE"), Failing("http_400")));
        var (carol, carolMe) = await _app.ActiveUser(table.Admin, "carol");
        await Ooc(table.Bob, table.Id, "Ready?");
        await table.StartOk();
        Assert.Equal("setup", (await table.WaitForOpeningAsync()).State);
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        // Lines between the opening and its new version: it has no dm_turn_started to keep its place above them.
        var (dave, daveMe) = await _app.ActiveUser(table.Admin, "dave");
        await AdventureApi.AddPlayer(table.Alice, table.Id, dave, daveMe);
        await Ok(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/turn-deadline", new { seconds = 43_200 }));
        await Ok(table.Regenerate(0));
        await table.WaitForPhaseAsync(1, "players");

        await table.ActOk(table.Bob, 1, "Mira looks around.");
        await table.WaitForPhaseAsync(2, "players");
        await Ok(table.EditTurn(1, "ROUND-ONE-EDITED" + hurt));
        await Ok(table.EditTurn(1, "ROUND-ONE-EDITED-TWICE" + hurt));
        await Ooc(table.Alice, table.Id, "Better?");
        await Ok(table.Alice.PutAsJsonAsync($"/api/adventures/{table.Id}/turn-deadline", new { seconds = 86_400 }));
        await Ok(table.Lifecycle("pause"));
        await Ok(table.Lifecycle("resume"));

        await table.ActOk(table.Bob, 2, "Mira runs.");
        await table.WaitForPhaseAsync(3, "players");
        await AdventureApi.AddPlayer(table.Alice, table.Id, carol, carolMe);

        await table.ActOk(table.Bob, 3, "Mira hides.");
        await table.WaitForPhaseAsync(3, "failed");
        await Ooc(table.Bob, table.Id, "Oh no");
        await Ok(carol.PostAsync($"/api/adventures/{table.Id}/leave", null));
        await Ok(table.ForceTurn(round: 3));
        await table.WaitForPhaseAsync(4, "players");
        await Ok(table.Regenerate(3));
        await table.WaitForPhaseAsync(4, "players");
        await Ok(table.Regenerate(3));
        await table.WaitForPhaseAsync(4, "players");
        Assert.Equal("ROUND-THREE-AGAIN", table.TurnText(3));

        await table.ActOk(table.Bob, 4, "Mira waits.");
        await table.WaitForPhaseAsync(5, "players");
        await table.Alice.CreateCardOk(table.Id, CodexApi.Card("The Lighthouse", "place"));
        await table.ActOk(table.Bob, 5, "Mira sleeps.");
        await table.WaitForPhaseAsync(6, "players");
        await table.ActOk(table.Bob, 6, "Mira wakes.");
        await table.WaitForPhaseAsync(6, "failed");
        await Ok(table.Lifecycle("finish"));
        await PlayEvents.WaitUntilAsync(() => _app.Scalar("SELECT COUNT(*) FROM turn_final_jobs WHERE state NOT IN ('done', 'skipped')") == 0,
            "the turn final jobs");
        return table;
    }

    private sealed record Stored(long Id, string Type, string Data, string? LiveKey, string At);

    private List<Stored> Feed(long id)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, type, data, live_key, created_at FROM feed_events WHERE adventure_id = $id ORDER BY id";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        var events = new List<Stored>();
        while (reader.Read())
        {
            events.Add(new Stored(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
        }
        return events;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Takes the feed back to its start and plays it in again, calling <paramref name="at"/> before the first event and after each one, so a slice can be
    /// taken at every point the adventure went through.
    /// </summary>
    private async Task AtEveryPoint(long id, List<Stored> feed, Func<int, Task> at)
    {
        Execute("DELETE FROM feed_events WHERE adventure_id = $id", ("$id", id));
        await at(0);
        for (var i = 0; i < feed.Count; i++)
        {
            var e = feed[i];
            Execute("INSERT INTO feed_events (id, adventure_id, type, data, live_key, created_at) VALUES ($event, $id, $type, $data, $live, $at)",
                ("$event", e.Id), ("$id", id), ("$type", e.Type), ("$data", e.Data), ("$live", e.LiveKey), ("$at", e.At));
            await at(i + 1);
        }
    }

    private static int? RoundOf(string type, JsonElement data) =>
        type.StartsWith("dm_turn", StringComparison.Ordinal) || type == "mechanics_applied" ? data.GetProperty("round").GetInt32() : null;

    /// <summary>The app's own story panel (wwwroot/js/views/feed.js) as the judge of what a reader sees.</summary>
    private sealed class Reader : IDisposable
    {
        private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

        public Reader()
        {
            _engine.Execute(StoryPanelTests.FakeDom);
            // The line about a turn deadline names its duration.
            _engine.Execute("Intl.NumberFormat = class { format(value) { return String(value); } }; Intl.ListFormat = class { format(parts) { return parts.join(' '); } };");
            _engine.Modules.Add("harness", "import { storyPanel } from './js/views/feed.js'; import { storyRounds } from './js/story-rounds.js'; Object.assign(globalThis, { storyPanel, storyRounds });");
            _engine.Modules.Import("harness");
        }

        public void Dispose() => _engine.Dispose();

        /// <summary>What the story shows after <paramref name="events"/>, piece by piece: each round, and each line between them.</summary>
        public List<string> Shows(IEnumerable<(string Type, string Data)> events, string role)
        {
            _engine.Execute($$"""
                globalThis.story = storyPanel({ id: 1, role: '{{role}}', state: 'active' });
                for (const [type, data] of [{{string.Join(",", events.Select(e => $"['{e.Type}', {e.Data}]"))}}]) story.handle(type, data);
                """);
            return Pieces();
        }

        /// <summary>The same as a reading page draws it, which knows nothing of what may still happen to a round.</summary>
        public List<string> Reads(IEnumerable<(string Type, string Data)> events, string role)
        {
            _engine.Execute($$"""
                globalThis.story = storyRounds({ id: 1, role: '{{role}}', state: 'active' });
                for (const [type, data] of [{{string.Join(",", events.Select(e => $"['{e.Type}', {e.Data}]"))}}]) story.draw(type, data);
                """);
            return Pieces();
        }

        private List<string> Pieces()
        {
            _engine.Execute("""
                globalThis.pieces = story.list.childNodes.map((n) => (n.tag === 'article' ? 'ROUND ' : 'LINE ') + visible(n).replace(/\s+/g, ' ').trim());
                """);
            return JsonSerializer.Deserialize<List<string>>(_engine.Evaluate("JSON.stringify(pieces)").AsString())!;
        }
    }

    [Theory]
    [InlineData("host")]
    [InlineData("player")]
    public async Task A_slice_and_the_stream_after_it_show_what_the_full_replay_shows_wherever_the_feed_stood(string role)
    {
        var table = await EventfulAdventure();
        var reader = role == "host" ? table.Alice : table.Bob;
        var feed = Feed(table.Id);
        // Everything the slices have to get right is in there.
        Assert.Superset(new HashSet<string>
        {
            "ooc", "adventure_state", "dm_turn", "dm_turn_regenerating", "dm_turn_retrying", "dm_turn_failed", "dm_turn_final", "dm_turn_started",
            "action_submitted", "mechanics_applied", "turn_deadline", "player_joined", "player_left", "codex_changed",
        }, feed.Select(e => e.Type).ToHashSet());
        var slices = new List<StorySliceRow>();
        var points = new List<int>();
        await AtEveryPoint(table.Id, feed, async count =>
        {
            foreach (var last in new[] { 1, 3, 10 })
            {
                slices.Add(await Slice(reader, table.Id, $"last={last}"));
                points.Add(count);
            }
        });
        using var panel = new Reader();
        var replay = panel.Shows(feed.Where(e => e.Type != "ooc").Select(e => (e.Type, e.Data)), role);
        var ooc = feed.Where(e => e.Type == "ooc").Select(e => e.Id).ToList();

        Assert.Equal(3 * (feed.Count + 1), slices.Count);
        foreach (var (slice, point) in slices.Zip(points))
        {
            // Before anything more happens: the slice alone shows the story as it stood, also in the middle of a failure or a rewrite.
            var soFar = panel.Shows(feed.Take(point).Where(e => e.Type != "ooc").Select(e => (e.Type, e.Data)), role);
            var alone = panel.Shows(slice.Events.Select(e => (e.Type, e.Data.GetRawText())), role);
            Assert.Equal(slice.FirstRound == 0 ? soFar : soFar.TakeLast(alone.Count), alone);

            var rest = new List<SseEvent>();
            if (feed[^1].Id > slice.Through)
            {
                await using var stream = await FeedStream.OpenAsync(reader, table.Id, query: $"?after={slice.Through}");
                rest = await stream.NextAsync(feed.Count(e => e.Id > slice.Through));
            }

            // No gap and nothing twice between the two.
            Assert.All(slice.Events.Concat(slice.Ooc!.Messages), e => Assert.True(e.Id <= slice.Through));
            Assert.Equal(feed.Where(e => e.Id > slice.Through).Select(e => e.Id), rest.Select(e => long.Parse(e.Id!, CultureInfo.InvariantCulture)));
            Assert.Equal(ooc, slice.Ooc.Messages.Select(e => e.Id).Concat(rest.Where(e => e.Type == "ooc").Select(e => long.Parse(e.Id!, CultureInfo.InvariantCulture))));
            // A browser leaves out what the stream tells of a round older than the oldest it loaded (a turn's mechanics can come late).
            var shown = panel.Shows(slice.Events.Select(e => (e.Type, e.Data.GetRawText())).Concat(rest
                .Where(e => e.Type != "ooc" && (RoundOf(e.Type, JsonElement.Parse(e.Data)) is not { } round || round >= slice.FirstRound)).Select(e => (e.Type, e.Data))), role);
            Assert.Equal(replay.TakeLast(shown.Count), shown);
            Assert.Equal(6 - slice.FirstRound + 1, shown.Count(piece => piece.StartsWith("ROUND ", StringComparison.Ordinal)));
            if (slice.FirstRound == 0)
            {
                Assert.Equal(replay.Count, shown.Count);
            }
        }
    }

    /// <summary>
    /// Both pages draw the story with the same code: on a reading page every round and line is as on the playing page, but for the marks of what may still
    /// happen to the latest turn, and for what is said about a turn that has failed or is being rewritten.
    /// </summary>
    [Theory]
    [InlineData("host")]
    [InlineData("player")]
    public async Task A_reading_page_shows_every_round_as_the_playing_page_does_wherever_the_feed_stood(string role)
    {
        var table = await EventfulAdventure();
        var feed = Feed(table.Id);
        using var panel = new Reader();
        var compared = 0;

        await AtEveryPoint(table.Id, feed, async _ =>
        {
            var slice = await Slice(role == "host" ? table.Alice : table.Bob, table.Id, "last=10");
            if (slice.Chapters.Count == 0)
            {
                return;
            }
            var events = slice.Events.Select(e => (e.Type, e.Data.GetRawText())).ToList();

            static string Settled(string piece) => string.Concat(piece.Split(' ').TakeWhile(word =>
                word is not ("story.lostInThought" or "story.regenerating" or "story.retrying" or "story.regenerateFailedHost" or "story.regenerateFailedPlayer"))
                .Where(word => !word.StartsWith("story.window.", StringComparison.Ordinal)).Select(word => word + " ")).Trim();
            Assert.Equal(panel.Shows(events, role).Select(Settled), panel.Reads(events, role));
            compared++;
        });

        Assert.True(compared > 30, $"{compared} points compared");
    }

    [Fact]
    public async Task The_pages_before_a_slice_complete_it_wherever_the_feed_stood_and_each_event_is_in_one_page()
    {
        var table = await EventfulAdventure();
        var feed = Feed(table.Id);

        await AtEveryPoint(table.Id, feed, async count =>
        {
            var newest = await Slice(table.Bob, table.Id, "last=2");
            var pages = new List<StorySliceRow> { newest };
            while (pages[^1].FirstRound > 0)
            {
                var older = await Slice(table.Bob, table.Id, $"before={pages[^1].FirstRound}&count=2");
                Assert.Equal((pages[^1].FirstRound - 1, newest.Through), (older.LastRound, older.Through));
                Assert.Null(older.Ooc);
                pages.Add(older);
            }
            var all = StorySlices.Current([.. feed.Take(count).Where(e => e.Type != "ooc").Select(e => new StoryEvent(e.Id, e.Type, JsonElement.Parse(e.Data)))]);
            Assert.Equal(all.OrderBy(e => e.Id).Select(e => (e.Id, e.Data.GetRawText())),
                pages.SelectMany(p => p.Events).OrderBy(e => e.Id).Select(e => (e.Id, e.Data.GetRawText())));
            Assert.Equal(count == 0 ? 0 : feed[count - 1].Id, newest.Through);
        });
    }

    [Fact]
    public async Task Superseded_and_overtaken_attempts_are_left_out_and_mechanics_come_with_their_own_round()
    {
        var table = await EventfulAdventure();

        var whole = await Slice(table.Bob, table.Id, "last=10");

        Assert.Equal((0, 6, 6), (whole.FirstRound, whole.LastRound, whole.NewestRound));
        Assert.Equal([(0, "OPENING-TWO"), (1, "ROUND-ONE-EDITED-TWICE"), (2, "ROUND-TWO"), (3, "ROUND-THREE-AGAIN"), (4, "ROUND-FOUR"), (5, "ROUND-FIVE")],
            whole.Events.Where(e => e.Type == "dm_turn").Select(e => (e.Data.GetProperty("round").GetInt32(), e.Data.GetProperty("text").GetString())));
        Assert.DoesNotContain(whole.Events, e => e.Type is "dm_turn_regenerating" or "dm_turn_retrying");
        // Round 3's failures were overtaken; round 6 is still failed, and the page must say so.
        Assert.Equal([6], whole.Events.Where(e => e.Type == "dm_turn_failed").Select(e => e.Data.GetProperty("round").GetInt32()));
        Assert.Equal([1, 2, 3, 4, 5, 6], whole.Events.Where(e => e.Type == "dm_turn_started").Select(e => e.Data.GetProperty("round").GetInt32()));
        for (var round = 0; round <= 3; round++)
        {
            var one = await Slice(table.Bob, table.Id, $"before={round + 1}&count=1");
            Assert.Equal((round, round), (one.FirstRound, one.LastRound));
            var applied = Assert.Single(one.Events, e => e.Type == "mechanics_applied");
            Assert.Equal(round, applied.Data.GetProperty("round").GetInt32());
            if (round > 0)
            {
                Assert.Equal("dm_turn_started", one.Events[0].Type);
            }
        }
    }

    /// <summary>
    /// Rounds in shorthand: <c>s</c> started (<c>S</c>: revealing something else), <c>t</c> turn written, <c>f</c> failed, <c>r</c> retrying, <c>g</c>
    /// regenerating, <c>x</c> final, <c>m</c> mechanics; upper-case <c>N</c> goes on with the next round.
    /// </summary>
    [Theory]
    [InlineData("st", "st")]
    [InlineData("sf", "sf")]
    [InlineData("sfs", "s..")]
    [InlineData("sfst", "s..t")]
    [InlineData("sfSt", "s.St")]
    [InlineData("sfSfst", "s....t")]
    [InlineData("srt", "s.t")]
    [InlineData("srf", "s.f")]
    [InlineData("stg", "stg")]
    [InlineData("stgr", "st.r")]
    [InlineData("stgf", "st.f")]
    [InlineData("stgtgt", "s....t")]
    // Once final, nothing is under way: the failed regeneration of a final turn is no longer told.
    [InlineData("stgfx", "st..x")]
    [InlineData("stgfxNsmt", "st..xNsmt")]
    [InlineData("tgtxNsf", "..txNsf")]
    public void Of_each_rounds_attempts_only_what_still_counts_is_kept_also_when_more_came_after_the_first_cut(string events, string kept)
    {
        var round = 0;
        var all = events.Select((e, i) =>
        {
            round += e == 'N' ? 1 : 0;
            var type = char.ToLowerInvariant(e) switch
            {
                's' => "dm_turn_started", 't' => "dm_turn", 'f' => "dm_turn_failed", 'r' => "dm_turn_retrying", 'g' => "dm_turn_regenerating",
                'x' => "dm_turn_final", 'm' => "mechanics_applied", _ => "player_joined",
            };
            return new StoryEvent(i + 1, type, JsonElement.Parse($$"""{"round":{{round}},"actions":[],"checks":[{"unable":"{{(e == 'S' ? "down" : "")}}"}]}"""));
        }).ToList();
        string Show(List<StoryEvent> current) => string.Concat(events.Select((e, i) => current.Exists(c => c.Id == i + 1) ? e : '.'));

        Assert.Equal(kept, Show(StorySlices.Current(all)));
        for (var cut = 0; cut <= all.Count; cut++)
        {
            Assert.Equal(kept, Show(StorySlices.Current([.. StorySlices.Current([.. all.Take(cut)]), .. all.Skip(cut)])));
        }
    }

    /// <summary>
    /// The same shorthand, with <c>j</c> for a line (someone joined) and <c>u</c> for a start that failed (back to Setup). The answer names the events
    /// kept by their number, in the order they come in.
    /// </summary>
    [Theory]
    [InlineData("tjt", "32")]
    [InlineData("tjgjt", "524")]
    [InlineData("tjtjt", "524")]
    [InlineData("tjgr", "124")]
    [InlineData("rj", "12")]
    [InlineData("rjt", "32")]
    // The screen drops the opening of a start that failed: the next start's opening comes below the line that says so.
    [InlineData("rjujt", "2345")]
    [InlineData("rjurjt", "2365")]
    [InlineData("rjurjtjt", "23857")]
    // Later rounds keep their place by their dm_turn_started.
    [InlineData("tjtxNsjtjt", "324567910")]
    public void A_new_version_of_the_opening_stands_where_the_opening_stood(string events, string kept)
    {
        var round = 0;
        var all = events.Select((e, i) =>
        {
            round += e == 'N' ? 1 : 0;
            var type = e switch
            {
                's' => "dm_turn_started", 't' => "dm_turn", 'r' => "dm_turn_retrying", 'g' => "dm_turn_regenerating", 'x' => "dm_turn_final",
                'u' => "adventure_state", _ => "player_joined",
            };
            return new StoryEvent(i + 1, type, JsonElement.Parse(e == 'u' ? """{"state":"setup"}""" : $$"""{"round":{{round}}}"""));
        }).ToList();

        for (var cut = 0; cut <= all.Count; cut++)
        {
            Assert.Equal(kept, string.Concat(StorySlices.Current([.. StorySlices.Current([.. all.Take(cut)]), .. all.Skip(cut)]).Select(e => e.Id)));
        }
    }

    [Fact]
    public async Task An_action_nobody_may_see_yet_is_in_no_slice_until_its_rounds_dm_turn_starts()
    {
        const string marker = "UNSEEN-7c41e";
        var written = new TaskCompletionSource();
        var table = await Playing(Reply("Round one."), Stream(Delta("Round"), written.Task, Delta(" two."), Finish(), "[DONE]"));
        await table.HostPlaysAsync();
        await table.ActOk(table.Bob, 1, "Mira looks around.");
        await table.ActOk(table.Alice, 1, "Corin sings.");
        await table.WaitForPhaseAsync(2, "players");

        await table.ActOk(table.Bob, 2, $"Mira steals the crown. {marker}");

        // It is stored, and its author can read it; the slices say that Mira acted, and nothing more, to everyone, its author included.
        Assert.Equal(1, _app.Scalar($"SELECT COUNT(*) FROM actions WHERE text LIKE '%{marker}%'"));
        string[] slices = [.. Enumerable.Range(1, 10).Select(n => $"last={n}"), "before=2", "before=1&count=1", "before=2&count=1", "chapterOf=0", "chapterOf=1"];
        foreach (var who in new[] { table.Alice, table.Bob })
        {
            foreach (var query in slices)
            {
                var response = await who.GetAsync(Url(table.Id, query));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.DoesNotContain(marker, await response.Content.ReadAsStringAsync());
            }
            Assert.DoesNotContain(marker, await who.GetStringAsync($"/api/adventures/{table.Id}/ooc?before={long.MaxValue}"));
            Assert.Contains((await Slice(who, table.Id, "last=1")).Events, e => e.Type == "action_submitted" && e.Data.GetProperty("round").GetInt32() == 2);
            // The round itself cannot be asked for: it is not told yet.
            foreach (var query in new[] { "before=3", "chapterOf=2" })
            {
                var response = await who.GetAsync(Url(table.Id, query));
                Assert.Equal((HttpStatusCode.BadRequest, "invalid_round"), (response.StatusCode, await response.ErrorCode()));
            }
        }

        await table.ActOk(table.Alice, 2, "Corin looks away.");

        // The DM turn has started, though not a word of it is stored: from here on everyone may read the action.
        foreach (var query in new[] { "last=1", "before=3&count=1", "chapterOf=2" })
        {
            var slice = await Slice(table.Alice, table.Id, query);
            Assert.Equal(2, slice.LastRound);
            Assert.Contains(marker, Assert.Single(slice.Events, e => e.Type == "dm_turn_started" && RoundOf(e.Type, e.Data) == 2).Data.GetRawText());
            Assert.DoesNotContain(slice.Events, e => e.Type == "dm_turn" && RoundOf(e.Type, e.Data) == 2);
        }
        written.SetResult();
        await table.WaitForPhaseAsync(3, "players");
    }

    [Fact]
    public async Task Only_the_host_and_the_players_read_slices_and_only_while_they_take_part()
    {
        var table = await Playing(Reply("Round one."));
        var (carol, _) = await _app.ActiveUser(table.Admin, "carol");
        var (dave, _) = await _app.ActiveUser(table.Admin, "dave");
        await Ok(dave.PostAsJsonAsync("/api/adventures/join", new { code = (await table.Alice.GetAdventure(table.Id)).InviteCode }));
        string[] urls = [Url(table.Id, "last=3"), Url(table.Id, "before=1"), Url(table.Id, "chapterOf=0"), $"/api/adventures/{table.Id}/ooc?before=1000"];

        foreach (var url in urls)
        {
            foreach (var member in new[] { table.Alice, table.Bob })
            {
                Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(url)).StatusCode);
            }
            // An admin who takes no part, a stranger, and someone who only asked to join.
            foreach (var outsider in new[] { table.Admin, carol, dave })
            {
                var response = await outsider.GetAsync(url);
                Assert.Equal((HttpStatusCode.NotFound, "not_found"), (response.StatusCode, await response.ErrorCode()));
            }
            Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await table.Alice.GetAsync(url.Replace($"/{table.Id}/", $"/{table.Id + 1000}/", StringComparison.Ordinal))).StatusCode);
        }

        await Ok(table.Alice.PostAsJsonAsync($"/api/adventures/{table.Id}/players/{table.BobMe.Id}/kick", new { npc = false, block = false }));

        foreach (var url in urls)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await table.Bob.GetAsync(url)).StatusCode);
        }
    }

    [Theory]
    [InlineData("story", "invalid_request")]
    [InlineData("story?last=0", "invalid_request")]
    [InlineData("story?last=-1", "invalid_request")]
    [InlineData("story?last=11", "invalid_request")]
    [InlineData("story?before=1&count=0", "invalid_request")]
    [InlineData("story?before=1&count=11", "invalid_request")]
    [InlineData("story?count=5", "invalid_request")]
    [InlineData("story?last=3&count=3", "invalid_request")]
    [InlineData("story?last=3&before=1", "invalid_request")]
    [InlineData("story?chapterOf=0&last=3", "invalid_request")]
    [InlineData("story?chapterOf=0&count=3", "invalid_request")]
    [InlineData("story?before=0", "invalid_round")]
    [InlineData("story?before=-5", "invalid_round")]
    [InlineData("story?before=2", "invalid_round")]
    [InlineData("story?before=2147483647", "invalid_round")]
    [InlineData("story?chapterOf=1", "invalid_round")]
    [InlineData("story?chapterOf=-1", "invalid_round")]
    [InlineData("story?last=three", "invalid_request")]
    [InlineData("story?last=", "invalid_request")]
    [InlineData("story?last=3.0", "invalid_request")]
    [InlineData("story?last=3&last=4", "invalid_request")]
    [InlineData("story?before=1&count=x", "invalid_request")]
    [InlineData("story?before=99999999999", "invalid_request")]
    [InlineData("story?chapterOf=99999999999", "invalid_request")]
    [InlineData("ooc", "invalid_event_id")]
    [InlineData("ooc?before=", "invalid_event_id")]
    [InlineData("ooc?before=-1", "invalid_event_id")]
    [InlineData("ooc?before=x", "invalid_event_id")]
    public async Task What_makes_no_slice_is_refused(string request, string error)
    {
        var table = await Playing();

        var response = await table.Bob.GetAsync($"/api/adventures/{table.Id}/{request}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, await response.ErrorCode());
    }

    [Fact]
    public async Task The_newest_fifty_ooc_messages_come_with_the_last_rounds_and_the_older_ones_by_pages()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var id = (await alice.CreateAdventureOk()).Id;
        // In Setup, before anything happened: nothing to show, and the stream starts at the feed's beginning.
        var empty = await Slice(alice, id, "last=3");
        Assert.Equal((0, 0, 0, 0L, 0, 0), (empty.FirstRound, empty.LastRound, empty.NewestRound, empty.Through, empty.Events.Count, empty.Chapters.Count));
        Assert.Equal((0, false), (empty.Ooc!.Messages.Count, empty.Ooc.More));
        for (var i = 1; i <= 120; i++)
        {
            await Ooc(alice, id, $"message {i}");
        }
        static IEnumerable<string?> Texts(OocPageRow page) => page.Messages.Select(m => m.Data.GetProperty("text").GetString());
        static IEnumerable<string> Messages(int from, int to) => Enumerable.Range(from, to - from + 1).Select(i => $"message {i}");

        var slice = await Slice(alice, id, "last=3");
        var older = await OlderOoc(alice, id, slice.Ooc!.Messages[0].Id);
        var oldest = await OlderOoc(alice, id, older.Messages[0].Id);
        var none = await OlderOoc(alice, id, oldest.Messages[0].Id);

        Assert.Equal(Messages(71, 120), Texts(slice.Ooc));
        Assert.Equal(Messages(21, 70), Texts(older));
        Assert.Equal(Messages(1, 20), Texts(oldest));
        Assert.Empty(none.Messages);
        Assert.Equal([true, true, false, false], [slice.Ooc.More, older.More, oldest.More, none.More]);
        // The chat is never among the story's events.
        Assert.Empty(slice.Events);
        Assert.Equal(slice.Ooc.Messages[^1].Id, slice.Through);
        // Exactly fifty left are one page, with nothing older.
        var fifty = await OlderOoc(alice, id, older.Messages[30].Id);
        Assert.Equal(Messages(1, 50), Texts(fifty));
        Assert.False(fifty.More);
    }

    [Fact]
    public async Task Slices_taken_while_messages_are_being_posted_and_their_streams_get_every_message_exactly_once()
    {
        var table = await Playing();
        const int count = 45;

        var posts = Enumerable.Range(0, count).Select(i => Ooc(i % 2 == 0 ? table.Alice : table.Bob, table.Id, $"m{i}")).ToList();
        var readers = Enumerable.Range(0, 8).Select(async i =>
        {
            var who = i % 2 == 0 ? table.Alice : table.Bob;
            await Task.Delay(i * 5);
            var slice = await Slice(who, table.Id, "last=3");
            await using var stream = await FeedStream.OpenAsync(who, table.Id, query: $"?after={slice.Through}");
            var ids = slice.Ooc!.Messages.Select(m => m.Id).ToList();
            ids.AddRange((await stream.NextAsync(count - ids.Count)).Select(e => long.Parse(e.Id!, CultureInfo.InvariantCulture)));
            return ids;
        }).ToList();
        await Task.WhenAll(posts);

        var stored = Feed(table.Id).Where(e => e.Type == "ooc").Select(e => e.Id).ToList();
        Assert.Equal(count, stored.Count);
        foreach (var ids in await Task.WhenAll(readers))
        {
            Assert.Equal(stored, ids);
        }
    }

    // Chapters, on a database of its own: long stories without playing them.

    /// <summary>An adventure of <paramref name="rounds"/> rounds told, with the chapters given by their rounds, and the store that reads it.</summary>
    private static (StoryStore Store, long Id) Told(MemoryDb memory, int rounds, params (int First, int Last)[] chapters)
    {
        var id = memory.Adventure(rounds: rounds);
        using var connection = memory.Db.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        void Event(string type, int round) => Run($$"""
            INSERT INTO feed_events (adventure_id, type, data, created_at)
            VALUES ({{id}}, '{{type}}', '{"round":{{round}},"attempt":1,"actions":[],"text":"Turn {{round}}."}', '2026-12-01T00:00:00Z')
            """);
        for (var round = 0; round < rounds; round++)
        {
            if (round > 0)
            {
                Event("dm_turn_started", round);
            }
            Event("dm_turn", round);
        }
        foreach (var (first, last) in chapters)
        {
            Run($"""
                INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
                VALUES ({id}, {first}, {last}, 'fallback', '', 0, '2026-12-01T00:00:00Z')
                """);
        }
        transaction.Commit();
        return (new StoryStore(memory.Db), id);
    }

    private static async Task<StorySlice> ChapterOf(StoryStore store, long id, int round)
    {
        var outcome = await store.SliceAsync(1, id, new StoryRange.ChapterOf(round));
        Assert.Equal(Failure.None, outcome.Failure);
        var slice = outcome.Value!;
        // Whatever part it is, it holds exactly its rounds.
        Assert.Equal(Enumerable.Range(slice.FirstRound, slice.LastRound - slice.FirstRound + 1),
            slice.Events.Where(e => e.Type == "dm_turn").Select(e => e.Data.GetProperty("round").GetInt32()));
        Assert.InRange(round, slice.FirstRound, slice.LastRound);
        return slice;
    }

    [Fact]
    public async Task A_closed_chapter_comes_whole_and_the_open_one_ten_rounds_at_a_time()
    {
        using var memory = new MemoryDb();
        var (store, id) = Told(memory, 48, (0, 11), (12, 24));

        var closed = await ChapterOf(store, id, 14);
        var parts = new[] { 25, 34, 35, 44, 45, 47 };
        var open = new List<(int, int)>();
        foreach (var round in parts)
        {
            var slice = await ChapterOf(store, id, round);
            open.Add((slice.FirstRound, slice.LastRound));
        }

        Assert.Equal((12, 24, 47), (closed.FirstRound, closed.LastRound, closed.NewestRound));
        Assert.Null(closed.Ooc);
        Assert.Equal([new StoryChapter(1, 0, 11, true), new StoryChapter(2, 12, 24, true), new StoryChapter(3, 25, 47, false)], closed.Chapters);
        // The round after a part asks for the next part.
        Assert.Equal([(25, 34), (25, 34), (35, 44), (35, 44), (45, 47), (45, 47)], open);
        Assert.Equal("invalid_round", (await store.SliceAsync(1, id, new StoryRange.ChapterOf(48))).Error);
    }

    [Fact]
    public async Task A_closed_chapter_beyond_the_highest_fallback_comes_a_hundred_rounds_at_a_time()
    {
        using var memory = new MemoryDb();
        var (store, id) = Told(memory, 231, (0, 229));

        var first = await ChapterOf(store, id, 99);
        var second = await ChapterOf(store, id, first.LastRound + 1);
        var third = await ChapterOf(store, id, second.LastRound + 1);

        Assert.Equal([(0, 99), (100, 199), (200, 229)], [(first.FirstRound, first.LastRound), (second.FirstRound, second.LastRound), (third.FirstRound, third.LastRound)]);
    }

    [Theory]
    [InlineData(-1, "")]
    [InlineData(0, "1:0-0")]
    [InlineData(9, "1:0-9")]
    [InlineData(9, "1:0-4! 2:5-9!", 0, 4, 5, 9)]
    [InlineData(10, "1:0-4! 2:5-9! 3:10-10", 0, 4, 5, 9)]
    // While a rebuild closes chapters again, the rounds between the ones it kept belong to a run without a number, and are still found.
    [InlineData(20, "?:0-4 1:5-9! ?:10-12 2:13-15! 3:16-20", 5, 9, 13, 15)]
    public void The_contents_hold_every_round_told_in_exactly_one_run(int newest, string expected, params int[] closed)
    {
        var contents = StorySlices.Contents(closed.Chunk(2).Select(c => (c[0], c[1])), newest);

        Assert.Equal(expected, string.Join(' ', contents.Select(c => $"{c.Number?.ToString(CultureInfo.InvariantCulture) ?? "?"}:{c.FirstRound}-{c.LastRound}{(c.Closed ? "!" : "")}")));
        Assert.Equal(Enumerable.Range(0, newest + 1), contents.SelectMany(c => Enumerable.Range(c.FirstRound, c.LastRound - c.FirstRound + 1)));
    }
}
