using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GhostQuillDM.Tests;

public sealed record OocData(long AuthorId, string Author, string Text, DateTimeOffset At);
public sealed record OocPosted(long EventId);

/// <summary>The adventure feed: OOC chat over SSE with Last-Event-ID replay (spec §5, §8; ADR-0008, ADR-0013).</summary>
public sealed class FeedTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    // OOC rate limiting has its own tests; here it would only get in the way of the concurrency tests.
    private readonly TestApp _app = new(settings: new Dictionary<string, string> { ["GhostQuill:OocMessagesPerMinute"] = "100000" });

    public void Dispose() => _app.Dispose();

    /// <summary>An adventure hosted by alice with bob as an approved player.</summary>
    private async Task<(long Id, HttpClient Admin, HttpClient Alice, Me AliceMe, HttpClient Bob, Me BobMe)> Table()
    {
        var (admin, _) = await _app.Admin();
        var (alice, aliceMe) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await AdventureApi.AddPlayer(alice, adventure.Id, bob, bobMe);
        return (adventure.Id, admin, alice, aliceMe, bob, bobMe);
    }

    private static OocData Ooc(SseEvent e)
    {
        Assert.Equal("ooc", e.Type);
        return JsonSerializer.Deserialize<OocData>(e.Data, Web)!;
    }

    [Fact]
    public async Task An_ooc_message_reaches_every_connected_host_and_player_with_an_event_id()
    {
        var (id, _, alice, _, bob, bobMe) = await Table();
        await using var aliceStream = await FeedStream.OpenAsync(alice, id);
        await using var bobStream = await FeedStream.OpenAsync(bob, id);
        Assert.Equal(HttpStatusCode.OK, aliceStream.StatusCode);
        Assert.Equal("text/event-stream", aliceStream.Response.Content.Headers.ContentType?.MediaType);

        var posted = await bob.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text = "Brb, getting snacks 🍕" });

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        var eventId = (await posted.Content.ReadFromJsonAsync<OocPosted>())!.EventId;
        foreach (var stream in new[] { aliceStream, bobStream })
        {
            var received = (await stream.NextAsync())!;
            Assert.Equal(eventId.ToString(System.Globalization.CultureInfo.InvariantCulture), received.Id);
            var ooc = Ooc(received);
            Assert.Equal((bobMe.Id, "bob", "Brb, getting snacks 🍕"), (ooc.AuthorId, ooc.Author, ooc.Text));
        }
    }

    private static async Task<long> PostOk(HttpClient client, long id, string text)
    {
        var response = await client.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OocPosted>())!.EventId;
    }

    private static string Id(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task Reconnecting_with_Last_Event_ID_replays_exactly_the_events_after_it_then_goes_live()
    {
        var (id, _, alice, _, bob, _) = await Table();
        var first = await PostOk(alice, id, "one");
        var second = await PostOk(bob, id, "two");
        var third = await PostOk(alice, id, "three");

        await using var stream = await FeedStream.OpenAsync(bob, id, lastEventId: Id(first));
        var replayed = await stream.NextAsync(2);
        var fourth = await PostOk(alice, id, "four");
        var live = (await stream.NextAsync())!;

        Assert.Equal([Id(second), Id(third)], replayed.Select(e => e.Id));
        Assert.Equal(["two", "three"], replayed.Select(e => Ooc(e).Text));
        Assert.Equal((Id(fourth), "four"), (live.Id, Ooc(live).Text));
        Assert.True(await stream.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task A_stream_without_a_cursor_replays_the_whole_feed_and_ids_increase()
    {
        var (id, _, alice, _, bob, _) = await Table();
        await PostOk(alice, id, "one");
        await PostOk(bob, id, "two");

        await using var stream = await FeedStream.OpenAsync(alice, id);
        var events = await stream.NextAsync(2);

        Assert.Equal(["one", "two"], events.Select(e => Ooc(e).Text));
        Assert.True(long.Parse(events[0].Id!, System.Globalization.CultureInfo.InvariantCulture)
            < long.Parse(events[1].Id!, System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>The tests' own reading of the stream: an event that never comes must leave a trace of what did (#138).</summary>
    [Fact]
    public async Task A_test_that_waits_in_vain_for_an_event_says_which_events_came_before()
    {
        var (id, _, alice, _, _, _) = await Table();
        var first = await PostOk(alice, id, "one");
        await PostOk(alice, id, "two" + new string('x', 500) + "THE-END");
        await using var whole = await FeedStream.OpenAsync(alice, id);
        await using var newest = await FeedStream.OpenAsync(alice, id, lastEventId: Id(first));

        // Read first, so the short waits below are in vain however slowly the events come.
        await whole.NextAsync(2);
        await newest.NextAsync(1);

        var two = await Assert.ThrowsAsync<TimeoutException>(() => whole.UntilAsync("dm_turn", TimeSpan.FromMilliseconds(200)));
        var one = await Assert.ThrowsAsync<TimeoutException>(() => newest.UntilAsync("dm_turn", TimeSpan.FromMilliseconds(200)));

        // A run of one type is one entry; a single event shows the start of its data.
        const string At = @"\+\d+\.\d\ds";
        Assert.Matches($@"^Waited in vain for dm_turn\. No event for 0\.2 s\. The stream brought {At} ping; {At} to {At} 2 x ooc; now it is {At}\.$", two.Message);
        Assert.Matches($@" The stream brought {At} ping; {At} ooc \{{.*""two.*…; now it is {At}\.$", one.Message);
        Assert.DoesNotContain("THE-END", one.Message);
    }

    [Fact]
    public void What_a_stream_brought_is_told_by_its_newest_entries_and_how_many_were_left_out()
    {
        var read = Enumerable.Range(0, FeedStream.ListedEntries + 5).Select(i => (TimeSpan.FromSeconds(i), i % 2 == 0 ? "even" : "odd", $"#{i}")).ToList();

        Assert.StartsWith("(5 earlier entries left out) +5.00s odd #5; +6.00s even #6; ", FeedStream.Describe(read));
        Assert.EndsWith("; +34.00s even #34", FeedStream.Describe(read));
        Assert.StartsWith("+5.00s odd #5; ", FeedStream.Describe(read[5..]));
    }

    [Fact]
    public async Task A_new_connection_can_resume_with_after_and_the_Last_Event_ID_header_wins_over_it()
    {
        var (id, _, alice, _, _, _) = await Table();
        var first = await PostOk(alice, id, "one");
        var second = await PostOk(alice, id, "two");
        await PostOk(alice, id, "three");

        await using var byQuery = await FeedStream.OpenAsync(alice, id, query: $"?after={first}");
        await using var both = await FeedStream.OpenAsync(alice, id, lastEventId: Id(second), query: $"?after={first}");

        Assert.Equal(["two", "three"], (await byQuery.NextAsync(2)).Select(e => Ooc(e).Text));
        Assert.Equal("three", Ooc((await both.NextAsync())!).Text);
        Assert.True(await both.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("1.5")]
    public async Task A_malformed_cursor_is_rejected(string cursor)
    {
        var (id, _, alice, _, _, _) = await Table();

        await using var byHeader = await FeedStream.OpenAsync(alice, id, lastEventId: cursor);
        await using var byQuery = await FeedStream.OpenAsync(alice, id, query: $"?after={Uri.EscapeDataString(cursor)}");

        Assert.Equal(HttpStatusCode.BadRequest, byHeader.StatusCode);
        Assert.Equal("invalid_event_id", await byHeader.Response.ErrorCode());
        Assert.Equal(HttpStatusCode.BadRequest, byQuery.StatusCode);
    }

    [Fact]
    public async Task Only_the_host_and_the_players_may_follow_or_chat_everyone_else_gets_404()
    {
        var (id, admin, alice, _, _, _) = await Table();
        var (carol, _) = await _app.ActiveUser(admin, "carol");
        var (dave, _) = await _app.ActiveUser(admin, "dave");
        var code = (await alice.GetAdventure(id)).InviteCode;
        (await dave.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();

        foreach (var outsider in new[] { admin, carol, dave })
        {
            await using var stream = await FeedStream.OpenAsync(outsider, id);
            var post = await outsider.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text = "hello?" });
            Assert.Equal(HttpStatusCode.NotFound, stream.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, post.StatusCode);
            Assert.Equal("not_found", await post.ErrorCode());
        }
        await using var anonymous = await FeedStream.OpenAsync(_app.Browser(), id);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await using var missing = await FeedStream.OpenAsync(alice, id + 1000);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    public static TheoryData<string, string> InvalidMessages() => new()
    {
        { "", "invalid_ooc_message" },
        { "   \n ", "invalid_ooc_message" },
        { "\u200B\u200B \u2060", "invalid_ooc_message" },
        { "\u202E\u2066", "invalid_ooc_message" },
        { new string('x', 2001), "ooc_message_too_long" },
        { "bell\u0007", "invalid_characters" },
    };

    [Theory]
    [MemberData(nameof(InvalidMessages))]
    public async Task Invalid_ooc_messages_are_rejected(string text, string error)
    {
        var (id, _, alice, _, _, _) = await Table();

        var response = await alice.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, await response.ErrorCode());
    }

    [Fact]
    public async Task An_ooc_message_keeps_its_line_breaks_and_loses_surrounding_space()
    {
        var (id, _, alice, aliceMe, _, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(alice, id);
        var longest = new string('y', 2000);

        await PostOk(alice, id, "  Line one\nLine two\t!  ");
        await PostOk(alice, id, longest);

        var events = await stream.NextAsync(2);
        Assert.Equal("Line one\nLine two\t!", Ooc(events[0]).Text);
        Assert.Equal(longest, Ooc(events[1]).Text);
        Assert.Equal(("alice", aliceMe.Id), (Ooc(events[0]).Author, Ooc(events[0]).AuthorId));
    }

    [Fact]
    public async Task Bidirectional_overrides_are_removed_so_a_message_cannot_display_reversed()
    {
        var (id, _, alice, _, _, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(alice, id);

        await PostOk(alice, id, "I say \u202Eyes\u202C, you say \u2067no\u2069 👨‍👩‍👧");

        Assert.Equal("I say yes, you say no 👨‍👩‍👧", Ooc((await stream.NextAsync())!).Text);
    }

    [Fact]
    public async Task A_finished_adventure_takes_no_more_ooc_messages_but_still_replays()
    {
        var (id, _, alice, _, _, _) = await Table();
        await PostOk(alice, id, "gg");
        // No API finishes an adventure yet, so set the state directly.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE adventures SET state = 'finished' WHERE id = $id";
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        var response = await alice.PostAsJsonAsync($"/api/adventures/{id}/ooc", new { text = "one more" });
        await using var stream = await FeedStream.OpenAsync(alice, id);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("adventure_finished", await response.ErrorCode());
        Assert.Equal("gg", Ooc((await stream.NextAsync())!).Text);
    }

    [Fact]
    public async Task Concurrent_posts_arrive_once_each_in_the_order_they_were_stored()
    {
        var (id, _, alice, _, bob, _) = await Table();
        await using var stream = await FeedStream.OpenAsync(alice, id);

        var posts = Enumerable.Range(0, 30)
            .Select(i => PostOk(i % 2 == 0 ? alice : bob, id, $"message {i}"))
            .ToList();
        var stored = await Task.WhenAll(posts);
        var received = await stream.NextAsync(30);

        var receivedIds = received.Select(e => long.Parse(e.Id!, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal(stored.Order(), receivedIds);
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"message {i}").Order(), received.Select(e => Ooc(e).Text).Order());
        Assert.True(await stream.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task Streams_opened_while_messages_are_being_posted_get_every_message_exactly_once()
    {
        var (id, _, alice, _, bob, _) = await Table();
        const int count = 60;

        var posts = Enumerable.Range(0, count).Select(i => PostOk(i % 2 == 0 ? alice : bob, id, $"m{i}")).ToList();
        var streams = new List<FeedStream>();
        for (var i = 0; i < 6; i++)
        {
            streams.Add(await FeedStream.OpenAsync(i % 2 == 0 ? alice : bob, id));
        }
        var stored = (await Task.WhenAll(posts)).Order().ToList();

        try
        {
            foreach (var stream in streams)
            {
                var ids = (await stream.NextAsync(count)).Select(e => long.Parse(e.Id!, System.Globalization.CultureInfo.InvariantCulture));
                Assert.Equal(stored, ids);
                Assert.True(await stream.QuietForAsync(TimeSpan.FromMilliseconds(100)));
            }
        }
        finally
        {
            foreach (var stream in streams)
            {
                await stream.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task An_ooc_post_waits_for_the_running_command_of_its_adventure_only()
    {
        var (id, _, alice, _, _, _) = await Table();
        var other = await alice.CreateAdventureOk("Another tale");
        var queue = _app.Services.GetRequiredService<AdventureCommandQueue>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = queue.RunAsync(id, () => gate.Task);

        var waiting = PostOk(alice, id, "after the blocker");
        await PostOk(alice, other.Id, "elsewhere").WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        Assert.False(waiting.IsCompleted);
        gate.SetResult();
        await blocker;
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Every_change_to_an_adventure_waits_for_its_running_command()
    {
        var (id, admin, alice, _, _, _) = await Table();
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var (dave, daveMe) = await _app.ActiveUser(admin, "dave");
        var code = (await alice.GetAdventure(id)).InviteCode;
        (await dave.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();
        var settings = await alice.GetAdventure(id);
        var queue = _app.Services.GetRequiredService<AdventureCommandQueue>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = queue.RunAsync(id, () => gate.Task);

        var changes = new List<Task<HttpResponseMessage>>
        {
            alice.PutAsJsonAsync($"/api/adventures/{id}", new
            {
                title = "Renamed", settings.Premise, settings.Genre, settings.Tone, settings.Lines, settings.Veils, settings.ProviderId,
                settings.DeathMode, settings.Attributes, settings.AttributeMin, settings.AttributeMax, settings.MaxPlayers, settings.MaxHp,
            }),
            alice.PostAsync($"/api/adventures/{id}/join-requests/{daveMe.Id}/reject", null),
            carol.PostAsJsonAsync("/api/adventures/join", new { code }),
        };
        await Task.Delay(150);

        Assert.All(changes, c => Assert.False(c.IsCompleted));
        gate.SetResult();
        await blocker;
        var responses = await Task.WhenAll(changes).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));

        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBlocker = queue.RunAsync(id, () => secondGate.Task);
        var more = new List<Task<HttpResponseMessage>>
        {
            alice.PostAsync($"/api/adventures/{id}/invite-code", null),
            alice.PostAsync($"/api/adventures/{id}/join-requests/{carolMe.Id}/approve", null),
        };
        await Task.Delay(150);
        Assert.All(more, c => Assert.False(c.IsCompleted));
        secondGate.SetResult();
        await secondBlocker;
        var moreResponses = await Task.WhenAll(more).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(moreResponses, r => Assert.True(r.IsSuccessStatusCode, r.StatusCode.ToString()));

        var thirdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdBlocker = queue.RunAsync(id, () => thirdGate.Task);
        var delete = alice.DeleteAsync($"/api/adventures/{id}");
        await Task.Delay(150);
        Assert.False(delete.IsCompleted);
        thirdGate.SetResult();
        await thirdBlocker;
        Assert.Equal(HttpStatusCode.NoContent, (await delete.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
    }

    [Fact]
    public async Task Character_changes_wait_for_the_running_command_of_their_adventure()
    {
        var (id, _, _, _, bob, _) = await Table();
        var queue = _app.Services.GetRequiredService<AdventureCommandQueue>();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = queue.RunAsync(id, () => gate.Task);
        var create = bob.CreateCharacter(id, CharacterApi.Mira());
        await Task.Delay(150);
        Assert.False(create.IsCompleted);
        gate.SetResult();
        await blocker;
        var created = await create.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var sheet = (await created.Content.ReadFromJsonAsync<CharacterSheet>())!;

        var secondGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondBlocker = queue.RunAsync(id, () => secondGate.Task);
        var changes = new List<Task<HttpResponseMessage>>
        {
            bob.PutAsJsonAsync($"/api/adventures/{id}/characters/{sheet.Id}", new { name = "Mira the Bold", concept = "Cartographer" }),
            bob.PutAsJsonAsync($"/api/adventures/{id}/characters/{sheet.Id}/attributes",
                new { attributes = CharacterApi.Values(("Strength", 0), ("Agility", 1), ("Wits", 2), ("Charm", 3)) }),
        };
        await Task.Delay(150);
        Assert.All(changes, c => Assert.False(c.IsCompleted));
        secondGate.SetResult();
        await secondBlocker;
        var responses = await Task.WhenAll(changes).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
    }

    [Fact]
    public async Task Ooc_text_is_stored_only_in_the_feed_never_in_the_event_log_the_dm_reads()
    {
        var (id, _, alice, _, _, _) = await Table();
        const string secret = "OOC-ONLY-7f3a: the DM must never read this";

        await PostOk(alice, id, secret);

        // Every table counts, including the event log tables later tickets add: only the feed may hold OOC text.
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        Assert.Equal(["feed_events"], TablesContaining(connection, "OOC-ONLY-7f3a"));
    }

    [Fact]
    public async Task A_cursor_beyond_every_id_this_server_handed_out_resets_the_client_and_replays_everything()
    {
        var (id, _, alice, _, bob, _) = await Table();
        await PostOk(alice, id, "one");

        // E.g. a tab that was open before the database was restored from an older backup.
        await using var stream = await FeedStream.OpenAsync(bob, id, lastEventId: "9223372036854775807");
        var reset = (await stream.NextAsync())!;
        var replayed = (await stream.NextAsync())!;
        await PostOk(alice, id, "two");
        var live = (await stream.NextAsync())!;

        Assert.Equal(("reset", null), (reset.Type, reset.Id));
        Assert.Equal("one", Ooc(replayed).Text);
        Assert.Equal("two", Ooc(live).Text);
    }

    [Fact]
    public async Task Live_only_events_reach_streams_without_an_id_and_a_late_stream_starts_from_a_snapshot()
    {
        var (id, _, alice, _, bob, _) = await Table();
        var hub = _app.Services.GetRequiredService<FeedHub>();
        await using var early = await FeedStream.OpenAsync(alice, id);
        using var live = hub.StartLive(id, "turn:1", text => new FeedEvent(0, "dm_snapshot", JsonSerializer.Serialize(text), "turn:1"));
        hub.AppendLive(id, "turn:1", "The door ", new FeedEvent(0, "dm_delta", "\"The door \"", "turn:1"));
        var firstDelta = (await early.NextAsync())!;

        await using var late = await FeedStream.OpenAsync(bob, id);
        var snapshot = (await late.NextAsync())!;
        hub.AppendLive(id, "turn:1", "creaks.", new FeedEvent(0, "dm_delta", "\"creaks.\"", "turn:1"));
        var final = await _app.Services.GetRequiredService<FeedStore>()
            .AppendAsync(id, "dm_turn", "\"The door creaks.\"", DateTimeOffset.UtcNow, "turn:1");
        hub.Publish(id, final);

        Assert.Equal(("dm_delta", null, "\"The door \""), (firstDelta.Type, firstDelta.Id, firstDelta.Data));
        Assert.Equal(["dm_delta", "dm_turn"], (await early.NextAsync(2)).Select(e => e.Type));
        Assert.Equal(("dm_snapshot", null, "\"The door \""), (snapshot.Type, snapshot.Id, snapshot.Data));
        var rest = await late.NextAsync(2);
        Assert.Equal(["dm_delta", "dm_turn"], rest.Select(e => e.Type));
        Assert.Equal(Id(final.Id), rest[1].Id);
        await using var after = await FeedStream.OpenAsync(bob, id);
        Assert.Equal("dm_turn", (await after.NextAsync())!.Type);
        Assert.True(await after.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    [Fact]
    public async Task A_live_text_that_finished_while_the_stream_replayed_is_not_shown_again_after_its_final_event()
    {
        var (id, _, alice, _, _, _) = await Table();
        var hub = _app.Services.GetRequiredService<FeedHub>();
        using var live = hub.StartLive(id, "turn:2", text => new FeedEvent(0, "dm_snapshot", JsonSerializer.Serialize(text), "turn:2"));
        hub.AppendLive(id, "turn:2", "Almost", new FeedEvent(0, "dm_delta", "\"Almost\"", "turn:2"));
        // The finished turn is committed, but not yet published, when the stream subscribes and replays.
        var final = await _app.Services.GetRequiredService<FeedStore>()
            .AppendAsync(id, "dm_turn", "\"Almost done.\"", DateTimeOffset.UtcNow, "turn:2");

        await using var stream = await FeedStream.OpenAsync(alice, id);
        var replayed = (await stream.NextAsync())!;
        hub.Publish(id, final);

        Assert.Equal(("dm_turn", Id(final.Id)), (replayed.Type, replayed.Id));
        Assert.True(await stream.QuietForAsync(TimeSpan.FromMilliseconds(200)), "a stale snapshot or delta followed the final turn");
    }

    [Fact]
    public async Task A_regenerated_turn_streams_again_under_a_fresh_live_key()
    {
        var (id, _, alice, _, _, _) = await Table();
        var hub = _app.Services.GetRequiredService<FeedHub>();
        var store = _app.Services.GetRequiredService<FeedStore>();
        await using var stream = await FeedStream.OpenAsync(alice, id);
        // The stream answers before it has replayed the database: wait until it is past its replay, or it might replay the first
        // attempt's final event and then (rightly) skip that attempt's live text.
        await PostOk(alice, id, "marker");
        Assert.Equal("ooc", (await stream.NextAsync())!.Type);
        // Each streamed attempt of turn 42 gets its own key; the payloads name the turn the client replaces.
        using (hub.StartLive(id, "turn:42:1", text => new FeedEvent(0, "dm_snapshot", text, "turn:42:1")))
        {
            hub.AppendLive(id, "turn:42:1", "First try", new FeedEvent(0, "dm_delta", "First try", "turn:42:1"));
            hub.Publish(id, await store.AppendAsync(id, "dm_turn", "First try.", DateTimeOffset.UtcNow, "turn:42:1"));
        }
        Assert.Equal(["dm_delta", "dm_turn"], (await stream.NextAsync(2)).Select(e => e.Type));

        using (hub.StartLive(id, "turn:42:2", text => new FeedEvent(0, "dm_snapshot", text, "turn:42:2")))
        {
            hub.AppendLive(id, "turn:42:2", "Second try", new FeedEvent(0, "dm_delta", "Second try", "turn:42:2"));
            hub.Publish(id, await store.AppendAsync(id, "dm_turn", "Second try.", DateTimeOffset.UtcNow, "turn:42:2"));
        }

        Assert.Equal(["dm_delta:Second try", "dm_turn:Second try."], (await stream.NextAsync(2)).Select(e => $"{e.Type}:{e.Data}"));
    }

    [Fact]
    public async Task A_feed_event_appended_in_a_rolled_back_transaction_never_appears()
    {
        var (id, _, alice, _, _, _) = await Table();
        var db = _app.Services.GetRequiredService<GhostQuillDM.Data.Db>();

        await using (var connection = await db.OpenAsync())
        {
            await using var rolledBack = connection.BeginTransaction();
            await FeedStore.AppendAsync(connection, rolledBack, id, "ooc", "{\"text\":\"gone\"}", DateTimeOffset.UtcNow);
            await rolledBack.RollbackAsync();
            await using var committed = connection.BeginTransaction();
            await FeedStore.AppendAsync(connection, committed, id, "ooc", "{\"text\":\"kept\"}", DateTimeOffset.UtcNow);
            await committed.CommitAsync();
        }

        await using var stream = await FeedStream.OpenAsync(alice, id);
        Assert.Equal("{\"text\":\"kept\"}", (await stream.NextAsync())!.Data);
        Assert.True(await stream.QuietForAsync(TimeSpan.FromMilliseconds(200)));
    }

    /// <summary>The tables with a column value containing <paramref name="needle"/>.</summary>
    private static List<string> TablesContaining(SqliteConnection connection, string needle)
    {
        var tables = Query(connection, "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        return tables.Where(table =>
        {
            var columns = Query(connection, $"SELECT name FROM pragma_table_info('{table}')");
            var condition = string.Join(" OR ", columns.Select(c => $"instr(CAST(\"{c}\" AS TEXT), $needle) > 0"));
            using var search = connection.CreateCommand();
            search.CommandText = $"SELECT EXISTS (SELECT 1 FROM \"{table}\" WHERE {condition})";
            search.Parameters.AddWithValue("$needle", needle);
            return (long)search.ExecuteScalar()! == 1;
        }).ToList();
    }

    private static List<string> Query(SqliteConnection connection, string sql)
    {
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
}
