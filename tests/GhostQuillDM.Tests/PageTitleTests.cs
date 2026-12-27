using System.Net.Http.Json;
using System.Text.RegularExpressions;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// Every page's title in the browser's tab, its start at the top and at its heading, and the menu entry it belongs to (#123, spec §8). The real web UI
/// in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed partial class PageTitleTests : IAsyncLifetime
{
    private const string App = "GhostQuillDM";
    private const string Adventure = "The Sunken Crown";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, FakeLlmServer.Reply("The tide turns."));
        foreach (var user in new[] { _table.Admin, _table.Alice, _table.Bob })
        {
            await SetLanguage(user, "en");
        }
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private static async Task SetLanguage(HttpClient who, string language) =>
        (await who.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();

    private BrowserTab Open(HttpClient who, string hash) => Open(new SimulatedBrowser(who), hash);

    private BrowserTab Open(SimulatedBrowser browser, string hash)
    {
        var tab = new BrowserTab(browser, hash);
        _tabs.Add(tab);
        return tab;
    }

    private static string Title(BrowserTab tab) => tab.Run("return document.title;");

    private static void AssertTitle(BrowserTab tab, params string[] parts) => Assert.Equal(string.Join(" · ", [.. parts, App]), Title(tab));

    /// <summary>The menu's marked entries, e.g. "All adventures: true".</summary>
    private static string Marked(BrowserTab tab) => tab.Run(
        "return [...document.getElementById('nav').querySelectorAll('[aria-current]')].map((a) => `${a.textContent}: ${a.attributes['aria-current']}`).join(', ');");

    private static void SpeakGerman(BrowserTab tab) =>
        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");

    private static async Task EndSession(HttpClient who) => (await who.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();

    private async Task<(HttpClient Client, Me Me)> User(string name)
    {
        var (client, me) = await _app.ActiveUser(_table.Admin, name);
        await SetLanguage(client, "en");
        return (client, me);
    }

    private async Task Rename(string title)
    {
        var adventure = await _table.Alice.GetAdventure(_table.Id);
        (await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}", new
        {
            title,
            premise = Table.Premise,
            genre = "Fantasy",
            tone = "Wistful",
            lines = Table.Lines,
            veils = Table.Veils,
            providerId = _table.ProviderId,
            deathMode = "heroic",
            attributes = adventure.Attributes,
            attributeMin = -2,
            attributeMax = 3,
            maxPlayers = 4,
            maxHp = 10,
        })).EnsureSuccessStatusCode();
    }

    // ---- Every route

    /// <summary>A page: who sees it at which address, its title in English and German, and the menu entry it belongs to (none for a visitor).</summary>
    private sealed record Page(HttpClient? Who, string Path, string English, string German, string? Entry = null);

    /// <summary>
    /// A page for each address in routes.js; <see cref="Every_route_has_a_page_in_these_tests"/> fails when one is missing. Alice hosts, and bob plays, an
    /// adventure that has started; alice hosts another one in Setup, which carol has asked to join.
    /// </summary>
    private async Task<List<Page>> Pages()
    {
        var setup = (await _table.Alice.CreateAdventureOk("Embers")).Id;
        var carol = (await User("carol")).Client;
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code = (await _table.Alice.GetAdventure(setup)).InviteCode })).EnsureSuccessStatusCode();
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        await (await _table.Admin.GetAsync($"/api/admin/providers/{_table.ProviderId}/test-stream")).ReadEvents();
        var call = (await _table.Admin.WaitForCallsAsync(_table.Id, 1))[0].Id;
        var test = (await _table.Admin.WaitForCallsAsync(null, 1))[0].Id;
        var mira = (await _table.Bob.Characters(_table.Id)).Single(c => c.Name == "Mira").Id;
        var code = (await _table.Alice.GetAdventure(_table.Id)).InviteCode;
        var (id, admin, alice, bob) = (_table.Id, _table.Admin, _table.Alice, _table.Bob);
        string[] steps = ["basics", "story", "boundaries", "rules", "players", "start"];
        string[] english = ["Basics", "Story", "Boundaries", "Rules", "Players", "Start"];
        string[] german = ["Grundlagen", "Geschichte", "Grenzen", "Regeln", "Mitspieler", "Start"];
        return
        [
            new(null, "/", "Sign in", "Anmelden"),
            new(null, "/register", "Register", "Registrieren"),
            new(null, $"/join/{code}", "Sign in", "Anmelden"),
            new(null, $"/join/{code}/register", "Register", "Registrieren"),
            new(alice, "/", "Your adventures", "Deine Abenteuer", "/"),
            new(alice, "/adventures/new", "New adventure", "Neues Abenteuer", "/"),
            new(alice, "/join", "Join with a code", "Mit Code beitreten", "/"),
            new(alice, $"/join/{code}", "Join with a code", "Mit Code beitreten", "/"),
            new(alice, "/account", "Account", "Konto", "/account"),
            new(admin, "/admin/users", "Users", "Benutzer", "/admin/users"),
            new(admin, "/admin/settings", "Server settings", "Servereinstellungen", "/admin/settings"),
            new(admin, "/admin/providers", "LLM providers", "LLM-Anbieter", "/admin/providers"),
            new(admin, "/admin/adventures", "All adventures", "Alle Abenteuer", "/admin/adventures"),
            new(admin, "/admin/system", "System checks", "Systemprüfung", "/admin/system"),
            new(admin, "/admin/calls", "Call log: provider tests", "Aufrufprotokoll: Anbietertests", "/admin/system"),
            new(admin, $"/admin/calls/{test}", $"Call #{test}", $"Aufruf #{test}", "/admin/system"),
            new(admin, $"/admin/calls/{call}", $"Call #{call} · {Adventure}", $"Aufruf #{call} · {Adventure}", "/admin/adventures"),
            new(admin, $"/admin/adventures/{id}/calls", $"Call log · {Adventure}", $"Aufrufprotokoll · {Adventure}", "/admin/adventures"),
            new(admin, $"/admin/adventures/{id}/memory", $"Memory · {Adventure}", $"Gedächtnis · {Adventure}", "/admin/adventures"),
            new(bob, $"/adventures/{id}", $"Adventure · {Adventure}", $"Abenteuer · {Adventure}", "/"),
            new(alice, $"/adventures/{id}/invite", $"Adventure · {Adventure}", $"Abenteuer · {Adventure}", "/"),
            new(bob, $"/adventures/{id}/settings", $"Adventure · {Adventure}", $"Abenteuer · {Adventure}", "/"),
            new(bob, $"/adventures/{id}/feed", $"Story & chat · {Adventure}", $"Geschichte & Chat · {Adventure}", "/"),
            new(bob, $"/adventures/{id}/story/0", $"Chapter 1, only the opening · {Adventure}", $"Kapitel 1, nur die Eröffnung · {Adventure}", "/"),
            new(bob, $"/adventures/{id}/codex", $"Codex · {Adventure}", $"Kodex · {Adventure}", "/"),
            new(alice, $"/adventures/{id}/characters/new", $"Build your character · {Adventure}", $"Charakter erstellen · {Adventure}", "/"),
            new(alice, $"/adventures/{id}/characters/{mira}", $"Character: Mira · {Adventure}", $"Charakter: Mira · {Adventure}", "/"),
            new(carol, $"/adventures/{setup}/waiting", "Waiting for the host · Embers", "Warten auf den Host · Embers", "/"),
            new(alice, $"/adventures/{setup}", "Step 6 of 6: Start · Embers", "Schritt 6 von 6: Start · Embers", "/"),
            .. steps.Select((step, i) => new Page(alice, $"/adventures/{setup}/setup/{step}",
                $"Step {i + 1} of 6: {english[i]} · Embers", $"Schritt {i + 1} von 6: {german[i]} · Embers", "/")),
        ];
    }

    [GeneratedRegex(@"from '\./views/([\w-]+)\.js'")]
    private static partial Regex ImportedView();

    [Fact]
    public async Task Every_route_has_a_page_in_these_tests()
    {
        var pages = await Pages();
        var tab = Open(_app.Browser(), "#/login");

        string Without(string routes, IEnumerable<Page> visited) => tab.Run($$"""
            const routes = (await import('./js/routes.js')).{{routes}};
            const paths = {{System.Text.Json.JsonSerializer.Serialize(visited.Select(page => page.Path))}};
            if (routes.length === 0) return 'no routes';
            return routes.map(([route]) => route).filter((route) => !paths.some((path) => (typeof route === 'string' ? route === path : route.test(path)))).join(', ');
            """);

        Assert.Equal("", Without("ROUTES", pages.Where(page => page.Who is not null)));
        Assert.Equal("", Without("ANONYMOUS_ROUTES", pages.Where(page => page.Who is null)));
        // app.js itself shows only what no address leads to: the forms before one is in, and an invite.
        var script = await File.ReadAllTextAsync(Path.Join(BrowserModules.WwwRoot(), "js", "app.js"));
        Assert.Equal(["auth", "joining"], ImportedView().Matches(script).Select(m => m.Groups[1].Value));
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task Every_page_names_itself_starts_at_its_top_and_heading_and_marks_its_menu_entry(string language)
    {
        var pages = await Pages();
        foreach (var who in pages.Select(page => page.Who).OfType<HttpClient>().Distinct())
        {
            await SetLanguage(who, language);
        }
        var visited = new Dictionary<string, string>();
        foreach (var page in pages)
        {
            var browser = new SimulatedBrowser(page.Who ?? _app.Browser());
            browser.LocalStorage["gq.lang"] = language;
            // As the first page of the tab, and coming from another one.
            using var first = new BrowserTab(browser, $"#{page.Path}");
            using var tab = new BrowserTab(browser, page.Path == "/account" ? "#/" : page.Path == "/register" ? "#/login" : page.Who is null ? "#/register" : "#/account");
            tab.Run("scrollTo(0, 5000);");
            tab.Hash = $"#{page.Path}";

            var title = $"{(language == "de" ? page.German : page.English)} · {App}";
            Assert.Equal((page.Path, title), (page.Path, Title(first)));
            Assert.Equal((page.Path, title), (page.Path, Title(tab)));
            visited.TryAdd(page.Path + (page.Who is null ? " signed out" : ""), title);
            Assert.Equal((page.Path, "1"), (page.Path, tab.Run("return String(document.getElementById('app').querySelectorAll('h1').length);")));
            Assert.Equal((page.Path, "0"), (page.Path, tab.Run("return String(scrollY);")));
            Assert.Equal((page.Path, "true"), (page.Path, tab.Run($$"""return String(document.activeElement?.tag === '{{(IsPart(page) ? "summary" : "h1")}}' || ['username', 'title', 'code', 'name'].includes(document.activeElement?.attributes.name));""")));
            var marked = tab.Run("return [...document.getElementById('nav').querySelectorAll('[aria-current]')].map((a) => `${a.attributes.href} ${a.attributes['aria-current']}`).join(', ');");
            var entry = page.Entry is null ? "" : $"#{page.Entry} {(page.Entry == page.Path ? "page" : "true")}";
            Assert.Equal((page.Path, entry), (page.Path, marked));
        }

        // No two pages have the same title, but for the forms that an invite link opens, the checklist, which has two addresses, and the page of an
        // adventure with the addresses of its parts.
        var same = visited.GroupBy(v => v.Value).Where(g => g.Count() > 1).Select(g => string.Join(' ', g.Select(v => v.Key))).ToList();
        Assert.All(same, keys => Assert.True(new[] { "/join", "/setup/start", "/invite" }.Any(part => keys.Contains(part, StringComparison.Ordinal)), keys));
    }

    /// <summary>Whether its address leads to a folded part of a page, which then has the focus.</summary>
    private static bool IsPart(Page page) => page.Path.EndsWith("/invite", StringComparison.Ordinal) || (page.Path.StartsWith("/adventures/", StringComparison.Ordinal) && page.Path.EndsWith("/settings", StringComparison.Ordinal));

    [Fact]
    public void An_unknown_address_and_an_admins_for_somebody_else_are_the_start_page()
    {
        foreach (var (who, path) in new[] { (_table.Alice, "/nowhere"), (_table.Alice, "/admin/users"), (_table.Alice, "/admin/calls/1"), (_table.Admin, "/admin/nothing") })
        {
            var tab = Open(who, "#/account");
            Assert.Equal("Account: page", Marked(tab));
            tab.Hash = $"#{path}";

            AssertTitle(tab, "Your adventures");
            Assert.Equal((path, "Adventures: page"), (path, Marked(tab)));
        }
    }

    // ---- What is no route

    [Fact]
    public async Task Who_waits_for_an_admin_or_has_to_choose_a_password_gets_a_page_with_its_own_title()
    {
        var dave = _app.Browser();
        await dave.RegisterOk("dave");
        await SetLanguage(dave, "en");
        AssertTitle(Open(dave, "#/"), "Waiting for approval");

        var reset = await _table.Admin.PostAsync($"/api/admin/users/{_table.AliceMe.Id}/reset-password", null);
        var temporary = (await reset.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TempPassword>())!.TemporaryPassword;
        var tab = Open(_app.Browser(), $"#/adventures/{_table.Id}");
        AssertTitle(tab, "Sign in");
        tab.Run("scrollTo(0, 300);");
        tab.Type("username", "alice").Type("password", temporary).Press("Sign in");
        AssertTitle(tab, "Change password");
        // The address stays the same, but it is another page.
        Assert.Equal("0", tab.Run("return String(scrollY);"));
    }

    [Theory]
    [InlineData("en", "This page could not be opened", "Not found.")]
    [InlineData("de", "Diese Seite konnte nicht geöffnet werden", "Nicht gefunden.")]
    public async Task A_page_that_could_not_be_loaded_has_a_heading_with_the_focus_and_a_title(string language, string heading, string reason)
    {
        await SetLanguage(_table.Alice, language);
        var tab = Open(_table.Alice, $"#/adventures/{_table.Id}");
        tab.Run("scrollTo(0, 5000);");

        tab.Hash = "#/adventures/9999";

        AssertTitle(tab, heading);
        Assert.Equal($"h1: {heading}", tab.Focused);
        Assert.Contains(reason, tab.Page);
        Assert.Equal("0", tab.Run("return String(scrollY);"));
        // The adventure of somebody else looks no different.
        (await _table.Alice.DeleteAsync($"/api/adventures/{_table.Id}")).EnsureSuccessStatusCode();
        tab.Hash = $"#/adventures/{_table.Id}/feed";
        AssertTitle(tab, heading);
    }

    // ---- What changes while the page is open

    [Fact]
    public void The_title_follows_the_language()
    {
        var tab = Open(_table.Bob, $"#/adventures/{_table.Id}");
        AssertTitle(tab, "Adventure", Adventure);

        SpeakGerman(tab);

        AssertTitle(tab, "Abenteuer", Adventure);
        var visitor = Open(_app.Browser(), "#/login");
        SpeakGerman(visitor);
        AssertTitle(visitor, "Anmelden");
    }

    [Fact]
    public void While_a_page_is_loading_the_one_that_still_stands_keeps_its_title()
    {
        var tab = Open(_table.Alice, $"#/adventures/{_table.Id}/setup/story");
        tab.Run("hold = 'GET /api/adventures';");
        tab.Hash = "#/";
        AssertTitle(tab, "Step 2 of 6: Story", Adventure);
        tab.Run("release();");
        AssertTitle(tab, "Your adventures");
        tab.Run("history.back();");
        AssertTitle(tab, "Step 2 of 6: Story", Adventure);
    }

    [Fact]
    public async Task The_hosts_page_has_the_new_title_of_the_adventure_as_soon_as_it_shows_it()
    {
        var tab = Open(_table.Alice, $"#/adventures/{_table.Id}/setup/basics");
        tab.Type("title", "Low Tide").Run("press('Save and continue: Story');");
        AssertTitle(tab, "Step 2 of 6: Story", "Low Tide");

        // Renamed on another device; a host action brings it to this page.
        tab.Hash = $"#/adventures/{_table.Id}/setup/players";
        await Rename("High Tide");
        tab.Press("New code");

        Assert.Contains("High Tide", tab.Page);
        AssertTitle(tab, "Step 5 of 6: Players", "High Tide");
    }

    [Fact]
    public async Task A_player_who_waits_has_the_new_title_of_the_adventure_and_none_once_the_waiting_is_over()
    {
        var (carol, me) = await User("carol");
        (await carol.PostAsJsonAsync("/api/adventures/join", new { code = (await _table.Alice.GetAdventure(_table.Id)).InviteCode })).EnsureSuccessStatusCode();
        var tab = Open(carol, $"#/adventures/{_table.Id}/waiting");
        AssertTitle(tab, "Waiting for the host", Adventure);

        await Rename("High Tide");
        tab.PassSeconds();
        AssertTitle(tab, "Waiting for the host", "High Tide");

        (await _table.Alice.PostAsync($"/api/adventures/{_table.Id}/join-requests/{me.Id}/reject", null)).EnsureSuccessStatusCode();
        tab.PassSeconds();
        AssertTitle(tab, "No longer waiting");
        // Whoever has not asked learns nothing.
        AssertTitle(Open((await User("dave")).Client, $"#/adventures/{_table.Id}/waiting"), "No longer waiting");
    }

    [Fact]
    public async Task The_playing_page_has_the_new_title_when_it_is_drawn_anew()
    {
        var tab = Open(_table.Bob, $"#/adventures/{_table.Id}/feed");
        await Rename("High Tide");

        tab.Run("streams.at(-1).handlers.reset();");

        Assert.Equal("High Tide", tab.Run("return document.getElementById('app').querySelector('h1').textContent;"));
        AssertTitle(tab, "Story & chat", "High Tide");
    }

    [Fact]
    public async Task The_page_that_takes_the_place_of_another_brings_its_title()
    {
        var tab = Open(_table.Alice, $"#/adventures/{_table.Id}/setup/players");
        await _table.StartOk();
        await _table.WaitForOpeningAsync();

        // The setup turns into the adventure's page.
        tab.Press("New code");

        Assert.True(tab.Offers("Pause"));
        AssertTitle(tab, "Adventure", Adventure);
    }

    [Fact]
    public async Task An_adventure_that_is_back_in_setup_brings_the_checklists_title()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        var tab = Open(_table.Alice, $"#/adventures/{_table.Id}");
        AssertTitle(tab, "Adventure", Adventure);
        _app.SetState(_table.Id, "setup");

        tab.Unfold("Invite players").Press("New code");

        AssertTitle(tab, "Step 6 of 6: Start", Adventure);
    }

    [Fact]
    public async Task A_renamed_character_is_in_the_title_and_so_is_one_whose_form_is_open_again()
    {
        var mira = (await _table.Bob.Characters(_table.Id)).Single(c => c.Name == "Mira").Id;
        var tab = Open(_table.Bob, $"#/adventures/{_table.Id}/characters/{mira}");
        tab.Press("Edit character").Type("name", "Mirabel").Press("Save");
        AssertTitle(tab, "Character: Mirabel", Adventure);

        tab.Press("Edit character").Type("concept", "A diver");
        tab.Hash = "#/account";
        tab.Hash = $"#/adventures/{_table.Id}/characters/{mira}";

        Assert.Equal("A diver", tab.Value("concept"));
        AssertTitle(tab, "Character: Mirabel", Adventure);
    }

    [Fact]
    public async Task A_sheet_that_was_saved_late_changes_nothing_on_the_page_its_player_went_to()
    {
        var mira = (await _table.Bob.Characters(_table.Id)).Single(c => c.Name == "Mira").Id;
        var tab = Open(_table.Bob, $"#/adventures/{_table.Id}/characters/{mira}");
        tab.Press("Edit character").Type("name", "Mirabel");
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/characters/{mira}';");
        tab.Press("Save");
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("release();");

        AssertTitle(tab, "Account");
        Assert.Contains("Change password", tab.Page);
        Assert.Equal("", tab.Heard());
        Assert.Equal("Mirabel", (await _table.Bob.Characters(_table.Id)).Single(c => c.Id == mira).Name);
    }

    [Fact]
    public void A_call_that_cannot_be_loaded_still_marks_an_area()
    {
        var tab = Open(_table.Admin, "#/account");

        tab.Hash = "#/admin/calls/999";

        AssertTitle(tab, "This page could not be opened");
        Assert.Equal("All adventures: true", Marked(tab));
    }

    // ---- The user goes

    [Fact]
    public async Task Nothing_of_an_adventure_is_left_in_the_title_once_its_user_is_gone()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, $"#/adventures/{_table.Id}");
        var other = Open(browser, $"#/adventures/{_table.Id}/feed");
        AssertTitle(other, "Story & chat", Adventure);
        tab.Run("hold = 'GET /api/auth/me';");

        other.Press("Sign out");
        AssertTitle(other, "Sign in");
        other.TellOtherTabs();
        // Until the server has said who is there now, nobody is.
        AssertTitle(tab);
        tab.Run("release();");
        AssertTitle(tab, "Sign in");

        other.Type("username", "dave").Type("password", Api.Password).Press("Sign in");
        other.TellOtherTabs();
        // Dave may not open it.
        AssertTitle(tab, "This page could not be opened");
    }

    [Fact]
    public async Task A_session_that_has_ended_takes_the_title_with_the_page()
    {
        var tab = Open(_table.Bob, $"#/adventures/{_table.Id}");
        await EndSession(_table.Bob);
        // The form for a new account asks the server first; the page of the user who is gone does not wait for that.
        tab.Run("hold = 'GET /api/auth/registration';");

        tab.Hash = "#/register";

        Assert.Equal("", tab.Page);
        AssertTitle(tab);
        tab.Run("release();");
        AssertTitle(tab, "Register");
    }

    [Fact]
    public async Task A_page_that_stays_when_the_session_ends_keeps_its_title_until_another_user_is_there()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, $"#/adventures/{_table.Id}/setup/players");
        await EndSession(_table.Alice);
        tab.PassSeconds();
        Assert.Contains("Please sign in again.", tab.Page);
        AssertTitle(tab, "Step 5 of 6: Players", Adventure);

        var other = Open(browser, "#/");
        other.Type("username", "dave").Type("password", Api.Password).Press("Sign in");
        other.TellOtherTabs();

        Assert.DoesNotContain(Adventure, Title(tab), StringComparison.Ordinal);
    }
}
