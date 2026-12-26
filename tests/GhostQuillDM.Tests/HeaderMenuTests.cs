using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// The menu of the header on a narrow screen (#129, spec §8): one button opens the links, the language and the theme. The real web UI in a
/// <see cref="BrowserTab"/> against the real server, with a screen as narrow as a phone's.
/// </summary>
public sealed class HeaderMenuTests : IDisposable
{
    private const string Narrow = "globalThis.narrow = true;";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private HttpClient _admin = null!;

    public void Dispose()
    {
        _tabs.ForEach(tab => tab.Dispose());
        _app.Dispose();
    }

    private async Task<BrowserTab> Open(string page = "#/", string language = "en", string before = Narrow)
    {
        if (_admin is null)
        {
            (_admin, _) = await _app.Admin();
            (await _admin.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        }
        return Open(new SimulatedBrowser(_admin), page, before);
    }

    private BrowserTab Open(SimulatedBrowser browser, string page = "#/", string before = Narrow)
    {
        var tab = new BrowserTab(browser, page, before: before);
        _tabs.Add(tab);
        return tab;
    }

    private static string Expanded(BrowserTab tab) => tab.Run("return document.getElementById('menu-button').attributes['aria-expanded'];");

    /// <summary>The links and buttons of the header that can be used now.</summary>
    private static string Header(BrowserTab tab) => tab.Run("""
        const header = document.querySelector('.topbar');
        return ['a', 'button', 'select'].flatMap((tag) => [...header.querySelectorAll(tag)]).filter(usable)
          .map((n) => n.attributes['aria-label'] ?? n.textContent).join(', ');
        """);

    private static void Key(BrowserTab tab, string key) => tab.Run($"(document.activeElement ?? document.body).dispatch('keydown', {{ key: '{key}' }});");

    /// <summary>What a tap does: it is told where the finger comes down, the focus goes to what can have it, else away, and then it is a click.</summary>
    private static void Tap(BrowserTab tab, string node, bool focusable) => tab.Run($$"""
        const node = {{node}};
        node.dispatch('pointerdown');
        document.activeElement = {{(focusable ? "node" : "null")}};
        node.dispatch('click');
        """);

    private const string AdminEntries = "Adventures, Account, Users, Settings, Providers, All adventures, System";

    [Theory]
    [InlineData("en", "Menu", "Users", "Theme: system")]
    [InlineData("de", "Menü", "Benutzer", "Design: System")]
    public async Task On_a_narrow_screen_the_header_is_the_name_and_a_button_that_opens_the_rest(string language, string menu, string users, string theme)
    {
        var tab = await Open(language: language);
        Assert.Equal($"GhostQuillDM, {menu}", Header(tab));
        Assert.Equal("false", Expanded(tab));
        Assert.Equal("menu", tab.Run("return document.getElementById('menu-button').attributes['aria-controls'];"));

        tab.Press(menu);

        Assert.Equal("true", Expanded(tab));
        foreach (var entry in new[] { users, theme, "Language / Sprache" })
        {
            Assert.Contains(entry, Header(tab));
        }

        tab.Press(menu);

        Assert.Equal("false", Expanded(tab));
        Assert.Equal($"GhostQuillDM, {menu}", Header(tab));
    }

    [Fact]
    public async Task On_a_wide_screen_everything_stands_in_the_header()
    {
        var tab = await Open(before: "");

        Assert.Equal($"GhostQuillDM, {AdminEntries}, Sign out, Theme: system, Language / Sprache", Header(tab));
    }

    [Fact]
    public async Task Choosing_a_link_closes_the_menu_and_goes_to_the_heading_of_its_page()
    {
        var tab = await Open();
        tab.Press("Menu").Run("pressable('Users')[0].focus();");

        tab.Press("Users");

        Assert.Equal("#/admin/users", tab.Hash);
        Assert.Equal("false", Expanded(tab));
        Assert.Equal("h1: Users", tab.Focused);
        tab.Press("Menu");
        Assert.Equal("Users", tab.Run("return [...document.getElementById('nav').querySelectorAll('a')].filter((a) => a.attributes['aria-current'] === 'page').map((a) => a.textContent).join();"));
    }

    [Fact]
    public async Task Choosing_the_page_that_is_open_closes_the_menu_and_gives_the_focus_back()
    {
        var tab = await Open("#/account");
        tab.Press("Menu").Run("pressable('Account')[0].focus();");

        tab.Press("Account");

        Assert.Equal("false", Expanded(tab));
        Assert.Equal("button: Menu", tab.Focused);
    }

    [Fact]
    public async Task Escape_closes_the_menu_and_gives_the_focus_back()
    {
        var tab = await Open();
        tab.Press("Menu").Run("pressable('Providers')[0].focus();");

        Key(tab, "ArrowDown");
        Assert.Equal("true", Expanded(tab));
        Key(tab, "Escape");

        Assert.Equal("false", Expanded(tab));
        Assert.Equal("button: Menu", tab.Focused);
    }

    [Fact]
    public async Task Escape_in_a_closed_menu_leaves_the_focus_alone()
    {
        var tab = await Open("#/adventures/new");

        Key(tab, "Escape");

        Assert.StartsWith("input: ", tab.Focused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tap_elsewhere_closes_the_menu_and_gives_the_focus_back_unless_it_went_to_something_else()
    {
        var tab = await Open("#/adventures/new");
        tab.Press("Menu").Run("pressable('Account')[0].focus();");
        Tap(tab, "document.getElementById('nav')", focusable: false);
        Assert.Equal("true", Expanded(tab));

        Tap(tab, "document.querySelector('h1')", focusable: false);
        Assert.Equal("false", Expanded(tab));
        Assert.Equal("button: Menu", tab.Focused);

        tab.Press("Menu");
        Tap(tab, "named('title')", focusable: true);
        Assert.Equal("false", Expanded(tab));
        Assert.StartsWith("input: ", tab.Focused, StringComparison.Ordinal);

        // A tap with no menu open is no concern of the menu's.
        Tap(tab, "document.querySelector('h1')", focusable: false);
        Assert.Equal("", tab.Focused);
    }

    [Fact]
    public async Task Leaving_the_menu_with_the_keyboard_closes_it_and_the_focus_goes_on()
    {
        var tab = await Open("#/adventures/new");
        tab.Press("Menu").Run("document.getElementById('theme').focus();");

        tab.Run("const from = document.activeElement; named('title').focus(); from.dispatch('focusout', { relatedTarget: named('title') });");

        Assert.Equal("false", Expanded(tab));
        Assert.StartsWith("input: ", tab.Focused, StringComparison.Ordinal);

        tab.Press("Menu").Run("document.getElementById('theme').focus(); document.getElementById('lang').dispatch('focusout', { relatedTarget: document.getElementById('theme') });");
        Assert.Equal("true", Expanded(tab));
    }

    [Fact]
    public async Task The_language_and_the_theme_leave_the_menu_open_and_the_focus_where_it_is()
    {
        var tab = await Open();
        tab.Press("Menu");

        tab.Run("const lang = document.getElementById('lang'); lang.focus(); lang.value = 'de'; lang.dispatch('change');");

        Assert.Equal("true", Expanded(tab));
        Assert.StartsWith("select: ", tab.Focused, StringComparison.Ordinal);
        Assert.StartsWith("GhostQuillDM, Abenteuer, Konto, Benutzer", Header(tab), StringComparison.Ordinal);
        Assert.Contains("Menü", Header(tab));

        tab.Press("Design: System");
        Assert.Equal("true", Expanded(tab));
    }

    [Fact]
    public async Task Going_back_closes_the_menu()
    {
        var tab = await Open();
        tab.Hash = "#/account";
        tab.Press("Menu");

        tab.Run("history.back();");

        Assert.Equal("false", Expanded(tab));
        Assert.StartsWith("h1: ", tab.Focused, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signing_out_in_the_menu_leads_to_the_sign_in_whose_menu_has_the_language_and_the_theme()
    {
        var tab = await Open();

        tab.Press("Menu").Press("Sign out");

        Assert.Equal("false", Expanded(tab));
        Assert.StartsWith("input: ", tab.Focused, StringComparison.Ordinal);
        tab.Press("Menu");
        Assert.Equal("GhostQuillDM, Menu, Theme: system, Language / Sprache", Header(tab));
    }

    [Fact]
    public void The_stylesheet_opens_the_menu_below_a_header_of_one_line_with_entries_large_enough_to_tap()
    {
        NarrowStyles.AssertHas(".menu", "display: none");
        NarrowStyles.AssertHas(".menu-button[aria-expanded=\"true\"] + .menu", "display: block");
        NarrowStyles.AssertHas(".nav a[aria-current]", "font-weight: 600");
        // The menu lies over the page, so opening it moves nothing, and it scrolls by itself where it is higher than the screen.
        NarrowStyles.AssertHas(".menu", "position: absolute");
        NarrowStyles.AssertHas(".menu", "overflow-y: auto");
        foreach (var selector in new[] { ".menu-button", ".nav :is(a, .link)", ".tools select" })
        {
            NarrowStyles.AssertHas(selector, "min-height: 2.75rem");
        }
    }
}
