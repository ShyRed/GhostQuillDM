using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// Where the feed screen opens and its bar (wwwroot/js/reading-position.js): the page opens at the newest round once the replay is over,
/// never moves by itself afterwards, and the bar leads to a new round or to the action box. The real module runs with the real story panel in
/// a JavaScript engine; each round is 1000 px high on a screen of 800 px, below a header of 100 px.
/// </summary>
public sealed class ReadingPositionTests : IDisposable
{
    private const string Harness =
        """
        globalThis.timers = new Map();
        globalThis.setTimeout = (callback, ms) => { const id = timers.size + 1; timers.set(id, { callback, ms }); return id; };
        globalThis.clearTimeout = (id) => { timers.delete(id); };
        // Runs the timers due within `ms`.
        globalThis.pass = (ms) => { for (const [id, timer] of [...timers]) if (timer.ms <= ms) { timers.delete(id); timer.callback(); } };
        globalThis.localStorage = { getItem: () => null, setItem: () => {} };
        globalThis.navigator = { language: 'en' };
        document.documentElement = {};
        globalThis.fetch = async () => ({ status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => dictionary });

        globalThis.listeners = {};
        globalThis.scrolls = 0;
        globalThis.window = {
          innerHeight: 800, scrollY: 0, history: { scrollRestoration: 'auto' },
          addEventListener: (type, listener) => { (listeners[type] ??= new Set()).add(listener); },
          removeEventListener: (type, listener) => { listeners[type]?.delete(listener); },
          scrollTo: (x, y) => { scrolls += 1; window.scrollY = y; },
        };
        globalThis.fire = (type) => { for (const listener of listeners[type] ?? []) listener({}); };
        globalThis.readerScrollsTo = (y) => { fire('wheel'); window.scrollY = y; fire('scroll'); };
        const boxAt = (top, height) => ({ top: top - window.scrollY, bottom: top - window.scrollY + height, height });
        const topbar = { getBoundingClientRect: () => ({ top: 0, bottom: 100, height: 100 }) };
        const announcer = { textContent: '' };
        document.querySelector = () => topbar;
        document.getElementById = (id) => (id === 'announcer' ? announcer : null);
        globalThis.said = () => announcer.textContent;
        // Rounds stand below each other from 500 px on.
        Element.prototype.getBoundingClientRect = function () {
          const index = this.classes.has('turn') ? this.parentNode.childNodes.filter((n) => n.classes?.has('turn')).indexOf(this) : -1;
          return index < 0 ? { top: 740, bottom: 800, height: this.hidden ? 0 : 60 } : boxAt(500 + 1000 * index, 1000);
        };
        globalThis.focused = null;
        Element.prototype.focus = function () { globalThis.focused = this; };

        // The feed screen's parts: the real story, and a stand-in for the round's panel whose action box is below the whole story.
        globalThis.open = (state, round) => {
          globalThis.round = null;
          globalThis.waiting = false;
          globalThis.wrote = false;
          globalThis.openings = 0;
          globalThis.story = storyPanel({ id: 1, role: 'player', state });
          const phase = {
            round: () => globalThis.round,
            awaitsAction: () => waiting,
            actionBox: { getBoundingClientRect: () => boxAt(600 + 1000 * story.rounds(), 200) },
            write: () => { globalThis.wrote = true; },
          };
          globalThis.position = readingPosition({ story, phase, state, onOpened: () => { openings += 1; } });
          position.connected();
          if (round) roundIs(round, 'players');
        };
        globalThis.roundIs = (number, phase) => { globalThis.round = { round: number, phase }; position.roundChanged(); };
        globalThis.event = (type, data, live = false) => { story.handle(type, data); position.event(type, data, live); };
        globalThis.at = '2026-12-20T10:00:00Z';
        globalThis.starts = (n) => event('dm_turn_started', { roundId: n + 1, round: n, actions: [], at });
        globalThis.streams = (n) => event('dm_turn_delta', { roundId: n + 1, round: n, attempt: 1, text: 'The door opens.' }, true);
        globalThis.ends = (n) => event('dm_turn', { roundId: n + 1, round: n, attempt: 1, text: 'Text.', kind: 'generated', at });
        globalThis.replay = (from, to) => { for (let n = from; n <= to; n++) { if (n > 0) starts(n); ends(n); } };
        // What the bar says and offers; empty while it is hidden.
        globalThis.bar = () => visible(position.node).replace(/\s+/g, ' ').trim();
        globalThis.press = () => find(position.node, (n) => n.tag === 'button').dispatch('click');
        """;

    private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

    public ReadingPositionTests()
    {
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.SetValue("dictionaryJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
        _engine.Execute("globalThis.dictionary = JSON.parse(dictionaryJson);");
        _engine.Execute(Harness);
        _engine.Modules.Add("harness", """
            import { storyPanel } from './js/views/feed.js';
            import { readingPosition } from './js/reading-position.js';
            import { setLanguage } from './js/i18n.js';
            globalThis.storyPanel = storyPanel;
            globalThis.readingPosition = readingPosition;
            await setLanguage('en');
            """);
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    private void Run(string script) => _engine.Execute(script);

    private string Text(string expression) => _engine.Evaluate(expression).AsString();

    private double Number(string expression) => _engine.Evaluate(expression).AsNumber();

    // The top of a round's article (its index is its number here), 8 px below the header.
    private static double TopOf(int round) => 500 + (1000.0 * round) - 100 - 8;

    [Fact]
    public void The_page_opens_at_the_top_of_the_newest_round_and_scrolls_once_for_the_whole_replay()
    {
        Run("open('active', 6); replay(0, 5);");
        Assert.Equal(0, Number("scrolls"));

        Run("pass(250);");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
        Assert.Equal(1, Number("scrolls"));
        Assert.Equal(1, Number("openings"));
        Assert.Equal("", Text("bar()"));
        Assert.Equal("", Text("said()"));
    }

    [Fact]
    public void A_pause_in_the_replay_does_not_open_the_page_at_an_older_round()
    {
        Run("open('active', 6); replay(0, 2); pass(250);");
        Assert.Equal(0, Number("scrolls"));

        Run("replay(3, 5); pass(250);");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
    }

    [Fact]
    public void A_finished_adventure_waits_for_its_end_before_it_opens()
    {
        Run("open('finished'); roundIs(5, 'none'); replay(0, 2); pass(250);");
        Assert.Equal(0, Number("scrolls"));

        Run("replay(3, 5); event('adventure_state', { state: 'finished', at }); pass(250);");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
    }

    [Fact]
    public void The_page_opens_at_the_round_the_dm_is_writing_as_soon_as_its_text_streams()
    {
        Run("open('active'); roundIs(6, 'writing'); replay(0, 5); starts(6); streams(6);");

        Assert.Equal(TopOf(6), Number("window.scrollY"));
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void An_opening_alone_leaves_the_page_at_its_top()
    {
        Run("open('active', 1); replay(0, 0); pass(250);");

        Assert.Equal(0, Number("scrolls"));
        Assert.Equal(1, Number("openings"));
    }

    [Fact]
    public void A_reader_who_moved_while_the_page_was_opening_stays_and_the_bar_leads_to_the_newest_round()
    {
        Run("open('active', 6); replay(0, 3); readerScrollsTo(40); replay(4, 5); pass(250);");

        Assert.Equal(40, Number("window.scrollY"));
        Assert.Equal("Round 5 is here Read it ↓", Text("bar()"));
    }

    [Fact]
    public void Without_the_rounds_view_the_page_still_opens_after_a_longer_silence()
    {
        Run("open('active'); replay(0, 5); pass(250);");
        Assert.Equal(0, Number("openings"));

        Run("pass(10000);");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
    }

    [Fact]
    public void A_new_round_never_moves_the_reader_and_the_bar_follows_it_until_it_is_read()
    {
        Run("open('active', 6); replay(0, 5); pass(250); readerScrollsTo(1000); starts(6);");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("bar()"));

        Run("streams(6);");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("bar()"));
        Assert.Equal("", Text("said()"));

        Run("ends(6);");
        Assert.Equal("Round 6 is here Read it ↓", Text("bar()"));
        Assert.Equal("Round 6 is here", Text("said()"));
        Assert.Equal(1000, Number("window.scrollY"));

        Run("press();");

        Assert.Equal(TopOf(6), Number("window.scrollY"));
        Assert.Equal("Round 6", Text("focused.textContent"));
        Assert.Equal("", Text("bar()"));
        // Read once, it does not come back when the reader scrolls up again.
        Run("readerScrollsTo(1000);");
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_new_round_that_only_peeks_in_at_the_bottom_still_gets_the_bar_and_one_further_up_does_not()
    {
        // Its top is at 600 px on the screen, then at 400 px, above the middle.
        Run("open('active', 6); replay(0, 5); pass(250); readerScrollsTo(5900); starts(6);");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("bar()"));
        Assert.Equal(5900, Number("window.scrollY"));

        Run("readerScrollsTo(6100);");

        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_reader_below_the_story_is_pointed_upwards()
    {
        Run("open('active', 6); replay(0, 5); pass(250); readerScrollsTo(9000); starts(6); ends(6);");

        Assert.Equal("Round 6 is here Read it ↑", Text("bar()"));
    }

    [Fact]
    public void A_failed_turn_says_only_that_the_round_has_started()
    {
        Run("open('active', 6); replay(0, 5); pass(250); readerScrollsTo(1000); starts(6);");
        Run("event('dm_turn_failed', { roundId: 7, round: 6, attempt: 1, error: 'timeout', at });");

        Assert.Equal("Round 6 has started Read it ↓", Text("bar()"));
    }

    [Fact]
    public void The_bar_offers_the_action_box_while_it_is_the_users_turn_and_the_box_is_out_of_sight()
    {
        Run("open('active', 6); replay(0, 5); waiting = true; pass(250);");
        Assert.Equal("Your turn · Round 6 Write your action", Text("bar()"));

        Run("press();");
        Assert.True(_engine.Evaluate("wrote").AsBoolean());

        Run("readerScrollsTo(6400);");
        Assert.Equal("", Text("bar()"));

        Run("readerScrollsTo(1000); waiting = false; roundIs(6, 'players');");
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_restored_database_opens_the_page_anew()
    {
        Run("open('active', 6); replay(0, 5); pass(250); readerScrollsTo(1000); story.reset(); position.reset(); replay(0, 5); pass(250);");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
        Assert.Equal(2, Number("openings"));
    }

    [Fact]
    public void Leaving_the_screen_removes_every_listener_and_gives_the_scroll_position_back_to_the_browser()
    {
        Run("open('active', 6);");
        Assert.Equal("manual", Text("window.history.scrollRestoration"));

        Run("position.stop();");

        Assert.Equal("auto", Text("window.history.scrollRestoration"));
        Assert.Equal(0, Number("Object.values(listeners).reduce((sum, set) => sum + set.size, 0)"));
        Assert.Equal(0, Number("timers.size"));
    }
}
