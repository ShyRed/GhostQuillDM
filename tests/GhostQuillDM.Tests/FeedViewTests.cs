using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// The whole feed screen (<c>feedView</c> in wwwroot/js/views/feed.js), the playing page, as its parts are connected: the slices, the stream, the
/// story, the story so far, the round's panel, the chat and the reading position, on the screen of <see cref="ReadingPositionTests"/>. A small
/// server in the page answers with slices of the feed the test has written; the real one is in <see cref="PlayingPageTests"/>.
/// </summary>
public sealed class FeedViewTests : IDisposable
{
    private const string Harness =
        """
        globalThis.stream = null;
        globalThis.streamsOpened = 0;
        Intl.NumberFormat ??= class { format(value) { return String(value); } };
        // The action box stands far below the story.
        const measured = Element.prototype.getBoundingClientRect;
        Element.prototype.getBoundingClientRect = function () {
          return this.id === 'action-text' ? { top: 50000 - window.scrollY, bottom: 50200 - window.scrollY, height: 200 } : measured.call(this);
        };
        // The layout tells its observers that it has another size.
        const observers = new Set();
        globalThis.ResizeObserver = class { constructor(callback) { this.callback = callback; } observe() { observers.add(this); } disconnect() { observers.delete(this); } };
        globalThis.resized = () => { for (const observer of observers) observer.callback(); };
        globalThis.watching = () => observers.size;
        globalThis.EventSource = class {
          static CONNECTING = 0;
          constructor(url) { this.url = url; this.handlers = {}; globalThis.stream = this; streamsOpened += 1; }
          addEventListener(type, handler) { this.handlers[type] = handler; }
          close() { this.closed = true; }
          send(type, data, id = '') { this.handlers[type]({ lastEventId: String(id), data: JSON.stringify(data ?? null) }); }
        };
        // The server: the feed as stored so far, each event with the round it stands in. A slice is cut when it is asked for, and answered at
        // release() while `holdStory` is set; /round answers only at answerRound().
        const adventure = { id: 1, title: 'The Mill', role: 'player', state: 'active', host: { username: 'wren' } };
        let feed = [];
        let round = 0;
        globalThis.chapters = [];
        globalThis.codex = { chapters: [], synopsis: null };
        globalThis.refuse = null;
        globalThis.holdStory = false;
        let heldAnswers = [];
        globalThis.release = () => { holdStory = false; for (const resolve of heldAnswers.splice(0)) resolve(); };
        globalThis.restore = () => { feed = []; round = 0; };
        const store = (type, data, place) => {
          if (type === 'dm_turn_started') round = data.round;
          const event = { id: (feed.at(-1)?.id ?? 0) + 1, type, data: { at, ...data }, place: place ?? round };
          feed.push(event);
          return event;
        };
        const plain = ({ id, type, data }) => ({ id, type, data });
        const messages = (before) => {
          const all = feed.filter((e) => e.type === 'ooc' && e.id < before);
          return { messages: all.slice(-50).map(plain), more: all.length > 50 };
        };
        const slice = (query) => {
          const ask = Object.fromEntries(query.split('&').map((part) => part.split('=').map((x, i) => (i ? Number(x) : x))));
          const last = ask.before === undefined ? round : ask.before - 1;
          const first = Math.max(0, last - (ask.last ?? ask.count) + 1);
          const answer = { firstRound: first, lastRound: last, newestRound: round, chapters, through: feed.at(-1)?.id ?? 0,
            events: feed.filter((e) => e.type !== 'ooc' && e.place >= first && e.place <= last).map(plain) };
          return ask.last ? { ...answer, ooc: messages(Infinity) } : answer;
        };
        const waitingForRound = [];
        globalThis.roundAnswer = null;
        globalThis.answerRound = (number, extra = {}) => {
          roundAnswer = { roundId: number + 1, round: number, phase: 'players', characters: [], myCharacterId: 3, actionMaxLength: 20000, ...extra };
          for (const resolve of waitingForRound.splice(0)) resolve();
        };
        const reply = (body, status = 200) => ({ status, ok: status < 400, headers: { get: () => 'application/json' }, json: async () => body });
        globalThis.requests = [];
        globalThis.fetch = async (url, options = {}) => {
          requests.push(`${options.method ?? 'GET'} ${url}`);
          if (refuse && url.includes(refuse)) return reply({ error: 'server_error' }, 500);
          if (url.endsWith('/roll')) return reply({ ...roundAnswer, myChecks: [{ id: '7-0', attribute: 'Agility', difficulty: 13, roll: { die: 12, modifier: 0, total: 12, success: false } }] });
          if (url.endsWith('/round')) {
            if (!roundAnswer) await new Promise((resolve) => waitingForRound.push(resolve));
            return reply(roundAnswer);
          }
          if (url.includes('/story?')) {
            const answer = slice(url.split('?')[1]);
            if (holdStory) await new Promise((resolve) => heldAnswers.push(resolve));
            return reply(answer);
          }
          if (url.includes('/ooc?before=')) return reply(messages(Number(url.split('=')[1])));
          if (url.endsWith('/codex')) return reply(codex);
          if (url.endsWith('/characters')) return reply([]);
          return reply(url.startsWith('i18n/') ? dictionary : { ...adventure });
        };
        globalThis.asked = (part) => requests.filter((r) => r.includes(part)).map((r) => r.slice(r.indexOf(part)));
        const app = { me: { id: 2 }, refresh: async () => {} };
        // Opens the page; the app puts it on the screen, then its first timers run.
        globalThis.openFeed = async () => { globalThis.view = await feedView(app, 1); stream.send('open'); pass(0); };
        // Something happens: it is stored and comes over the stream. told(): it was stored before the page was opened.
        const stored = (type, data, place) => { const e = store(type, data, place); stream.send(type, e.data, e.id); };
        const startOf = (n) => ['dm_turn_started', { roundId: n + 1, round: n, actions: [] }];
        const endOf = (n) => ['dm_turn', { roundId: n + 1, round: n, attempt: 1, text: `Text ${n}.`, kind: 'generated' }];
        globalThis.feedStarts = (n) => stored(...startOf(n));
        globalThis.feedEnds = (n) => stored(...endOf(n));
        globalThis.told = (to) => {
          store('adventure_state', { state: 'active' });
          for (let n = 0; n <= to; n++) { if (n > 0) store(...startOf(n)); store('ooc', { author: 'ben', authorId: 9, text: `Hello ${n}` }); store(...endOf(n)); }
        };
        const collect = (node, test, found = []) => { for (const c of node.childNodes) { if (c instanceof Element && test(c)) found.push(c); collect(c, test, found); } return found; };
        // The rounds on the page, in their order.
        globalThis.rounds = () => collect(view, (n) => n.classes.has('turn')).map((n) => n.attributes['aria-label'].replace('Round ', '')).join(' ');
        globalThis.pageText = () => visible(view).replace(/\s+/g, ' ');
        globalThis.labelled = (label) => find(view, (n) => n.tag === 'button' && n.textContent === label);
        globalThis.click = (label) => { const b = labelled(label); if (!b) throw new Error(`no button ${label} on: ${pageText()}`); b.focus(); b.dispatch('click'); };
        globalThis.soFar = () => find(view, (n) => n.classes.has('so-far'));
        globalThis.openSoFar = () => { const d = find(soFar(), (n) => n.tag === 'details'); d.open = true; d.dispatch('toggle'); };
        globalThis.hello = () => collect(chat(), (n) => n.classes.has('ooc-text')).map((n) => n.textContent.replace('Hello ', '')).join(' ');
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

    /// <summary>A round's top on the screen's page, 8 px below the header, for the round at this place among those shown.</summary>
    private static double TopOf(int place) => 500 + (1000.0 * place) - 100 - 8;

    private string Text(string expression) => _engine.Evaluate(expression).AsString();

    private double Number(string expression) => _engine.Evaluate(expression).AsNumber();

    [Fact]
    public void The_page_loads_the_last_three_rounds_and_goes_on_with_the_stream_from_there()
    {
        Run("told(100); openFeed();");

        Assert.Equal("98 99 100", Text("rounds()"));
        Assert.Equal("story?last=3", Text("asked('story?').join()"));
        Assert.Equal("/api/adventures/1/events?after=303", Text("stream.url"));
        // The newest 50 messages, and nothing announced of all that.
        Assert.StartsWith("51 52", Text("hello()"), StringComparison.Ordinal);
        Assert.EndsWith("99 100", Text("hello()"), StringComparison.Ordinal);
        Assert.Equal("", Text("said()"));
        // It opens at once, though the round's panel is still waiting for the server.
        Assert.Equal(1, Number("scrolls"));
        Assert.Equal(TopOf(2), Number("window.scrollY"));
        Assert.Equal("Round 100", Text("focused.textContent"));
        Assert.Equal("", Text("viewBar()"));
        Assert.Equal("polite", Text("chat().attributes['aria-live']"));

        // A frame is drawn at once here, before the panel shows its action box; in a browser it comes after that.
        Run("answerRound(101);");
        Run("fire('resize');");
        Assert.Equal("Your turn · Round 101 Write your action", Text("viewBar()"));
        Assert.Equal(1, Number("scrolls"));
    }

    /// <summary>
    /// A page with an end, which no browser scrolls past: below a short newest round stand the round's panel and the party card, once they have
    /// something to show, and the room the page keeps free.
    /// </summary>
    private const string PageWithAnEnd = """
        globalThis.newestHeight = 200;
        globalThis.panelHeight = 100;
        globalThis.partyHeight = 50;
        const shows = (name) => !find(view, (n) => n.classes.has(name)).hidden;
        globalThis.room = () => { const space = find(view, (n) => n.classes.has('feed-space')); return space.hidden ? 0 : parseFloat(space.style.height); };
        const pageEnd = () => Math.max(800, 500 + 1000 * (rounds().split(' ').length - 1) + newestHeight + (shows('phase') ? panelHeight : 0) + (shows('party') ? partyHeight : 0) + room());
        Object.defineProperty(document.documentElement, 'scrollHeight', { get: pageEnd });
        let y = 0;
        Object.defineProperty(window, 'scrollY', { get: () => { y = Math.max(0, Math.min(y, pageEnd() - 800)); return y; }, set: (value) => { y = value; } });
        """;

    /// <summary>The page's height without the free room, when its three rounds and the panels show something.</summary>
    private const int ShortPage = 500 + 2000 + 200 + 100;

    [Theory]
    [InlineData("answerRound(6);")]
    [InlineData("refuse = '/round'; answerRound(6);")]
    [InlineData("panelHeight = 900; answerRound(6);")]
    public void A_short_newest_round_is_at_the_top_when_the_page_opens_and_stays_there_when_the_panels_have_answered(string answers)
    {
        Run(PageWithAnEnd + "told(5); openFeed();");
        Assert.Equal(TopOf(2), Number("window.scrollY"));

        Run(answers);

        Assert.Equal(TopOf(2), Number("window.scrollY"));
        Assert.Equal(1, Number("scrolls"));
    }

    [Theory]
    [InlineData("refuse = '/round';")]
    [InlineData("refuse = '/characters'; answerRound(6);")]
    [InlineData("const real = fetch; fetch = (url, options) => (/round|characters/.test(url) ? Promise.reject(new TypeError()) : real(url, options));")]
    [InlineData("answerRound(6);")]
    public void It_is_there_too_when_the_panels_answer_or_fail_before_the_page_has_opened(string before)
    {
        Run(PageWithAnEnd + before + "told(5); openFeed();");

        Assert.Equal(TopOf(2), Number("window.scrollY"));
        Assert.InRange(Number("room()"), 1, 799);
    }

    [Fact]
    public void The_free_room_below_the_story_is_what_the_reader_still_needs_and_goes_without_moving_the_text()
    {
        Run(PageWithAnEnd + "told(5); openFeed();");
        Run("answerRound(6);");
        var needed = TopOf(2) + 800 - ShortPage;
        Assert.InRange(Number("room()"), needed, needed + 1);

        // The DM writes on: the text takes the room.
        Run("newestHeight = 300; resized();");
        Assert.InRange(Number("room()"), needed - 100, needed - 99);
        Assert.Equal(TopOf(2), Number("window.scrollY"));

        // The reader scrolls up: what they left is not kept for them.
        Run($"readerScrollsTo({TopOf(2) - 150});");
        Assert.InRange(Number("room()"), needed - 250, needed - 249);
        Assert.Equal(TopOf(2) - 150, Number("window.scrollY"));
        Run("readerScrollsTo(0);");
        Assert.Equal(0, Number("room()"));

        // It does not come back by itself.
        Run("newestHeight = 100; resized(); fire('scroll');");
        Assert.Equal(0, Number("room()"));
    }

    [Fact]
    public void The_free_room_waits_for_the_round_and_for_the_characters()
    {
        Run(PageWithAnEnd + """
            const real = fetch;
            fetch = async (url, options) => { if (url.endsWith('/characters')) await new Promise((resolve) => { globalThis.charactersAnswer = resolve; }); return real(url, options); };
            told(5); openFeed();
            """);
        Run("answerRound(6); fire('scroll'); resized();");
        Assert.Equal(800, Number("room()"));

        Run("charactersAnswer();");

        Assert.InRange(Number("room()"), 1, 799);
    }

    [Fact]
    public void The_bar_takes_the_reader_to_the_top_of_a_short_new_round_too()
    {
        Run(PageWithAnEnd + "answerRound(6); told(5); openFeed();");
        Run("readerScrollsTo(500); feedStarts(6);");

        Run("click('Read it ↓');");

        Assert.Equal(TopOf(3), Number("window.scrollY"));
    }

    [Fact]
    public void A_story_of_one_round_needs_no_free_room()
    {
        Run(PageWithAnEnd + "told(0); openFeed();");

        Assert.Equal(0, Number("room()"));
        Assert.Equal(0, Number("window.scrollY"));
    }

    [Fact]
    public void A_live_turn_moves_nothing_and_shows_in_the_bar()
    {
        Run("answerRound(6); told(5); openFeed();");
        Run("readerScrollsTo(1000); scrolls = 0;");

        Run("feedStarts(6); stream.send('dm_turn_delta', { roundId: 7, round: 6, attempt: 1, text: 'The door opens.' });");
        Assert.Equal("Round 6: the DM is writing Read it ↓", Text("viewBar()"));

        Run("feedEnds(6);");
        Assert.Equal("Round 6 is here Read it ↓", Text("viewBar()"));
        Assert.Equal("Round 6 is here", Text("said()"));
        Assert.Equal(0, Number("scrolls"));
        Assert.Equal(1000, Number("window.scrollY"));
        Assert.Equal("3 4 5 6", Text("rounds()"));
    }

    [Fact]
    public void What_the_slice_says_of_the_adventures_state_counts_when_it_is_newer_than_the_adventure_loaded_with_it()
    {
        // The adventure was read as active, the slice a moment later.
        Run("told(5); store('adventure_state', { state: 'paused' }); openFeed();");

        Assert.Equal("Paused", Text("find(view, (n) => n.classes.has('badge-state')).textContent"));
    }

    [Fact]
    public void Earlier_rounds_come_in_above_the_text_without_moving_it_and_the_keyboard_stays_at_it()
    {
        Run("told(20); openFeed();");
        Run("readerScrollsTo(300); scrolls = 0;");

        Run("click('Show rounds 13–17');");

        Assert.Equal("story?before=18&count=5", Text("asked('story?')[1]"));
        Assert.Equal("13 14 15 16 17 18 19 20", Text("rounds()"));
        // Five rounds of 1,000 px above the reader; the page itself did not jump anywhere.
        Assert.Equal(5300, Number("window.scrollY"));
        Assert.Equal(0, Number("scrolls"));
        Assert.Equal("|", Text("[document.documentElement, document.body].map(({ style }) => style.overflowAnchor).join('|')"));
        Assert.Equal("Round 18", Text("focused.textContent"));
        Assert.Equal("Rounds 13–17 are above now.", Text("heard()"));

        // The last step takes the rest along, so no round is left over.
        Run("click('Show rounds 8–12');");
        Run("click('Show rounds 3–7');");
        Run("click('Show rounds 0–2');");
        Assert.StartsWith("Opening 1 2 3 4", Text("rounds()"), StringComparison.Ordinal);
        Assert.Equal("null", Text("String(find(view, (n) => n.tag === 'button' && n.textContent.startsWith('Show rounds') && !n.parentNode.hidden))"));
        // A round that is above only was never news.
        Assert.DoesNotContain("is here", Text("viewBar()"));
    }

    [Theory]
    [InlineData(3, "Show the opening", "story?before=1&count=1")]
    [InlineData(9, "Show rounds 2–6", "story?before=7&count=5")]
    [InlineData(8, "Show rounds 0–5", "story?before=6&count=6")]
    public void One_round_is_never_left_over(int newest, string label, string request)
    {
        Run($"told({newest}); openFeed();");

        Run($"click('{label}');");

        Assert.Equal(request, Text("asked('story?')[1]"));
    }

    [Fact]
    public void A_short_story_offers_nothing_earlier()
    {
        Run("told(2); openFeed();");

        Assert.Equal("Opening 1 2", Text("rounds()"));
        Assert.DoesNotContain("Show ", Text("pageText()"), StringComparison.Ordinal);
        Assert.True(_engine.Evaluate("soFar().hidden").AsBoolean());
    }

    [Fact]
    public void Earlier_rounds_that_cannot_be_loaded_say_so_and_can_be_asked_for_again()
    {
        Run("told(20); openFeed();");
        Run("refuse = 'before='; click('Show rounds 13–17');");
        Assert.Contains("Something went wrong on the server.", Text("pageText()"));
        Assert.Equal("18 19 20", Text("rounds()"));

        Run("refuse = null; click('Show rounds 13–17');");

        Assert.Equal("13 14 15 16 17 18 19 20", Text("rounds()"));
        Assert.DoesNotContain("Something went wrong", Text("pageText()"));
    }

    private const string Mechanics = "stored('mechanics_applied', { roundId: 16, round: 15, changes: [{ kind: 'item+', characterName: 'Mira', text: 'LANTERN' }] }, 15);";

    /// <summary>A turn's mechanics can be applied long after it: the round they belong to is not on the page then (ADR-0032).</summary>
    [Fact]
    public void An_event_of_a_round_not_loaded_waits_for_it_and_is_shown_once()
    {
        Run("told(20); openFeed();");

        // One before the slice with the round is cut, one while it is on its way, one when it is there.
        Run(Mechanics);
        Assert.Equal("18 19 20", Text("rounds()"));
        Run("holdStory = true; click('Show rounds 13–17');");
        Run(Mechanics.Replace("LANTERN", "ROPE", StringComparison.Ordinal));
        Assert.DoesNotContain("ROPE", Text("pageText()"));
        Run("release();");
        Assert.Contains("ROPE", Text("pageText()"));
        Assert.DoesNotContain("LANTERN", Text("pageText()"));
        Run(Mechanics.Replace("LANTERN", "TORCH", StringComparison.Ordinal));
        Assert.Contains("TORCH", Text("pageText()"));
        Assert.Equal("13 14 15 16 17 18 19 20", Text("rounds()"));
    }

    [Fact]
    public void What_a_slice_already_has_is_not_shown_again_from_what_was_kept()
    {
        Run("told(20); openFeed();");
        // The slice below holds both; the first one kept from the stream must not come after the second again.
        Run(Mechanics + Mechanics.Replace("LANTERN", "ROPE", StringComparison.Ordinal));
        // A line in the story would even be there twice.
        Run("stored('turn_deadline_passed', { roundId: 16, round: 15 }, 15);");

        Run("click('Show rounds 13–17');");

        Assert.Equal(2, Number("pageText().split('turn deadline').length"));

        Assert.Contains("ROPE", Text("pageText()"));
        Assert.DoesNotContain("LANTERN", Text("pageText()"));
    }

    private const string Chapters = """
        chapters = [{ number: 1, firstRound: 0, lastRound: 9, closed: true }, { number: null, firstRound: 10, lastRound: 11, closed: false },
          { number: 2, firstRound: 12, lastRound: 21, closed: true }, { number: 3, firstRound: 22, lastRound: 30, closed: false }];
        codex = { synopsis: { text: 'The mill is drowned.' }, chapters: [{ firstRound: 0, lastRound: 9, summary: 'They met Marten.' }, { firstRound: 12, lastRound: 21, summary: 'They found the map.' }] };
        """;

    [Fact]
    public void A_chapter_of_the_opening_alone_and_one_of_a_single_round_are_named_as_such()
    {
        Run("chapters = [{ number: 1, firstRound: 0, lastRound: 0, closed: true }, { number: 2, firstRound: 1, lastRound: 1, closed: false }]; told(30); openFeed();");
        Assert.Equal("The story so far: 1 chapter, only the opening", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));

        Run("openSoFar();");

        Assert.Contains("Chapter 2 (now) round 1 ", Text("visible(soFar()).replace(/\\s+/g, ' ').trim()"));
        Assert.Contains("Chapter 1 only the opening ", Text("visible(soFar()).replace(/\\s+/g, ' ').trim()"));
    }

    [Fact]
    public void The_story_so_far_shows_the_synopsis_and_every_run_of_rounds_and_asks_for_them_only_when_it_is_opened()
    {
        Run(Chapters + "told(30); openFeed();");
        Assert.Equal("The story so far: 2 chapters, rounds 0–21", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));
        Assert.Equal("", Text("asked('codex').join()"));

        Run("openSoFar();");

        Assert.Equal("The story so far: 2 chapters, rounds 0–21 The mill is drowned. Read from the beginning "
            + "Chapter 3 (now) rounds 22–30 Read from round 22 Chapter 2 rounds 12–21 They found the map. Read from round 12 "
            + "rounds 10–11 Read from round 10 Chapter 1 rounds 0–9 They met Marten. Read from the opening", Text("visible(soFar()).replace(/\\s+/g, ' ').trim()"));
    }

    [Fact]
    public void A_chapter_opens_in_the_page_with_every_round_up_to_the_newest_and_the_bar_leads_back()
    {
        Run(Chapters + "told(30); answerRound(31, { myCharacterId: null }); openFeed();");
        Run("openSoFar();");

        Run("click('Read from round 12');");

        // Rounds 12 to 27 in the slices' largest size, side by side; then the page goes to round 12.
        Assert.Equal("story?before=28&count=10|story?before=18&count=6", Text("asked('story?before').join('|')"));
        Assert.Equal(string.Join(' ', Enumerable.Range(12, 19)), Text("rounds()"));
        Assert.Equal(TopOf(0), Number("window.scrollY"));
        Assert.Equal("Round 12", Text("focused.textContent"));
        Assert.Equal("You are reading earlier rounds To the newest round ↓", Text("viewBar()"));

        Run("find(view, (n) => n.tag === 'button' && n.textContent.startsWith('To the newest')).dispatch('click');");
        Assert.Equal(TopOf(18), Number("window.scrollY"));
        Assert.Equal("Round 30", Text("focused.textContent"));
        Assert.Equal("", Text("viewBar()"));

        // It is there now: going to it again loads nothing.
        Run("click('Read from round 22');");
        Assert.Equal("Round 22", Text("focused.textContent"));
        Assert.Equal(2, Number("asked('story?before').length"));

        Run("click('Read from the beginning');");
        Assert.StartsWith("Opening 1 2 ", Text("rounds()"), StringComparison.Ordinal);
        Assert.Equal("Opening", Text("focused.textContent"));
    }

    [Fact]
    public void The_story_so_far_appears_when_the_first_chapter_closes_while_the_page_is_open()
    {
        Run("chapters = [{ number: 1, firstRound: 0, lastRound: 5, closed: false }]; told(5); openFeed();");
        Assert.True(_engine.Evaluate("soFar().hidden").AsBoolean());

        Run("chapters = [{ number: 1, firstRound: 0, lastRound: 5, closed: true }, { number: 2, firstRound: 6, lastRound: 6, closed: false }]; feedStarts(6);");
        Run("pass(150);");

        Assert.False(_engine.Evaluate("soFar().hidden").AsBoolean());
        Assert.Equal("The story so far: 1 chapter, rounds 0–5", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));

        // Somebody is reading it: it stays as it is, the title with the list.
        Run("openSoFar();");
        Run("chapters[1].closed = true; feedEnds(6);");
        Run("pass(150);");
        Assert.Equal("The story so far: 1 chapter, rounds 0–5", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));
        Assert.Contains("Chapter 2 (now)", Text("visible(soFar())"));
    }

    [Fact]
    public void The_text_stays_where_it_is_when_the_card_appears_above_it()
    {
        Run("""
            const before = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function () { return this.classes.has('story') ? { top: 300 + (soFar().hidden ? 0 : 70) - window.scrollY } : before.call(this); };
            chapters = [{ number: 1, firstRound: 0, lastRound: 5, closed: false }]; told(5); openFeed();
            """);
        Run("readerScrollsTo(1000); chapters[0].closed = true; feedStarts(6);");

        Run("pass(150);");

        Assert.False(_engine.Evaluate("soFar().hidden").AsBoolean());
        Assert.Equal(1070, Number("window.scrollY"));
    }

    [Fact]
    public void Many_rounds_at_once_ask_for_the_chapters_once_and_an_overtaken_answer_is_dropped()
    {
        Run("chapters = [{ number: 1, firstRound: 0, lastRound: 5, closed: true }]; told(5); openFeed();");
        Run("requests.length = 0; for (let n = 6; n <= 15; n++) { feedStarts(n); feedEnds(n); }");
        Run("holdStory = true; pass(150);");
        Assert.Equal("story?last=1", Text("asked('story?').join()"));

        // Another round while the answer is on its way; the newer answer comes first.
        Run("chapters = [...chapters, { number: 2, firstRound: 6, lastRound: 15, closed: true }]; feedStarts(16); pass(150);");
        Run("heldAnswers.pop()();");
        Run("release();");

        Assert.Equal("The story so far: 2 chapters, rounds 0–15", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));
    }

    [Fact]
    public void Leaving_the_page_ends_a_long_way_back_after_the_requests_under_way()
    {
        Run("told(200); openFeed();");
        Run("openSoFar();");
        Run("requests.length = 0; holdStory = true; click('Read from the beginning');");
        Run("feedStarts(201); view.cleanup();");

        Run("release();");
        Run("pass(100000);");

        Assert.Equal(5, Number("asked('story?').length"));
    }

    [Theory]
    [InlineData("click('Show rounds 23–27');", "click('Read from round 12');", "Round 12")]
    [InlineData("click('Read from round 12');", "click('Show rounds 23–27');", "Round 12")]
    [InlineData("click('Read from round 12');", "click('Read from round 22');", "Round 22")]
    [InlineData("click('Read from round 22');", "click('Read from round 12');", "Round 12")]
    public void A_button_pressed_while_other_rounds_are_loading_still_does_what_it_says(string first, string second, string arrivesAt)
    {
        Run(Chapters + "told(30); openFeed();");
        Run("openSoFar();");

        Run($"holdStory = true; {first}");
        Run(second);
        Run("release();");

        Assert.Equal(string.Join(' ', Enumerable.Range(12, 19)), Text("rounds()"));
        Assert.Equal(arrivesAt, Text("focused.textContent"));
    }

    [Fact]
    public void Rounds_that_arrive_when_the_reader_has_started_to_write_leave_the_page_and_the_focus_alone()
    {
        Run(Chapters + "answerRound(31); told(30); openFeed();");
        Run("openSoFar();");
        Run("holdStory = true; click('Read from round 12');");
        Run("find(view, (n) => n.id === 'action-text').focus(); readerScrollsTo(300); scrolls = 0; heard();");

        Run("release();");

        Assert.Equal(string.Join(' ', Enumerable.Range(12, 19)), Text("rounds()"));
        Assert.Equal("action-text", Text("focused.id"));
        // 16 rounds came in above; the page itself went nowhere.
        Assert.Equal(16300, Number("window.scrollY"));
        Assert.Equal(0, Number("scrolls"));
        Assert.Equal("Rounds 12–27 are above now.", Text("heard()"));
    }

    [Theory]
    [InlineData(23, 22, "Round 22 is above now.")]
    [InlineData(1, 0, "The opening is above now.")]
    public void A_single_round_that_comes_in_above_is_named(int shownFrom, int round, string line)
    {
        // The chapter before the last begins one round before the ones shown.
        Run($"chapters = [{{ number: 1, firstRound: 0, lastRound: {round}, closed: true }}, {{ number: 2, firstRound: {round}, lastRound: {round}, closed: true }}]; answerRound({shownFrom + 3}); told({shownFrom + 2}); openFeed();");
        Run("openSoFar();");
        Run($"holdStory = true; collect(soFar(), (n) => n.tag === 'button')[1].dispatch('click'); find(view, (n) => n.id === 'action-text').focus();");

        Run("release();");

        Assert.Equal(line, Text("heard()"));
    }

    [Fact]
    public void Many_rounds_are_asked_for_a_few_at_a_time_and_what_has_arrived_stays_when_one_answer_fails()
    {
        Run("told(100); openFeed();");
        Run("openSoFar();");
        Run("holdStory = true; click('Read from the beginning');");
        Assert.Equal(5, Number("heldAnswers.length"));
        Run("refuse = 'before=38'; release();");

        Assert.Equal(string.Join(' ', Enumerable.Range(38, 63)), Text("rounds()"));
        Assert.Contains("Something went wrong on the server.", Text("visible(soFar())"));

        Run("refuse = null; requests.length = 0; click('Read from the beginning');");
        Assert.Equal("story?before=38&count=10", Text("asked('story?')[0]"));
        Assert.Equal(101, Number("rounds().split(' ').length"));
        Assert.Equal("Opening", Text("focused.textContent"));
    }

    [Theory]
    [InlineData("player", "the DM turn starts with the first action.")]
    [InlineData("host", "the DM turn starts with the first action, or when you start it.")]
    public void Earlier_rounds_are_worded_for_who_reads_them(string role, string line)
    {
        Run($"adventure.role = '{role}'; told(20); store('turn_deadline_passed', {{ roundId: 16, round: 15 }}, 15); openFeed();");

        Run("click('Show rounds 13–17');");

        Assert.Contains(line, Text("pageText()"));
        Assert.DoesNotContain("Try again", Text("pageText()"));
    }

    [Fact]
    public void Without_a_closed_chapter_the_story_so_far_still_leads_to_the_beginning_of_a_long_one()
    {
        Run("chapters = [{ number: 1, firstRound: 0, lastRound: 40, closed: false }]; told(40); openFeed();");
        Assert.Equal("The story so far", Text("find(soFar(), (n) => n.tag === 'summary').textContent"));

        Run("openSoFar();");
        Run("click('Read from the beginning');");

        Assert.Equal("Opening", Text("focused.textContent"));
        Assert.Equal(41, Number("rounds().split(' ').length"));
    }

    [Fact]
    public void The_story_so_far_says_when_it_cannot_be_loaded_and_tries_again_when_it_is_opened_again()
    {
        Run(Chapters + "told(30); openFeed();");
        Run("refuse = 'codex'; openSoFar();");
        Assert.Contains("Something went wrong on the server.", Text("visible(soFar())"));

        Run("refuse = null; openSoFar();");
        Assert.Contains("They met Marten.", Text("visible(soFar())"));

        Run("refuse = 'before='; click('Read from round 12');");
        Assert.Contains("Something went wrong on the server.", Text("visible(soFar())"));
        Assert.Equal("28 29 30", Text("rounds()"));
    }

    [Fact]
    public void Older_messages_come_in_above_the_ones_shown()
    {
        Run("told(120); openFeed();");
        Run("const list = find(view, (n) => n.classes.has('ooc-list')); Object.defineProperty(list, 'scrollHeight', { get: () => 40 * collect(list, (n) => n.classes.has('ooc-text')).length }); list.scrollTop = 0;");

        Run("click('Show older messages');");

        Assert.Equal(string.Join(' ', Enumerable.Range(21, 100)), Text("hello()"));
        // 50 messages of 40 px came in above, and they are not read out as news.
        Assert.Equal(2000, Number("find(view, (n) => n.classes.has('ooc-list')).scrollTop"));
        Assert.Equal("off", Text("chat().attributes['aria-live']"));
        Assert.Equal("ooc-list", Text("focused.className"));
        // A new one that comes in this second is said all the same, and the chat follows it if the reader is at its end.
        Run("heard(); list.clientHeight = 0; list.scrollTop = 4000; stored('ooc', { author: 'ben', authorId: 9, text: 'Hello now' });");
        Assert.Equal("ben: Hello now", Text("heard()"));
        Assert.Equal(4040, Number("list.scrollTop"));
        Run("pass(1000);");
        Assert.Equal("polite", Text("chat().attributes['aria-live']"));

        Run("click('Show older messages');");
        Assert.Equal(string.Join(' ', Enumerable.Range(0, 121)) + " now", Text("hello()"));
        Assert.Equal("null", Text("String(labelled('Show older messages'))"));

        Run("stored('ooc', { author: 'ben', authorId: 9, text: 'Hello again' });");
        Assert.EndsWith("120 now again", Text("hello()"), StringComparison.Ordinal);
    }

    [Fact]
    public void After_the_servers_database_was_restored_the_page_loads_the_newest_rounds_again()
    {
        Run("told(20); openFeed();");
        Run("click('Show rounds 13–17');");
        Run("heard();");

        // The older database knows less than the page; what its stream would replay now is not waited for.
        Run("restore(); told(8); globalThis.old = stream; holdStory = true; old.send('reset');");
        Assert.True(_engine.Evaluate("old.closed").AsBoolean());
        // Until the answer is there, the page keeps what it shows.
        Assert.Equal("13 14 15 16 17 18 19 20", Text("rounds()"));
        Run("release();");

        Assert.Equal("6 7 8", Text("rounds()"));
        Assert.Equal("0 1 2 3 4 5 6 7 8", Text("hello()"));
        Assert.Equal("/api/adventures/1/events?after=27", Text("stream.url"));
        Assert.Equal(TopOf(2), Number("window.scrollY"));
        Assert.Equal("", Text("heard()"));
        Run("stream.send('open'); feedStarts(9); feedEnds(9);");
        Assert.Equal("6 7 8 9", Text("rounds()"));
        Assert.Equal("Round 9 is here", Text("heard()"));
    }

    /// <summary>Everything the page still waits for when the reader leaves it arrives on another page: it must not scroll that one or be read out there.</summary>
    [Theory]
    [InlineData("click('Show rounds 23–27');")]
    [InlineData("click('Read from round 12');")]
    [InlineData("stream.send('reset');")]
    public void What_arrives_after_the_reader_has_left_the_page_does_nothing_to_the_next_one(string action)
    {
        Run(Chapters + "told(30); openFeed();");
        Run("openSoFar();");
        Run($"holdStory = true; {action}");
        Run("view.cleanup(); heard(); scrolls = 0; window.scrollY = 700; globalThis.before = streamsOpened; focused = null; document.activeElement = null;");
        // What is no longer on the screen has no place there.
        Run("Element.prototype.getBoundingClientRect = () => ({ top: 0, bottom: 0, height: 0 });");

        Run("release();");
        Run("pass(100000);");

        Assert.Equal(0, Number("scrolls"));
        Assert.Equal(700, Number("window.scrollY"));
        Assert.Equal("", Text("heard()"));
        Assert.Equal("null", Text("String(focused)"));
        Assert.Equal(0, Number("streamsOpened - before"));
    }

    [Fact]
    public void Earlier_rounds_asked_for_before_a_restore_do_not_come_into_the_new_story()
    {
        Run("told(20); openFeed();");
        Run("holdStory = true; click('Show rounds 13–17');");
        Run("restore(); told(8); stream.send('reset');");

        // The new story is there before the answer to the old question.
        Run("heldAnswers.pop()();");
        Assert.Equal("6 7 8", Text("rounds()"));
        Run("release();");

        Assert.Equal("6 7 8", Text("rounds()"));
        Assert.DoesNotContain("Something went wrong", Text("pageText()"));
        Run("click('Show rounds 0–5');");
        Assert.Equal("Opening 1 2 3 4 5 6 7 8", Text("rounds()"));
    }

    [Fact]
    public void A_restored_server_that_does_not_answer_yet_is_asked_again()
    {
        Run("told(20); openFeed();");
        Run("restore(); told(8); refuse = 'story?last'; globalThis.old = stream; stream.send('reset');");
        Assert.Equal("18 19 20", Text("rounds()"));
        Assert.Contains("Reconnecting…", Text("pageText()"));

        Run("refuse = null; pass(1000);");

        Assert.Equal("6 7 8", Text("rounds()"));
        Assert.Equal("/api/adventures/1/events?after=27", Text("stream.url"));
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
    [InlineData("host", FailedStart, "The DM could not begin: The provider did not answer in time. Fix the cause and start the adventure again under “Adventure details”.")]
    [InlineData("player", FailedRewrite, "The DM is lost in thought, so this version stays.")]
    [InlineData("host", FailedRewrite, "Rewriting this turn failed: The provider did not answer in time. The previous version stays; you can try again.")]
    [InlineData("player", Finished, "The adventure is finished.")]
    [InlineData("player", Died, "Mira has died.")]
    [InlineData("player", DeadlinePassed, "The turn deadline of round 6 has passed with no action yet: the DM turn starts with the first action.")]
    [InlineData("host", DeadlinePassed, "The turn deadline of round 6 has passed with no action yet: the DM turn starts with the first action, or when you start it.")]
    public void What_the_reader_must_not_miss_is_announced_when_it_happens_and_never_from_what_was_loaded(string role, string happens, string line)
    {
        // It is among what the page loads, twice even; then it happens.
        Run($"adventure.role = '{role}'; answerRound(6); told(5);" + (happens + happens).Replace("stored(", "store(", StringComparison.Ordinal) + "openFeed();");
        Assert.Equal("", Text("heard()"));

        Run(happens);
        Assert.Equal(line, Text("heard()"));

        // The server's database was restored: the newest rounds are loaded again.
        Run("stream.send('reset');");
        Assert.Equal("", Text("heard()"));
    }

    [Fact]
    public void The_box_the_user_writes_in_stays_where_it_is_when_the_round_above_it_grows()
    {
        Run("answerRound(6); told(5); openFeed();");
        // The chat stands below the round's panel, whose people take 40 px each.
        Run("""
            const usual = Element.prototype.getBoundingClientRect;
            const people = () => collect(view, (n) => n.classes.has('phase-people'))[0].childNodes.length;
            globalThis.chatBox = collect(view, (n) => n.tag === 'textarea' && n.attributes.name === 'text')[0];
            Element.prototype.getBoundingClientRect = function () {
              return this === chatBox ? { top: 9000 + 40 * people() - window.scrollY, bottom: 9100, height: 100 } : usual.call(this);
            };
            Object.defineProperty(chatBox, 'isConnected', { value: true });
            chatBox.tagName = 'TEXTAREA';
            chatBox.focus();
            window.scrollY = 8500;
            globalThis.stood = chatBox.getBoundingClientRect().top;
            """);

        Run("answerRound(6, { characters: [{ id: 3, name: 'Mira' }, { id: 4, name: 'Ash' }, { id: 5, name: 'Corin' }] }); stored('character_joined', { name: 'Ash', player: 'cleo' }); stored('action_submitted', { characterId: 4 }); pass(1000);");

        Assert.Equal(Number("stood"), Number("chatBox.getBoundingClientRect().top"));
        Assert.True(Number("window.scrollY") > 8500);
    }

    [Fact]
    public void Ordinary_story_lines_are_not_announced()
    {
        Run("answerRound(6); told(5); openFeed();");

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
        Assert.Equal(0, Number("watching()"));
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
