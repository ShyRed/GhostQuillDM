using GhostQuillDM.Tests.Infrastructure;
using Jint;

namespace GhostQuillDM.Tests;

/// <summary>
/// Browser notifications while a tab is open (#28, wwwroot/js/notify.js): only after the user opts in (permission asked from the toggle,
/// never on load, remembered per browser and user), worked out from two copies of the adventure list, never about what the user is looking
/// at in any tab (the adventure, or the list with its badges), told once across tabs, in the UI language, and a click opens the adventure;
/// and the list's badges, as text in the UI language. The real ES modules run in a JavaScript engine per browser tab, with a stand-in for
/// the browser's <c>Notification</c> that records what it is asked to show, the minimal DOM of <see cref="StoryPanelTests"/>, both
/// dictionaries, and one <c>localStorage</c> shared by the tabs.
/// </summary>
public sealed class NotificationUiTests : IDisposable
{
    private readonly Dictionary<string, string> _storage = [];
    private readonly Tab _tab;

    public NotificationUiTests() => _tab = new Tab(_storage);

    public void Dispose() => _tab.Dispose();

    private string Run(string script) => _tab.Run(script);

    private string Shown() => _tab.Shown();

    /// <summary>One browser tab of the app, signed in as user 1, in the background (not focused) on the account page.</summary>
    private sealed class Tab : IDisposable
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
            globalThis.tick = (ms) => { for (const interval of intervals) if (interval && interval.ms === ms) interval.callback(); };
            // The browser's site data, shared by the tabs; writes fail while failWrites is set (a browser that keeps no site data).
            globalThis.failWrites = false;
            globalThis.localStorage = {
              getItem: (key) => storageGet(key),
              setItem: (key, value) => { if (failWrites) throw new Error('QuotaExceededError'); storageSet(key, String(value)); },
              removeItem: (key) => storageRemove(key),
            };
            globalThis.navigator = { language: 'en' };
            document.documentElement = {};
            document.visibilityState = 'visible';
            globalThis.focused = false;
            document.hasFocus = () => focused;
            // Events of the window (focus, storage, pagehide, ...) and the document, fired by the tests.
            globalThis.windowListeners = {};
            globalThis.documentListeners = {};
            document.addEventListener = (type, fn) => (documentListeners[type] ??= []).push(fn);
            globalThis.location = { hash: '#/account' };
            globalThis.window = globalThis;
            globalThis.addEventListener = (type, fn) => (windowListeners[type] ??= []).push(fn);
            globalThis.fire = (type, event = {}) => { for (const fn of [...(windowListeners[type] ?? []), ...(documentListeners[type] ?? [])]) fn(event); };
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
            // The server: the dictionaries and the adventure list; with holdFetches, list answers wait in `held` until released.
            globalThis.requests = [];
            globalThis.list = [];
            globalThis.holdFetches = false;
            globalThis.held = [];
            globalThis.me = { id: 1 };
            const answer = (body) => ({ status: 200, ok: true, headers: { get: () => 'application/json' }, json: async () => body });
            globalThis.fetch = (url) => {
              requests.push(url);
              if (url.startsWith('i18n/')) return Promise.resolve(answer(url === 'i18n/de.json' ? german : english));
              if (url === '/api/auth/me') return Promise.resolve(answer(me));
              if (!holdFetches) return Promise.resolve(answer(list));
              return new Promise((resolve) => held.push((body) => resolve(answer(body))));
            };
            globalThis.listRequests = () => requests.filter((u) => u === '/api/adventures').length;
            // An adventure as the list shows it to a player (or, with needs, to the host).
            globalThis.item = (id, round, attempt, more = {}) =>
              ({ id, title: `Tale ${id}`, state: 'active', role: 'player', yourTurn: false, turn: { round, attempt }, ...more });
            globalThis.optIn = () => { Notification.permission = 'granted'; localStorage.setItem('gq.notifications.1', 'on'); startNotifications(1); };
            // A rendered node as tags with their class and attributes around its text.
            globalThis.html = (node) => node.tag === undefined ? node.textContent : `<${node.tag}${node.className ? ` class="${node.className}"` : ''}${
              Object.entries(node.attributes).map(([k, v]) => ` ${k}="${v}"`).join('')}>${node.childNodes.map(html).join('')}</${node.tag}>`;
            """;

        private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()));

        public Tab(Dictionary<string, string> storage)
        {
            _engine.Execute(StoryPanelTests.FakeDom);
            _engine.SetValue("storageGet", new Func<string, string?>(key => storage.GetValueOrDefault(key)));
            _engine.SetValue("storageSet", new Action<string, string>((key, value) => storage[key] = value));
            _engine.SetValue("storageRemove", new Action<string>(key => storage.Remove(key)));
            _engine.Execute(Harness);
            _engine.SetValue("englishJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "en.json")));
            _engine.SetValue("germanJson", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "i18n", "de.json")));
            _engine.SetValue("actedJson", File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Fixtures", "adventure-list-acted.json")));
            _engine.SetValue("writtenJson", File.ReadAllText(Path.Join(AppContext.BaseDirectory, "Fixtures", "adventure-list-written.json")));
            _engine.Execute("globalThis.english = JSON.parse(englishJson); globalThis.german = JSON.parse(germanJson);");
            _engine.Modules.Add("harness", """
                import * as notify from './js/notify.js';
                import { setLanguage } from './js/i18n.js';
                import { adventureList, notificationToggle } from './js/views/adventures.js';
                Object.assign(globalThis, notify, { setLanguage, adventureList, notificationToggle });
                await setLanguage('en');
                """);
            _engine.Modules.Import("harness");
        }

        public void Dispose() => _engine.Dispose();

        /// <summary>Runs <paramref name="script"/> (it may await), lets the engine finish its tasks, and returns <c>result</c> as a string.</summary>
        public string Run(string script)
        {
            _engine.Execute($"globalThis.result = undefined; (async () => {{ {script} }})().then((r) => {{ globalThis.result = r; }}, (e) => {{ globalThis.result = 'error: ' + e; }});");
            _engine.Advanced.ProcessTasks();
            return _engine.Evaluate("String(result)").AsString();
        }

        /// <summary>The notifications shown so far, as "title | body".</summary>
        public string Shown() => Run("return shown.map((n) => `${n.title} | ${n.options.body}`).join('\\n');");
    }

    [Fact]
    public void Nothing_is_shown_and_nothing_asked_before_the_user_opts_in()
    {
        Run("""
            Notification.permission = 'granted';
            startNotifications(1);
            observe([item(1, 0, 1)]);
            observe([item(1, 1, 1, { yourTurn: true })]);
            """);

        Assert.Equal("", Shown());
        Assert.Equal("0|0|off", Run("return `${asked}|${intervals.filter(Boolean).length}|${notificationState()}`;"));
    }

    [Fact]
    public void Opting_in_asks_the_browser_once_and_is_remembered_for_this_user_in_this_browser_and_opting_out_stops_the_poll()
    {
        Run("startNotifications(1);");
        Assert.Equal("on|1|on|60000", Run(
            "const state = await setNotifications(true); return `${state}|${asked}|${localStorage.getItem('gq.notifications.1')}|${intervals.filter(Boolean).map((i) => i.ms).filter((ms) => ms === 60000)}`;"));
        // A later page load finds it on without asking again; another user of this browser starts with it off.
        Assert.Equal("on|1", Run("return `${notificationState()}|${asked}`;"));
        Assert.Equal("off", Run("stopNotifications(); startNotifications(2); return notificationState();"));

        Assert.Equal("off|off|", Run(
            "startNotifications(1); const state = await setNotifications(false); return `${state}|${localStorage.getItem('gq.notifications.1')}|${intervals.filter(Boolean).map((i) => i.ms).filter((ms) => ms === 60000)}`;"));
    }

    [Fact]
    public void A_browser_that_blocks_notifications_or_has_none_or_keeps_no_site_data_leaves_them_off()
    {
        Assert.Equal("denied|null", Run(
            "startNotifications(1); Notification.answer = 'denied'; const state = await setNotifications(true); return `${state}|${localStorage.getItem('gq.notifications.1')}`;"));
        Assert.Equal("unsaved|off", Run(
            "Notification.permission = 'granted'; failWrites = true; const state = await setNotifications(true); return `${state}|${notificationState()}`;"));
        Assert.Equal("unsupported", Run("delete globalThis.Notification; return await setNotifications(true);"));
    }

    [Theory]
    [InlineData("en", "Your turn: Tale 1 | The DM has written. What do you do?")]
    [InlineData("de", "Du bist dran: Tale 1 | Der DM hat geschrieben. Was tust du?")]
    public void A_new_player_phase_in_which_the_user_can_act_says_it_is_their_turn_in_the_UI_language(string language, string expected)
    {
        Run($"await setLanguage('{language}'); optIn();");

        // The first list is only remembered; the next one has round 1's player phase open after the opening.
        Run("observe([item(1, 0, 1), item(2, 0, 1)]); observe([item(1, 0, 1), item(2, 0, 1)]);");
        Assert.Equal("", Shown());
        Run("observe([item(1, 1, 1, { yourTurn: true }), item(2, 0, 1)]);");

        Assert.Equal(expected, Shown());
        Assert.Equal($"gq:1:1.1:your_turn|{language}", Run("return `${shown[0].options.tag}|${shown[0].options.lang}`;"));
    }

    [Fact]
    public void The_servers_own_lists_before_and_after_a_DM_turn_say_it_is_the_users_turn()
    {
        Run("optIn(); observe(JSON.parse(actedJson)); observe(JSON.parse(writtenJson));");

        Assert.Equal("Your turn: The Sunken Crown | The DM has written. What do you do?", Shown());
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
    public void Nothing_is_told_about_an_adventure_new_in_the_list_or_one_the_user_only_asked_to_join()
    {
        Run("""
            optIn();
            observe([item(1, 2, 1), item(3, 0, 1, { role: 'requested' })]);
            observe([item(1, 2, 1), item(2, 3, 1, { yourTurn: true }), item(3, 1, 1, { role: 'requested' })]);
            """);

        Assert.Equal("", Shown());
    }

    [Fact]
    public void A_DM_turn_written_while_Paused_is_told_when_the_adventure_resumes()
    {
        Run("optIn(); observe([item(1, 1, 1)]); observe([item(1, 2, 1, { state: 'paused' })]);");
        Assert.Equal("", Shown());

        Run("observe([item(1, 2, 1, { state: 'paused' })]); observe([item(1, 2, 1, { yourTurn: true })]);");

        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }

    [Theory]
    [InlineData(true, "visible", "#/adventures/1/feed", false)]
    [InlineData(true, "visible", "#/adventures/1", false)]
    [InlineData(true, "visible", "#/adventures/1/characters/4", false)]
    // Who reads an old chapter does not see the new turn (#142).
    [InlineData(true, "visible", "#/adventures/1/story/0", true)]
    [InlineData(true, "visible", "#/adventures/1/story/12", true)]
    [InlineData(true, "visible", "#/adventures/1/story/12.", true)]
    [InlineData(true, "visible", "#/", false)]
    [InlineData(true, "visible", "", false)]
    [InlineData(false, "visible", "#/adventures/1/feed", true)]
    [InlineData(true, "hidden", "#/adventures/1/feed", true)]
    [InlineData(true, "visible", "#/adventures/12/feed", true)]
    [InlineData(true, "visible", "#/account", true)]
    public void Nothing_is_told_about_what_the_focused_tab_shows_the_adventure_or_the_list_with_its_badges(bool focused, string visibility,
        string hash, bool told)
    {
        Run($"optIn(); focused = {(focused ? "true" : "false")}; document.visibilityState = '{visibility}'; location.hash = '{hash}';");

        Run("observe([item(1, 0, 1)]); observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal(told ? "1" : "0", Run("return shown.length;"));
    }

    /// <summary>The list with the turn comes half a second after it: whoever has gone on to read an old chapter by then has seen it (#142).</summary>
    [Theory]
    [InlineData(true, "#/adventures/1/feed", "")]
    // It arrived while nobody looked.
    [InlineData(false, "#/adventures/1/feed", "Your turn: Tale 1 | The DM has written. What do you do?")]
    [InlineData(true, "#/adventures/12/feed", "Your turn: Tale 1 | The DM has written. What do you do?")]
    public void A_turn_the_user_saw_arrive_is_not_told_once_they_have_gone_on_to_a_reading_page(bool focused, string hash, string told)
    {
        Run($"optIn(); observe([item(1, 0, 1)]); focused = {(focused ? "true" : "false")}; location.hash = '{hash}';");

        Run("turnShown(1, { round: 1, attempt: 1 }); location.hash = '#/adventures/1/story/0'; observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal(told, Shown());
        // The next one is news again.
        Run("observe([item(1, 2, 1, { yourTurn: true })]);");
        Assert.Equal((told == "" ? "" : told + "\n") + "Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }

    [Fact]
    public void Another_tab_tells_nothing_about_the_adventure_a_focused_tab_shows_nor_what_a_tab_told_already()
    {
        using var other = new Tab(_storage);
        Run("optIn(); observe([item(1, 0, 1), item(2, 0, 1)]);");
        other.Run("optIn(); observe([item(1, 0, 1), item(2, 0, 1)]);");

        // This tab is in front on adventure 1's feed and says so (its heartbeat); the other tab, in the background, hears of both turns first.
        Run("focused = true; location.hash = '#/adventures/1/feed'; tick(3000);");
        other.Run("observe([item(1, 1, 1, { yourTurn: true }), item(2, 1, 1, { yourTurn: true })]);");
        Run("observe([item(1, 1, 1, { yourTurn: true }), item(2, 0, 1)]);");

        Assert.Equal("", Shown());
        Assert.Equal("Your turn: Tale 2 | The DM has written. What do you do?", other.Shown());

        // Once told (and clicked away), the same news is not told again by this tab, now in the background too.
        other.Run("shown[0].onclick();");
        Run("focused = false; location.hash = '#/account'; observe([item(1, 1, 1, { yourTurn: true }), item(2, 1, 1, { yourTurn: true })]);");
        Assert.Equal("", Shown());
    }

    [Fact]
    public void A_tab_that_stopped_saying_what_it_shows_no_longer_holds_back_the_others()
    {
        Run("optIn(); observe([item(1, 0, 1)]);");
        _storage["gq.notifications.watching"] = "{\"tab\":\"gone\",\"showing\":1,\"at\":" + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 20_000) + "}";

        Run("observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }

    [Fact]
    public void A_browser_that_cannot_make_notifications_is_marked_unsupported_and_the_screen_still_gets_its_list()
    {
        Run("""
            optIn();
            Notification = class { constructor() { throw new TypeError('Illegal constructor'); } };
            Notification.permission = 'granted';
            globalThis.seen = [];
            watchList((l) => seen.push(l.length));
            observe([item(1, 0, 1)]);
            observe([item(1, 1, 1, { yourTurn: true })]);
            """);

        Assert.Equal("unsupported|1|1,1", Run("return `${notificationState()}|${localStorage.getItem('gq.notifications.unsupported')}|${seen}`;"));
        // The toggle says so, and stays off.
        Assert.Equal("true|false|This browser cannot show notifications.",
            Run("const toggle = notificationToggle(); const box = find(toggle, (n) => n.tag === 'input'); return `${box.disabled}|${box.checked}|${visible(find(toggle, (n) => n.tag === 'p'))}`;"));
    }

    [Fact]
    public void Why_the_browser_shows_no_notifications_is_announced_after_the_click_and_not_when_the_list_opens()
    {
        Run("""
            globalThis.told = document.createElement('div');
            document.getElementById = (id) => (id === 'announcer' ? told : null);
            startNotifications(1);
            Notification.answer = 'denied';
            globalThis.box = find(notificationToggle(), (n) => n.tag === 'input'); box.checked = true; box.dispatch('change');
            """);
        const string Denied = "This browser blocks notifications for this site. Allow them in the browser's site settings, then turn them on here.";
        Assert.Equal(Denied, Run("return visible(told);"));

        Assert.Equal(Denied, Run("return visible(notificationToggle()).includes('This browser blocks') ? visible(told) : 'no note';"));
    }

    [Fact]
    public void The_toggle_is_usable_again_when_the_browsers_permission_request_fails()
    {
        Run("startNotifications(1); Notification.requestPermission = async () => { throw new Error('no'); };");

        Run("globalThis.box = find(notificationToggle(), (n) => n.tag === 'input'); box.checked = true; box.dispatch('change');");

        Assert.Equal("false|false", Run("return `${box.disabled}|${box.checked}`;"));
    }

    [Fact]
    public void Clicking_a_notification_opens_the_adventure_in_this_tab()
    {
        Run("optIn(); observe([item(7, 0, 1)]); observe([item(7, 1, 1, { yourTurn: true })]);");
        Run("shown[0].onclick();");

        Assert.Equal("#/adventures/7/feed|1|true", Run("return `${location.hash}|${windowFocused}|${shown[0].closed}`;"));
    }

    [Fact]
    public void While_on_the_list_is_polled_and_an_open_feed_asks_for_it_at_once()
    {
        Run("list = [item(1, 0, 1)]; optIn();");
        Assert.Equal("1", Run("return listRequests();"));

        Run("list = [item(1, 1, 1, { yourTurn: true })]; tick(60000);");
        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());

        // A burst of feed events: one request.
        Run("list = [item(1, 2, 1)]; checkSoon(); checkSoon(); checkSoon(); flushTimers();");
        Assert.Equal("3", Run("return listRequests();"));
        Assert.Contains("New DM turn: Tale 1", Shown(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_list_screen_and_the_notifications_share_one_poll()
    {
        Run("globalThis.seen = []; const stop = watchList((l) => seen.push(l.length)); list = [item(1, 0, 1)]; tick(60000); globalThis.stop = stop;");
        Assert.Equal("1|1|1", Run("return `${intervals.filter((i) => i?.ms === 60000).length}|${listRequests()}|${seen}`;"));

        // Signing in starts from the user's own copy (one request), then the same poll serves both.
        Run("optIn(); tick(60000);");
        Assert.Equal("1|3", Run("return `${intervals.filter((i) => i?.ms === 60000).length}|${listRequests()}`;"));

        Run("stop(); setNotifications(false);");
        Assert.Equal("0", Run("return intervals.filter((i) => i?.ms === 60000).length;"));
    }

    [Fact]
    public void An_older_answer_arriving_after_a_newer_one_is_dropped()
    {
        Run("""
            optIn();
            observe([item(1, 0, 1)]);
            globalThis.seen = [];
            watchList((l) => seen.push(l[0].turn.round));
            holdFetches = true;
            fetchList(); fetchList();
            """);

        // The second request is answered first, then the first.
        Run("held[1]([item(1, 1, 1, { yourTurn: true })]);");
        Run("held[0]([item(1, 0, 1)]);");
        Run("holdFetches = false; observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("1,1", Run("return `${seen}`;"));
        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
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

    [Fact]
    public void A_notice_held_back_only_by_another_tabs_screen_is_told_once_that_tab_is_gone()
    {
        using var other = new Tab(_storage);
        other.Run("optIn(); focused = true; location.hash = '#/adventures/1/feed'; tick(3000);");
        Run("optIn(); observe([item(1, 0, 1)]); observe([item(1, 1, 1, { yourTurn: true })]);");
        Assert.Equal("", Shown());
        Assert.DoesNotContain("1:1.1:your_turn", _storage.GetValueOrDefault("gq.notifications.told") ?? "", StringComparison.Ordinal);

        // The other tab is closed: its heartbeat goes with it, and the next copy tells what it held back.
        other.Run("fire('pagehide');");
        Assert.False(_storage.ContainsKey("gq.notifications.watching"));
        Run("observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }

    [Fact]
    public void Notifications_turned_on_in_one_tab_reach_the_others()
    {
        using var other = new Tab(_storage);
        Run("startNotifications(1);");
        other.Run("startNotifications(1); Notification.permission = 'granted';");
        Assert.Equal("on", Run("return await setNotifications(true);"));
        Assert.Equal("0", other.Run("return intervals.filter(Boolean).length;"));

        // The browser tells the other tab that the opt-in changed: it polls (at once and every minute) and says what it shows.
        other.Run("list = [item(1, 0, 1)]; fire('storage', { key: 'gq.notifications.1' });");
        Assert.Equal("3000,60000|1", other.Run("return `${intervals.filter(Boolean).map((i) => i.ms).sort()}|${listRequests()}`;"));
    }

    [Fact]
    public void A_tab_coming_to_the_front_picks_up_notifications_turned_on_elsewhere()
    {
        using var other = new Tab(_storage);
        Run("startNotifications(1); await setNotifications(true);");
        other.Run("startNotifications(1); Notification.permission = 'granted'; focused = true; location.hash = '#/adventures/2/feed';");

        other.Run("fire('focus');");

        Assert.Equal("3000,60000", other.Run("return `${intervals.filter(Boolean).map((i) => i.ms).sort()}`;"));
        Assert.Contains("\"showing\":2", _storage["gq.notifications.watching"], StringComparison.Ordinal);
    }

    [Fact]
    public void An_answer_for_another_user_signed_in_meanwhile_starts_from_their_list_and_their_own_setting()
    {
        Run("optIn(); observe([item(1, 0, 1)]); me = { id: 2 }; observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("", Shown());
        Assert.Equal("off", Run("return notificationState();"));
    }

    [Fact]
    public void Another_failure_to_make_a_notification_costs_only_that_notice()
    {
        Run("""
            optIn();
            globalThis.Real = Notification;
            Notification = class { constructor() { throw new Error('quota'); } };
            Notification.permission = 'granted';
            observe([item(1, 0, 1), item(2, 0, 1)]);
            observe([item(1, 1, 1, { yourTurn: true }), item(2, 0, 1)]);
            """);
        Run("globalThis.Notification = Real; observe([item(1, 1, 1, { yourTurn: true }), item(2, 1, 1)]);");

        Assert.Equal("on|New DM turn: Tale 2 | The DM has written the next turn.", Run("return notificationState();") + "|" + Shown());
    }

    [Fact]
    public void A_heartbeat_from_ahead_of_this_tabs_clock_is_stale()
    {
        Run("optIn(); observe([item(1, 0, 1)]);");
        _storage["gq.notifications.watching"] = "{\"tab\":\"other\",\"showing\":1,\"at\":" + (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 60_000) + "}";

        Run("observe([item(1, 1, 1, { yourTurn: true })]);");

        Assert.Equal("Your turn: Tale 1 | The DM has written. What do you do?", Shown());
    }
}
