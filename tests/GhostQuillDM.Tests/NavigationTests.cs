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

    [Fact]
    public void A_reload_finds_the_user_where_they_were()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        using var tab = new BrowserTab(browser, Adventure);
        // The browser itself would scroll while the page is still loading.
        Assert.Equal("manual", tab.Run("return history.scrollRestoration;"));
        tab.Run("scrollTo(0, 700); fire('pagehide');");
        var state = tab.Run("return JSON.stringify(history.state);");

        using var reloaded = new BrowserTab(browser, Adventure, tab.SessionStorage, before: $"history.replaceState({state}, '');");

        Assert.Equal("700", reloaded.Run("return scrollY;"));
        Assert.Equal("", reloaded.Focused);
        // A change of the language leaves it alone.
        reloaded.Run("scrollTo(0, 650); const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        Assert.Equal("650", reloaded.Run("return scrollY;"));
    }

    [Fact]
    public void A_screen_the_user_came_back_to_is_held_at_their_place_while_parts_of_it_still_come_in()
    {
        // As in a browser: what comes in above moves the page, and the focus scrolls to where it is put.
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), $"{Adventure}/characters/new", before: """
            globalThis.sizes = new Set();
            globalThis.ResizeObserver = class {
              constructor(changed) { this.changed = changed; }
              observe() { sizes.add(this.changed); }
              disconnect() { sizes.delete(this.changed); }
            };
            globalThis.partsComeIn = () => { scrollY += 115; for (const changed of [...sizes]) changed(); };
            const focus = Element.prototype.focus;
            Element.prototype.focus = function (options) { focus.call(this); if (!options?.preventScroll) scrollY = 90; };
            """);
        tab.Run("scrollTo(0, 400);");
        tab.Hash = "#/account";
        tab.Run("history.back();");
        Assert.Equal("name", Field(tab));
        Assert.Equal("400", tab.Run("return scrollY;"));

        tab.Run("partsComeIn();");
        Assert.Equal("400", tab.Run("return scrollY;"));
        // Gone again before all of it was there.
        tab.Run("scrollY = 120;");
        tab.Hash = "#/account";
        tab.Run("history.back();");
        Assert.Equal("400", tab.Run("return scrollY;"));

        // From the user's first scroll on the page is theirs.
        tab.Run("fire('wheel'); scrollTo(0, 600); partsComeIn();");
        Assert.Equal("715", tab.Run("return scrollY;"));
        Assert.Equal("0 ", tab.Run("return `${sizes.size} ${document.documentElement.style.overflowAnchor}`;"));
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

    [Fact]
    public void The_place_of_a_user_who_is_gone_is_not_the_one_of_the_next()
    {
        using var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), Adventure);
        tab.Run("scrollTo(0, 700);");

        tab.Press("Sign out");

        Assert.Equal("0", tab.Run("return scrollY;"));
        tab.Type("username", "alice").Type("password", Api.Password).Run("scrollTo(0, 50); press('Sign in');");
        Assert.Equal("0", tab.Run("return scrollY;"));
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
