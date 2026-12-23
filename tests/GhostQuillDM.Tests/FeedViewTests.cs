using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The whole feed screen (<c>feedView</c> in wwwroot/js/views/feed.js) as its parts are connected: the stream, the story, the round's panel, the
/// chat and the reading position, on the screen of <see cref="ReadingPositionTests"/>. The stream and the server's answers are scripted.
/// </summary>
public sealed class FeedViewTests : IDisposable
{
    private const string Harness =
        """
        globalThis.stream = null;
        Intl.NumberFormat ??= class { format(value) { return String(value); } };
        // The action box stands far below the story.
        const measured = Element.prototype.getBoundingClientRect;
        Element.prototype.getBoundingClientRect = function () {
          return this.id === 'action-text' ? { top: 50000 - window.scrollY, bottom: 50200 - window.scrollY, height: 200 } : measured.call(this);
        };
        globalThis.EventSource = class {
          static CONNECTING = 0;
          constructor(url) { this.url = url; this.handlers = {}; globalThis.stream = this; this.lastId = 0; }
          addEventListener(type, handler) { this.handlers[type] = handler; }
          close() { this.closed = true; }
          send(type, data, id = '') { this.handlers[type]({ lastEventId: String(id), data: JSON.stringify(data ?? null) }); }
        };
        // The server: /round answers only at answerRound().
        const adventure = { id: 1, title: 'The Mill', role: 'player', state: 'active', host: { username: 'wren' } };
        const waitingForRound = [];
        globalThis.roundAnswer = null;
        globalThis.answerRound = (number, extra = {}) => {
          roundAnswer = { roundId: number + 1, round: number, phase: 'players', characters: [], myCharacterId: 3, actionMaxLength: 20000, ...extra };
          for (const resolve of waitingForRound.splice(0)) resolve();
        };
        const reply = (body) => ({ status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => body });
        globalThis.requests = [];
        globalThis.fetch = async (url, options = {}) => {
          requests.push(`${options.method ?? 'GET'} ${url}`);
          if (url.endsWith('/roll')) return reply({ ...roundAnswer, myChecks: [{ id: '7-0', attribute: 'Agility', difficulty: 13, roll: { die: 12, modifier: 0, total: 12, success: false } }] });
          if (url.endsWith('/round')) {
            if (!roundAnswer) await new Promise((resolve) => waitingForRound.push(resolve));
            return reply(roundAnswer);
          }
          if (url.endsWith('/characters')) return reply([]);
          return reply(url.startsWith('i18n/') ? dictionary : adventure);
        };
        const app = { me: { id: 2 }, refresh: async () => {} };
        globalThis.openFeed = async () => { globalThis.view = await feedView(app, 1); stream.send('open'); };
        let eventId = 0;
        const stored = (type, data) => stream.send(type, { at, ...data }, ++eventId);
        globalThis.feedStarts = (n) => stored('dm_turn_started', { roundId: n + 1, round: n, actions: [] });
        globalThis.feedEnds = (n) => stored('dm_turn', { roundId: n + 1, round: n, attempt: 1, text: 'Text.', kind: 'generated' });
        globalThis.feedReplays = (from, to) => {
          if (from === 0) stored('adventure_state', { state: 'active' });
          for (let n = from; n <= to; n++) { if (n > 0) feedStarts(n); stored('ooc', { author: 'ben', authorId: 9, text: 'Hello' }); feedEnds(n); }
        };
        globalThis.viewBar = () => { const bar = find(view, (n) => n.classes.has('turn-bar')); return visible(bar).replace(/\s+/g, ' ').trim(); };
        // What was announced since the last call.
        globalThis.heard = () => { const lines = said(); announcer.replaceChildren(); return lines; };
        globalThis.chat = () => find(view, (n) => n.attributes.role === 'log');
        """;

    private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

    public FeedViewTests()
    {
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.SetValue("dictionaryJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
        _engine.Execute("globalThis.dictionary = JSON.parse(dictionaryJson);");
        _engine.Execute(ReadingPositionTests.Harness);
        _engine.Execute(Harness);
        _engine.Modules.Add("harness", """
            import { feedView } from './js/views/feed.js';
            import { setLanguage } from './js/i18n.js';
            globalThis.feedView = feedView;
            await setLanguage('en');
            """);
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    private void Run(string script)
    {
        _engine.Execute(script);
        _engine.Advanced.ProcessTasks();
    }

    private string Text(string expression) => _engine.Evaluate(expression).AsString();

    private double Number(string expression) => _engine.Evaluate(expression).AsNumber();

    [Fact]
    public void The_feed_waits_for_a_slow_round_and_a_pause_in_the_stream_and_opens_once_at_the_newest_round()
    {
        Run("openFeed();");
        Run("feedReplays(0, 4); pass(250);");
        Assert.Equal(0, Number("scrolls"));
        Assert.Equal("off", Text("chat().attributes['aria-live']"));

        Run("answerRound(6); feedReplays(5, 5);");
        Run("pass(250);");

        Assert.Equal(1, Number("scrolls"));
        Assert.Equal(5392, Number("window.scrollY"));
        Assert.Equal("Your turn · Round 6 Write your action", Text("viewBar()"));
        Assert.Equal("polite", Text("chat().attributes['aria-live']"));
        Assert.Equal("", Text("said()"));
    }

    [Fact]
    public void A_live_turn_moves_nothing_and_shows_in_the_bar()
    {
        Run("answerRound(6); openFeed();");
        Run("feedReplays(0, 5);");
        Run("pass(250); readerScrollsTo(1000); scrolls = 0;");

        Run("feedStarts(6); stream.send('dm_turn_delta', { roundId: 7, round: 6, attempt: 1, text: 'The door opens.' });");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("viewBar()"));

        Run("feedEnds(6);");
        Assert.Equal("Round 6 is here Read it ↓", Text("viewBar()"));
        Assert.Equal("Round 6 is here", Text("said()"));
        Assert.Equal(0, Number("scrolls"));
        Assert.Equal(1000, Number("window.scrollY"));
    }

    [Fact]
    public void The_result_of_a_roll_is_announced()
    {
        Run("answerRound(6, { myChecks: [{ id: '7-0', attribute: 'Agility', difficulty: 13 }] }); openFeed();");

        Run("find(view, (n) => n.tag === 'button' && n.textContent === 'Roll').dispatch('click');");

        Assert.Equal("You rolled 12 +0 = 12 against 13: failure.", Text("said()"));
    }

    private const string FailedStart = "stored('adventure_state', { state: 'setup', failure: { stage: 'opening', error: 'timeout' } });";
    private const string FailedRewrite = "stored('dm_turn_failed', { roundId: 6, round: 5, attempt: 2, error: 'timeout', regeneration: true });";
    private const string Finished = "stored('adventure_state', { state: 'finished' });";
    private const string Died = "stored('character_died', { name: 'Mira' });";
    private const string DeadlinePassed = "stored('turn_deadline_passed', { roundId: 7, round: 6 });";

    /// <summary>What the reader must learn although nothing asks for it: failures, the end, a death, and a deadline nobody met.</summary>
    [Theory]
    [InlineData("player", FailedStart, "The DM could not begin: The provider did not answer in time. The host can start the adventure again.")]
    [InlineData("host", FailedStart, "The DM could not begin: The provider did not answer in time. Fix the cause and start the adventure again at the end of its setup.")]
    [InlineData("player", FailedRewrite, "The DM is lost in thought, so this version stays.")]
    [InlineData("host", FailedRewrite, "Rewriting this turn failed: The provider did not answer in time. The previous version stays; you can try again.")]
    [InlineData("player", Finished, "The adventure is finished.")]
    [InlineData("player", Died, "Mira has died.")]
    [InlineData("player", DeadlinePassed, "The turn deadline of round 6 has passed with no action yet: the DM turn starts with the first action.")]
    [InlineData("host", DeadlinePassed, "The turn deadline of round 6 has passed with no action yet: the DM turn starts with the first action, or when you start it.")]
    public void What_the_reader_must_not_miss_is_announced_when_it_happens_and_never_from_the_replay(string role, string happens, string line)
    {
        Run($"adventure.role = '{role}'; answerRound(6); openFeed();");
        Run("feedReplays(0, 5);" + happens);
        Run("pass(250);");
        Assert.Equal(1, Number("scrolls"));
        Assert.Equal("", Text("heard()"));

        Run(happens);
        Assert.Equal(line, Text("heard()"));

        // The server's database was restored: the whole feed comes again.
        Run("stream.send('reset'); eventId = 0; feedReplays(0, 5);" + happens);
        Assert.Equal("", Text("heard()"));
    }

    [Fact]
    public void Ordinary_story_lines_are_not_announced()
    {
        Run("answerRound(6); openFeed();");
        Run("feedReplays(0, 5);");
        Run("pass(250); heard();");

        Run("""
            stored('player_joined', { username: 'cleo' });
            stored('character_joined', { name: 'Ash', player: 'cleo' });
            stored('character_status', { name: 'Ash', status: 'npc' });
            stored('player_left', { username: 'cleo' });
            stored('codex_changed', { entry: 'synopsis' });
            stored('turn_deadline', { seconds: 3600 });
            stored('adventure_state', { state: 'paused' });
            stored('adventure_state', { state: 'active' });
            stored('dm_turn_regenerating', { roundId: 6, round: 5, attempt: 2 });
            stored('dm_turn_failed', { roundId: 6, round: 5, attempt: 2, error: 'adventure_finished', regeneration: true });
            """);

        Assert.Equal("", Text("heard()"));
    }

    [Fact]
    public void Leaving_the_feed_closes_the_stream_and_removes_its_listeners()
    {
        Run("answerRound(6); openFeed();");

        Run("view.cleanup();");

        Assert.True(_engine.Evaluate("stream.closed").AsBoolean());
        Assert.Equal(0, Number("Object.values(listeners).reduce((sum, set) => sum + set.size, 0)"));
    }

    [Fact]
    public async Task The_page_is_no_live_region_and_brings_the_line_for_announcements()
    {
        using var server = new TestApp();
        var html = await server.Browser().GetStringAsync("/");

        Assert.Contains("<main id=\"app\" class=\"page\"></main>", html);
        Assert.Contains("<div id=\"announcer\" class=\"visually-hidden\" role=\"status\" aria-atomic=\"false\"></div>", html);
    }
}
