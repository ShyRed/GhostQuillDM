using System.Globalization;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

/// <summary>
/// The playing page (#102, spec §8 "Feed screen"): the real web UI in a <see cref="BrowserTab"/> against the real server, with adventures of many
/// rounds written straight into the feed. How it is laid out and what the stream brings is in <see cref="FeedViewTests"/>.
/// </summary>
public sealed class PlayingPageTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private Table _table = null!;
    private readonly List<BrowserTab> _tabs = [];

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, FakeLlmServer.Reply("The tide turns."));
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        }
        await _table.StartOk();
        await _table.WaitForPhaseAsync(1, "players");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(t => t.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Feed => $"#/adventures/{_table.Id}/feed";

    /// <summary>Writes rounds <paramref name="from"/> to <paramref name="to"/> into the feed, an OOC message each, and the chapters given by their rounds.</summary>
    private void Told(int from, int to, params (int First, int Last)[] chapters)
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql, string? data = null)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", _table.Id);
            command.Parameters.AddWithValue("$data", data ?? "");
            command.ExecuteNonQuery();
        }
        void Event(string type, string data) =>
            Run($"INSERT INTO feed_events (adventure_id, type, data, created_at) VALUES ($id, '{type}', $data, '2026-12-01T00:00:00Z')", data);
        const string at = "\"at\":\"2026-12-01T00:00:00Z\"";
        for (var round = from; round <= to; round++)
        {
            Event("dm_turn_started", $$"""{"roundId":{{1000 + round}},"round":{{round}},"attempt":1,"forced":false,"actions":[{"characterName":"Mira","holdingBack":false,"text":"Action {{round}}."}],{{at}}}""");
            Event("dm_turn", $$"""{"roundId":{{1000 + round}},"round":{{round}},"attempt":1,"text":"The DM tells round {{round}}.","kind":"generated",{{at}}}""");
            Event("ooc", $$"""{"author":"bob","authorId":{{_table.BobMe.Id}},"text":"Message {{round}}",{{at}}}""");
        }
        if (chapters.Length > 0)
        {
            // These rounds are in the feed only; the table wants a chapter to end with a played one.
            Run("DROP TRIGGER chapters_of_final_rounds");
        }
        foreach (var (first, last) in chapters)
        {
            Run($"""
                INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
                VALUES ($id, {first}, {last}, 'fallback', 'What happened from {first} to {last}.', {last - first + 1}, '2026-12-01T00:00:00Z')
                """);
        }
        transaction.Commit();
    }

    private BrowserTab Open(HttpClient who)
    {
        var tab = new BrowserTab(new SimulatedBrowser(who), Feed);
        _tabs.Add(tab);
        tab.Heard();
        return tab;
    }

    private static int Count(BrowserTab tab, string selector) =>
        int.Parse(tab.Run($"return document.getElementById('app').querySelectorAll('{selector}').length;"), CultureInfo.InvariantCulture);

    [Fact]
    public void Opening_the_page_costs_the_same_with_three_hundred_rounds_as_with_sixty()
    {
        const string measure = "return [requests.filter((r) => r.includes('/adventures/')).join(), document.getElementById('app').querySelectorAll('.turn').length, document.getElementById('app').querySelectorAll('.ooc-message').length, all(document.getElementById('app'), () => true).length].join(' ; ');";
        Told(1, 60);
        var short_ = Open(_table.Bob).Run(measure);
        Told(61, 300);

        var tab = Open(_table.Bob);

        Assert.Equal(short_, tab.Run(measure));
        Assert.Equal((3, 50), (Count(tab, ".turn"), Count(tab, ".ooc-message")));
        Assert.Contains("The DM tells round 298.", tab.Page);
        Assert.Contains("The DM tells round 300.", tab.Page);
        Assert.DoesNotContain("The DM tells round 297.", tab.Page);
        // The stream goes on where the slice ends.
        Assert.Equal($"/api/adventures/{_table.Id}/events?after={_app.Scalar("SELECT MAX(id) FROM feed_events")}", tab.Run("return streams.at(-1).url;"));
        Assert.Equal("h3: Round 300", tab.Focused);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("player")]
    public void Every_older_round_and_message_can_be_reached(string role)
    {
        Told(1, 45, (0, 11), (12, 24));
        var tab = Open(role == "host" ? _table.Alice : _table.Bob);
        Assert.Contains("The story so far: 2 chapters, rounds 0–24", tab.Page);

        tab.Press("Show rounds 38–42");
        Assert.Equal(8, Count(tab, ".turn"));

        tab.Run("const d = document.getElementById('app').querySelector('.so-far').querySelector('details'); d.open = true; d.dispatch('toggle');");
        Assert.Contains("What happened from 12 to 24.", tab.Page);
        tab.Press("Read from round 12");
        Assert.Equal("h3: Round 12", tab.Focused);
        Assert.Equal(34, Count(tab, ".turn"));

        tab.Press("Read from the beginning");
        Assert.Equal("h3: Opening", tab.Focused);
        Assert.Equal(46, Count(tab, ".turn"));
        for (var round = 1; round <= 45; round++)
        {
            Assert.Contains($"Action {round}. The DM tells round {round}.", tab.Page);
        }
        Assert.Contains("The tide turns.", tab.Page);
        // Only the newest round has the edit window's badge.
        Assert.Equal(1, Count(tab, ".turn-window") - int.Parse(tab.Run("return [...document.getElementById('app').querySelectorAll('.turn-window')].filter((n) => n.hidden).length;"), CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Older_messages_are_loaded_fifty_at_a_time()
    {
        Told(1, 120);
        var tab = Open(_table.Bob);
        Assert.DoesNotContain("Message 70 ", tab.Page);

        tab.Press("Show older messages");
        Assert.Contains("Message 21 ", tab.Page);
        Assert.Equal(100, Count(tab, ".ooc-message"));
        tab.Press("Show older messages");

        Assert.Contains("Message 1 ", tab.Page);
        Assert.Equal(120, Count(tab, ".ooc-message"));
        Assert.False(tab.Offers("Show older messages"));
    }

    [Fact]
    public async Task An_adventure_that_has_not_begun_and_one_that_has_ended_open_too()
    {
        var waiting = (await _table.Alice.CreateAdventureOk()).Id;
        using var before = new BrowserTab(new SimulatedBrowser(_table.Alice), $"#/adventures/{waiting}/feed");
        before.Heard();
        Assert.Contains("The story appears here once the host starts the adventure.", before.Page);
        Assert.Equal($"/api/adventures/{waiting}/events", before.Run("return streams.at(-1).url;"));

        Told(1, 12);
        (await _table.Lifecycle("finish")).EnsureSuccessStatusCode();
        var tab = Open(_table.Bob);
        Assert.Contains("The adventure is finished.", tab.Page);
        Assert.Contains("the chat is read-only", tab.Page);
        Assert.Equal("h3: Round 12", tab.Focused);
    }
}
