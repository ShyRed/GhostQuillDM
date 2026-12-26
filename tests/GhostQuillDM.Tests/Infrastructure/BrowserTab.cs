using System.Net.Http.Headers;
using System.Text;
using Jint;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>What the tabs of one simulated browser share: its cookies and its site data (<c>localStorage</c>).</summary>
public sealed class SimulatedBrowser(HttpClient client)
{
    public HttpClient Client { get; } = client;
    public Dictionary<string, string> LocalStorage { get; } = [];

    /// <summary>A browser that keeps no site data: every access to its storage throws.</summary>
    public bool KeepsNoSiteData { get; init; }

    /// <summary>The address the app is opened under.</summary>
    public string Origin { get; init; } = "https://play.example";

    /// <summary>No room left in <c>localStorage</c>: writing to it throws, removing from it works.</summary>
    public bool LocalStorageFull { get; set; }

    internal List<BrowserTab> Tabs { get; } = [];
}

/// <summary>
/// The whole web UI in one browser tab: the real <c>app.js</c> and its modules in Jint against the real test server, on a small DOM with
/// bubbling events, form values as a browser keeps them, hash navigation and the tab's own <c>sessionStorage</c>. Timers never run by
/// themselves (<see cref="PassMinute"/> runs what the page repeats every minute, <see cref="PassSeconds"/> what it repeats every few seconds, <see cref="Heard"/> what it does right after it was shown). A reload is a new tab with the <see cref="SessionStorage"/> of the old one.
/// </summary>
public sealed class BrowserTab : IDisposable
{
    private const string Harness =
        """
        const elements = Element.prototype;
        // How often the page's text or elements changed: what a live region would read out.
        globalThis.domChanges = 0;
        const attach = Node.prototype.append;
        Node.prototype.append = function (...children) {
          domChanges++;
          for (const c of children) if (c instanceof Node) c.remove();
          attach.apply(this, children.map((c) => (c instanceof Node ? c : String(c))));
        };
        Node.prototype.replaceChildren = function (...children) {
          for (const c of this.childNodes) c.parentNode = null;
          this.childNodes = [];
          this.append(...children);
        };
        elements.removeAttribute = function (name) { delete this.attributes[name]; };
        elements.replaceWith = function (node) {
          const parent = this.parentNode;
          if (!parent || node === this) return;
          domChanges++;
          node.remove();
          parent.childNodes[parent.childNodes.indexOf(this)] = node;
          node.parentNode = parent;
          this.parentNode = null;
        };
        Object.defineProperty(Node.prototype, 'isConnected', { get() { let n = this; while (n.parentNode) n = n.parentNode; return n === document.body; } });
        // Form values: what was typed or set, else what the markup says.
        const all = (node, test, found = []) => { for (const c of node.childNodes) { if (c instanceof Element) { if (test(c)) found.push(c); all(c, test, found); } } return found; };
        const optionValue = (o) => o.attributes.value ?? o.textContent;
        Object.defineProperty(elements, 'value', {
          get() {
            if (this.tag === 'select') {
              if (this.typed !== undefined) return all(this, (o) => o.tag === 'option').some((o) => optionValue(o) === this.typed) ? this.typed : '';
              const options = all(this, (o) => o.tag === 'option');
              const chosen = options.find((o) => o.attributes.selected !== undefined) ?? options[0];
              return chosen ? optionValue(chosen) : '';
            }
            return this.typed ?? (this.tag === 'textarea' ? this.textContent : this.attributes.value ?? '');
          },
          set(value) { this.typed = String(value); },
        });
        Object.defineProperty(elements, 'selectedIndex', { get() { return all(this, (o) => o.tag === 'option').findIndex((o) => optionValue(o) === this.value); } });
        Object.defineProperty(elements, 'checked', { get() { return this.ticked ?? this.attributes.checked !== undefined; }, set(value) { this.ticked = Boolean(value); } });
        // A folded part: of an unopened <details> only the summary is there to be seen, read and pressed. Opening and closing it is told a moment later.
        Object.defineProperty(elements, 'open', {
          get() { return this.attributes.open !== undefined; },
          set(value) {
            if (this.open === Boolean(value)) return;
            if (value) this.attributes.open = ''; else delete this.attributes.open;
            Promise.resolve().then(() => this.dispatch('toggle'));
          },
        });
        // Also for one that is built open.
        const setAttribute = elements.setAttribute;
        elements.setAttribute = function (name, value) {
          if (this.tag === 'details' && name === 'open') this.open = true;
          else setAttribute.call(this, name, value);
        };
        const isFolded = (node) => node.parentNode?.tag === 'details' && !node.parentNode.open && node.tag !== 'summary';
        globalThis.visible = (node) => node instanceof Text ? node.data
          : node.hidden || node.tag === 'textarea' ? '' : node.childNodes.filter((c) => !isFolded(c)).map(visible).join(' ');
        globalThis.unfold = (heading) => {
          const summary = all(document.body, (n) => n.tag === 'summary' && usable(n)).find((n) => n.textContent.startsWith(heading));
          if (!summary) throw new Error(`nothing to unfold named ${heading} on: ${page()}`);
          return summary.parentNode;
        };
        // Selectors as the app uses them: tag, .class, [attribute] and [attribute="value"], combined, and more than one with commas.
        const matches = (node, selectors) => selectors.split(',').some((selector) => matchesOne(node, selector.trim()));
        const matchesOne = (node, selector) => [...selector.matchAll(/^[a-z][a-z0-9]*|\.[\w-]+|\[[^\]]+\]/g)].every(([part]) => {
          if (part[0] === '.') return node.classes.has(part.slice(1));
          if (part[0] !== '[') return node.tag === part;
          const [, name, value] = /^\[([\w-]+)(?:="([^"]*)")?\]$/.exec(part);
          const own = name.startsWith('data-') ? node.dataset[name.slice(5)] : node.attributes[name];
          return own !== undefined && (value === undefined || own === value);
        });
        // As in a browser no array: it can be counted, indexed and gone through, but has no find, map or filter.
        globalThis.NodeList = class {
          constructor(nodes) { nodes.forEach((n, i) => { this[i] = n; }); Object.defineProperty(this, 'length', { value: nodes.length }); }
          item(i) { return this[i] ?? null; }
          forEach(callback) { for (let i = 0; i < this.length; i++) callback(this[i], i, this); }
          * [Symbol.iterator]() { for (let i = 0; i < this.length; i++) yield this[i]; }
        };
        elements.querySelectorAll = function (selector) { return new NodeList(all(this, (n) => matches(n, selector))); };
        elements.querySelector = function (selector) { return this.querySelectorAll(selector)[0] ?? null; };
        Node.prototype.insertBefore = function (node, before) {
          if (before === null) return this.append(node);
          domChanges++;
          node.remove();
          this.childNodes.splice(this.childNodes.indexOf(before), 0, node);
          node.parentNode = this;
        };
        Object.defineProperty(elements, 'nextElementSibling', { get() { const all = this.parentNode?.childNodes ?? []; return all.slice(all.indexOf(this) + 1).find((n) => n instanceof Element) ?? null; } });
        elements.select = function () { document.selected = this; };
        elements.reset = function () { for (const field of all(this, (n) => ['input', 'textarea', 'select'].includes(n.tag))) { field.typed = undefined; field.ticked = undefined; } };
        elements.removeEventListener = function (type, listener) { this.listeners[type] = (this.listeners[type] ?? []).filter((l) => l !== listener); };
        elements.dispatch = function (type, details = {}) {
          const event = { type, target: this, button: 0, ...details, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; }, stopPropagation() { stopped = true; } };
          let stopped = false;
          const path = [];
          for (let n = this; n; n = n.parentNode) path.push(n);
          const onPage = path.includes(document.body);
          if (onPage) for (const listener of [...(capturing[type] ?? [])]) listener(event);
          for (const n of path) if (!stopped) for (const listener of [n[`on${type}`], ...(n.listeners?.[type] ?? [])]) listener?.(event);
          if (onPage && !stopped) for (const listener of [...(documentListeners[type] ?? [])]) listener(event);
          if (onPage && !stopped && type === 'keydown') fire(type, event);
          return event;
        };
        elements.focus = function () { if (this.isConnected && usable(this)) document.activeElement = this; }; // as in a browser, nothing that is not on the page, hidden or inert
        // A browser takes the focus from what is hidden, inert or gone.
        let active = null;
        Object.defineProperty(document, 'activeElement', { configurable: true, get: () => (active?.isConnected && usable(active) ? active : null), set: (node) => { active = node; } });
        elements.contains = function (node) { for (let n = node; n; n = n.parentNode) if (n === this) return true; return false; };
        const create = document.createElement;
        document.createElement = (tag) => { const node = create(tag); delete node.typed; node.typed = undefined; return node; };

        document.body = document.createElement('body');
        document.documentElement = document.createElement('html');
        // The style of the whole page can hold values for the style sheet.
        Object.assign(document.documentElement.style, { setProperty(name, value) { this[name] = value; }, removeProperty(name) { delete this[name]; } });
        document.visibilityState = 'visible';
        document.hasFocus = () => true;
        const documentListeners = {};
        const capturing = {};
        document.addEventListener = (type, fn, first = false) => { ((first ? capturing : documentListeners)[type] ??= []).push(fn); };
        document.removeEventListener = (type, fn) => { documentListeners[type] = (documentListeners[type] ?? []).filter((l) => l !== fn); };
        // The tab goes to the back, or comes to the front again.
        globalThis.show = (seen) => { document.visibilityState = seen ? 'visible' : 'hidden'; for (const fn of [...(documentListeners.visibilitychange ?? [])]) fn({}); };
        // The page as index.html has it.
        const byId = {};
        const open = [document.body];
        for (const [, end, tag, attributes, text] of indexHtml.split(/<\/?body>/)[1].matchAll(/<(\/)?([a-z]+)([^>]*)>|([^<]+)/g)) {
          if (text !== undefined) { if (text.trim()) open.at(-1).append(text.trim()); continue; }
          if (end) { open.pop(); continue; }
          const node = document.createElement(tag);
          for (const [, name, value] of attributes.matchAll(/([\w-]+)="([^"]*)"/g)) {
            if (name === 'class') node.className = value; else node.setAttribute(name, value);
            if (name === 'id') byId[value] = node;
          }
          open.at(-1).append(node);
          open.push(node);
        }
        // What the stylesheet does with the header: on a narrow screen a button opens the menu, on a wide one the menu is part of it.
        globalThis.narrow = false;
        const isPutAway = (node) => (node === byId.menu ? narrow && byId['menu-button'].attributes['aria-expanded'] !== 'true' : node === byId['menu-button'] && !narrow);
        document.getElementById = (id) => byId[id];
        // The screen is turned, or the window gets another size. What goes with that has lost the focus before the page is told.
        const widths = [];
        globalThis.matchMedia = (query) => {
          if (query !== '(max-width: 960px)') throw new Error(`no answer to ${query}`);
          return { get matches() { return narrow; }, addEventListener(type, fn) { widths.push(fn); } };
        };
        globalThis.turn = (isNarrow) => {
          narrow = isNarrow;
          if (active && !usable(active)) { const gone = active; active = null; gone.dispatch('focusout', { relatedTarget: null }); }
          for (const fn of widths) fn({ matches: narrow });
        };

        globalThis.window = globalThis;
        const windowListeners = {};
        globalThis.addEventListener = (type, fn) => { const known = (windowListeners[type] ??= []); if (!known.includes(fn)) known.push(fn); };
        globalThis.removeEventListener = (type, fn) => { windowListeners[type] = (windowListeners[type] ?? []).filter((l) => l !== fn); };
        globalThis.fire = (type, event = {}) => { for (const fn of [...(windowListeners[type] ?? [])]) fn(event); return event; };
        // The history's entries: following a link adds one, back() returns to the one before.
        const entries = [{ hash: '', state: null }];
        globalThis.history = {
          scrollRestoration: 'auto',
          get state() { return entries.at(-1).state; },
          replaceState(state, title, url) { entries.at(-1).state = state; if (url !== undefined) { hash = url; entries.at(-1).hash = url; } },
          back() { entries.pop(); hash = entries.at(-1).hash; Promise.resolve().then(() => fire('hashchange')); },
        };
        globalThis.scrollY = 0;
        globalThis.innerHeight = 800;
        globalThis.ResizeObserver = class { observe() {} disconnect() {} };
        globalThis.scrollBy = (x, y) => { globalThis.scrollY += y; };
        // Nothing has a size here: where the text stands is what FeedViewTests looks at.
        elements.getBoundingClientRect = () => ({ top: 0, bottom: 0, height: 0 });
        // What is hidden has no box.
        elements.getClientRects = function () { return this.isConnected && shown(this) ? [this.getBoundingClientRect()] : []; };
        document.querySelector = (selector) => document.body.querySelector(selector);
        globalThis.scrollTo = (x, y) => { globalThis.scrollY = y; };
        let hash = '';
        globalThis.location = {
          origin: openedAt, hostname: openedAt.replace(/^https?:\/\//, '').replace(/:\d+$/, ''), pathname: '/',
          get hash() { return hash; },
          set hash(value) { const next = value.startsWith('#') ? value : `#${value}`; if (next === hash) return; hash = next; entries.push({ hash, state: null }); Promise.resolve().then(() => fire('hashchange')); },
          replace(value) { hash = value; entries[entries.length - 1] = { hash, state: null }; Promise.resolve().then(() => fire('hashchange')); },
        };
        globalThis.navigator = { language: 'en' };
        const area = (name) => ({
          getItem: (key) => storageGet(name, key), setItem: (key, value) => { if (!storageSet(name, key, String(value))) throw new Error('QuotaExceededError'); }, removeItem: (key) => storageRemove(name, key),
        });
        for (const name of ['localStorage', 'sessionStorage']) {
          Object.defineProperty(globalThis, name, { get() { if (keepsNoSiteData) throw new Error('SecurityError'); return area(name); } });
        }
        // Timers never run by themselves; the tests run the ones of a minute.
        let timers = 0;
        const minutes = new Map();
        const often = new Map();
        let soon = [];
        const short = new Map();
        const long = new Map();
        globalThis.setTimeout = (callback, ms) => { timers++; if (!ms) soon.push(callback); else (ms <= 1500 ? short : long).set(timers, callback); return timers; };
        globalThis.passWhile = () => { const due = [...long.values()]; long.clear(); for (const callback of due) callback(); };
        globalThis.passSecond = () => { const due = [...short.values()]; short.clear(); for (const callback of due) callback(); };
        globalThis.passMoment = () => { const due = soon; soon = []; for (const callback of due) callback(); };
        globalThis.clearTimeout = (id) => { short.delete(id); long.delete(id); };
        globalThis.setInterval = (callback, ms) => { timers++; if (ms === 60000) minutes.set(timers, callback); else if (ms === 10000) often.set(timers, callback); return timers; };
        globalThis.clearInterval = (id) => { minutes.delete(id); often.delete(id); };
        globalThis.passSeconds = () => { for (const callback of [...often.values()]) callback(); };
        globalThis.passMinute = () => { for (const callback of [...minutes.values()]) callback(); };
        globalThis.queueMicrotask ??= (callback) => { Promise.resolve().then(callback); };
        globalThis.AbortController ??= class { abort() {} };
        // The streams the page opened, by their address; what they bring, the tests send themselves.
        globalThis.streams = [];
        globalThis.EventSource = class {
          constructor(url) { this.url = url; this.handlers = {}; streams.push(this); }
          addEventListener(type, handler) { this.handlers[type] = handler; }
          close() { this.closed = true; }
        };
        globalThis.Intl = {
          DateTimeFormat: class { format() { return 'now'; } },
          NumberFormat: class { format(value) { return String(value); } },
          RelativeTimeFormat: class { format(value) { return String(value); } },
        };
        // Requests go to the test server at once; with hold set to "METHOD url", that request is sent only at release().
        globalThis.requests = [];
        globalThis.hold = null;
        globalThis.offline = false;
        globalThis.release = null;
        globalThis.fetch = (url, init = {}) => {
          const method = init.method ?? 'GET';
          requests.push(`${method} ${url}`);
          if (offline) return Promise.reject(new TypeError('Failed to fetch'));
          const reply = () => {
            const [status, type, ...body] = send(method, url, init.body ?? null).split('\n');
            const text = body.join('\n');
            return { status: Number(status), ok: status < 400, headers: { get: () => type }, json: async () => JSON.parse(text) };
          };
          if (hold !== `${method} ${url}`) return Promise.resolve(reply());
          hold = null;
          return new Promise((resolve) => { release = () => resolve(reply()); });
        };

        // The user: what they see, type and press on the page.
        globalThis.page = () => visible(byId.app).replace(/\s+/g, ' ');
        globalThis.named = (name) => byId.app.querySelector(`[name="${name}"]`) ?? byId.app.querySelector(`[id="${name}"]`) ?? (() => { throw new Error(`no field ${name} on: ${page()}`); })();
        globalThis.type = (name, text) => { const input = named(name); if (!usable(input)) return; input.value = text; input.dispatch('input'); };
        globalThis.shown = (node) => { for (let n = node; n; n = n.parentNode) if (n.hidden || isFolded(n) || isPutAway(n)) return false; return true; };
        // Not hidden, and not within something inert, which takes no key and no click.
        globalThis.usable = (node) => { for (let n = node; n; n = n.parentNode) if (n.inert) return false; return shown(node); };
        globalThis.formOf = (node) => { let n = node; while (n && n.tag !== 'form') n = n.parentNode; return n; };
        globalThis.pressable = (label) => all(document.body, (n) => ['button', 'a'].includes(n.tag) && usable(n) && !n.disabled
          && (n.attributes['aria-label'] ?? n.textContent) === label);
        globalThis.press = (label, index = 0, clicks = 1) => {
          const node = pressable(label)[index];
          if (!node) throw new Error(`nothing to press named ${label} on: ${page()}`);
          const event = node.dispatch('click', { detail: clicks });
          if (event.defaultPrevented) return;
          if (node.tag === 'a') location.hash = node.attributes.href;
          if (node.attributes.type === 'submit') formOf(node).dispatch('submit');
        };
        globalThis.closing = () => fire('beforeunload', { defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } }).defaultPrevented;
        """;

    private readonly SimulatedBrowser _browser;
    // A page that never comes to rest fails its test instead of hanging the run.
    private readonly Engine _engine = new(options => options.EnableModules(BrowserModules.WwwRoot()).TimeoutInterval(TimeSpan.FromMinutes(1)));

    /// <summary>
    /// Opens the app at <paramref name="hash"/> in a new tab, or reloads one given its <paramref name="sessionStorage"/>; <paramref name="before"/> is
    /// a script that runs before the app starts, such as what the user does while it is still loading.
    /// </summary>
    public BrowserTab(SimulatedBrowser browser, string hash = "#/", Dictionary<string, string>? sessionStorage = null, string before = "")
    {
        _browser = browser;
        SessionStorage = sessionStorage ?? [];
        _engine.Execute(StoryPanelTests.FakeDom);
        _engine.SetValue("keepsNoSiteData", browser.KeepsNoSiteData);
        _engine.SetValue("openedAt", browser.Origin);
        _engine.SetValue("indexHtml", File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "index.html")));
        _engine.SetValue("storageGet", new Func<string, string, string?>((area, key) => Area(area).GetValueOrDefault(key)));
        _engine.SetValue("storageSet", new Func<string, string, string, bool>(Set));
        _engine.SetValue("storageRemove", new Action<string, string>(Remove));
        _engine.SetValue("send", new Func<string, string, string?, string>(Send));
        _engine.Execute(Harness);
        Hash = hash;
        browser.Tabs.Add(this);
        _engine.Execute(before);
        _engine.Modules.Import("./js/app.js");
        _engine.Advanced.ProcessTasks();
    }

    public Dictionary<string, string> SessionStorage { get; }

    public SimulatedBrowser Browser => _browser;

    /// <summary>The address: setting it is what following a link does.</summary>
    public string Hash
    {
        get => _engine.Evaluate("location.hash").AsString();
        set => Run($"location.hash = '{value}';");
    }

    /// <summary>The text the page shows.</summary>
    public string Page => Run("return page();");

    /// <summary>Whether closing the tab now would show the browser's own warning.</summary>
    public bool WarnsOnClosing => Run("return closing();") == "true";

    /// <summary>Closes this tab and opens the same page again with its <see cref="SessionStorage"/>, as a reload does.</summary>
    public BrowserTab Reload()
    {
        var hash = Hash;
        Dispose();
        return new BrowserTab(_browser, hash, SessionStorage);
    }

    /// <summary>Runs <paramref name="script"/> (it may await), lets the page finish its work, and returns <c>result</c> as a string.</summary>
    public string Run(string script)
    {
        _engine.Execute($"globalThis.result = undefined; (async () => {{ {script} }})().then((r) => {{ globalThis.result = r; }}, (e) => {{ globalThis.result = 'error: ' + e; }});");
        _engine.Advanced.ProcessTasks();
        var result = _engine.Evaluate("String(result)").AsString();
        Assert.False(result.StartsWith("error: ", StringComparison.Ordinal), result);
        return result;
    }

    public string Value(string name) => Run($"return named('{name}').value;");

    public BrowserTab Type(string name, string text)
    {
        Run($"type('{name}', {System.Text.Json.JsonSerializer.Serialize(text)});");
        return this;
    }

    /// <summary>Clicks the checkbox with this name or id.</summary>
    public BrowserTab Tick(string name)
    {
        Run($"const box = named('{name}'); box.checked = !box.checked; box.dispatch('click'); box.dispatch('change');");
        return this;
    }

    /// <summary>Clicks the (n-th) visible button or link with this label.</summary>
    public BrowserTab Press(string label, int index = 0)
    {
        Run($"press({System.Text.Json.JsonSerializer.Serialize(label)}, {index});");
        return this;
    }

    /// <summary>Clicks the button with this label in the form that holds the field <paramref name="name"/>.</summary>
    public BrowserTab PressIn(string name, string label)
    {
        Run($"press({System.Text.Json.JsonSerializer.Serialize(label)}, pressable({System.Text.Json.JsonSerializer.Serialize(label)}).findIndex((n) => formOf(n) === formOf(named('{name}'))));");
        return this;
    }

    /// <summary>Opens the folded part with this heading; one that is open stays so.</summary>
    public BrowserTab Unfold(string heading)
    {
        Run($"unfold({System.Text.Json.JsonSerializer.Serialize(heading)}).open = true;");
        return this;
    }

    /// <summary>Folds the part with this heading.</summary>
    public BrowserTab Fold(string heading)
    {
        Run($"unfold({System.Text.Json.JsonSerializer.Serialize(heading)}).open = false;");
        return this;
    }

    public bool IsUnfolded(string heading) => Run($"return unfold({System.Text.Json.JsonSerializer.Serialize(heading)}).open;") == "true";

    /// <summary>Opens everything on the page that is folded.</summary>
    public BrowserTab UnfoldAll()
    {
        Run("for (const d of document.getElementById('app').querySelectorAll('details')) d.open = true;");
        return this;
    }

    /// <summary>A second or so passes: runs what the page does a moment later.</summary>
    public BrowserTab PassSecond()
    {
        Run("passSecond();");
        return this;
    }

    /// <summary>A while passes, less than a minute: a line that stands on the page for some seconds is gone, and no button waits for its second click any more.</summary>
    public BrowserTab PassWhile()
    {
        Run("passWhile();");
        return this;
    }

    /// <summary>A minute passes: runs what the page repeats every minute, such as asking for the adventure list.</summary>
    public void PassMinute() => Run("passMinute();");

    /// <summary>Some seconds pass: runs what a page that waits for somebody else (an admin, a host, a player) repeats every few seconds.</summary>
    public BrowserTab PassSeconds()
    {
        Run("passSeconds();");
        return this;
    }

    /// <summary>The tab goes to the back (<paramref name="seen"/> false), or comes to the front again.</summary>
    public void Show(bool seen) => Run($"show({(seen ? "true" : "false")});");

    /// <summary>
    /// The page's stream brings these events (type, data, id), and a second passes: the page asks for the round again. Events it has already are
    /// passed over, as after a reconnect.
    /// </summary>
    public void Receive(IEnumerable<(string Type, string Data, long Id)> events)
    {
        foreach (var (type, data, id) in events)
        {
            Run($"streams.at(-1).handlers['{type}']?.({{ data: {System.Text.Json.JsonSerializer.Serialize(data)}, lastEventId: '{id}' }});");
        }
        Run("passSecond();");
    }

    /// <summary>
    /// What screen readers were told since the last call: runs what the page does right after it was shown, and empties the line for announcements.
    /// </summary>
    public string Heard() => Run("passMoment(); const line = document.getElementById('announcer'); const told = line.childNodes.map((n) => n.textContent).join(' | '); line.replaceChildren(); return told;");

    /// <summary>The element with the focus: its tag and text.</summary>
    public string Focused => Run("const f = document.activeElement; return f && f.isConnected ? `${f.tag}: ${f.textContent}` : '';");

    public bool Offers(string label) => Run($"return pressable({System.Text.Json.JsonSerializer.Serialize(label)}).length > 0;") == "true";

    public void Dispose()
    {
        _browser.Tabs.Remove(this);
        _engine.Dispose();
    }

    private Dictionary<string, string> Area(string name) => name == "localStorage" ? _browser.LocalStorage : SessionStorage;

    /// <summary>Stores a value; one in <c>localStorage</c> that changed is told to the browser's other tabs once this tab's work is done.</summary>
    private bool Set(string area, string key, string value)
    {
        if (area == "localStorage" && _browser.LocalStorageFull)
        {
            return false;
        }
        var values = Area(area);
        var changed = values.GetValueOrDefault(key) != value;
        values[key] = value;
        if (area == "localStorage" && changed)
        {
            _untold.Add((key, value));
        }
        return true;
    }

    private void Remove(string area, string key)
    {
        if (Area(area).Remove(key) && area == "localStorage")
        {
            _untold.Add((key, null));
        }
    }

    private readonly List<(string Key, string? Value)> _untold = [];

    /// <summary>Delivers the storage events this tab's writes caused to the browser's other tabs.</summary>
    public void TellOtherTabs()
    {
        foreach (var (key, value) in _untold)
        {
            foreach (var tab in _browser.Tabs.Where(t => t != this).ToList())
            {
                tab.Run($"fire('storage', {{ key: '{key}', newValue: {System.Text.Json.JsonSerializer.Serialize(value)} }});");
            }
        }
        _untold.Clear();
    }

    private string Send(string method, string url, string? body) => Task.Run(async () =>
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url.StartsWith('/') ? url : "/" + url);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }
        using var response = await _browser.Client.SendAsync(request);
        return $"{(int)response.StatusCode}\n{response.Content.Headers.ContentType}\n{await response.Content.ReadAsStringAsync()}";
    }).GetAwaiter().GetResult();
}
