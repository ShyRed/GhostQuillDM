using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// Where the feed screen opens and its bar (wwwroot/js/reading-position.js): the page opens at the newest round once the newest rounds are drawn,
/// never moves by itself afterwards, and the bar leads to a new round or to the action box. The real module runs with the real story panel in
/// a JavaScript engine; each round is 1000 px high on a screen of 800 px, below a header of 100 px.
/// </summary>
public sealed class ReadingPositionTests : IDisposable
{
    internal const string Harness =
        """
        globalThis.timers = new Map();
        let timerIds = 0;
        globalThis.setTimeout = (callback, ms) => { timerIds += 1; timers.set(timerIds, { callback, ms }); return timerIds; };
        globalThis.clearTimeout = (id) => { timers.delete(id); };
        // Runs the timers due within `ms`.
        globalThis.pass = (ms) => { for (const [id, timer] of [...timers]) if (timer.ms <= ms) { timers.delete(id); timer.callback(); } };
        globalThis.localStorage = { getItem: () => null, setItem: () => {} };
        globalThis.navigator = { language: 'en' };
        globalThis.fetch = async () => ({ status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => dictionary });

        globalThis.listeners = {};
        globalThis.scrolls = 0;
        globalThis.window = {
          innerHeight: 800, scrollY: 0, history: { scrollRestoration: 'auto' },
          addEventListener: (type, listener) => { (listeners[type] ??= new Set()).add(listener); },
          removeEventListener: (type, listener) => { listeners[type]?.delete(listener); },
          scrollTo: (x, y) => { scrolls += 1; window.scrollY = y; },
          scrollBy: (x, y) => { window.scrollY += y; },
        };
        globalThis.fire = (type) => { for (const listener of listeners[type] ?? []) listener({}); };
        globalThis.readerScrollsTo = (y) => { fire('wheel'); window.scrollY = y; fire('scroll'); };
        const boxAt = (top, height) => ({ top: top - window.scrollY, bottom: top - window.scrollY + height, height });
        const topbar = { getBoundingClientRect: () => ({ top: 0, bottom: 100, height: 100 }) };
        const announcer = document.createElement('div');
        document.querySelector = () => topbar;
        document.getElementById = (id) => (id === 'announcer' ? announcer : null);
        globalThis.said = () => announcer.childNodes.map((line) => line.textContent).join(' | ');
        const roundsIn = (node, found = []) => { for (const c of node.childNodes) { if (c.classes?.has('turn')) found.push(c); else roundsIn(c, found); } return found; };
        // Rounds stand below each other from 500 px on.
        Element.prototype.getBoundingClientRect = function () {
          let top = this;
          while (top.parentNode) top = top.parentNode;
          const rounds = roundsIn(top);
          if (this.classes.has('story-earlier')) return boxAt(500, 1000 * roundsIn(this).length);
          const index = rounds.indexOf(this);
          return index < 0 ? { top: 740, bottom: 800, height: this.hidden ? 0 : 60 } : boxAt(500 + 1000 * index, 1000);
        };
        globalThis.focused = null;
        Element.prototype.focus = function () { globalThis.focused = this; document.activeElement = this; };

        // The feed screen's parts: the real story, and a stand-in for the round's panel whose action box is below the whole story.
        globalThis.open = (state, round) => {
          globalThis.round = null;
          globalThis.waiting = false;
          globalThis.wrote = false;
          globalThis.opened = false;
          globalThis.story = storyPanel({ id: 1, role: 'player', state });
          const phase = {
            round: () => globalThis.round,
            awaitsAction: () => waiting,
            actionBox: { getBoundingClientRect: () => boxAt(600 + 1000 * story.rounds(), 200) },
            write: () => { globalThis.wrote = true; },
          };
          globalThis.position = readingPosition({ story, phase });
          if (round) roundIs(round, 'players');
        };
        globalThis.roundIs = (number, phase) => { globalThis.round = { round: number, phase }; position.roundChanged(); };
        // The page's newest rounds are drawn: it opens.
        globalThis.drawn = () => { opened = true; position.open(); };
        // What the page loaded is only drawn; what the stream brings after it was opened also reaches the bar.
        globalThis.event = (type, data) => { story.handle(type, data); if (opened) position.event(type, data); };
        globalThis.at = '2026-12-20T10:00:00Z';
        globalThis.starts = (n) => event('dm_turn_started', { roundId: n + 1, round: n, actions: [], at });
        globalThis.streams = (n) => event('dm_turn_delta', { roundId: n + 1, round: n, attempt: 1, text: 'The door opens.' });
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
            import { announce, confirmButton } from './js/dom.js';
            globalThis.announce = announce;
            globalThis.confirmButton = confirmButton;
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
    public void The_page_opens_at_the_top_of_the_newest_round()
    {
        Run("open('active', 6); replay(0, 5);");
        Assert.Equal(0, Number("scrolls"));

        Run("drawn();");

        Assert.Equal(TopOf(5), Number("window.scrollY"));
        Assert.Equal(1, Number("scrolls"));
        Assert.Equal("", Text("bar()"));
        Assert.Equal("", Text("said()"));
        // The keyboard and a screen reader start there too.
        Assert.Equal("Round 5", Text("focused.textContent"));
    }

    [Fact]
    public void The_page_opens_at_the_round_the_dm_is_writing()
    {
        Run("open('active'); roundIs(6, 'writing'); replay(0, 5); starts(6); drawn(); streams(6);");

        Assert.Equal(TopOf(6), Number("window.scrollY"));
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void An_opening_alone_leaves_the_page_at_its_top()
    {
        Run("open('active', 1); replay(0, 0); drawn();");

        Assert.Equal(0, Number("scrolls"));
    }

    [Fact]
    public void Drawn_anew_the_page_opens_at_its_newest_round_again()
    {
        Run("open('active', 9); replay(0, 8); drawn(); readerScrollsTo(1000); story.show({ firstRound: 0, lastRound: 0, events: [] }, 'active'); opened = false; replay(0, 3); drawn();");

        Assert.Equal(TopOf(3), Number("window.scrollY"));
        Assert.Equal("", Text("bar()"));
        // An older database: its next round is news, though the page had been further before.
        Run("readerScrollsTo(1000); starts(4); ends(4);");
        Assert.Equal("Round 4 is here Read it ↓", Text("bar()"));
        Assert.Equal("Round 4 is here", Text("said()"));
    }

    [Theory]
    [InlineData("h1", "Round 5")]
    [InlineData("textarea", "elsewhere")]
    public void The_focus_goes_to_the_newest_round_from_the_pages_heading_but_not_from_where_the_user_put_it(string tag, string expected)
    {
        Run($"open('active', 6); const at = document.createElement('{tag}'); at.tagName = '{tag}'.toUpperCase(); at.append('elsewhere'); at.focus();");

        Run("replay(0, 5); drawn();");

        Assert.Equal(expected, Text("focused.textContent"));
    }

    [Fact]
    public void A_new_round_never_moves_the_reader_and_the_bar_follows_it_until_it_is_read()
    {
        Run("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(1000); starts(6);");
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

    [Theory]
    [InlineData("open('active'); roundIs(6, 'writing'); replay(0, 5); starts(6); drawn(); streams(6);")]
    [InlineData("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(1000); starts(6); press();")]
    public void A_round_reached_while_it_was_written_is_announced_by_the_bar_once_it_is_finished_unless_the_reader_is_at_it(string reached)
    {
        Run(reached + "readerScrollsTo(1000);");
        Assert.Equal("", Text("bar()"));

        Run("ends(6);");
        Assert.Equal("Round 6 is here Read it ↓", Text("bar()"));

        Run("press();");
        Assert.Equal("", Text("bar()"));
        Run("readerScrollsTo(1000);");
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_reader_who_stays_at_the_round_while_it_is_written_gets_no_bar_when_it_is_finished()
    {
        Run("open('active'); roundIs(6, 'writing'); replay(0, 5); starts(6); drawn(); streams(6); readerScrollsTo(6600); ends(6); readerScrollsTo(1000);");

        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_round_cut_short_by_the_end_of_the_adventure_is_not_being_written()
    {
        Run("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(1000);");
        Run("event('dm_turn_started', { roundId: 7, round: 6, actions: [{ characterName: 'Mira', text: 'I wait.' }], at }); streams(6);");

        Run("event('adventure_state', { state: 'finished', at });");

        Assert.Equal("Round 6 has started Read it ↓", Text("bar()"));
    }

    [Fact]
    public void An_announcement_is_a_new_line_each_time_and_goes_away()
    {
        Run("announce('Saved.'); announce('Saved.');");
        Assert.Equal("Saved. | Saved.", Text("said()"));

        Run("pass(10000);");
        Assert.Equal("", Text("said()"));
    }

    [Fact]
    public void A_button_that_asks_again_says_so()
    {
        Run("globalThis.pressed = 0; const ask = confirmButton('Delete', 'Really delete?', () => { pressed += 1; }); ask.dispatch('click');");
        Assert.Equal("Really delete?", Text("said()"));
        Assert.Equal(0, Number("pressed"));
    }

    [Fact]
    public void A_new_round_that_only_peeks_in_at_the_bottom_still_gets_the_bar_and_one_further_up_does_not()
    {
        // Its top is at 600 px on the screen, then at 400 px, above the middle.
        Run("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(5900); starts(6);");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("bar()"));
        Assert.Equal(5900, Number("window.scrollY"));

        Run("readerScrollsTo(6100);");

        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void A_reader_below_the_story_is_pointed_upwards()
    {
        Run("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(9000); starts(6); ends(6);");

        Assert.Equal("Round 6 is here Read it ↑", Text("bar()"));
    }

    [Fact]
    public void A_failed_turn_says_only_that_the_round_has_started()
    {
        Run("open('active', 6); replay(0, 5); drawn(); readerScrollsTo(1000); starts(6);");
        Run("event('dm_turn_failed', { roundId: 7, round: 6, attempt: 1, error: 'timeout', at });");

        Assert.Equal("Round 6 has started Read it ↓", Text("bar()"));
    }

    [Fact]
    public void The_bar_offers_the_action_box_while_it_is_the_users_turn_and_the_box_is_out_of_sight()
    {
        Run("open('active', 6); replay(0, 5); waiting = true; drawn();");
        Assert.Equal("Your turn · Round 6 Write your action", Text("bar()"));

        Run("press();");
        Assert.True(_engine.Evaluate("wrote").AsBoolean());

        Run("readerScrollsTo(6400);");
        Assert.Equal("", Text("bar()"));

        Run("readerScrollsTo(1000); waiting = false; roundIs(6, 'players');");
        Assert.Equal("", Text("bar()"));
    }

    [Fact]
    public void Leaving_the_screen_removes_every_listener_and_gives_the_scroll_position_back_to_the_browser()
    {
        // The browser keeps the setting per page visited, so a second visit finds the one of the first.
        Run("window.history.scrollRestoration = 'manual'; open('active', 6);");
        Assert.Equal("manual", Text("window.history.scrollRestoration"));

        Run("position.stop();");

        Assert.Equal("auto", Text("window.history.scrollRestoration"));
        Assert.Equal(0, Number("Object.values(listeners).reduce((sum, set) => sum + set.size, 0)"));
        Assert.Equal(0, Number("timers.size"));
    }
}
