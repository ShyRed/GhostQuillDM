using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The way into a friend's adventure (#116, spec §3 and §8): the invite link through signing in, registering and waiting for an admin; asking and waiting
/// for the host; join requests that show up on the host's open page; what a player needs next; and errors at the field in the character builder.
/// The real web UI in a <see cref="BrowserTab"/> against the real server. Alice hosts, bob plays Mira, carol is new.
/// </summary>
public sealed class JoiningTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;
    private Dictionary<string, string> _texts = null!;
    private string _language = "en";

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, Sequence(Reply("The king never drowned."), Reply("The tide turns.")));
        await Speak("en");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Adventure => $"#/adventures/{_table.Id}";
    private string Waiting => $"{Adventure}/waiting";
    private string Builder => $"{Adventure}/characters/new";

    /// <summary>Sets the UI language of alice, bob and every browser opened from now on, and the texts <see cref="T"/> looks up.</summary>
    private async Task Speak(string language)
    {
        _language = language;
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        }
        _texts = (await _table.Alice.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;
    }

    private string T(string key, params (string Name, string Value)[] values) =>
        values.Aggregate(_texts[key], (text, value) => text.Replace($"{{{value.Name}}}", value.Value, StringComparison.Ordinal));

    private BrowserTab Open(string hash, HttpClient? who = null) => Open(new SimulatedBrowser(who ?? _table.Alice), hash);

    private BrowserTab Open(SimulatedBrowser browser, string hash)
    {
        browser.LocalStorage.TryAdd("gq.lang", _language);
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

    private async Task<string> Code() => (await _table.Alice.GetAdventure(_table.Id)).InviteCode!;

    /// <summary>The address of the invite link, as the host's page shows it.</summary>
    private async Task<string> Link() => $"#/join/{await Code()}";

    private async Task<List<string>> Asking() => (await _table.Alice.GetAdventure(_table.Id)).JoinRequests!.ConvertAll(r => r.Username);

    /// <summary>A new user the admin has unlocked, with the UI language of the test.</summary>
    private async Task<(HttpClient Client, Me Me)> User(string name)
    {
        var user = await _app.ActiveUser(_table.Admin, name);
        (await user.Client.PutAsJsonAsync("/api/auth/me/language", new { language = _language })).EnsureSuccessStatusCode();
        return user;
    }

    private async Task Unlock(string name)
    {
        var id = (await _table.Admin.GetFromJsonAsync<List<UserRow>>("/api/admin/users"))!.Single(u => u.Username == name).Id;
        (await _table.Admin.PostAsync($"/api/admin/users/{id}/unlock", null)).EnsureSuccessStatusCode();
    }

    /// <summary>Asks to join; <paramref name="code"/> while alice cannot be asked for it, because nobody or somebody else is signed in in her browser.</summary>
    private async Task Ask(HttpClient who, string? code = null) =>
        (await who.PostAsJsonAsync("/api/adventures/join", new { code = code ?? await Code() })).EnsureSuccessStatusCode();

    private async Task Decide(Me who, string answer) =>
        (await _table.Alice.PostAsync($"/api/adventures/{_table.Id}/join-requests/{who.Id}/{answer}", null)).EnsureSuccessStatusCode();

    private static int Requests(BrowserTab tab, string request) =>
        int.Parse(tab.Run($"return requests.filter((r) => r === '{request}').length;"), System.Globalization.CultureInfo.InvariantCulture);

    private const string AskedForTheList = "GET /api/adventures";
    private const string AskedWho = "GET /api/auth/me";

    /// <summary>The next requests like this one are answered at once, but the n-th answer arrives only with <c>late[n]()</c>.</summary>
    private static void AnswersLate(BrowserTab tab, string request, int times = 1) => tab.Run($$"""
        const real = fetch;
        let expected = {{times}};
        globalThis.late = [];
        globalThis.fetch = (url, init) => {
          if (expected === 0 || `${init?.method ?? 'GET'} ${url}` !== '{{request}}') return real(url, init);
          expected--;
          const made = real(url, init);
          return new Promise((resolve) => { late.push(() => resolve(made)); });
        };
        """);

    /// <summary>Asserts that the page <paramref name="tab"/> shows asks for the list, once in a while, and that nothing of it does after it was left.</summary>
    private static void AsksOnlyWhileItIsShown(BrowserTab tab)
    {
        var before = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(before + 1, Requests(tab, AskedForTheList));

        tab.Hash = "#/account";
        before = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(before, Requests(tab, AskedForTheList));
    }

    /// <summary>Opens the host's page with the join requests: the Players step of the setup, or the page of the adventure once it has started.</summary>
    private async Task<BrowserTab> OpenHosts(bool started)
    {
        if (!started)
        {
            return Open($"{Adventure}/setup/players");
        }
        await StartAsync();
        return Open(Adventure).Unfold(T("adventures.inviteTitle"));
    }

    private async Task StartAsync()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
    }

    // ---- The invite link

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task An_invite_link_leads_a_new_person_from_registering_to_their_character(string language)
    {
        await Speak(language);
        var host = Open($"{Adventure}/setup/players");
        var link = host.Run("return document.getElementById('app').querySelector('.invite-link').value;");
        Assert.Equal($"https://play.example/{await Link()}", link);

        // The link leads to signing in first; the way to a new account keeps it.
        var tab = Open(new SimulatedBrowser(_app.Browser()), link[link.IndexOf('#')..]);
        Assert.Contains(T("auth.invited"), tab.Page);
        tab.Press(T("auth.login.toRegister"));
        Assert.Contains(T("auth.invited"), tab.Page);
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        Assert.Contains(T("pending.invited"), tab.Page);
        Assert.Contains(T("pending.auto"), tab.Page);

        // Still waiting; then an admin unlocks the account, and the page goes on by itself.
        tab.PassSeconds();
        Assert.Contains(T("pending.title"), tab.Page);
        tab.Heard();
        await Unlock("carol");
        tab.PassSeconds();
        Assert.Equal(await Link(), tab.Hash);
        Assert.Equal(await Code(), tab.Value("code"));
        Assert.Contains(T("join.linkIntro"), tab.Page);
        Assert.Equal(T("pending.unlocked"), tab.Heard());
        Assert.Equal($"h1: {T("adventures.join")}", tab.Focused);
        // The link alone asks for nothing.
        Assert.Empty(await Asking());

        tab.Press(T("adventures.joinSubmit"));
        Assert.Equal(["carol"], await Asking());
        Assert.Equal(Waiting, tab.Hash);
        Assert.Contains(T("join.waitingFor", ("title", "The Sunken Crown"), ("host", "alice")), tab.Page);
        Assert.Equal($"h1: {T("join.waitingTitle")}", tab.Focused);

        host.PassSeconds();
        host.Press(T("adventures.approve"));
        tab.Heard();
        tab.PassSeconds();
        Assert.Equal(Builder, tab.Hash);
        Assert.Contains(T("join.letIn", ("title", "The Sunken Crown")), tab.Heard());
        tab.Type("name", "Corin").Press(T("characters.create"));
        Assert.Contains((await _table.Alice.Characters(_table.Id)), c => c is { Name: "Corin", Player.Username: "carol" });
        // The code was in no address the server saw, and nothing of it stays in the browser.
        var code = await Code();
        Assert.DoesNotContain(code, tab.Run("return requests.join(' ');"));
        Assert.DoesNotContain(tab.SessionStorage.Concat(tab.Browser.LocalStorage), kept => kept.Value.Contains(code, StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invite_link_waits_until_the_user_has_signed_in()
    {
        await User("carol");
        var tab = Open(new SimulatedBrowser(_app.Browser()), $"{await Link()}/register");

        // Also after having looked at the other form.
        tab.Press(T("auth.register.toLogin")).Type("username", "carol").Type("password", Api.Password).Press(T("auth.login.submit"));

        Assert.Equal(await Link(), tab.Hash);
        Assert.Equal(await Code(), tab.Value("code"));
        Assert.Empty(await Asking());
    }

    [Fact]
    public async Task A_waiting_user_has_the_invite_after_a_reload_and_after_signing_in_again_later_and_nobody_else_gets_it()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = Open(browser, $"{await Link()}/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        tab = Reload(tab);
        Assert.Contains(T("pending.invited"), tab.Page);
        tab.Press(T("nav.logout"));
        Assert.Equal("#/login", tab.Hash);

        // Somebody else signs in at the same browser.
        tab.Type("username", "dave").Type("password", Api.Password).Press(T("auth.login.submit"));
        Assert.Equal("#/", tab.Hash);
        Assert.Contains(T("adventures.title"), tab.Page);
        tab.Press(T("nav.logout"));
        await Unlock("carol");

        // In a tab of its own, which knows nothing of the first one.
        var later = Open(browser, "#/");
        later.Type("username", "carol").Type("password", Api.Password).Press(T("auth.login.submit"));
        Assert.Equal(await Link(), later.Hash);
        Assert.Equal(await Code(), later.Value("code"));

        // Whoever turns it down is not led there again.
        later.Press(T("common.cancel"));
        Assert.Equal("#/", later.Hash);
        later = Reload(later);
        Assert.Equal("#/", later.Hash);
        Assert.DoesNotContain(browser.LocalStorage.Keys, key => key.StartsWith("gq.invite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invite_that_has_waited_for_weeks_leads_nobody_anywhere()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = Open(browser, $"{await Link()}/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        tab.Press(T("nav.logout"));
        await Unlock("carol");

        var later = Open(browser, "#/");
        later.Run("const now = Date.now; Date.now = () => now() + 15 * 24 * 60 * 60 * 1000;");
        later.Type("username", "carol").Type("password", Api.Password).Press(T("auth.login.submit"));

        Assert.Equal("#/", later.Hash);
        Assert.DoesNotContain(browser.LocalStorage.Keys, key => key.StartsWith("gq.invite", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_site_data_the_link_still_leads_through_waiting_for_an_admin()
    {
        var tab = Open(new SimulatedBrowser(_app.Browser()) { KeepsNoSiteData = true }, $"{await Link()}/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press("Register");
        await Unlock("carol");

        tab.PassSeconds();

        Assert.Equal(await Code(), tab.Value("code"));
    }

    [Fact]
    public async Task A_sign_out_in_another_tab_takes_the_invite_from_this_one()
    {
        var (carol, _) = await User("carol");
        var browser = new SimulatedBrowser(carol);
        var tab = Open(browser, await Link());
        var other = Open(browser, "#/account");

        other.Press(T("nav.logout"));
        other.TellOtherTabs();

        Assert.Equal("#/", tab.Hash);
        Assert.DoesNotContain(T("auth.invited"), tab.Page);
    }

    [Fact]
    public async Task A_new_code_makes_the_old_link_useless_and_the_page_says_so_in_plain_words()
    {
        var old = await Link();
        var host = Open($"{Adventure}/setup/players");
        host.Press(T("adventures.regenerate"));
        Assert.Contains(T("adventures.regenerated"), host.Page);
        Assert.Equal($"https://play.example/{await Link()}", host.Run("return document.getElementById('app').querySelector('.invite-link').value;"));
        Assert.NotEqual(old, await Link());

        var (carol, _) = await User("carol");
        var tab = Open(old, carol);
        tab.Press(T("adventures.joinSubmit"));
        Assert.Contains(T("join.linkInvalid"), tab.Page);
        Assert.Equal("input: ", tab.Focused);

        // Another code can still be typed there by hand.
        tab.Type("code", "ABCD-EFGH").Press(T("adventures.joinSubmit"));
        Assert.Contains(T("error.invalid_invite_code"), tab.Page);
        tab.Type("code", (await Code()).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant()).Press(T("adventures.joinSubmit"));
        Assert.Equal(Waiting, tab.Hash);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("?fbclid=x1")]
    [InlineData("/")]
    [InlineData("?utm=a/b")]
    [InlineData("./register/")]
    public async Task What_a_chat_app_adds_to_a_link_is_no_part_of_the_code(string added)
    {
        var (carol, _) = await User("carol");

        Assert.Equal(await Code(), Open(await Link() + added, carol).Value("code"));
    }

    [Fact]
    public async Task Who_is_in_the_adventure_already_is_led_to_it()
    {
        var host = Open(await Link());
        host.Press(T("adventures.joinSubmit"));
        Assert.Contains(T("join.yours", ("title", "The Sunken Crown")), host.Page);
        Assert.Contains(T("join.yours", ("title", "The Sunken Crown")), host.Heard());
        host.Press(T("join.open"));
        Assert.Equal(Adventure, host.Hash);

        var bob = Open(await Link(), _table.Bob);
        bob.Press(T("adventures.joinSubmit"));
        Assert.Contains(T("join.already", ("title", "The Sunken Crown")), bob.Page);
        Assert.False(bob.Offers(T("characters.build")));

        // A player without a character has something to do there.
        var (carol, carolMe) = await User("carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), carolMe);
        var tab = Open(await Link(), carol);
        tab.Press(T("adventures.joinSubmit")).Press(T("characters.build"));
        Assert.Equal(Builder, tab.Hash);
    }

    [Fact]
    public async Task Who_has_asked_already_goes_on_waiting()
    {
        var (carol, _) = await User("carol");
        await Ask(carol);

        var tab = Open(await Link(), carol);
        tab.Press(T("adventures.joinSubmit"));

        Assert.Equal(Waiting, tab.Hash);
        Assert.Equal(["carol"], await Asking());
        // From the list, too.
        tab.Hash = "#/";
        tab.Press("The Sunken Crown");
        Assert.Equal(Waiting, tab.Hash);
    }

    [Fact]
    public async Task The_link_is_copied_with_the_clipboard_and_without_one()
    {
        var tab = Open("#/account");
        tab.Run("navigator.clipboard = { writeText: async (text) => { globalThis.copied = text; } };");
        tab.Hash = $"{Adventure}/setup/players";
        tab.Heard();
        tab.Press(T("invite.copyLink"));
        Assert.Equal($"https://play.example/{await Link()}", tab.Run("return copied;"));
        Assert.Equal(T("adventures.copied"), tab.Heard());

        // Over plain HTTP there is none; the browser then copies what is selected.
        tab.Run("navigator.clipboard = undefined; document.execCommand = () => { globalThis.copied = `selected ${document.selected.value}`; return true; };");
        tab.Run($"pressable('{T("invite.copyLink")}')[0].focus();");
        tab.Press(T("invite.copyLink"));
        Assert.Equal($"selected https://play.example/{await Link()}", tab.Run("return copied;"));
        Assert.Equal($"button: {T("invite.copyLink")}", tab.Focused);

        // Refused altogether: the link is selected for the host to copy.
        tab.Run("document.execCommand = () => false;");
        tab.Press(T("invite.copyLink"));
        Assert.Contains(T("kept.copyFailed"), tab.Page);
        Assert.Equal($"https://play.example/{await Link()}", tab.Run("return document.activeElement.value;"));
    }

    // ---- Requests on the host's open page

    [Fact]
    public async Task A_request_shows_up_in_the_Players_step_without_touching_the_rest()
    {
        var (carol, _) = await User("carol");
        var tab = Open($"{Adventure}/setup/players");
        Assert.Contains(T("adventures.requestsNone"), tab.Page);
        tab.Run("globalThis.kick = document.getElementById('app').querySelector('.kick-form'); pressable('Copy link')[0].focus();");
        tab.Heard();
        tab.PassSeconds();
        Assert.Equal("", tab.Heard());

        await Ask(carol);
        tab.PassSeconds();

        Assert.Contains("carol", tab.Page);
        Assert.True(tab.Offers(T("adventures.approve")));
        Assert.DoesNotContain(T("adventures.requestsNone"), tab.Page);
        Assert.Contains(T("setup.waiting"), tab.Page);
        Assert.Equal(T("setup.check.requests", ("names", "carol")), tab.Heard());
        Assert.Equal("button: Copy link", tab.Focused);
        Assert.Equal("true", tab.Run("return kick.isConnected;"));

        // Another one: the first stays the row it is, with the focus in it.
        tab.Run($"pressable('{T("adventures.approve")}')[0].focus(); globalThis.first = document.activeElement;");
        await Ask((await User("dave")).Client);
        tab.PassSeconds();
        Assert.Equal("true", tab.Run("return document.activeElement === first;"));
        Assert.Equal(T("setup.check.requests", ("names", "dave")), tab.Heard());
        tab.Press(T("adventures.approve"), 1);
        Assert.Equal(["carol"], await Asking());
        Assert.Contains(T("adventures.approved", ("name", "dave")), tab.Page);
    }

    [Theory]
    [InlineData('n', 40)] // what the host is at, below the requests
    [InlineData('o', 0)] // out of sight, and so are the requests' neighbours
    [InlineData('p', 40)] // nothing focused, but scrolled past the requests
    public async Task What_the_host_looks_at_stays_in_its_place_when_a_request_comes_in(char at, int scrolled)
    {
        var (carol, _) = await User("carol");
        var tab = Open($"{Adventure}/setup/players");
        // Each request makes the page 40 px longer below its row.
        tab.Run($$"""
            const root = document.getElementById('app');
            const card = [...root.querySelectorAll('h2')].find((h) => h.textContent === '{{T("adventures.requestsTitle")}}').parentNode;
            const below = card.nextElementSibling;
            const rows = () => card.querySelectorAll('.approve').length * 40;
            const rect = (top) => ({ top, bottom: top + 20, height: 20 });
            card.getBoundingClientRect = () => rect('{{at}}' === 'p' ? -100 : 200);
            below.getBoundingClientRect = () => rect(300 + rows() - scrollY);
            const box = below.querySelector('summary');
            box.getBoundingClientRect = () => rect(('{{at}}' === 'o' ? 5000 : 320) + rows() - scrollY);
            if ('{{at}}' !== 'p') box.focus();
            """);

        await Ask(carol);
        tab.PassSeconds();

        Assert.Equal(scrolled.ToString(System.Globalization.CultureInfo.InvariantCulture), tab.Run("return scrollY;"));
    }

    [Fact]
    public async Task A_request_shows_up_in_the_checklist_and_leaves_the_focus_in_it()
    {
        var (carol, _) = await User("carol");
        var tab = Open(Adventure);
        tab.Run("globalThis.link = [...document.getElementById('app').querySelector('.checklist').querySelectorAll('a')].at(-1); link.focus();");

        await Ask(carol);
        tab.PassSeconds();
        Assert.Contains(T("setup.check.requests", ("names", "carol")), tab.Page);
        Assert.Equal("true", tab.Run("return document.activeElement === link;"));

        // The line about the requests changes in place.
        tab.Run("globalThis.row = [...document.getElementById('app').querySelectorAll('li')].find((li) => li.textContent.includes('carol')); row.querySelector('a').focus();");
        await Ask((await User("dave")).Client);
        tab.PassSeconds();
        Assert.Contains(T("setup.check.requests", ("names", "carol, dave")), tab.Page);
        Assert.Equal("true", tab.Run("return row.contains(document.activeElement);"));
    }

    [Fact]
    public async Task A_request_that_arrives_while_the_host_is_typing_changes_nothing_they_are_at()
    {
        var (carol, _) = await User("carol");
        var tab = Open($"{Adventure}/setup/story");
        tab.Type("premise", "A caravan crosses");
        tab.Run("named('premise').focus(); globalThis.box = document.activeElement; scrollTo(0, 400);");

        await Ask(carol);
        tab.PassSeconds();

        Assert.Contains(T("setup.waiting"), tab.Page);
        Assert.Equal("true|A caravan crosses|400", tab.Run("return [document.activeElement === box, box.value, scrollY].join('|');"));
        Assert.Equal(Table.Premise, (await _table.Alice.GetAdventure(_table.Id)).Premise);
    }

    [Fact]
    public async Task A_request_shows_up_on_the_page_of_a_running_adventure_while_the_host_edits_the_bible()
    {
        var (carol, carolMe) = await User("carol");
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        var tab = Open(Adventure);
        tab.Unfold(T("bible.title")).Press(T("bible.reveal")).Press(T("common.edit"));
        tab.Type("bible", "The king never").Run("named('bible').focus(); globalThis.box = document.activeElement; scrollTo(0, 900);");
        // A question that waits for its second click.
        tab.Unfold(T("part.endTitle")).Press(T("lifecycle.finish"));

        await Ask(carol);
        tab.PassSeconds();

        Assert.Contains("carol", tab.Page);
        Assert.Equal("true|The king never|900", tab.Run("return [document.activeElement === box, box.value, scrollY].join('|');"));
        Assert.True(tab.Offers(T("lifecycle.confirmFinish")));

        // Decided on another device: it goes again.
        await Decide(carolMe, "reject");
        tab.PassSeconds();
        Assert.DoesNotContain(T("adventures.requestsTitle"), tab.Page);
        Assert.Equal("The king never", tab.Value("bible"));
    }

    [Fact]
    public async Task A_refresh_under_way_does_not_bring_back_a_request_the_host_has_just_decided_on()
    {
        var (carol, _) = await User("carol");
        var (dave, _) = await User("dave");
        await Ask(carol);
        var tab = Open($"{Adventure}/setup/players");
        await Ask(dave);
        // The answer is made before the decision and arrives after it.
        AnswersLate(tab, $"GET /api/adventures/{_table.Id}");
        tab.PassSeconds();

        tab.Press(T("adventures.reject"));
        Assert.Contains(T("adventures.rejected", ("name", "carol")), tab.Page);
        tab.Run("late[0]();");

        Assert.Equal("dave", RequestNames(tab));
        tab.PassSeconds();
        Assert.Equal("dave", RequestNames(tab));
    }

    [Fact]
    public async Task A_page_that_loaded_slowly_does_not_hide_a_request_that_a_newer_answer_brought()
    {
        await User("carol");
        var tab = Open($"{Adventure}/setup/players");
        Assert.Equal("new|new", tab.Run($$"""
            const { askAdventure } = await import('./js/join-requests.js');
            const waiting = [];
            globalThis.fetch = () => new Promise((resolve) => waiting.push((name) => resolve({ status: 200, ok: true, headers: { get: () => 'json' },
              json: async () => ({ id: {{_table.Id}}, role: 'host', joinRequests: [name] }) })));
            const older = askAdventure({{_table.Id}});
            const newer = askAdventure({{_table.Id}});
            waiting[1]('new');
            const second = await newer;
            waiting[0]('old');
            return [(await older).joinRequests[0], second.joinRequests[0]].join('|');
            """));
    }

    private static string RequestNames(BrowserTab tab) =>
        tab.Run("return [...document.getElementById('app').querySelectorAll('.approve')].map((b) => b.parentNode.parentNode.querySelector('strong').textContent).join(', ');");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_hosts_page_stops_asking_when_it_is_left_also_after_a_host_action(bool started)
    {
        var tab = await OpenHosts(started);
        tab.Press(T("adventures.regenerate"));
        Assert.Contains(T("adventures.regenerated"), tab.Page);

        AsksOnlyWhileItIsShown(tab);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task Two_quick_decisions_leave_one_page_without_either_request(int first, int second)
    {
        await Ask((await User("carol")).Client);
        await Ask((await User("dave")).Client);
        var tab = await OpenHosts(started: true);
        // The page the first one leads to is not there yet when the second one is made.
        AnswersLate(tab, $"GET /api/adventures/{_table.Id}/characters", times: 2);
        tab.Press(T("adventures.approve"));
        tab.Press(T("adventures.approve"), 1);
        Assert.Empty(await Asking());

        tab.Run($"late[{first}]();");
        tab.Run($"late[{second}]();");

        Assert.Equal("", RequestNames(tab));
        Assert.Contains(T("adventures.approved", ("name", "dave")), tab.Page);
        AsksOnlyWhileItIsShown(tab);
    }

    [Fact]
    public async Task The_page_that_stands_there_once_the_setup_is_over_shows_new_requests_and_stops_asking_when_it_is_left()
    {
        var tab = await OpenHosts(started: false);
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        AnswersLate(tab, $"GET /api/adventures/{_table.Id}/characters", times: 2);
        tab.Press(T("adventures.regenerate")).Press(T("adventures.regenerate"));
        tab.Run("late[0]();");
        tab.Run("late[1]();");
        Assert.True(tab.Offers(T("lifecycle.pause")));

        await Ask((await User("carol")).Client);
        tab.PassSeconds();

        Assert.Equal("carol", RequestNames(tab));
        AsksOnlyWhileItIsShown(tab);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_page_that_was_slow_to_load_has_the_request_that_came_in_meanwhile(bool started)
    {
        await Ask((await User("carol")).Client);
        var (dave, _) = await User("dave");
        var tab = await OpenHosts(started);
        AnswersLate(tab, $"GET /api/adventures/{_table.Id}/characters");
        tab.Press(T("adventures.reject"));
        await Ask(dave);
        tab.PassSeconds();
        Assert.Contains(T("setup.check.requests", ("names", "dave")), tab.Heard());

        tab.Run("late[0]();");

        Assert.Contains(T("adventures.rejected", ("name", "carol")), tab.Page);
        Assert.Equal("dave", RequestNames(tab));
        tab.Heard();
        tab.PassSeconds();
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task A_step_that_is_saved_keeps_the_request_that_came_in_meanwhile()
    {
        var (carol, _) = await User("carol");
        var tab = Open($"{Adventure}/setup/rules");
        tab.Press(T("setup.attributesChange"));
        tab.Run("const [first] = document.getElementById('app').querySelectorAll('[name=\"attribute\"]'); first.value = 'Might'; first.dispatch('input');");
        AnswersLate(tab, $"PATCH /api/adventures/{_table.Id}");
        tab.Press(T("setup.attributesApply"));
        await Ask(carol);
        tab.PassSeconds();
        Assert.Contains(T("setup.waiting"), tab.Page);
        tab.Heard();

        tab.Run("late[0]();");

        Assert.Contains("Might", tab.Page);
        Assert.Contains(T("setup.waiting"), tab.Page);
        tab.Heard();
        tab.PassSeconds();
        Assert.Equal("", tab.Heard());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_place_that_becomes_free_lets_the_host_approve(bool started)
    {
        await Ask((await User("carol")).Client);
        var max = (await _table.Alice.GetAdventure(_table.Id)).MaxPlayers;
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { maxPlayers = new { from = max, to = 1 } })).EnsureSuccessStatusCode();
        var tab = await OpenHosts(started);
        // Only the setup can still raise max players.
        var full = T(started ? "adventures.fullRunning" : "adventures.fullHint");
        Assert.Contains(full, tab.Page);
        Assert.DoesNotContain(T(started ? "adventures.fullHint" : "adventures.fullRunning"), tab.Page);
        Assert.False(tab.Offers(T("adventures.approve")));

        (await _table.Bob.PostAsync($"/api/adventures/{_table.Id}/leave", null)).EnsureSuccessStatusCode();
        tab.PassSeconds();

        Assert.True(tab.Offers(T("adventures.approve")));
        Assert.DoesNotContain(full, tab.Page);
        // Then the page knows it, and asks for the list only.
        var asked = Requests(tab, $"GET /api/adventures/{_table.Id}");
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, $"GET /api/adventures/{_table.Id}"));
    }

    [Theory]
    [InlineData(1, ".one")]
    [InlineData(2, "")]
    public async Task At_the_servers_limit_the_setup_does_not_tell_the_host_to_raise_max_players(int ceiling, string form)
    {
        if (ceiling == 2)
        {
            var (dave, daveMe) = await User("dave");
            await Ask(dave);
            await Decide(daveMe, "approve");
        }
        await Ask((await User("carol")).Client);
        var max = (await _table.Alice.GetAdventure(_table.Id)).MaxPlayers;
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { maxPlayers = new { from = max, to = ceiling } })).EnsureSuccessStatusCode();
        (await _table.Admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = ceiling })).EnsureSuccessStatusCode();

        var tab = Open($"{Adventure}/setup/players");

        Assert.Contains(T($"adventures.fullAtCeiling{form}", ("max", $"{ceiling}")), tab.Page);
        Assert.Contains(T($"characters.hostFullAtCeiling{form}", ("max", $"{ceiling}")), tab.Page);
        Assert.DoesNotContain(T("adventures.fullHint"), tab.Page);
        Assert.DoesNotContain(T("characters.hostFullHint"), tab.Page);
    }

    [Fact]
    public async Task What_a_full_adventure_says_follows_its_state_on_an_open_page()
    {
        await Ask((await User("carol")).Client);
        var max = (await _table.Alice.GetAdventure(_table.Id)).MaxPlayers;
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { maxPlayers = new { from = max, to = 1 } })).EnsureSuccessStatusCode();
        var setup = Open($"{Adventure}/setup/players");
        Assert.Contains(T("adventures.fullHint"), setup.Page);
        Assert.Contains(T("characters.hostFullHint"), setup.Page);

        // Started elsewhere.
        await StartAsync();
        setup.PassSeconds();

        Assert.Contains(T("adventures.fullRunning"), setup.Page);
        Assert.Contains(T("characters.hostFullLaterHint"), setup.Page);
        Assert.DoesNotContain(T("adventures.fullHint"), setup.Page);
        Assert.DoesNotContain(T("characters.hostFullHint"), setup.Page);

        // An opening that failed takes the adventure back to its setup.
        var running = Open(Adventure);
        Assert.Contains(T("adventures.fullRunning"), running.Page);
        _app.Execute("UPDATE adventures SET state = 'setup' WHERE id = $id", _table.Id);
        running.PassSeconds();

        Assert.Contains(T("adventures.fullHint"), running.Page);
        Assert.DoesNotContain(T("adventures.fullRunning"), running.Page);
        // Then the page knows it, and does not ask again.
        var asked = Requests(running, $"GET /api/adventures/{_table.Id}");
        running.PassSeconds();
        Assert.Equal(asked, Requests(running, $"GET /api/adventures/{_table.Id}"));
    }

    [Fact]
    public async Task When_the_last_place_is_taken_elsewhere_the_focus_on_the_way_to_the_hosts_character_goes_to_its_heading()
    {
        var max = (await _table.Alice.GetAdventure(_table.Id)).MaxPlayers;
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { maxPlayers = new { from = max, to = 2 } })).EnsureSuccessStatusCode();
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open($"{Adventure}/setup/players");
        tab.Run($"pressable('{T("characters.build")}')[0].focus();");
        Assert.Equal($"a: {T("characters.build")}", tab.Focused);
        // A browser takes the focus from what is hidden only later.
        tab.Run("let at = document.activeElement; Object.defineProperty(document, 'activeElement', { get: () => (at?.isConnected ? at : null), set: (node) => { at = node; } });");

        await Decide(carolMe, "approve");
        tab.PassSeconds();

        Assert.False(tab.Offers(T("characters.build")));
        Assert.Equal($"h2: {T("characters.title")}", tab.Focused);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_setup_speaks_of_one_character_or_player_as_one(string language)
    {
        await Speak(language);
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        await Decide(carolMe, "approve");
        var tab = Open($"{Adventure}/setup/rules");
        tab.Press(T("setup.attributesChange"));
        Assert.Contains(T("setup.attributesWarn.one", ("names", "Mira")), tab.Page);
        tab.Run("const [first] = document.getElementById('app').querySelectorAll('[name=\"attribute\"]'); first.value = 'Might'; first.dispatch('input');");
        Assert.Contains(T("setup.attributesOutdated.one", ("names", "Mira")), tab.Press(T("setup.attributesApply")).Page);

        var start = Open($"{Adventure}/setup/start");

        Assert.Contains(T("setup.check.outdatedHint.one"), start.Page);
        Assert.Contains(T("setup.check.buildingHint.one"), start.Page);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_request_the_host_is_at_goes_the_focus_goes_to_the_heading(bool started)
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = await OpenHosts(started);
        tab.Run($"pressable('{T("adventures.approve")}')[0].focus();");

        await Decide(carolMe, "reject");
        tab.PassSeconds();

        // On the page of a running adventure the card goes with its last request.
        Assert.Equal(started ? "h1: The Sunken Crown" : $"h2: {T("adventures.requestsTitle")}", tab.Focused);
    }

    [Fact]
    public async Task When_the_checklists_line_the_host_is_at_goes_the_focus_goes_to_the_heading()
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open(Adventure);
        tab.Run("[...document.getElementById('app').querySelectorAll('li')].find((li) => li.textContent.includes('carol')).querySelector('a').focus();");

        await Decide(carolMe, "reject");
        tab.PassSeconds();

        Assert.Equal($"h1: {T("setup.startTitle")}", tab.Focused);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task When_the_hosts_session_has_ended_the_page_says_so_keeps_what_they_typed_and_stops_asking(bool started)
    {
        var tab = await OpenHosts(started);
        var typed = started ? "bible" : "premise";
        if (started)
        {
            tab.Unfold(T("bible.title")).Press(T("bible.reveal")).Press(T("common.edit"));
        }
        else
        {
            tab.Hash = $"{Adventure}/setup/story";
        }
        tab.Type(typed, "A caravan crosses");
        // A lost connection is no reason to stop.
        tab.Run("offline = true;");
        tab.PassSeconds();
        tab.Run("offline = false;");
        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);

        (await _table.Alice.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        tab.PassSeconds();

        Assert.Contains(T("error.unauthorized"), tab.Page);
        Assert.Equal("A caravan crosses", tab.Value(typed));
        var asked = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, AskedForTheList));
    }

    // ---- Signed in again in another tab (#120)

    /// <summary>The host's page with unsaved text in it, the cursor there and the page scrolled, after the session has ended and the page has said so.</summary>
    private async Task<BrowserTab> OpenHostsWithoutSession(SimulatedBrowser browser, bool started)
    {
        if (started)
        {
            await StartAsync();
        }
        var tab = Open(browser, started ? Adventure : $"{Adventure}/setup/story");
        if (started)
        {
            tab.Unfold(T("bible.title")).Press(T("bible.reveal")).Press(T("common.edit"));
        }
        tab.Type(started ? "bible" : "premise", "A caravan crosses");
        tab.Run($"named('{(started ? "bible" : "premise")}').focus(); globalThis.box = document.activeElement; scrollTo(0, 400);");
        // As in a browser, a field that goes away with the cursor in it says that it was changed.
        tab.Run("const app = document.getElementById('app'); const put = app.replaceChildren; app.replaceChildren = function (...nodes) { if (this.contains(box)) box.dispatch('change'); put.apply(this, nodes); };");
        await EndSession(_table.Alice);
        tab.PassSeconds();
        Assert.Contains(T("error.unauthorized"), tab.Page);
        return tab;
    }

    /// <summary>The session behind the browser's cookie is over, without anybody having signed out in one of its tabs.</summary>
    private static async Task EndSession(HttpClient who) => (await who.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();

    /// <summary>Signs in in a new tab of the same browser, which tells the others.</summary>
    private void SignInInAnotherTab(SimulatedBrowser browser, string name)
    {
        var other = Open(browser, "#/");
        other.Type("username", name).Type("password", Api.Password).Press(T("auth.login.submit"));
        other.TellOtherTabs();
    }

    /// <summary>Asserts that nothing the host was at has changed.</summary>
    private static void KeepsWhatTheHostIsAt(BrowserTab tab) =>
        Assert.Equal("true|A caravan crosses|400", tab.Run("return [document.activeElement === box, box.value, scrollY].join('|');"));

    /// <summary>Asserts that carol's and then dave's request show up by themselves.</summary>
    private async Task ShowsNewRequests(BrowserTab tab)
    {
        foreach (var name in new[] { "carol", "dave" })
        {
            tab.Heard();
            await Ask((await User(name)).Client);
            tab.PassSeconds();
            Assert.Equal(T("setup.check.requests", ("names", name)), tab.Heard());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Once_the_host_is_signed_in_again_in_another_tab_requests_appear_by_themselves_again(bool started)
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = await OpenHostsWithoutSession(browser, started);

        SignInInAnotherTab(browser, "alice");

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
        Assert.Contains(started ? "dave" : T("setup.waiting"), tab.Page);
        KeepsWhatTheHostIsAt(tab);
        AsksOnlyWhileItIsShown(tab);
    }

    [Fact]
    public async Task A_request_from_the_time_without_a_session_is_there_at_once()
    {
        var code = await Code();
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = await OpenHostsWithoutSession(browser, started: true);
        await Ask((await User("carol")).Client, code);

        SignInInAnotherTab(browser, "alice");

        Assert.Equal("carol", RequestNames(tab));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Without_site_data_the_hosts_page_goes_on_when_the_host_comes_back_to_it(bool started)
    {
        var browser = new SimulatedBrowser(_table.Alice) { KeepsNoSiteData = true };
        var tab = await OpenHostsWithoutSession(browser, started);

        // Still signed out: one question each time, nothing else, and the page stays as it is.
        tab.Run("requests.length = 0;");
        tab.PassSeconds();
        Assert.Equal("", tab.Run("return requests.join(', ');"));
        tab.Show(false);
        Assert.Equal("", tab.Run("return requests.join(', ');"));
        tab.Show(true);
        Assert.Equal("GET /api/auth/me", tab.Run("return requests.join(', ');"));
        Assert.Contains(T("error.unauthorized"), tab.Page);
        KeepsWhatTheHostIsAt(tab);

        SignInInAnotherTab(browser, "alice");
        Assert.Contains(T("error.unauthorized"), tab.Page);
        // Coming back fires both: one question.
        tab.Run("requests.length = 0; fire('focus'); show(true);");
        Assert.Equal(1, Requests(tab, AskedWho));

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
        KeepsWhatTheHostIsAt(tab);
        AsksOnlyWhileItIsShown(tab);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_action_that_works_again_makes_the_page_look_for_requests_again(bool started)
    {
        var tab = await OpenHosts(started);
        await EndSession(_table.Alice);
        tab.PassSeconds();
        // Refused in its own words, which go too.
        tab.Press(T("adventures.regenerate"));
        Assert.Contains(T("error.unauthorized"), tab.Page);
        (await _table.Alice.Login("alice")).EnsureSuccessStatusCode();

        tab.Press(T("adventures.regenerate"));

        Assert.Contains(T("adventures.regenerated"), tab.Page);
        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
        Assert.Equal("carol, dave", RequestNames(tab));
        AsksOnlyWhileItIsShown(tab);
    }

    [Fact]
    public async Task What_a_refused_host_action_said_about_the_session_goes_once_the_host_is_signed_in_again()
    {
        var tab = await OpenHosts(started: true);
        await EndSession(_table.Alice);
        tab.PassSeconds();
        tab.Press(T("adventures.regenerate"));
        Assert.Contains(T("error.unauthorized"), tab.Page);

        SignInInAnotherTab(tab.Browser, "alice");

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Another_user_who_signs_in_in_another_tab_gets_nothing_of_the_hosts_page(bool started, bool noSiteData)
    {
        await User("dave");
        var code = await Code();
        var browser = new SimulatedBrowser(_table.Alice) { KeepsNoSiteData = noSiteData };
        var tab = await OpenHostsWithoutSession(browser, started);

        SignInInAnotherTab(browser, "dave");
        if (noSiteData)
        {
            tab.Show(true);
        }

        Assert.DoesNotContain("The Sunken Crown", tab.Page);
        Assert.Equal("true", tab.Run("return !box.isConnected;"));
        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await Ask((await User("carol")).Client, code);
        tab.Run("requests.length = 0;");
        tab.PassSeconds();
        tab.Show(true);
        Assert.Equal("", tab.Run("return requests.join(', ');"));
        Assert.DoesNotContain("carol", tab.Page);
        // What the host typed is not there for them either, in the tab's storage or, without site data, in its memory.
        Assert.DoesNotContain(tab.SessionStorage, kept => kept.Value.Contains("caravan", StringComparison.Ordinal));
        Assert.False(tab.WarnsOnClosing);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task What_a_host_action_said_before_the_page_noticed_goes_once_the_host_is_signed_in_again(bool started, bool noSiteData)
    {
        if (started)
        {
            await StartAsync();
        }
        var browser = new SimulatedBrowser(_table.Alice) { KeepsNoSiteData = noSiteData };
        var tab = Open(browser, started ? $"{Adventure}/invite" : $"{Adventure}/setup/players");
        await EndSession(_table.Alice);
        tab.Press(T("adventures.regenerate"));
        Assert.Contains(T("error.unauthorized"), tab.Page);

        SignInInAnotherTab(browser, "alice");
        if (noSiteData)
        {
            // Nobody has told the page; its next check does.
            tab.PassSeconds();
        }

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
        AsksOnlyWhileItIsShown(tab);
    }

    [Fact]
    public async Task A_check_from_before_the_sign_in_that_is_refused_after_it_does_not_stop_the_page()
    {
        var tab = await OpenHosts(started: true);
        await EndSession(_table.Alice);
        AnswersLate(tab, AskedForTheList);
        tab.PassSeconds();

        SignInInAnotherTab(tab.Browser, "alice");
        tab.Run("late[0]();");

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
        AsksOnlyWhileItIsShown(tab);
    }

    [Fact]
    public async Task After_a_password_reset_the_page_goes_on_once_the_host_has_a_new_password()
    {
        var tab = await OpenHosts(started: true);
        var reset = await _table.Admin.PostAsync($"/api/admin/users/{_table.AliceMe.Id}/reset-password", null);
        var temporary = (await reset.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TempPassword>())!.TemporaryPassword;
        tab.PassSeconds();
        Assert.Contains(T("error.unauthorized"), tab.Page);

        // The temporary password alone does not let the host in.
        var other = Open(tab.Browser, "#/");
        other.Type("username", "alice").Type("password", temporary).Press(T("auth.login.submit"));
        tab.Run("requests.length = 0;");
        other.TellOtherTabs();
        Assert.Contains(T("error.unauthorized"), tab.Page);
        Assert.Equal("GET /api/auth/me", tab.Run("return requests.join(', ');"));

        other.Run($$"""
            const [current, next, repeat] = document.getElementById('app').querySelectorAll('input');
            current.value = '{{temporary}}'; next.value = 'another-password-1'; repeat.value = 'another-password-1';
            """);
        other.Press(T("common.save"));
        other.TellOtherTabs();

        Assert.DoesNotContain(T("error.unauthorized"), tab.Page);
        await ShowsNewRequests(tab);
    }

    [Fact]
    public async Task Only_the_newest_answer_about_who_is_signed_in_counts_when_the_user_changes()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, "#/account");
        var other = Open(browser, "#/account");

        // Asked while nobody is signed in, answered after dave is.
        AnswersLate(tab, AskedWho);
        other.Press(T("nav.logout")).TellOtherTabs();
        // Until then nothing of the first user is there.
        Assert.Equal("", tab.Page);
        other.Type("username", "dave").Type("password", Api.Password).Press(T("auth.login.submit"));
        other.TellOtherTabs();
        tab.Run("late[0]();");

        Assert.Contains(T("account.title"), tab.Page);
        Assert.Equal(T("home.title", ("name", "dave")), Greeting(tab));
    }

    [Fact]
    public async Task An_answer_from_before_another_user_signed_in_signs_nobody_in_and_leaves_their_drafts_alone()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = Open(browser, "#/login");
        var other = Open(browser, "#/login");
        AnswersLate(tab, AskedWho, times: 9);
        other.Type("username", "alice").Type("password", Api.Password).Press(T("auth.login.submit"));
        other.TellOtherTabs();
        other.Press(T("nav.logout")).TellOtherTabs();
        other.Type("username", "dave").Type("password", Api.Password).Press(T("auth.login.submit"));
        other.TellOtherTabs();
        other.Hash = "#/adventures/new";
        other.Type("title", "Dave's own");

        // The first answer still says alice.
        tab.Run("late[0]();");
        tab.TellOtherTabs();

        Assert.Contains(T("auth.login.title"), tab.Page);
        Assert.Equal("Dave's own", other.Value("title"));
        Assert.Contains(other.SessionStorage, kept => kept.Value.Contains("Dave's own", StringComparison.Ordinal));
        tab.Run("late.slice(1).forEach((answer) => answer());");
        Assert.Equal(T("home.title", ("name", "dave")), Greeting(tab));
    }

    [Fact]
    public void When_a_sign_in_that_did_not_last_overtakes_a_sign_out_the_sign_in_form_still_comes()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, "#/account");
        var other = Open(browser, "#/account");
        AnswersLate(tab, AskedWho, times: 2);
        other.Press(T("nav.logout")).TellOtherTabs();
        Assert.Equal("", tab.Page);
        // Somebody signed in, but is gone again before the server has answered.
        tab.Run("fire('storage', { key: 'gq.signed-in', newValue: 'now' });");

        tab.Run("late[1]();");
        tab.Run("late[0]();");

        Assert.Contains(T("auth.login.title"), tab.Page);
        Assert.Equal("username", tab.Run("return document.activeElement.attributes.name;"));
    }

    [Fact]
    public void A_page_that_was_still_loading_when_its_user_signed_out_elsewhere_never_appears()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, "#/account");
        var other = Open(browser, "#/account");
        AnswersLate(tab, $"GET /api/adventures/{_table.Id}/codex");
        tab.Hash = $"{Adventure}/codex";
        tab.Run("hold = 'GET /api/auth/me';");
        other.Press(T("nav.logout")).TellOtherTabs();
        Assert.Equal("", tab.Page);

        tab.Run("late[0]();");

        Assert.Equal("", tab.Page);
        Assert.Equal("GhostQuillDM", tab.Run("return document.title;"));
        tab.Run("release();");
        Assert.Contains(T("auth.login.title"), tab.Page);
    }

    [Fact]
    public void An_answer_from_before_the_user_signed_out_here_does_not_sign_them_in_again()
    {
        var tab = Open("#/account");
        AnswersLate(tab, AskedWho);
        tab.Run("fire('storage', { key: 'gq.signed-in', newValue: 'now' });");
        tab.Press(T("nav.logout"));
        tab.Run("requests.length = 0;");

        tab.Run("late[0]();");

        // Not even until the server refuses what their page would ask for.
        Assert.Equal("", tab.Run("return requests.join(', ');"));
        Assert.Equal("#/login", tab.Hash);
        Assert.Contains(T("auth.login.title"), tab.Page);
    }

    [Fact]
    public void An_answer_from_before_the_user_signed_in_here_does_not_send_them_back_to_the_form()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = Open(browser, "#/account");
        var other = Open(browser, "#/account");
        AnswersLate(tab, AskedWho);
        other.Press(T("nav.logout")).TellOtherTabs();
        // The server takes its time to say that nobody is signed in; the user does not wait for it.
        tab.Hash = "#/login";
        tab.Type("username", "alice").Type("password", Api.Password).Press(T("auth.login.submit"));
        Assert.Contains(T("adventures.title"), tab.Page);

        tab.Run("late[0]();");

        Assert.Contains(T("adventures.title"), tab.Page);
        Assert.True(tab.Offers(T("nav.logout")));
    }

    [Fact]
    public void A_start_page_that_is_still_loading_when_the_user_signs_out_asks_for_nothing_any_more()
    {
        var tab = Open("#/account");
        AnswersLate(tab, AskedForTheList);
        tab.Hash = "#/";
        tab.Press(T("nav.logout"));

        tab.Run("late[0]();");
        tab.Run("requests.length = 0;");
        tab.PassMinute();

        Assert.Contains(T("auth.login.title"), tab.Page);
        Assert.Equal("", tab.Run("return requests.join(', ');"));
    }

    /// <summary>What the adventure list says to the user it is for.</summary>
    private static string Greeting(BrowserTab tab)
    {
        tab.Hash = "#/";
        return tab.Run("return document.getElementById('app').querySelector('.page-head').querySelector('p').textContent;");
    }

    [Fact]
    public async Task Without_site_data_the_page_finds_out_by_the_list_that_another_user_is_there()
    {
        await User("dave");
        var browser = new SimulatedBrowser(_table.Alice) { KeepsNoSiteData = true };
        var tab = Open(browser, $"{Adventure}/setup/story");
        tab.Type("premise", "A caravan crosses");
        await EndSession(_table.Alice);
        SignInInAnotherTab(browser, "dave");

        tab.PassSeconds();

        Assert.DoesNotContain("The Sunken Crown", tab.Page);
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public async Task An_adventure_that_was_deleted_elsewhere_makes_the_page_ask_once_who_is_signed_in()
    {
        var tab = await OpenHosts(started: true);
        (await _table.Alice.DeleteAsync($"/api/adventures/{_table.Id}")).EnsureSuccessStatusCode();

        tab.Run("requests.length = 0;");
        tab.PassSeconds().PassSeconds().PassSeconds();

        Assert.Equal(1, Requests(tab, AskedWho));
        Assert.Equal(4, Requests(tab, AskedForTheList));
    }

    [Fact]
    public async Task A_user_who_was_given_the_id_of_a_deleted_one_is_another_user()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = await OpenHostsWithoutSession(browser, started: false);
        tab.Run($$"""
            const real = fetch;
            globalThis.fetch = async (url, init) => (url === '/api/auth/me'
              ? { status: 200, ok: true, headers: { get: () => 'json' }, json: async () => ({ id: {{_table.AliceMe.Id}}, username: 'alicia', status: 'active', uiLanguage: 'en' }) }
              : real(url, init));
            """);

        tab.Show(true);

        Assert.Equal("true", tab.Run("return !box.isConnected;"));
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public async Task Notifications_go_on_with_the_hosts_page()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        browser.LocalStorage[$"gq.notifications.{_table.AliceMe.Id}"] = "on";
        await StartAsync();
        var tab = new BrowserTab(browser, Adventure, before: "globalThis.Notification = class { static permission = 'granted'; };");
        _tabs.Add(tab);
        var asked = Requests(tab, AskedForTheList);
        tab.PassMinute();
        Assert.Equal(asked + 1, Requests(tab, AskedForTheList));
        await EndSession(_table.Alice);
        tab.PassSeconds().PassMinute();
        asked = Requests(tab, AskedForTheList);
        tab.PassMinute();
        Assert.Equal(asked, Requests(tab, AskedForTheList));

        SignInInAnotherTab(browser, "alice");

        asked = Requests(tab, AskedForTheList);
        tab.PassMinute();
        Assert.Equal(asked + 1, Requests(tab, AskedForTheList));
    }

    [Fact]
    public async Task A_page_that_was_left_without_a_session_does_not_come_back_to_life()
    {
        var browser = new SimulatedBrowser(_table.Alice);
        var tab = await OpenHostsWithoutSession(browser, started: true);
        tab.Hash = "#/account";
        SignInInAnotherTab(browser, "alice");
        Assert.Contains(T("account.title"), tab.Page);

        tab.Run("requests.length = 0;");
        tab.PassSeconds();
        tab.Show(true);

        Assert.Equal("", tab.Run("return requests.join(', ');"));
    }

    [Fact]
    public async Task A_player_who_waits_for_the_host_goes_on_waiting_once_they_are_signed_in_again_in_another_tab()
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var browser = new SimulatedBrowser(carol);
        var tab = Open(browser, Waiting);
        await EndSession(carol);
        tab.PassSeconds();
        Assert.Contains(T("auth.login.title"), tab.Page);

        SignInInAnotherTab(browser, "carol");

        Assert.Equal(Waiting, tab.Hash);
        Assert.Contains(T("join.waitingTitle"), tab.Page);
        await Decide(carolMe, "approve");
        tab.PassSeconds();
        Assert.Equal(Builder, tab.Hash);
    }

    [Fact]
    public async Task A_user_who_waits_for_an_admin_goes_on_waiting_once_they_are_signed_in_again_in_another_tab()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = Open(browser, "#/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        await EndSession(browser.Client);
        tab.PassSeconds();
        Assert.Contains(T("auth.login.title"), tab.Page);

        SignInInAnotherTab(browser, "carol");

        Assert.Contains(T("pending.title"), tab.Page);
        await Unlock("carol");
        tab.PassSeconds();
        Assert.Contains(T("adventures.title"), tab.Page);
    }

    // ---- Waiting for the host

    [Fact]
    public async Task A_rejection_is_said_in_plain_words_and_ends_the_waiting()
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open("#/", carol);
        tab.Press("The Sunken Crown");
        tab.Heard();

        await Decide(carolMe, "reject");
        tab.PassSeconds();

        Assert.Contains(T("join.declined", ("title", "The Sunken Crown")), tab.Page);
        Assert.Equal(T("join.declined", ("title", "The Sunken Crown")), tab.Heard());
        Assert.Equal($"h1: {T("join.overTitle")}", tab.Focused);
        var asked = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, AskedForTheList));
        // They may ask again.
        tab.Press(T("adventures.join"));
        Assert.Equal("#/join", tab.Hash);
    }

    [Fact]
    public async Task The_waiting_page_of_an_adventure_tells_an_outsider_nothing_not_even_that_it_exists()
    {
        var (carol, _) = await User("carol");

        var there = Open(Waiting, carol).Page;
        var nowhere = Open("#/adventures/4711/waiting", carol).Page;

        Assert.Contains(T("join.notWaiting"), there);
        Assert.Equal(nowhere, there);
        Assert.Equal(T("join.notWaiting"), Open(Waiting, carol).Heard());
    }

    [Fact]
    public async Task That_a_player_was_let_in_is_not_told_to_the_next_user_of_the_browser()
    {
        await User("dave");
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var browser = new SimulatedBrowser(carol);
        var tab = Open(browser, Waiting);
        await Decide(carolMe, "approve");
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}';");
        tab.PassSeconds();
        Assert.Equal(Builder, tab.Hash);

        Open(browser, "#/").Press(T("nav.logout"));
        SignInInAnotherTab(browser, "dave");
        tab.Run("release();");

        Assert.Contains(T("page.error"), tab.Page);
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task A_full_adventure_is_said_while_asking_and_while_waiting()
    {
        var (carol, _) = await User("carol");
        var (dave, _) = await User("dave");
        await Ask(carol);
        var tab = Open(Waiting, carol);
        Assert.DoesNotContain("full", tab.Page);

        await _table.Alice.ConfigureOk(_table.Id, maxPlayers: 1);
        tab.PassSeconds();
        Assert.Contains(T("join.full.one", ("count", "1"), ("max", "1")), tab.Page);

        var late = Open(await Link(), dave);
        late.Press(T("adventures.joinSubmit"));
        Assert.Contains(T("error.adventure_full"), late.Page);
    }

    [Fact]
    public async Task Waiting_pauses_in_a_hidden_tab_survives_a_lost_connection_and_ends_with_the_page()
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open(Waiting, carol);
        var asked = Requests(tab, AskedForTheList);

        tab.Show(false);
        tab.PassSeconds().PassMinute();
        Assert.Equal(asked, Requests(tab, AskedForTheList));

        // At once when it is seen again.
        tab.Show(true);
        Assert.Equal(asked + 1, Requests(tab, AskedForTheList));

        tab.Run("offline = true;");
        tab.PassSeconds();
        Assert.Contains(T("waiting.offline"), tab.Page);
        await Decide(carolMe, "approve");
        tab.Run("offline = false; fire('online');");
        Assert.Equal(Builder, tab.Hash);

        asked = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, AskedForTheList));
    }

    [Fact]
    public async Task A_session_that_ends_while_waiting_leads_to_the_sign_in_and_ends_the_asking()
    {
        var (carol, _) = await User("carol");
        await Ask(carol);
        var tab = Open(Waiting, carol);

        (await carol.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
        tab.PassSeconds();

        Assert.Contains(T("auth.login.title"), tab.Page);
        Assert.Equal("true", tab.Run("return document.activeElement === named('username');"));
        var asked = Requests(tab, AskedForTheList);
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, AskedForTheList));
    }

    [Fact]
    public async Task Nobody_is_sent_away_from_a_page_they_went_to_themselves()
    {
        var (carol, carolMe) = await User("carol");
        var tab = Open(await Link(), carol);

        // The request to join is answered after they have gone on.
        AnswersLate(tab, "POST /api/adventures/join");
        tab.Press(T("adventures.joinSubmit"));
        tab.Hash = "#/account";
        tab.Run("late[0]();");
        Assert.Equal("#/account", tab.Hash);
        Assert.Equal(["carol"], await Asking());

        // And so is what the waiting page asks for first.
        await Decide(carolMe, "approve");
        AnswersLate(tab, AskedForTheList);
        tab.Hash = Waiting;
        tab.Hash = "#/account";
        tab.Run("late[0]();");
        Assert.Equal("#/account", tab.Hash);
        Assert.Contains(T("account.title"), tab.Page);
    }

    [Fact]
    public async Task A_check_that_never_ends_does_not_end_the_checking()
    {
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open(Waiting, carol);
        tab.Run($"hold = '{AskedForTheList}';");
        tab.PassSeconds();
        await Decide(carolMe, "approve");
        tab.PassSeconds();
        Assert.Equal(Waiting, tab.Hash);

        tab.Run("const now = Date.now; Date.now = () => now() + 31000;");
        tab.PassSeconds();

        Assert.Equal(Builder, tab.Hash);
    }

    [Fact]
    public async Task An_account_waits_for_the_admin_through_a_lost_connection_and_can_check_at_once()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        var tab = Open(browser, "#/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        Assert.DoesNotContain(T("pending.invited"), tab.Page);
        tab.Press(T("pending.check"));
        Assert.Contains(T("pending.still"), tab.Page);
        tab.Run("offline = true;");
        tab.PassSeconds();
        Assert.Contains(T("waiting.offline"), tab.Page);
        tab.Run("offline = false;");
        tab.PassSeconds();
        Assert.DoesNotContain(T("waiting.offline"), tab.Page);

        await Unlock("carol");
        tab.Press(T("pending.check"));

        Assert.Contains(T("adventures.title"), tab.Page);
        var asked = Requests(tab, "GET /api/auth/me");
        tab.PassSeconds();
        Assert.Equal(asked, Requests(tab, "GET /api/auth/me"));
    }

    [Fact]
    public async Task The_page_of_an_account_the_admin_has_deleted_goes_to_the_sign_in()
    {
        var tab = Open(new SimulatedBrowser(_app.Browser()), "#/register");
        tab.Type("username", "carol").Type("password", Api.Password).Press(T("auth.register.submit"));
        var id = (await _table.Admin.GetFromJsonAsync<List<UserRow>>("/api/admin/users"))!.Single(u => u.Username == "carol").Id;
        (await _table.Admin.DeleteAsync($"/api/admin/users/{id}")).EnsureSuccessStatusCode();

        tab.PassSeconds();

        Assert.Contains(T("auth.login.title"), tab.Page);
        Assert.Equal("true", tab.Run("return document.activeElement === named('username');"));
    }

    // ---- What a player needs next

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_player_without_a_character_is_told_so_in_the_list_and_at_the_top_of_the_adventures_page(string language)
    {
        await Speak(language);
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var tab = Open("#/", carol);
        Assert.False(tab.Offers(T("adventures.needsCharacter")));
        tab.Heard();

        // Also when the approval comes while the list is open.
        await Decide(carolMe, "approve");
        tab.PassMinute();
        Assert.Equal(T("join.letIn", ("title", "The Sunken Crown")), tab.Heard());
        tab.Press(T("adventures.needsCharacter"));
        Assert.Equal(Builder, tab.Hash);

        tab.Hash = Adventure;
        Assert.Equal(T("characters.buildFirstTitle"), tab.Run("return document.getElementById('app').querySelector('h2').textContent;"));
        Assert.Equal("1", tab.Run($"return pressable('{T("characters.build")}').length;"));
        tab.Press(T("characters.build")).Type("name", "Corin").Press(T("characters.create"));
        tab.Hash = Adventure;
        Assert.DoesNotContain(T("characters.buildFirstTitle"), tab.Page);
        tab.Hash = "#/";
        Assert.False(tab.Offers(T("adventures.needsCharacter")));
    }

    [Fact]
    public void A_host_without_a_character_is_not_pressed_to_build_one()
    {
        Assert.False(Open("#/").Offers(T("adventures.needsCharacter")));
        Assert.DoesNotContain(T("characters.buildFirstTitle"), Open($"{Adventure}/setup/players").Page);
    }

    // ---- Errors at the field

    private static string ErrorAt(BrowserTab tab, string field) =>
        tab.Run($"return document.getElementById('app').querySelector('[id=\"character-{field}-error\"]').textContent;");

    private static string Marked(BrowserTab tab, string field) => tab.Run($"return String(named('{field}').attributes['aria-invalid'] === 'true');");

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_builder_says_at_the_field_what_is_wrong_until_it_is_right(string language)
    {
        await Speak(language);
        var (carol, carolMe) = await User("carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), carolMe);
        var tab = Open(Builder, carol);
        tab.Run("named('background').focus();");
        // Screen readers say that it is needed; the browser's own bubble does not get in the way of the message.
        Assert.Equal("true undefined", tab.Run("const { attributes } = named('name'); return `${attributes['aria-required']} ${attributes.required}`;"));

        tab.Press(T("characters.create"));
        Assert.Equal((T("error.invalid_character_name"), "true"), (ErrorAt(tab, "name"), Marked(tab, "name")));
        Assert.Equal("true", tab.Run("return document.activeElement === named('name');"));
        Assert.Equal("character-name-error character-name-hint", tab.Run("return named('name').attributes['aria-describedby'];"));
        Assert.Equal(0, Requests(tab, $"POST /api/adventures/{_table.Id}/characters"));

        tab.Type("name", "M");
        Assert.Equal(("", "false"), (ErrorAt(tab, "name"), Marked(tab, "name")));

        // What only the server knows.
        tab.Type("name", "mira").Run("named('background').focus();");
        tab.Press(T("characters.create"));
        Assert.Equal((T("error.character_name_taken"), "true"), (ErrorAt(tab, "name"), Marked(tab, "name")));
        Assert.Equal("true", tab.Run("return document.activeElement === named('name');"));
        Assert.Equal("1", tab.Run($"return String(page().split({JsonSerializer.Serialize(T("error.character_name_taken"))}).length - 1);"));
        tab.Type("name", "mirabel");
        Assert.Equal("", ErrorAt(tab, "name"));
        tab.Press(T("characters.create"));
        Assert.Contains("mirabel", tab.Page);
    }

    [Theory]
    [InlineData("name", "Mira [1]", "character_name_reserved")]
    [InlineData("concept", "one\u0007", "invalid_characters")]
    [InlineData("background", "one\ttwo\n\u0007", "invalid_characters")]
    public async Task Each_field_of_the_builder_and_of_the_sheets_form_has_its_own_error(string field, string text, string error)
    {
        var mira = (await _table.Bob.Characters(_table.Id)).Single();
        var tab = Open($"{Adventure}/characters/{mira.Id}", _table.Bob);
        tab.Press(T("characters.edit"));

        tab.Type(field, text).Press(T("common.save"));

        Assert.Equal((T($"error.{error}"), "true"), (ErrorAt(tab, field), Marked(tab, field)));
        Assert.Equal("true", tab.Run($"return document.activeElement === named('{field}');"));
        Assert.Equal(mira.Background, (await _table.Bob.Characters(_table.Id)).Single().Background);
    }

    [Fact]
    public async Task Attribute_values_the_host_has_changed_meanwhile_are_an_error_at_the_attributes()
    {
        var (carol, carolMe) = await User("carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), carolMe);
        var tab = Open(Builder, carol);
        tab.Type("name", "Corin");
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new
        {
            attributes = new { from = new[] { "Strength", "Agility", "Wits", "Charm" }, to = new[] { "Might" } },
        })).EnsureSuccessStatusCode();

        tab.Press(T("characters.create"));

        Assert.Equal(T("error.invalid_attribute_values"), ErrorAt(tab, "attributes"));
        Assert.StartsWith("button: ", tab.Focused, StringComparison.Ordinal);

        // A click that changes nothing leaves it there; one on a stepper's button is a change.
        tab.Run("document.activeElement.parentNode.dispatch('click');");
        Assert.Equal(T("error.invalid_attribute_values"), ErrorAt(tab, "attributes"));
        tab.Press(T("characters.increase", ("name", "Wits")));
        Assert.Equal("", ErrorAt(tab, "attributes"));
    }
}
