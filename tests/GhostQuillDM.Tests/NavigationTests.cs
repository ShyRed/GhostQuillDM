using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// Going from screen to screen (wwwroot/js/app.js, spec §8): the page is no live region, so the focus goes to the new screen's heading, and a
/// screen not visited before starts at its top, one the user comes back to at their place (#123); a form that is there to be typed into starts in its first field (#121). The real web UI in a
/// <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class NavigationTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private Table _table = null!;

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, FakeLlmServer.Reply("The tide turns."));
        foreach (var user in new[] { _table.Admin, _table.Alice })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        }
    }

    public async Task DisposeAsync()
    {
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Adventure => $"#/adventures/{_table.Id}";

    [Fact]
    public void Another_screen_starts_at_its_top_with_the_focus_on_its_heading()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 5000);");

        tab.Hash = "#/account";

        Assert.StartsWith("h1: ", tab.Focused, StringComparison.Ordinal);
        Assert.Equal("0", tab.Run("return scrollY;"));
    }

    [Fact]
    public void Coming_back_to_a_screen_finds_the_user_where_they_were_on_it()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 700);");
        // Scrolled on while the next page is loading: the last position counts.
        tab.Run("hold = 'GET /api/adventures';");
        tab.Hash = "#/";
        tab.Run("scrollTo(0, 720);");
        tab.Run("release();");
        Assert.Equal("0", tab.Run("return scrollY;"));
        tab.Hash = "#/account";
        tab.Run("scrollTo(0, 30); history.back();");
        Assert.Equal("0", tab.Run("return scrollY;"));
        tab.Run("history.back();");

        Assert.Equal(Adventure, tab.Hash);
        Assert.Equal("h1: Ready to start?", tab.Focused);
        Assert.Equal("720", tab.Run("return scrollY;"));
        // Going there anew, not back, starts at the top again.
        tab.Hash = "#/account";
        tab.Hash = Adventure;
        Assert.Equal("0", tab.Run("return scrollY;"));
    }

    [Theory]
    [InlineData("fire('pagehide')")]
    // A phone's browser that throws the tab away while it is in the background says no more than this.
    [InlineData("show(false)")]
    public void A_reload_finds_the_user_where_they_were(string gone)
    {
        var browser = new SimulatedBrowser(_table.Alice);
        using var tab = new BrowserTab(browser, Adventure);
        // The browser itself would scroll while the page is still loading.
        Assert.Equal("manual", tab.Run("return history.scrollRestoration;"));
        tab.Run($"scrollTo(0, 700); {gone};");
        var state = tab.Run("return JSON.stringify(history.state);");

        using var reloaded = new BrowserTab(browser, Adventure, tab.SessionStorage, before: $"history.replaceState({state}, '');");

        Assert.Equal("700", reloaded.Run("return scrollY;"));
        Assert.Equal("", reloaded.Focused);
        // A change of the language leaves it alone.
        reloaded.Run("scrollTo(0, 650); const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        Assert.Equal("650", reloaded.Run("return scrollY;"));
    }

    /// <summary>
    /// The page's height as in a browser: nobody can scroll beyond its end, what comes in above moves the user along with it unless that is switched off
    /// (on the body: Chromium does not ask the root element, #133), and a field that gets the focus is scrolled to. <c>over()</c> is what the page does when its time for late parts is over.
    /// </summary>
    private const string Layout = """
        globalThis.pageHeight = 5000;
        const end = () => pageHeight - 800;
        Object.defineProperty(document.documentElement, 'scrollHeight', { get: () => pageHeight });
        globalThis.scrollTo = (x, y) => { scrollY = Math.min(y, end()); };
        const observed = new Set();
        globalThis.ResizeObserver = class {
          constructor(changed) { this.changed = changed; }
          observe() { observed.add(this.changed); }
          disconnect() { observed.delete(this.changed); }
        };
        globalThis.grow = (px) => {
          if (px > 0 && document.body.style.overflowAnchor !== 'none') scrollY += px;
          pageHeight += px;
          scrollTo(0, scrollY);
          for (const changed of [...observed]) changed();
        };
        const focus = Element.prototype.focus;
        Element.prototype.focus = function (options) { focus.call(this); if (!options?.preventScroll) scrollY = 90; };
        // Whether the browser moves the user along: as the root element says it, and the body.
        globalThis.anchors = () => [document.documentElement, document.body].map(({ style }) => style.overflowAnchor || 'auto').join(' ');
        const usual = setTimeout;
        globalThis.setTimeout = (callback, ms) => { if (ms === 3000) globalThis.over = callback; return usual(callback, ms); };
        """;

    private static string Scrolled(BrowserTab tab) => tab.Run("return scrollY;");

    /// <summary>Opens the form for a character, scrolls to 400, goes on, and comes back; the page is <paramref name="height"/> high by then.</summary>
    private BrowserTab BackAt400(int height = 5000)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), $"{Adventure}/characters/new", before: Layout);
        tab.Run("scrollTo(0, 400);");
        tab.Hash = "#/account";
        tab.Run($"pageHeight = {height}; history.back();");
        Assert.Equal("name", Field(tab));
        return tab;
    }

    private static void GoesAndComesBack(BrowserTab tab)
    {
        tab.Hash = "#/account";
        tab.Run("pageHeight = 5000; history.back();");
    }

    [Fact]
    public void A_screen_the_user_came_back_to_is_held_at_their_place_while_parts_of_it_still_come_in()
    {
        using var tab = BackAt400();
        Assert.Equal("400", Scrolled(tab));

        tab.Run("grow(115); fire('scroll'); grow(40);");
        Assert.Equal("400", Scrolled(tab));

        // Once they have had their time, the page moves as any other does.
        tab.Run("over(); grow(30);");
        Assert.Equal("430", Scrolled(tab));
    }

    [Fact]
    public void A_screen_that_is_too_short_at_first_gets_the_user_to_their_place_once_it_is_long_enough()
    {
        using var tab = BackAt400(height: 1000);
        Assert.Equal("200", Scrolled(tab));

        // The browser tells of the first scrolling only when the page has grown already.
        tab.Run("grow(100); fire('scroll');");
        Assert.Equal("300", Scrolled(tab));
        // It can get shorter in between; that is not the user.
        tab.Run("grow(-200); fire('scroll');");
        Assert.Equal("100", Scrolled(tab));
        tab.Run("grow(3000);");
        Assert.Equal("400", Scrolled(tab));
    }

    [Fact]
    public void Who_leaves_before_the_screen_is_long_enough_comes_back_to_the_same_place()
    {
        using var tab = BackAt400(height: 1000);

        // Such as with Alt and the left arrow.
        tab.Run("fire('keydown');");
        GoesAndComesBack(tab);

        Assert.Equal("400", Scrolled(tab));
    }

    [Fact]
    public async Task What_the_page_makes_up_for_itself_does_not_let_go_of_the_user_who_came_back()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure, before: Layout);
        tab.Run("scrollTo(0, 700);");
        tab.Hash = "#/account";
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/chapter'; history.back();");
        Assert.Equal("700", Scrolled(tab));

        // The chapter comes in above them: their place was taken with it on the page.
        tab.Run("""
            const [, chapter, below] = document.getElementById('app').querySelector('.chapter-panel').childNodes;
            const rect = (top, height) => ({ top, bottom: top + height, height });
            globalThis.grown = () => (chapter.childNodes.length > 0 ? 180 : 0);
            chapter.getBoundingClientRect = () => rect(100 - scrollY, grown());
            below.getBoundingClientRect = () => rect(100 + grown() - scrollY, 20);
            release();
            """);
        tab.Run("grow(grown());");

        Assert.Contains("chapter", tab.Page, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("700", Scrolled(tab));
        Assert.Equal("5180", tab.Run("return pageHeight;"));
    }

    [Fact]
    public async Task A_join_request_that_comes_in_while_the_user_is_held_at_their_place_is_not_made_up_for_twice()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure, before: Layout);
        tab.Run("scrollTo(0, 700);");
        tab.Hash = "#/account";
        tab.Run("history.back();");
        // It makes the page 120 px longer above "playing on", which is what the host sees first.
        tab.Run("""
            const root = document.getElementById('app').childNodes[0];
            const waiting = root.querySelector('.waiting');
            const rect = (top, height) => ({ top, bottom: top + height, height });
            globalThis.grown = () => (waiting.textContent ? 120 : 0);
            root.childNodes[0].getBoundingClientRect = () => rect(100 - scrollY, 100);
            root.querySelector('.playing').getBoundingClientRect = () => rect(200 + grown() - scrollY, 900);
            """);
        var (carol, _) = await _app.ActiveUser(_table.Admin, "carol");
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code = (await _table.Alice.GetAdventure(_table.Id)).InviteCode })).EnsureSuccessStatusCode();

        tab.PassSeconds();

        Assert.Contains("carol", tab.Page);
        // The hold brings them to their place itself, once the browser tells that the page has grown; until then it keeps the browser's own correction off.
        Assert.Equal("700|none none", tab.Run("return `${scrollY}|${anchors()}`;"));
        tab.Run("grow(grown());");
        Assert.Equal("700", Scrolled(tab));

        // Afterwards the page makes up for it, and the browser may again.
        tab.Run("over();");
        (await _table.Alice.PostAsync($"/api/adventures/{_table.Id}/join-requests/{(await _table.Alice.GetAdventure(_table.Id)).JoinRequests![0].UserId}/reject", null)).EnsureSuccessStatusCode();
        tab.PassSeconds();
        Assert.Equal("580|auto auto", tab.Run("return `${scrollY}|${anchors()}`;"));
    }

    [Fact]
    public async Task A_part_that_came_in_right_before_the_user_was_brought_to_their_place_leaves_the_browsers_correction_off()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        // The next frame comes when the test says so.
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure,
            before: Layout + "\nglobalThis.frames = []; globalThis.requestAnimationFrame = (callback) => { frames.push(callback); return 1; };");
        tab.Run("scrollTo(0, 700);");
        tab.Hash = "#/account";
        // A last change of the page they leave: its frame is still to come when they are back.
        tab.Hash = Adventure;
        tab.Press("Pause");
        Assert.NotEqual("0", tab.Run("return frames.length;"));
        tab.Run("history.back();");
        tab.Run("history.back();");
        Assert.Equal("none none", tab.Run("return anchors();"));

        tab.Run("for (const frame of frames.splice(0)) frame();");

        Assert.Equal("none none", tab.Run("return anchors();"));
        tab.Run("over();");
        Assert.Equal("auto auto", tab.Run("return anchors();"));
    }

    [Theory]
    [InlineData("release();", "const chapter = root.querySelector('.chapter-panel').childNodes[1]; chapter.replaceChildren = broken; chapter.getBoundingClientRect = () => ({ top: -200, bottom: -100, height: 100 });")]
    [InlineData("press('Pause');", "release(); root.querySelector('.playing').insertBefore = broken;")]
    public async Task An_error_while_the_page_changes_does_not_leave_the_browsers_correction_off(string change, string breaks)
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure, before: Layout + $$"""
            hold = 'GET /api/adventures/{{_table.Id}}/chapter';
            globalThis.frames = [];
            globalThis.requestAnimationFrame = (callback) => { frames.push(callback); return 1; };
            globalThis.frame = () => { for (const callback of frames.splice(0)) callback(); };
            globalThis.broke = 0;
            globalThis.broken = () => { broke++; throw new Error('made up'); };
            """);
        tab.Run($"const root = document.getElementById('app').childNodes[0]; {breaks}");
        tab.Run("frame();");
        Assert.Equal("auto auto", tab.Run("return anchors();"));

        tab.Run(change);

        Assert.Equal("1|none none", tab.Run("return `${broke}|${anchors()}`;"));
        tab.Run("frame();");
        Assert.Equal("auto auto", tab.Run("return anchors();"));
    }

    [Fact]
    public async Task An_address_of_a_part_leads_there_past_the_sign_in_and_so_does_going_back()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), "#/", before: Layout + "\nElement.prototype.scrollIntoView = () => { scrollY = 650; };");
        tab.Run("scrollTo(0, 500);");
        (await _table.Alice.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();

        tab.Hash = $"{Adventure}/invite";
        Assert.True(tab.Offers("Sign in"));
        Assert.Equal("username", Field(tab));
        tab.Run("scrollTo(0, 60);");
        tab.Type("username", "alice").Type("password", Api.Password).PressIn("username", "Sign in");

        Assert.Equal(Adventure, tab.Hash);
        Assert.True(tab.IsUnfolded("Invite players"));
        Assert.StartsWith("summary: ", tab.Focused, StringComparison.Ordinal);
        Assert.Equal("650", Scrolled(tab));

        // Coming back, it is a page like any other: where they were, with the focus on its heading.
        tab.Run("scrollTo(0, 620);");
        tab.Hash = "#/account";
        tab.Run("history.back();");
        Assert.Equal("h1: The Sunken Crown", tab.Focused);
        Assert.Equal("620", Scrolled(tab));
    }

    [Theory]
    [InlineData("wheel")]
    [InlineData("touchstart")]
    [InlineData("pointerdown")]
    [InlineData("keydown")]
    [InlineData("click")]
    public void Whatever_the_user_does_makes_the_page_theirs(string act)
    {
        using var tab = BackAt400();

        tab.Run($"fire('{act}'); grow(115);");

        Assert.Equal("515", Scrolled(tab));
    }

    [Theory]
    [InlineData("fire('scroll'); grow(115);", "2315")]
    [InlineData("grow(115);", "2200")]
    [InlineData("", "2200")]
    public void Who_moves_the_page_by_other_means_is_never_pulled_back(string then, string at)
    {
        using var tab = BackAt400();

        // A screen reader, voice control, or the browser's search on the page.
        tab.Run($"scrollTo(0, 2200); {then}");
        Assert.Equal(at, Scrolled(tab));

        GoesAndComesBack(tab);
        Assert.Equal(at, Scrolled(tab));
    }

    [Fact]
    public void The_playing_page_opens_where_it_says_itself_also_when_the_user_comes_back_to_it()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), $"{Adventure}/feed");
        tab.Run("scrollTo(0, 700);");
        tab.Hash = "#/account";
        tab.Run("scrollTo(0, 300); history.back();");

        Assert.Equal("0", tab.Run("return scrollY;"));
    }

    [Theory]
    [InlineData("alice")]
    [InlineData("bob")]
    public async Task The_places_of_a_user_who_is_gone_are_nobodys(string next)
    {
        (await _table.Bob.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 700);");
        // The place of the page on the screen is only known once they have gone on.
        tab.Hash = "#/account";

        tab.Press("Sign out");

        Assert.Equal("0", Scrolled(tab));
        tab.Type("username", next).Type("password", Api.Password).Run("scrollTo(0, 50); press('Sign in');");
        Assert.Equal("0", Scrolled(tab));
        while (tab.Hash != Adventure)
        {
            tab.Run("scrollTo(0, 60); history.back();");
        }
        Assert.Contains("The Sunken Crown", tab.Page);
        Assert.Equal("0", Scrolled(tab));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("bob")]
    public async Task A_reload_without_the_user_finds_nothing_of_their_places(string? next)
    {
        var browser = new SimulatedBrowser(_table.Alice);
        using var tab = new BrowserTab(browser, Adventure);
        tab.Run("scrollTo(0, 700); fire('pagehide');");
        Assert.Contains("gq.scroll", tab.SessionStorage.Keys);
        (await _table.Alice.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        if (next is not null)
        {
            (await _table.Alice.Login(next)).EnsureSuccessStatusCode();
        }

        using var reloaded = new BrowserTab(browser, Adventure, tab.SessionStorage, before: $"history.replaceState({tab.Run("return JSON.stringify(history.state);")}, '');");

        Assert.Equal("0", Scrolled(reloaded));
        Assert.DoesNotContain("gq.scroll", reloaded.SessionStorage.Keys);
    }

    [Fact]
    public void A_screen_that_could_not_be_loaded_opens_at_its_top_and_leaves_the_place_alone()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 700);");
        tab.Hash = "#/account";
        tab.Run("offline = true; scrollTo(0, 30); history.back();");
        Assert.Equal("This page could not be opened", Heading(tab));
        Assert.Equal("0", Scrolled(tab));
        tab.Run("offline = false; scrollTo(0, 20);");

        tab.Hash = "#/account";
        tab.Run("history.back();");

        Assert.Equal("Ready to start?", Heading(tab));
        Assert.Equal("700", Scrolled(tab));
    }

    [Fact]
    public void Going_back_to_a_step_shows_why_the_one_after_it_was_not_saved()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), $"{Adventure}/setup/story");
        tab.Run("scrollTo(0, 800);");
        tab.Hash = $"{Adventure}/setup/boundaries";
        tab.Type("lines", "No spiders");
        tab.Run("""
            const real = fetch;
            globalThis.fetch = (url, init) => (init?.method === 'PATCH' ? Promise.reject(new TypeError('Failed to fetch')) : real(url, init));
            history.back();
            """);

        Assert.Contains("“Boundaries” was not saved.", tab.Page);
        // It stands in the bar on the screen (#130), so the host comes to where they were.
        Assert.Equal("800", Scrolled(tab));
    }

    [Fact]
    public void The_first_page_and_a_change_of_the_language_take_no_focus()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        Assert.DoesNotContain("h1", tab.Focused);

        tab.Run("const lang = document.getElementById('lang'); lang.focus(); lang.value = 'de'; lang.dispatch('change');");

        Assert.StartsWith("select: ", tab.Focused, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sign_out_in_another_tab_moves_the_focus_like_any_other_change_of_the_screen()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        using var tab = new BrowserTab(browser, Adventure);
        using var other = new BrowserTab(browser, "#/account");

        tab.Press("Sign out");
        tab.TellOtherTabs();

        Assert.Equal("username", Field(tab));
        Assert.Equal("username", Field(other));
    }

    // ---- Forms that start in their first field (#121)

    /// <summary>The name of the field with the focus, or what else has it.</summary>
    private static string Field(BrowserTab tab) =>
        tab.Run("const at = document.activeElement; return at ? at.attributes.name ?? at.attributes.id ?? at.tag : 'nothing';");

    private static string Heading(BrowserTab tab) => tab.Run("return document.getElementById('app').querySelector('h1').textContent;");

    private async Task<string> Link() => $"#/join/{(await _table.Alice.GetAdventure(_table.Id)).InviteCode}";

    [Theory]
    [InlineData("#/", "Sign in")]
    [InlineData("#/register", "Register")]
    [InlineData("link", "Sign in")]
    [InlineData("link/register", "Register")]
    public async Task The_sign_in_and_the_registration_start_in_the_user_name(string hash, string title)
    {
        var address = hash.Replace("link", await Link(), StringComparison.Ordinal);

        // As the first page of the tab, and from another one.
        using var tab = new BrowserTab(new SimulatedBrowser(_app.Browser()), address);
        Assert.Equal(title, Heading(tab));
        Assert.Equal("username", Field(tab));

        using var other = new BrowserTab(new SimulatedBrowser(_app.Browser()), title == "Sign in" ? "#/register" : "#/login");
        other.Hash = address;
        Assert.Equal(title, Heading(other));
        Assert.Equal("username", Field(other));
    }

    [Theory]
    [InlineData("#/adventures/new", "title")]
    [InlineData("#/join", "code")]
    [InlineData("builder", "name")]
    public void Other_forms_that_are_there_to_be_typed_into_start_in_their_first_field_too(string hash, string field)
    {
        var address = hash == "builder" ? $"{Adventure}/characters/new" : hash;

        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), address);
        Assert.Equal(field, Field(tab));

        tab.Hash = "#/account";
        tab.Hash = address;
        Assert.Equal(field, Field(tab));
    }

    [Fact]
    public async Task The_form_of_a_sheet_starts_in_the_name_also_when_it_is_open_again()
    {
        var mira = (await _table.Bob.Characters(_table.Id)).Single(c => c.Name == "Mira");
        (await _table.Bob.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Bob), $"{Adventure}/characters/{mira.Id}");

        tab.Press("Edit character");
        Assert.Equal("name", Field(tab));

        tab.Type("concept", "A diver");
        tab.Hash = "#/account";
        tab.Hash = $"{Adventure}/characters/{mira.Id}";
        Assert.Equal("A diver", tab.Value("concept"));
        Assert.Equal("name", Field(tab));
        ChangesTheLanguageWithoutTakingTheFocus(tab);
    }

    [Theory]
    [InlineData("#/login", false)]
    [InlineData("#/register", false)]
    [InlineData("#/adventures/new", true)]
    [InlineData("#/join", true)]
    [InlineData("builder", true)]
    public void A_change_of_the_language_leaves_the_focus_where_the_user_has_it(string hash, bool signedIn)
    {
        using var tab = new BrowserTab(new SimulatedBrowser(signedIn ? _table.Alice : _app.Browser()), hash == "builder" ? $"{Adventure}/characters/new" : hash);

        ChangesTheLanguageWithoutTakingTheFocus(tab);
    }

    private static void ChangesTheLanguageWithoutTakingTheFocus(BrowserTab tab)
    {
        tab.Run("const lang = document.getElementById('lang'); lang.focus(); lang.value = 'de'; lang.dispatch('change');");

        // Also not a moment later.
        tab.Heard();
        Assert.StartsWith("select: ", tab.Focused, StringComparison.Ordinal);
    }

    [Fact]
    public void A_user_who_is_quicker_than_the_first_page_keeps_the_focus()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_app.Browser()), "#/login", before: "document.getElementById('lang').focus();");

        Assert.Equal("Sign in", Heading(tab));
        Assert.Equal("lang", tab.Run("return document.activeElement === document.getElementById('lang') ? 'lang' : 'elsewhere';"));
    }

    [Fact]
    public void What_is_typed_into_the_sign_in_stays_when_somebody_signs_out_in_another_tab()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        using var tab = new BrowserTab(browser, "#/login");
        tab.Type("username", "ali").Run("named('password').focus();");

        tab.Run("fire('storage', { key: 'gq.session', newValue: ':elsewhere' });");

        Assert.Equal("ali", tab.Value("username"));
        Assert.Equal("password", Field(tab));
    }

    [Fact]
    public void Signing_in_at_a_link_puts_the_focus_on_the_page_it_leads_to()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_app.Browser()), Adventure);

        tab.Type("username", "alice").Type("password", Api.Password).Press("Sign in");

        Assert.Equal("h1: Ready to start?", tab.Focused);
    }

    [Fact]
    public async Task Signing_in_with_a_temporary_password_puts_the_focus_on_the_form_for_a_new_one()
    {
        var reset = await _table.Admin.PostAsync($"/api/admin/users/{_table.AliceMe.Id}/reset-password", null);
        var temporary = (await reset.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TempPassword>())!.TemporaryPassword;
        using var tab = new BrowserTab(new SimulatedBrowser(_app.Browser()), Adventure);

        tab.Type("username", "alice").Type("password", temporary).Press("Sign in");

        Assert.Equal("h1: Change password", tab.Focused);
    }

    // ---- Announced: what answers a click without being a success message

    /// <summary>What is in the line for screen readers, without emptying it.</summary>
    private static string Announced(BrowserTab tab) => tab.Run("return document.getElementById('announcer').textContent;");

    [Fact]
    public void What_was_announced_goes_with_its_page_and_stays_through_a_change_of_the_language()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/settings");
        tab.Heard();
        tab.Press("Save");
        Assert.Equal("Nothing changed.", Announced(tab));

        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        Assert.Equal("Nothing changed.", Announced(tab));

        tab.Hash = "#/account";
        Assert.Equal("", Announced(tab));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_was_announced_goes_when_the_user_signs_out(bool elsewhere)
    {
        var browser = new SimulatedBrowser(_table.Admin);
        using var tab = new BrowserTab(browser, "#/admin/settings");
        using var other = new BrowserTab(browser, "#/account");
        tab.Press("Save");

        if (elsewhere) other.Press("Sign out").TellOtherTabs();
        else tab.Press("Sign out");

        Assert.Contains("No account yet?", tab.Page);
        Assert.Equal("", Announced(tab));
    }

    [Fact]
    public void A_success_that_comes_after_its_page_was_left_is_not_announced()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/settings");
        tab.Run("hold = 'PUT /api/admin/settings';");
        tab.Run("const ceiling = [...document.getElementById('app').querySelectorAll('input')].find((n) => n.attributes.id === 'setting-maxPlayersCeiling'); ceiling.value = '5'; ceiling.dispatch('input');");
        tab.Press("Save");
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("release();");

        Assert.Equal("5", _app.Scalar("SELECT CAST(value AS INTEGER) FROM settings WHERE key = 'max_players_ceiling'").ToString());
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public void A_success_is_announced_also_when_the_language_was_changed_while_the_action_ran()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/system");
        tab.Run("hold = 'POST /api/admin/backups';");
        tab.Press("Backup now");
        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        tab.Heard();

        tab.Run("release();");

        Assert.StartsWith("Sicherung ", tab.Heard(), StringComparison.Ordinal);
    }

    [Fact]
    public void What_a_page_says_after_a_wait_is_not_announced_once_it_was_left()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), $"{Adventure}/setup/players");
        tab.Run("navigator.clipboard = { writeText: () => new Promise((resolve) => { globalThis.copied = resolve; }) };");
        tab.Press("Copy code");
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("copied();");

        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task That_a_key_was_forgotten_is_not_announced_once_the_page_was_left()
    {
        (await _table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "Moving", baseUrl = "http://127.0.0.1:9/v1", apiKey = "sk-test", narrationModel = "m" })).EnsureSuccessStatusCode();
        var id = _app.Scalar("SELECT id FROM providers WHERE name = 'Moving'");
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/providers");
        tab.Press("Edit");
        Assert.Equal("Moving", tab.Value("name"));
        tab.Type("baseUrl", "http://127.0.0.1:10/v1");
        tab.Run($"hold = 'PUT /api/admin/providers/{id}';");
        tab.Press("Save");
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("release();");

        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public void What_was_announced_is_gone_before_it_is_known_who_is_signed_in_now()
    {
        var browser = new SimulatedBrowser(_table.Admin);
        using var tab = new BrowserTab(browser, "#/admin/settings");
        using var other = new BrowserTab(browser, "#/account");
        tab.Press("Save");
        Assert.Equal("Nothing changed.", Announced(tab));
        tab.Run("hold = 'GET /api/auth/me';");

        other.Press("Sign out").TellOtherTabs();

        Assert.Equal("", tab.Page.Trim());
        Assert.Equal("", Announced(tab));
    }

    /// <summary>Alice signs in with a temporary password and has typed a new one; that it was taken is only known at release().</summary>
    private async Task<(BrowserTab Tab, SimulatedBrowser Browser)> NewPassword()
    {
        var reset = await _table.Admin.PostAsync($"/api/admin/users/{_table.AliceMe.Id}/reset-password", null);
        var temporary = (await reset.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TempPassword>())!.TemporaryPassword;
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = new BrowserTab(browser, "#/", before: Layout);
        tab.Type("username", "alice").Type("password", temporary).Press("Sign in");
        tab.Heard();
        tab.Run($$"""
            const [current, next, repeat] = document.getElementById('app').querySelectorAll('input');
            current.value = '{{temporary}}'; next.value = 'another-password-1'; repeat.value = 'another-password-1';
            const real = fetch;
            globalThis.fetch = (url, init) => {
              const answer = real(url, init);
              return url === '/api/auth/password' ? new Promise((resolve) => { release = () => resolve(answer); }) : answer;
            };
            """);
        return (tab, browser);
    }

    [Fact]
    public async Task Who_signs_out_before_the_new_password_is_there_finds_the_pages_as_ever()
    {
        var (tab, browser) = await NewPassword();
        using var _ = tab;
        tab.Press("Save").Press("Sign out");
        // They have signed in again in another tab, and this one has not heard of it yet.
        using var other = new BrowserTab(browser, "#/");
        other.Type("username", "alice").Type("password", "another-password-1").Press("Sign in");

        tab.Run("release();");

        Assert.Equal("h1: Your adventures", tab.Focused);
        Assert.Equal("", tab.Heard());
        tab.Hash = "#/account";
        tab.Run("scrollTo(0, 400);");
        tab.Hash = "#/";
        tab.Run("history.back();");
        Assert.Equal("400", Scrolled(tab));
    }

    [Fact]
    public async Task That_the_password_was_changed_is_announced_on_the_page_it_leads_to()
    {
        var (tab, _) = await NewPassword();
        using var closing = tab;

        tab.Press("Save").Run("release();");

        Assert.Equal("h1: Your adventures", tab.Focused);
        Assert.Equal("Password changed.", tab.Heard());
        // There only.
        tab.Hash = "#/account";
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public void Copying_the_invite_code_is_announced()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), "#/account");
        tab.Run("navigator.clipboard = { writeText: async () => {} };");
        tab.Hash = $"{Adventure}/setup/players";
        tab.Heard();

        tab.Press("Copy code");

        Assert.Equal("Copied", tab.Heard());
    }

    [Fact]
    public void Saving_unchanged_server_settings_is_announced()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/settings");
        tab.Heard();

        tab.Press("Save");

        Assert.Equal("Nothing changed.", tab.Heard());
    }

    [Fact]
    public async Task A_forgotten_api_key_is_announced_once()
    {
        (await _table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "Moving", baseUrl = "http://127.0.0.1:9/v1", apiKey = "sk-test", narrationModel = "m" })).EnsureSuccessStatusCode();
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Admin), "#/admin/providers");
        tab.Press("Edit");
        Assert.Equal("Moving", tab.Value("name"));
        tab.Heard();

        tab.Type("baseUrl", "http://127.0.0.1:10/v1");
        Assert.Equal("You have unsaved changes.", tab.Heard());
        tab.Press("Save");

        Assert.Equal("Moving: the stored API key was removed, because the base URL is now on another server. Enter the key for the new server if it needs one.", tab.Heard());
    }
}
