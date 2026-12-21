using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// Browser notifications while a tab is open (#28, wwwroot/js/notify.js): only after the user opts in (permission asked from the toggle,
/// never on load, remembered per browser), worked out from two snapshots of the adventure list, never for a focused tab that shows the
/// adventure, in the UI language, and a click opens the adventure; and the list's badges, as text in the UI language. The real ES modules run in a JavaScript engine with a stand-in for the
/// browser's <c>Notification</c> that records what it is asked to show, the minimal DOM of <see cref="StoryPanelTests"/> and both dictionaries.
/// </summary>
public sealed class NotificationUiTests : IDisposable
{
    private const string Harness =
        """
        globalThis.timers = [];
        globalThis.setTimeout = (callback) => { timers.push(callback); return timers.length; };
        globalThis.clearTimeout = (id) => { if (id) timers[id - 1] = null; };
        globalThis.flushTimers = () => { const due = timers; globalThis.timers = []; for (const callback of due) callback?.(); };
        globalThis.intervals = [];
        globalThis.setInterval = (callback, ms) => { intervals.push({ callback, ms }); return intervals.length; };
        globalThis.clearInterval = (id) => { if (id) intervals[id - 1] = null; };
        globalThis.tick = () => { for (const interval of intervals) interval?.callback(); };
        globalThis.stored = {};
        globalThis.localStorage = { getItem: (key) => stored[key] ?? null, setItem: (key, value) => { stored[key] = String(value); } };
        globalThis.navigator = { language: 'en' };
        document.documentElement = {};
        document.visibilityState = 'visible';
        globalThis.focused = true;
        document.hasFocus = () => focused;
        globalThis.location = { hash: '#/' };
        globalThis.window = globalThis;
        globalThis.windowFocused = 0;
        globalThis.focus = () => { windowFocused++; };
        // The browser's notifications: what was shown, and how often the user was asked.
        globalThis.shown = [];
        globalThis.asked = 0;
        class FakeNotification {
          constructor(title, options) { this.title = title; this.options = options; this.closed = false; shown.push(this); }
          close() { this.closed = true; }
          static async requestPermission() { asked++; FakeNotification.permission = FakeNotification.answer; return FakeNotification.answer; }
        }
        FakeNotification.permission = 'default';
        FakeNotification.answer = 'granted';
        globalThis.Notification = FakeNotification;
        // The server: the dictionaries and the adventure list.
        globalThis.requests = [];
        globalThis.list = [];
        globalThis.fetch = async (url) => {
          requests.push(url);
          const answer = url === 'i18n/de.json' ? german : url.startsWith('i18n/') ? english : list;
          return { status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => answer };
        };
        // An adventure as the list shows it to a player (or, with needs, to the host).
        globalThis.item = (id, round, attempt, more = {}) =>
          ({ id, title: `Tale ${id}`, state: 'active', role: 'player', yourTurn: false, turn: { round, attempt }, ...more });
        globalThis.optIn = () => { Notification.permission = 'granted'; stored['gq.notifications'] = 'on'; };
        // A rendered node as tags with their class and attributes around its text.
        globalThis.html = (node) => node.tag === undefined ? node.textContent : `<${node.tag}${node.className ? ` class="${node.className}"` : ''}${
          Object.entries(node.attributes).map(([k, v]) => ` ${k}="${v}"`).join('')}>${node.childNodes.map(html).join('')}</${node.tag}>`;
        """;

    private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

    public NotificationUiTests()
    {
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.Execute(Harness);
        _engine.SetValue("englishJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
        _engine.SetValue("germanJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "de.json")));
        _engine.Execute("globalThis.english = JSON.parse(englishJson); globalThis.german = JSON.parse(germanJson);");
        _engine.Modules.Add("harness", """
            import * as notify from './js/notify.js';
            import { setLanguage } from './js/i18n.js';
            import { adventureList } from './js/views/adventures.js';
            Object.assign(globalThis, notify, { setLanguage, adventureList });
            await setLanguage('en');
            """);
        _engine.Modules.Import("harness");
    }

    public void Dispose() => _engine.Dispose();

    /// <summary>Runs <paramref name="script"/> (it may await), lets the engine finish its tasks, and returns <c>result</c> as a string.</summary>
    private string Run(string script)
    {
        _engine.Execute($"globalThis.result = undefined; (async () => {{ {script} }})().then((r) => {{ globalThis.result = r; }}, (e) => {{ globalThis.result = 'error: ' + e; }});");
        _engine.Advanced.ProcessTasks();
        return _engine.Evaluate("String(result)").AsString();
    }

    /// <summary>The notifications shown so far, as "title | body".</summary>
    private string Shown() => Run("return shown.map((n) => `${n.title} | ${n.options.body}`).join('\\n');");

    [Fact]
    public void Nothing_is_shown_and_nothing_asked_before_the_user_opts_in()
    {
        Run("""
            Notification.permission = 'granted';
            startNotifications();
            observe([item(1, 0, 1)]);
            observe([item(1, 1, 1, { yourTurn: true })]);
            """);

        Assert.Equal("", Shown());
        Assert.Equal("0|0|off", Run("return `${asked}|${intervals.length}|${notificationState()}`;"));
    }

    [Fact]
    public void Opting_in_asks_the_browser_once_and_is_remembered_in_this_browser_and_opting_out_stops_the_poll()
    {
        Assert.Equal("on|1|on|1", Run("const state = await setNotifications(true); return `${state}|${asked}|${stored['gq.notifications']}|${intervals.filter(Boolean).length}`;"));
        // A later page load finds it on without asking again.
        Assert.Equal("on|1", Run("return `${notificationState()}|${asked}`;"));

        Assert.Equal("off|off|0", Run("const state = await setNotifications(false); return `${state}|${stored['gq.notifications']}|${intervals.filter(Boolean).length}`;"));
    }

    [Fact]
    public void A_browser_that_blocks_notifications_or_has_none_leaves_them_off()
    {
        Assert.Equal("denied|undefined", Run("Notification.answer = 'denied'; const state = await setNotifications(true); return `${state}|${stored['gq.notifications']}`;"));
        Assert.Equal("unsupported", Run("delete globalThis.Notification; return await setNotifications(true);"));
    }

    [Theory]
    [InlineData("en", "Your turn: Tale 1 | The DM has written. What do you do?")]
    [InlineData("de", "Du bist dran: Tale 1 | Der DM hat geschrieben. Was tust du?")]
    public void A_new_player_phase_in_which_the_user_can_act_says_it_is_their_turn_in_the_UI_language(string language, string expected)
    {
        Run($"await setLanguage('{language}'); optIn(); location.hash = '#/';");

        // The first list is only remembered; the next one has round 1's player phase open after the opening.
        Run("observe([item(1, 0, 1), item(2, 0, 1)]); observe([item(1, 0, 1), item(2, 0, 1)]);");
        Assert.Equal("", Shown());
        Run("observe([item(1, 1, 1, { yourTurn: true }), item(2, 0, 1)]);");

        Assert.Equal(expected, Shown());
        Assert.Equal($"gq:1:your_turn:1.1|{language}", Run("return `${shown[0].options.tag}|${shown[0].options.lang}`;"));
    }

    [Theory]
    [InlineData("en", "New DM turn: Tale 1 | The DM has written the next turn.")]
    [InlineData("de", "Neuer DM-Zug: Tale 1 | Der DM hat den nächsten Zug geschrieben.")]
    public void A_DM_turn_written_where_the_user_cannot_act_still_tells_them(string language, string expected)
    {
        Run($"await setLanguage('{language}'); optIn(); observe([item(1, 2, 1)]); observe([item(1, 3, 1)]);");

        Assert.Equal(expected, Shown());
    }

    [Fact]
    public void A_regenerated_DM_turn_is_a_new_turn_too_but_the_same_list_again_tells_nothing()
    {
        Run("optIn(); observe([item(1, 2, 1)]); observe([item(1, 2, 1)]); observe([item(1, 2, 2, { yourTurn: true })]); observe([item(1, 2, 2, { yourTurn: true })]);");

        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }

    [Theory]
    [InlineData("en", "Lost in thought: Tale 1 | The DM turn failed. Open the adventure to retry it.")]
    [InlineData("de", "In Gedanken versunken: Tale 1 | Der DM-Zug ist fehlgeschlagen. Öffne das Abenteuer, um ihn erneut zu versuchen.")]
    public void A_failed_DM_turn_tells_the_host_once(string language, string expected)
    {
        Run($$"""
            await setLanguage('{{language}}'); optIn();
            observe([item(1, 2, 1, { role: 'host', needs: [] })]);
            observe([item(1, 2, 1, { role: 'host', needs: ['retry'] })]);
            observe([item(1, 2, 1, { role: 'host', needs: ['retry', 'join_requests'] })]);
            """);

        Assert.Equal(expected, Shown());
    }

    [Fact]
    public void Nothing_is_told_about_a_paused_adventure_or_one_new_in_the_list()
    {
        Run("optIn(); observe([item(1, 2, 1)]); observe([item(1, 3, 1, { state: 'paused' }), item(2, 3, 1, { yourTurn: true })]);");

        Assert.Equal("", Shown());
    }

    [Theory]
    [InlineData(true, "visible", "#/adventures/1/feed", false)]
    [InlineData(true, "visible", "#/adventures/1", false)]
    [InlineData(true, "visible", "#/adventures/1/characters/4", false)]
    [InlineData(false, "visible", "#/adventures/1/feed", true)]
    [InlineData(true, "hidden", "#/adventures/1/feed", true)]
    [InlineData(true, "visible", "#/adventures/12/feed", true)]
    [InlineData(true, "visible", "#/", true)]
    public void A_focused_tab_showing_the_adventure_is_not_told_again(bool focused, string visibility, string hash, bool told)
    {
        Run($"optIn(); focused = {(focused ? "true" : "false")}; document.visibilityState = '{visibility}'; location.hash = '{hash}';");

        Run("observe([item(1, 0, 1)]); observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal(told ? "1" : "0", Run("return shown.length;"));
    }

    [Fact]
    public void Clicking_a_notification_opens_the_adventure_in_this_tab()
    {
        Run("optIn(); location.hash = '#/'; observe([item(7, 0, 1)]); observe([item(7, 1, 1, { yourTurn: true })]); shown[0].onclick();");

        Assert.Equal("#/adventures/7/feed|1|true", Run("return `${location.hash}|${windowFocused}|${shown[0].closed}`;"));
    }

    [Fact]
    public void While_on_the_list_is_polled_and_an_open_feed_asks_for_it_at_once()
    {
        Run("optIn(); list = [item(1, 0, 1)]; startNotifications();");
        Assert.Equal("60000|1", Run("return `${intervals[0].ms}|${requests.filter((u) => u === '/api/adventures').length}`;"));

        Run("list = [item(1, 1, 1, { yourTurn: true })]; tick();");
        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());

        // A burst of feed events: one request.
        Run("list = [item(1, 2, 1)]; checkSoon(); checkSoon(); checkSoon(); flushTimers();");
        Assert.Equal("3", Run("return requests.filter((u) => u === '/api/adventures').length;"));
        Assert.Contains("New DM turn: Tale 1", Shown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Signing_out_forgets_the_list_so_the_next_user_starts_from_their_own()
    {
        Run("optIn(); observe([item(1, 0, 1)]); stopNotifications(); observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("", Shown());
    }

    [Theory]
    [InlineData("en", "Your turn", "Needs you: the DM turn failed, retry it", "Needs you: the turn deadline passed with nobody acting",
        "Latest DM turn still editable")]
    [InlineData("de", "Du bist dran", "Braucht dich: DM-Zug fehlgeschlagen, erneut versuchen", "Braucht dich: Zugfrist abgelaufen, niemand hat gehandelt",
        "Letzter DM-Zug noch bearbeitbar")]
    public void The_list_shows_what_waits_for_the_user_as_badges_with_text_in_the_UI_language(string language, string yourTurn, string retry,
        string deadline, string editWindow)
    {
        var html = Run($$"""
            await setLanguage('{{language}}');
            const list = adventureList([
              item(1, 1, 1, { yourTurn: true }),
              item(2, 1, 1, { role: 'host', needs: ['retry', 'join_requests', 'deadline_waiting'], joinRequestCount: 2, editWindow: true }),
              item(3, 1, 1),
            ]);
            return html(list);
            """);

        Assert.Contains($"<a class=\"badge badge-turn\" href=\"#/adventures/1/feed\">{yourTurn}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"badge badge-needs\" href=\"#/adventures/2/feed\">{retry}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"<a class=\"badge badge-needs\" href=\"#/adventures/2\">{deadline}</a>", html, StringComparison.Ordinal);
        Assert.Contains($"<span class=\"edit-window-note\">{editWindow}</span>", html, StringComparison.Ordinal);
        // Join requests keep their own count badge, once; an adventure that waits for nobody gets no badge and no stripe.
        Assert.Equal(1, html.Split("badge badge-pending").Length - 1);
        Assert.Equal(2, html.Split("adventure-item wanted").Length - 1);
        Assert.Equal(2, html.Split("badge-needs").Length - 1);
    }
}
