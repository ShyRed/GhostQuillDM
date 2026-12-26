using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// An admin's first steps from an empty server to the first adventure (#122, spec §8): the list on the start page in every state it can have, who sees
/// it, and what a page says while there is no provider. The real web UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class AdminFirstStepsTests : IDisposable
{
    private const string Providers = "#/admin/providers";
    private const string NewAdventure = "#/adventures/new";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private HttpClient _admin = null!;
    private Me _adminMe = null!;
    private Dictionary<string, string> _texts = null!;

    public void Dispose()
    {
        _tabs.ForEach(tab => tab.Dispose());
        _app.Dispose();
    }

    private async Task SignUpAdmin(string language = "en")
    {
        await Speak(language);
        (_admin, _adminMe) = await _app.Admin();
        await SetLanguage(_admin, language);
    }

    private async Task Speak(string language) =>
        _texts = (await _app.Browser().GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;

    private static async Task SetLanguage(HttpClient who, string language) =>
        (await who.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();

    private string T(string key, params (string Name, string Value)[] values) =>
        values.Aggregate(_texts[key], (text, value) => text.Replace($"{{{value.Name}}}", value.Value, StringComparison.Ordinal));

    private BrowserTab Open(string hash = "#/", HttpClient? who = null) => Open(new SimulatedBrowser(who ?? _admin), hash);

    private BrowserTab Open(SimulatedBrowser browser, string hash = "#/")
    {
        var tab = new BrowserTab(browser, hash);
        _tabs.Add(tab);
        return tab;
    }

    private BrowserTab Reload(BrowserTab tab)
    {
        var fresh = tab.Reload();
        _tabs.Add(fresh);
        return fresh;
    }

    private async Task<long> AddProvider()
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/providers",
            new { name = "local", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "fake-7b", contextSize = 16384, maxParallel = 1 });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    private async Task<HttpClient> AddUser(string name, string language = "en")
    {
        var (client, _) = await _app.ActiveUser(_admin, name);
        await SetLanguage(client, language);
        return client;
    }

    /// <summary>The steps as the page shows them, e.g. "done next open"; empty without the list.</summary>
    private static string Steps(BrowserTab tab) => tab.Run("""
        return [...document.getElementById('app').querySelectorAll('li')].filter((li) => li.parentNode.classes.has('first-steps-list'))
          .map((li) => (li.classes.has('done') ? 'done' : li.classes.has('next') ? 'next' : 'open')).join(' ');
        """);

    private static string LinkTo(BrowserTab tab, string label) =>
        tab.Run($"return pressable({System.Text.Json.JsonSerializer.Serialize(label)}).map((a) => a.attributes.href).join(' ');");

    private static string Requests(BrowserTab tab) => tab.Run("return requests.join(' ');");

    /// <summary>From now on the server answers requests for this address with an error.</summary>
    private static void Fails(BrowserTab tab, string url) => tab.Run($$"""
        globalThis.realFetch ??= fetch;
        globalThis.fetch = (url, init) => (url === '{{url}}'
          ? Promise.resolve({ status: 500, ok: false, headers: { get: () => 'text/plain' } }) : realFetch(url, init));
        """);

    // ---- The way from an empty server to an adventure

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task On_an_empty_server_the_list_alone_leads_to_an_adventure_with_a_provider_and_its_invite_link(string language)
    {
        await Speak(language);
        _admin = _app.Browser();
        var browser = new SimulatedBrowser(_admin);
        browser.LocalStorage["gq.lang"] = language;
        var tab = Open(browser, "#/register");
        tab.Type("username", "alice").Type("password", Api.Password).Press(T("auth.register.submit"));

        Assert.Equal("next open open", Steps(tab));
        Assert.Contains(T("firstSteps.title"), tab.Page);
        foreach (var why in new[] { "firstSteps.provider.why", "firstSteps.adventure.why", "firstSteps.people.adventure", "firstSteps.people.newcomers", "firstSteps.people.done" })
        {
            Assert.Contains(T(why), tab.Page);
        }
        Assert.Contains(T("firstSteps.people.server", ("address", "https://play.example/")), tab.Page);
        Assert.Equal("#/admin/users", LinkTo(tab, T("firstSteps.toUsers")));
        // Without an adventure there is no invite link to go to.
        Assert.False(tab.Offers(T("firstSteps.toInvite")));

        tab.Press(T("firstSteps.toProviders"));
        Assert.Equal(Providers, tab.Hash);
        tab.Press(T("providers.add")).Type("name", "local").Type("baseUrl", "http://127.0.0.1:9/v1").Type("narrationModel", "fake-7b").Type("apiKey", "SECRET-KEY");
        tab.Heard();
        tab.PressIn("name", T("common.save"));

        var says = T("firstSteps.savedNext", ("step", T("firstSteps.adventure")));
        Assert.Contains(says, tab.Page);
        Assert.Contains(says, tab.Heard());
        Assert.Equal($"a: {T("adventures.new")}", tab.Focused);
        Assert.DoesNotContain("SECRET-KEY", tab.Page + string.Concat(browser.LocalStorage.Values) + string.Concat(tab.SessionStorage.Values));
        tab.Press(T("adventures.new"));
        Assert.Equal(NewAdventure, tab.Hash);
        Assert.DoesNotContain(T("noProvider.text"), tab.Page);
        tab.Type("title", "The Sunken Crown").Press(T("setup.create"));

        var adventure = Assert.Single((await _admin.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!);
        Assert.NotNull((await _admin.GetAdventure(adventure.Id)).ProviderId);
        tab.Hash = "#/";
        Assert.Equal("done done next", Steps(tab));
        tab.Press(T("firstSteps.toInvite"));
        Assert.Equal($"#/adventures/{adventure.Id}/setup/players", tab.Hash);
        Assert.Contains((await _admin.GetAdventure(adventure.Id)).InviteCode!, tab.Page);

        // Somebody who is only registered has not arrived yet.
        var bob = _app.Browser();
        var bobMe = await bob.RegisterOk("bob");
        tab.Hash = "#/";
        Assert.Equal("done done next", Steps(tab));
        (await _admin.PostAsync($"/api/admin/users/{bobMe.Id}/unlock", null)).EnsureSuccessStatusCode();
        // The open page notices by itself, with its next copy of the list of adventures.
        tab.PassMinute();
        Assert.Equal("", Steps(tab));
        Assert.DoesNotContain(T("firstSteps.title"), tab.Page);
        Assert.Contains("The Sunken Crown", tab.Page);
    }

    // ---- Every state of the list

    [Theory]
    [InlineData(false, false, false, "next open open")]
    [InlineData(true, false, false, "done next open")]
    [InlineData(false, true, false, "next done open")]
    [InlineData(false, false, true, "next open done")]
    [InlineData(true, true, false, "done done next")]
    [InlineData(true, false, true, "done next done")]
    [InlineData(false, true, true, "next done done")]
    [InlineData(true, true, true, "")]
    public async Task Each_step_is_ticked_by_what_is_on_the_server(bool provider, bool adventure, bool people, string steps)
    {
        await SignUpAdmin();
        if (provider)
        {
            await AddProvider();
        }
        if (adventure)
        {
            await _admin.CreateAdventureOk();
        }
        if (people)
        {
            await AddUser("bob");
        }

        var tab = Open();

        Assert.Equal(steps, Steps(tab));
        Assert.Equal(steps.Length > 0, tab.Page.Contains(T("firstSteps.title"), StringComparison.Ordinal));
        // The next step says so in words too.
        Assert.Equal(steps.Length > 0, tab.Page.Contains(T("firstSteps.next"), StringComparison.Ordinal));
        Assert.DoesNotContain(T("noProvider.text"), tab.Page);
    }

    [Fact]
    public async Task Somebody_else_s_adventure_counts_and_the_invite_link_is_only_offered_for_one_s_own_unfinished_one()
    {
        await SignUpAdmin();
        var bob = await AddUser("bob");
        await bob.CreateAdventureOk();
        Assert.Equal("next done done", Steps(Open()));

        var bobId = (await bob.MeOrNull())!.Id;
        (await _admin.PostAsync($"/api/admin/users/{bobId}/lock", null)).EnsureSuccessStatusCode();
        var tab = Open();
        // A locked user cannot play.
        Assert.Equal("next done open", Steps(tab));
        Assert.False(tab.Offers(T("firstSteps.toInvite")));

        var running = await _admin.CreateAdventureOk("Running");
        var finished = await _admin.CreateAdventureOk("Finished");
        _app.SetState(running.Id, "active");
        _app.SetState(finished.Id, "finished");
        tab = Reload(tab);
        Assert.Equal($"#/adventures/{running.Id}/invite", LinkTo(tab, T("firstSteps.toInvite")));
    }

    [Fact]
    public async Task A_page_that_cannot_tell_a_step_shows_no_list_until_it_can()
    {
        await SignUpAdmin();
        await AddProvider();
        var tab = Open("#/account");
        foreach (var url in new[] { "/api/adventures/providers", "/api/admin/users", "/api/admin/adventures" })
        {
            Fails(tab, url);
            tab.Hash = "#/";
            Assert.Contains(T("adventures.none"), tab.Page);
            Assert.Equal("", Steps(tab));
            Assert.DoesNotContain(T("noProvider.text"), tab.Page);
            tab.Hash = "#/account";
        }

        tab.Hash = "#/";
        tab.Run("globalThis.fetch = realFetch;");
        tab.PassMinute();
        Assert.Equal("done next open", Steps(tab));

        // What is known stays when a later look fails.
        Fails(tab, "/api/admin/users");
        tab.PassMinute();
        Assert.Equal("done next open", Steps(tab));
    }

    [Theory]
    [InlineData("/api/adventures/providers")]
    [InlineData("/api/admin/users")]
    public async Task The_start_page_waits_until_it_knows_whether_there_is_a_list(string slow)
    {
        await SignUpAdmin();
        await AddProvider();
        await _admin.CreateAdventureOk();
        await AddUser("bob");
        var tab = Open("#/account");
        tab.Run($"hold = 'GET {slow}';");

        tab.Hash = "#/";
        Assert.Contains(T("account.title"), tab.Page);
        Assert.DoesNotContain(T("firstSteps.title"), tab.Page);
        tab.Run("release();");

        Assert.Contains("The Sunken Crown", tab.Page);
        Assert.Equal("", Steps(tab));
    }

    [Fact]
    public async Task A_minute_without_news_leaves_the_list_and_the_focus_in_it_alone()
    {
        await SignUpAdmin();
        var tab = Open();
        tab.Run($"pressable('{T("firstSteps.toProviders")}')[0].focus();");
        tab.PassMinute();
        Assert.Equal($"a: {T("firstSteps.toProviders")}", tab.Focused);

        // Once the step is done its row is another one, and the focus stays on the page.
        await AddProvider();
        tab.PassMinute();
        Assert.Equal("done next open", Steps(tab));
        Assert.Equal($"h1: {T("adventures.title")}", tab.Focused);
    }

    [Fact]
    public async Task An_older_answer_that_comes_late_changes_nothing()
    {
        await SignUpAdmin();
        await AddProvider();
        var tab = Open();
        HoldAnswer(tab, "/api/admin/users");
        tab.PassMinute();
        await AddUser("bob");
        tab.PassMinute();
        Assert.Equal("done next done", Steps(tab));

        tab.Run("late();");

        Assert.Equal("done next done", Steps(tab));
    }

    [Fact]
    public async Task The_page_waits_for_the_newest_look_when_two_meet_while_it_loads()
    {
        await SignUpAdmin();
        await AddProvider();
        var tab = Open("#/account");
        HoldAnswer(tab, "/api/admin/users");
        tab.Hash = "#/";
        tab.Run("globalThis.first = late;");
        HoldAnswer(tab, "/api/admin/users");
        tab.PassMinute();

        tab.Run("first();");
        Assert.Contains(T("account.title"), tab.Page);
        tab.Run("late();");

        Assert.Equal("done next open", Steps(tab));
    }

    /// <summary>The next request for this address is answered by the server at once, but the answer arrives only with <c>late()</c>.</summary>
    private static void HoldAnswer(BrowserTab tab, string url) => tab.Run($$"""
        const before = fetch;
        globalThis.fetch = (asked, init) => {
          if (asked !== '{{url}}') return before(asked, init);
          globalThis.fetch = before;
          const made = before(asked, init);
          return new Promise((resolve) => { globalThis.late = () => resolve(made); });
        };
        """);

    [Fact]
    public async Task What_changes_in_the_list_by_itself_is_announced()
    {
        await SignUpAdmin();
        var tab = Open();
        Assert.Equal("", tab.Heard());
        tab.PassMinute();
        Assert.Equal("", tab.Heard());

        await AddProvider();
        tab.PassMinute();
        Assert.Equal(T("firstSteps.stepDone", ("step", T("firstSteps.provider"))), tab.Heard());

        await _admin.CreateAdventureOk();
        await AddUser("bob");
        tab.PassMinute();
        Assert.Equal(T("firstSteps.allDone"), tab.Heard());
        tab.PassMinute();
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task What_a_look_finds_after_the_page_was_left_is_not_announced_on_the_next_one()
    {
        await SignUpAdmin();
        await AddProvider();
        await _admin.CreateAdventureOk();
        var tab = Open();
        Assert.Equal("done done next", Steps(tab));
        await AddUser("bob");
        HoldAnswer(tab, "/api/admin/users");
        tab.PassMinute();
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("late();");

        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task A_look_that_another_one_has_overtaken_never_waits_for_itself()
    {
        await SignUpAdmin();
        var tab = Open("#/account");

        // Rights are gone: the first look asks who is signed in; meanwhile the second one is on its way, and its refusal is the last answer to arrive.
        var ended = tab.Run("""
            const { startNotes } = await import('./js/views/first-steps.js');
            const answers = [];
            globalThis.fetch = (url) => new Promise((resolve) => {
              const answer = (status, body) => resolve({ status, ok: status < 400, headers: { get: () => 'application/json' }, json: async () => body });
              if (url === '/api/admin/users') answers.push(() => answer(403, { error: 'forbidden' }));
              else answer(200, url === '/api/auth/registration' ? { open: true } : []);
            });
            let known = null;
            const app = { me: { id: 1, username: 'zoe', isAdmin: true }, lookAgain: () => new Promise((resolve) => { known = resolve; }) };
            const moment = async () => { for (let i = 0; i < 50; i++) await null; };
            const notes = startNotes(app, document.createElement('h1'));
            const ends = [];
            const look = () => notes.update([]).then(() => ends.push('done'), (error) => ends.push(String(error)));
            look();
            await moment();
            answers[0]();
            await moment();
            look();
            await moment();
            app.me = { ...app.me, isAdmin: false };
            known();
            await moment();
            answers[1]();
            await moment();
            return `${ends.join(', ')}; ${notes.node.querySelector('.no-provider') !== null}`;
            """);

        Assert.Equal("done, done; true", ended);
    }

    [Fact]
    public async Task A_note_about_a_missing_provider_that_goes_is_announced()
    {
        await SignUpAdmin();
        var tab = Open("#/", await AddUser("bob"));
        Assert.Contains(T("noProvider.text"), tab.Page);
        await AddProvider();
        tab.Heard();

        tab.PassMinute();

        Assert.Equal(T("noProvider.gone"), tab.Heard());
    }

    [Fact]
    public async Task A_done_step_does_not_say_what_it_takes_to_be_done()
    {
        await SignUpAdmin();
        await AddUser("bob");
        var tab = Open();
        Assert.Equal("next open done", Steps(tab));
        Assert.DoesNotContain(T("firstSteps.people.done"), tab.Page);
    }

    // ---- The address others need, and whether they can register

    [Theory]
    [InlineData("http://localhost:5080", true)]
    [InlineData("http://quill.localhost", true)]
    [InlineData("http://127.0.0.1:5080", true)]
    [InlineData("http://[::1]:5080", true)]
    [InlineData("http://192.168.1.20:5080", false)]
    [InlineData("https://localhost.example", false)]
    public async Task An_address_that_works_on_this_computer_only_is_not_passed_on_without_saying_so(string origin, bool onlyHere)
    {
        await SignUpAdmin();
        await AddProvider();
        var adventure = await _admin.CreateAdventureOk();
        var browser = new SimulatedBrowser(_admin) { Origin = origin };

        var tab = Open(browser);
        Assert.Equal(!onlyHere, tab.Page.Contains(T("firstSteps.people.server", ("address", $"{origin}/")), StringComparison.Ordinal));
        Assert.Equal(onlyHere, tab.Page.Contains(T("firstSteps.people.serverHere"), StringComparison.Ordinal));
        Assert.Equal(onlyHere, tab.Page.Contains(T("invite.onlyHere"), StringComparison.Ordinal));

        tab.Hash = $"#/adventures/{adventure.Id}/setup/players";
        Assert.Equal(onlyHere, tab.Page.Contains(T("invite.onlyHere"), StringComparison.Ordinal));
        _app.SetState(adventure.Id, "active");
        Assert.Equal(onlyHere, Open(browser, $"#/adventures/{adventure.Id}/invite").Page.Contains(T("invite.onlyHere"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_registration_closed_the_list_says_so_and_leads_to_the_settings()
    {
        await SignUpAdmin();
        var tab = Open();
        Assert.Contains(T("firstSteps.people.newcomers"), tab.Page);
        Assert.DoesNotContain(T("firstSteps.people.closed"), tab.Page);
        (await _admin.PutAsJsonAsync("/api/admin/settings", new { registrationOpen = false })).EnsureSuccessStatusCode();

        tab.PassMinute();

        Assert.Contains(T("firstSteps.people.closed"), tab.Page);
        Assert.DoesNotContain("https://play.example/", tab.Page);
        Assert.DoesNotContain(T("firstSteps.people.newcomers"), tab.Page);
        Assert.Equal("#/admin/settings", LinkTo(tab, T("firstSteps.toSettings")));
    }

    [Fact]
    public async Task The_form_for_a_new_adventure_starts_in_its_title_also_with_the_note_about_a_provider()
    {
        await SignUpAdmin();

        var tab = Open(NewAdventure);

        AssertSaysWhatToDo(tab, admin: true);
        Assert.Equal("title", tab.Run("return document.activeElement.attributes.name;"));
    }

    // ---- Rights that go

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_admin_whose_rights_are_taken_away_is_treated_like_everybody_else(bool open)
    {
        await SignUpAdmin();
        var zoe = await AddUser("zoe");
        var id = (await zoe.MeOrNull())!.Id;
        (await _admin.PostAsJsonAsync($"/api/admin/users/{id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();
        var tab = Open(open ? "#/" : "#/account", zoe);
        (await _admin.PostAsJsonAsync($"/api/admin/users/{id}/admin", new { isAdmin = false })).EnsureSuccessStatusCode();

        if (open)
        {
            Assert.Equal("next open done", Steps(tab));
            tab.PassMinute();
        }
        else
        {
            tab.Hash = "#/";
        }

        Assert.Equal("", Steps(tab));
        AssertSaysWhatToDo(tab, admin: false);
        // Nor does the menu lead them to the admins' pages any more.
        Assert.Equal("#/ #/account", tab.Run("return [...document.getElementById('nav').querySelectorAll('a')].map((a) => a.attributes.href).join(' ');"));
        tab.Hash = NewAdventure;
        AssertSaysWhatToDo(tab, admin: false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_site_data_another_user_who_is_signed_in_by_now_gets_their_own_start_page(bool open)
    {
        await SignUpAdmin();
        await AddUser("zoe");
        // Nothing tells the admin's tab that somebody else has signed in.
        var tab = Open(new SimulatedBrowser(_admin) { KeepsNoSiteData = true }, open ? "#/" : "#/account");
        (await _admin.Login("zoe")).EnsureSuccessStatusCode();

        if (open)
        {
            tab.PassMinute();
        }
        else
        {
            tab.Hash = "#/";
        }

        Assert.Contains(T("home.title", ("name", "zoe")), tab.Page);
        Assert.Equal("", Steps(tab));
        AssertSaysWhatToDo(tab, admin: false);
        Assert.False(tab.Offers(T("nav.users")));
        // Of the two start pages only hers is left.
        tab.Run("requests.length = 0;");
        tab.PassMinute();
        Assert.Equal("1", tab.Run("return requests.filter((r) => r === 'GET /api/adventures').length;"));
        Assert.Equal("1", tab.Run("return requests.filter((r) => r === 'GET /api/adventures/providers').length;"));
    }

    // ---- Hidden

    [Fact]
    public async Task Hiding_the_list_in_one_tab_takes_it_from_the_other_with_its_next_look()
    {
        await SignUpAdmin();
        await AddProvider();
        var browser = new SimulatedBrowser(_admin);
        var (one, other) = (Open(browser), Open(browser));

        one.Press(T("firstSteps.hide"));
        other.PassMinute();

        Assert.Equal("", Steps(other));
        Assert.Equal("", other.Heard());
    }

    [Fact]
    public async Task A_hidden_list_stays_hidden_for_this_admin_in_this_browser_only()
    {
        await SignUpAdmin();
        await AddProvider();
        var browser = new SimulatedBrowser(_admin);
        var tab = Open(browser);

        // As a click with the mouse or a key on the button does.
        tab.Run($"pressable('{T("firstSteps.hide")}')[0].focus();");
        tab.Press(T("firstSteps.hide"));
        Assert.Equal("", Steps(tab));
        Assert.Equal($"h1: {T("adventures.title")}", tab.Focused);
        Assert.DoesNotContain(T("noProvider.text"), tab.Page);

        tab = Reload(tab);
        Assert.Equal("", Steps(tab));
        // The page does not even ask any more.
        Assert.DoesNotContain("/api/admin/", Requests(tab));
        // Also after signing out and in again.
        tab.Press(T("nav.logout")).Type("username", "admin").Type("password", Api.Password).Press(T("auth.login.submit"));
        Assert.Contains(T("adventures.title"), tab.Page);
        Assert.Equal("", Steps(tab));

        // Another browser, and another admin in this one.
        (await _admin.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = Api.Password })).EnsureSuccessStatusCode();
        Assert.Equal("done next open", Steps(Open(new SimulatedBrowser(_admin))));
        await AddUser("zoe");
        var zoe = (await _admin.GetFromJsonAsync<List<UserRow>>("/api/admin/users"))!.Single(u => u.Username == "zoe");
        (await _admin.PostAsJsonAsync($"/api/admin/users/{zoe.Id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();
        tab.Press(T("nav.logout")).Type("username", "zoe").Type("password", Api.Password).Press(T("auth.login.submit"));
        Assert.Equal("done next done", Steps(tab));
    }

    [Fact]
    public async Task Without_site_data_a_hidden_list_stays_hidden_while_the_page_is_open()
    {
        await SignUpAdmin();
        var tab = Open(new SimulatedBrowser(_admin) { KeepsNoSiteData = true });
        Assert.Equal("next open open", Steps(tab));

        tab.Press(T("firstSteps.hide"));
        tab.Hash = "#/account";
        tab.Hash = "#/";

        Assert.Equal("", Steps(tab));
        // Nothing can be played yet, and that is still said, with the way to change it.
        Assert.Contains(T("noProvider.text"), tab.Page);
        Assert.Equal(Providers, LinkTo(tab, T("noProvider.add")));
    }

    // ---- Everybody else

    [Fact]
    public async Task Others_never_see_the_list_and_learn_nothing_new_about_providers_and_users()
    {
        await SignUpAdmin();
        var bob = await AddUser("bob");

        var tab = Open("#/", bob);
        Assert.Equal("", Steps(tab));
        Assert.DoesNotContain(T("firstSteps.title"), tab.Page);
        Assert.Contains(T("noProvider.text"), tab.Page);
        Assert.Contains(T("noProvider.ask"), tab.Page);
        Assert.Equal("", LinkTo(tab, T("noProvider.add")));
        Assert.DoesNotContain("/api/admin/", Requests(tab));

        // What the page asks for tells a user the names of the providers, as before, and an admin's requests stay an admin's.
        await AddProvider();
        var choice = Assert.Single((await bob.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/adventures/providers"))!);
        Assert.Equal(["id", "name"], choice.EnumerateObject().Select(p => p.Name));
        foreach (var url in new[] { "/api/admin/users", "/api/admin/adventures", "/api/admin/providers" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync(url)).StatusCode);
        }

        tab.PassMinute();
        Assert.DoesNotContain(T("noProvider.text"), tab.Page);
    }

    [Fact]
    public async Task A_player_who_hosts_nothing_is_not_told_about_a_missing_provider()
    {
        await SignUpAdmin();
        var adventure = await _admin.CreateAdventureOk();
        var (bob, me) = await _app.ActiveUser(_admin, "bob");
        await SetLanguage(bob, "en");
        await AdventureApi.AddPlayer(_admin, adventure.Id, bob, me);

        var tab = Open("#/", bob);
        Assert.Contains("The Sunken Crown", tab.Page);
        Assert.DoesNotContain(T("noProvider.text"), tab.Page);
        // So the page does not ask for one either.
        Assert.DoesNotContain("/api/adventures/providers", Requests(tab));

        await bob.CreateAdventureOk("Bob's own");
        Assert.Contains(T("noProvider.ask"), Reload(tab).Page);
    }

    // ---- Where a provider is missing

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task Wherever_a_provider_is_missing_an_admin_gets_the_link_and_a_host_is_told_to_ask(string language)
    {
        await SignUpAdmin(language);
        var bob = await AddUser("bob", language);
        foreach (var (who, admin) in new[] { (_admin, true), (bob, false) })
        {
            var adventure = await who.CreateAdventureOk();
            foreach (var hash in new[] { NewAdventure, $"#/adventures/{adventure.Id}", $"#/adventures/{adventure.Id}/setup/rules" })
            {
                AssertSaysWhatToDo(Open(hash, who), admin);
            }
            // The provider was deleted while the adventure was running.
            _app.SetState(adventure.Id, "active");
            var running = Open($"#/adventures/{adventure.Id}", who);
            AssertSaysWhatToDo(running, admin);
            Assert.Contains(T("noProvider.running"), running.Page);
            Assert.DoesNotContain(T("noProvider.text"), running.Page);
        }

        await AddProvider();
        Assert.DoesNotContain(T("noProvider.text"), Open(NewAdventure, bob).Page);
    }

    private void AssertSaysWhatToDo(BrowserTab tab, bool admin)
    {
        Assert.Equal(admin ? Providers : "", LinkTo(tab, T("noProvider.add")));
        Assert.Equal(!admin, tab.Page.Contains(T("noProvider.ask"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_title_typed_before_the_provider_was_added_is_still_there()
    {
        await SignUpAdmin();
        var tab = Open(NewAdventure).Type("title", "The Sunken Crown").Press(T("noProvider.add"));
        tab.Press(T("providers.add")).Type("name", "local").Type("baseUrl", "http://127.0.0.1:9/v1").Type("narrationModel", "fake-7b").PressIn("name", T("common.save"));
        tab.Press(T("adventures.new"));
        Assert.Equal("The Sunken Crown", tab.Value("title"));
    }

    // ---- After the first provider

    [Theory]
    [InlineData("setup", "/setup/rules")]
    [InlineData("active", "/settings")]
    public async Task The_first_provider_leads_to_the_adventure_that_waits_for_one(string state, string page)
    {
        await SignUpAdmin();
        var adventure = await _admin.CreateAdventureOk();
        _app.SetState(adventure.Id, state);
        var tab = Open(Providers);

        AddInPage(tab, "local");
        Assert.Contains(T("firstSteps.savedChoose", ("title", "The Sunken Crown")), tab.Page);
        Assert.Equal($"a: {T("firstSteps.choose")}", tab.Focused);
        Assert.Equal($"#/adventures/{adventure.Id}{page}", LinkTo(tab, T("firstSteps.choose")));

        // Only the first one leads on, and the way on goes with the last provider.
        tab = Reload(tab);
        AddInPage(tab, "second");
        Assert.False(tab.Offers(T("firstSteps.choose")));
        Assert.Equal($"button: {T("providers.add")}", tab.Focused);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_first_provider_leads_to_the_start_page_when_no_step_is_next(bool hidden)
    {
        await SignUpAdmin();
        if (!hidden)
        {
            await (await AddUser("bob")).CreateAdventureOk();
        }
        var tab = Open();
        if (hidden)
        {
            tab.Press(T("firstSteps.hide"));
        }
        tab.Hash = Providers;

        AddInPage(tab, "local");
        Assert.Contains(T("firstSteps.saved"), tab.Page);
        tab.Press(T("firstSteps.toStart"));
        Assert.Equal("#/", tab.Hash);
        Assert.Equal("", Steps(tab));
    }

    [Fact]
    public async Task The_way_to_the_waiting_adventure_needs_nothing_else()
    {
        await SignUpAdmin();
        await _admin.CreateAdventureOk();
        var tab = Open(Providers);
        Fails(tab, "/api/admin/users");

        AddInPage(tab, "local");

        Assert.True(tab.Offers(T("firstSteps.choose")));
    }

    [Fact]
    public async Task The_way_on_leaves_an_admin_alone_who_has_gone_on_already()
    {
        await SignUpAdmin();
        var tab = Open(Providers);
        tab.Run("hold = 'GET /api/admin/users';");
        AddInPage(tab, "local");
        tab.Press(T("providers.add")).Type("name", "second");
        tab.Run("named('name').focus(); release();");

        Assert.True(tab.Offers(T("adventures.new")));
        Assert.Equal("name", tab.Run("return document.activeElement.attributes.name;"));
    }

    [Fact]
    public async Task The_way_on_is_not_announced_on_another_page()
    {
        await SignUpAdmin();
        var tab = Open(Providers);
        tab.Run("hold = 'GET /api/admin/users';");
        AddInPage(tab, "local");
        tab.Hash = "#/account";
        tab.Heard();

        tab.Run("release();");

        Assert.Equal("", tab.Heard());
        Assert.Equal($"h1: {T("account.title")}", tab.Focused);
    }

    [Fact]
    public async Task The_way_on_goes_when_the_provider_is_deleted_again()
    {
        await SignUpAdmin();
        var tab = Open(Providers);
        AddInPage(tab, "local");
        Assert.True(tab.Offers(T("adventures.new")));

        tab.Press(T("common.delete")).Press(T("common.confirmDelete"));

        Assert.False(tab.Offers(T("adventures.new")));
        Assert.Contains(T("providers.none"), tab.Page);
    }

    private void AddInPage(BrowserTab tab, string name) =>
        tab.Press(T("providers.add")).Type("name", name).Type("baseUrl", "http://127.0.0.1:9/v1").Type("narrationModel", "fake-7b").PressIn("name", T("common.save"));
}
