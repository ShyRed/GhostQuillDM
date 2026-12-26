using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The page of an adventure that has started (#126, spec §8), sorted by what matters now: what waits for the user, playing on, the group, and the rest
/// folded. The first test names everything the page could do and say before it was sorted; it passed against that page too. The real web UI in a
/// <see cref="BrowserTab"/> against the real server. Alice hosts, bob plays Mira.
/// </summary>
public sealed class AdventurePageTests : IAsyncLifetime
{
    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;
    private Dictionary<string, string> _texts = null!;
    private string _language = "en";

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, Sequence(Reply("The king never drowned. SECRET-BIBLE."), Reply("The tide turns."), HttpError(400, "{\"error\":\"bad request\"}")));
        await Speak("en");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Adventure => $"#/adventures/{_table.Id}";

    private async Task Speak(string language)
    {
        _language = language;
        foreach (var user in new[] { _table.Alice, _table.Bob, _table.Admin })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        }
        _texts = (await _table.Alice.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;
    }

    private string T(string key, params (string Name, string Value)[] values) =>
        values.Aggregate(_texts[key], (text, value) => text.Replace($"{{{value.Name}}}", value.Value, StringComparison.Ordinal));

    private BrowserTab Open(string hash, HttpClient? who = null)
    {
        var browser = new SimulatedBrowser(who ?? _table.Alice);
        browser.LocalStorage.TryAdd("gq.lang", _language);
        var tab = new BrowserTab(browser, hash);
        _tabs.Add(tab);
        return tab;
    }

    private async Task StartedAsync()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        await _table.WaitForPhaseAsync(1, "players");
    }

    private async Task OkAsync(Task<HttpResponseMessage> request) => (await request).EnsureSuccessStatusCode();

    private async Task<(HttpClient Client, Me Me)> User(string name)
    {
        var user = await _app.ActiveUser(_table.Admin, name);
        await OkAsync(user.Client.PutAsJsonAsync("/api/auth/me/language", new { language = _language }));
        return user;
    }

    private async Task Ask(HttpClient who) =>
        await OkAsync(who.PostAsJsonAsync("/api/adventures/join", new { code = (await _table.Alice.GetAdventure(_table.Id)).InviteCode }));

    private async Task<Me> Join(string name, string? character = null)
    {
        var (client, me) = await User(name);
        await client.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), me);
        if (character is not null)
        {
            await client.CreateCharacterOk(_table.Id, CharacterApi.Mira(character));
        }
        return me;
    }

    private Task Kick(Me who, bool block = false) =>
        OkAsync(_table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{who.Id}/kick", new { npc = false, block }));

    /// <summary>A started adventure with everybody the page can show: carol without a character, two departed characters, one of a blocked user, and frank, who asks.</summary>
    private async Task BusyAsync()
    {
        await StartedAsync();
        await Kick(await Join("dave", "Ivo"));
        await Kick(await Join("erin", "Nell"), block: true);
        await Join("carol");
        await Ask((await User("frank")).Client);
    }

    /// <summary>What of these the page neither offers as a button or link nor, for the texts, says; everything folded is opened first.</summary>
    private static string Missing(BrowserTab tab, IEnumerable<string> offers, IEnumerable<string> says)
    {
        tab.UnfoldAll();
        var page = tab.Page;
        return string.Join('\n', offers.Where(label => !tab.Offers(label)).Select(label => $"offers: {label}")
            .Concat(says.Where(text => !page.Contains(text, StringComparison.Ordinal)).Select(text => $"says: {text}")));
    }

    private static string Field(BrowserTab tab, string name) =>
        tab.Run($"const f = document.getElementById('app').querySelector('[name=\"{name}\"]'); return f ? usable(f) : false;");

    /// <summary>Chooses a turn deadline of its own, in hours, without saving it.</summary>
    private static void Deadline(BrowserTab tab, string hours)
    {
        tab.Type("turnDeadline", "custom").Run("named('turnDeadline').dispatch('change');");
        tab.Type("turnDeadlineAmount", hours);
    }

    /// <summary>Clicks a button as most browsers do it: it gets the focus as well.</summary>
    private static BrowserTab Click(BrowserTab tab, string label)
    {
        tab.Run($"pressable({System.Text.Json.JsonSerializer.Serialize(label)})[0].focus();");
        return tab.Press(label);
    }

    // ---- Everything is still there

    [Theory]
    [InlineData("host", "active", "en")]
    [InlineData("host", "paused", "de")]
    [InlineData("host", "finished", "en")]
    [InlineData("player", "active", "de")]
    [InlineData("player", "paused", "en")]
    [InlineData("player", "finished", "de")]
    public async Task Everything_the_page_could_do_and_say_before_it_was_sorted_it_still_can(string role, string state, string language)
    {
        await Speak(language);
        await BusyAsync();
        if (state != "active")
        {
            await OkAsync(_table.Lifecycle(state == "paused" ? "pause" : "finish"));
        }
        var host = role == "host";
        var open = state != "finished";
        var tab = Open(Adventure, host ? _table.Alice : _table.Bob);

        List<string> offers = [T("feed.open"), T("codex.open"), T("adventures.back"), "Mira", "Ivo", "Nell"];
        List<string> says =
        [
            "The Sunken Crown", T($"adventures.state.{state}"), T($"adventures.role.{role}"), T("adventures.language.en"), T("adventures.hostedBy", ("name", "alice")),
            // The group.
            "Exiled cartographer", "bob", "carol", T("characters.formerlyPlayedBy", ("name", "dave")), T("characters.formerlyPlayedBy", ("name", "erin")),
            T("characters.writtenOut"), T("adventures.hostPlaysHint"),
            // The settings.
            Table.Premise, "Fantasy", "Wistful", Table.Lines, Table.Veils, "fake", T("adventures.death.heroic"), "Strength, Agility, Wits, Charm", "−2 … +3",
            T("adventures.field.maxPlayers"), T("adventures.field.maxHp"), T("deadline.none"),
        ];
        if (host)
        {
            offers.AddRange([T("export.story"), T("export.data"), T("adventures.delete"), T("adventures.unblock"), T("bible.reveal")]);
            says.AddRange([T("adventures.blockedTitle"), T("adventures.blockedHint"), "erin", T("usage.hostHint"), T("usage.total"), T("usage.calls"), T("export.hint"),
                T(open ? "export.intro" : "export.finishedIntro"), T("adventures.deleteHint"), T("bible.hint")]);
        }
        else
        {
            says.Add(T("characters.yours"));
        }
        if (open)
        {
            says.Add(T("deadline.noneHint"));
        }
        if (host && open)
        {
            offers.AddRange([T(state == "active" ? "lifecycle.pause" : "lifecycle.resume"), T("lifecycle.finish"), T("invite.copyLink"), T("adventures.copy"), T("adventures.regenerate"),
                T("adventures.approve"), T("adventures.reject"), T("adventures.kick"), T("characters.build"), T("characters.makeNpc")]);
            says.AddRange(["frank", T("adventures.requestsTitle"), T("adventures.inviteHint"), (await _table.Alice.GetAdventure(_table.Id)).InviteCode!, T("lifecycle.providerHint"),
                T("deadline.hint"), T("chapter.open", ("number", "1"), ("from", "0"), ("rounds", "1")), T("chapter.justStarted"), T("chapter.hint", ("fallback", "10")),
                T("adventures.kickCharacter", ("name", "Mira")), T("adventures.kickWrittenOut"), T("adventures.kickNpc"), T("adventures.kickBlock"),
                T("characters.departureHint"), T("characters.hostBuildHint")]);
            if (state == "paused")
            {
                says.Add(T("lifecycle.pausedHint"));
            }
        }
        if (host && !open)
        {
            says.Add(T("lifecycle.finishedHint"));
        }
        if (!host && open)
        {
            offers.Add(T("adventures.leave"));
            says.Add(T("adventures.leaveHint"));
        }
        if (!host && state == "active")
        {
            offers.Add(T("phase.goWrite", ("number", "1")));
            says.Add(T("phase.yourTurn"));
        }
        Assert.Equal("", Missing(tab, offers, says));

        // The forms: the host's until the end, never a player's.
        foreach (var name in new[] { "providerId", "turnDeadline" })
        {
            Assert.Equal(host && open ? "true" : "false", Field(tab, name));
        }
        // And what is the host's alone stays theirs.
        string[] hostsOnly = [T("lifecycle.pause"), T("lifecycle.resume"), T("lifecycle.finish"), T("export.story"), T("export.data"), T("adventures.delete"), T("bible.reveal"),
            T("adventures.copy"), T("adventures.approve"), T("adventures.kick"), T("adventures.unblock"), T("characters.makeNpc"), T("chapter.end")];
        string[] hostsWords = [T("bible.title"), T("usage.title"), T("chapter.title"), T("adventures.blockedTitle"), "frank", T("lifecycle.providerHint")];
        if (!host)
        {
            Assert.DoesNotContain(hostsOnly, tab.Offers);
            Assert.DoesNotContain(hostsWords, text => tab.Page.Contains(text, StringComparison.Ordinal));
        }
        if (host)
        {
            tab.Press(T("bible.reveal"));
            Assert.Contains("SECRET-BIBLE", tab.Page);
            Assert.True(tab.Offers(T("bible.hide")));
            Assert.Equal(open, tab.Offers(T("common.edit")));
        }
    }

    // ---- The order

    /// <summary>The headings of the page's cards in their order, each folded one with a "+" before it.</summary>
    private static string Cards(BrowserTab tab) => tab.Run(
        "return [...document.getElementById('app').querySelectorAll('h2')].filter(shown).map((h) => (h.parentNode.tag === 'summary' && !h.parentNode.parentNode.open ? '+' : '') + h.textContent).join(', ');");

    private static string Waiting(BrowserTab tab) => tab.Run("return visible(document.getElementById('app').querySelector('.waiting')).replace(/\\s+/g, ' ').trim();");

    private string Group(int count) => T("group.title", ("count", $"{count}"), ("max", "4"));

    [Theory]
    [InlineData("active", "en")]
    [InlineData("paused", "de")]
    public async Task The_host_finds_what_waits_first_then_playing_on_then_the_group_and_the_rest_folded(string state, string language)
    {
        await Speak(language);
        await StartedAsync();
        if (state == "paused")
        {
            await OkAsync(_table.Lifecycle("pause"));
        }
        string[] rest = [T("play.title"), Group(1), $"+{T("bible.title")}", $"+{T("adventures.inviteTitle")}", $"+{T("part.settings")}", $"+{T("usage.title")}", $"+{T("export.title")}",
            $"+{T("part.endTitle")}"];

        // Nothing waits: nothing is said about it.
        var tab = Open(Adventure);
        Assert.Equal(string.Join(", ", rest), Cards(tab));
        Assert.Equal("", Waiting(tab));

        await Ask((await User("carol")).Client);
        tab.PassSeconds();
        Assert.Equal(string.Join(", ", rest.Prepend(T("adventures.requestsTitle"))), Cards(tab));

        // Beside a heading stands what is inside, and in plain words what it is.
        foreach (var text in new[] { T("part.bible"), T("part.usage"), T("part.settingsHost", ("name", "fake")) })
        {
            Assert.Contains(text, tab.Page);
        }
        Assert.DoesNotContain(T("bible.hint"), tab.Page);
    }

    [Fact]
    public async Task A_finished_adventure_starts_with_taking_the_story_along()
    {
        await StartedAsync();
        await OkAsync(_table.Lifecycle("finish"));

        Assert.Equal($"{T("export.title")}, {T("play.story")}, {Group(1)}, +{T("bible.title")}, +{T("part.settings")}, +{T("usage.title")}, +{T("adventures.deleteTitle")}", Cards(Open(Adventure)));
        Assert.Equal($"{T("play.story")}, {Group(1)}, +{T("part.settings")}", Cards(Open(Adventure, _table.Bob)));
    }

    [Fact]
    public async Task Finishing_it_brings_the_export_to_the_top()
    {
        await StartedAsync();
        var tab = Click(Open(Adventure).Unfold(T("part.endTitle")), T("lifecycle.finish")).Press(T("lifecycle.confirmFinish"));

        Assert.StartsWith($"{T("export.title")}, {T("play.story")}", Cards(tab), StringComparison.Ordinal);
        Assert.Contains(T("lifecycle.finishedNote"), tab.Page);
        Assert.True(tab.Offers(T("adventures.delete")));
        Assert.False(tab.Offers(T("lifecycle.pause")));
        Assert.Equal($"summary: {T("adventures.deleteTitle")} {T("part.delete")}", tab.Focused);
    }

    [Fact]
    public async Task A_player_finds_the_same_order_with_what_concerns_them()
    {
        // While the host is still preparing it, the settings are what there is to see.
        var tab = Open(Adventure, _table.Bob);
        Assert.Equal($"{T("play.story")}, {Group(1)}, {T("part.settings")}", Cards(tab));
        Assert.Equal(T("setup.playerNote"), Waiting(tab));

        await StartedAsync();
        tab = Open(Adventure, _table.Bob);
        Assert.Equal($"{T("play.title")}, {Group(1)}, +{T("part.settings")}", Cards(tab));
        Assert.Equal($"{T("phase.yourTurn")} {T("phase.goWrite", ("number", "1"))}", Waiting(tab));
        Assert.Equal($"{Adventure}/feed", tab.Press(T("phase.goWrite", ("number", "1"))).Hash);

        var (carol, carolMe) = await User("carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), carolMe);
        Assert.StartsWith($"{T("characters.buildFirstTitle")}, {T("play.title")}", Cards(Open(Adventure, carol)), StringComparison.Ordinal);

        _app.Execute("UPDATE characters SET dead = 1 WHERE adventure_id = $id", _table.Id);
        tab = Open(Adventure, _table.Bob);
        Assert.Contains(T("phase.dead", ("name", "Mira")), Waiting(tab));
        Assert.Equal($"{Adventure}/characters/new", tab.Press(T("characters.buildNew")).Hash);
    }

    // ---- What waits for the host

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_dm_turn_that_failed_waits_for_the_host_alone(string language)
    {
        await Speak(language);
        await StartedAsync();
        await _table.ActOk(_table.Bob, 1, "Mira climbs the tower.");
        await _table.WaitForPhaseAsync(1, "failed");

        var tab = Open(Adventure);
        Assert.StartsWith(T("phase.failedHost", ("reason", T("error.http_error"))), Waiting(tab), StringComparison.Ordinal);
        Assert.Equal($"{Adventure}/feed", tab.Press(T("waits.retry")).Hash);
        Assert.Equal("", Waiting(Open(Adventure, _table.Bob)));

        await OkAsync(_table.Lifecycle("pause"));
        Assert.Equal("", Waiting(Open(Adventure)));
    }

    [Fact]
    public async Task A_missing_provider_waits_for_the_host_and_leads_to_where_it_is_chosen()
    {
        await StartedAsync();
        _app.Execute("UPDATE adventures SET provider_id = NULL WHERE id = $id", _table.Id);
        Assert.DoesNotContain(T("waits.noProvider"), Open(Adventure, _table.Bob).Page);

        var tab = Open(Adventure).Press(T("waits.chooseProvider"));

        Assert.True(tab.IsUnfolded(T("part.settings")));
        Assert.StartsWith($"summary: {T("part.settings")}", tab.Focused, StringComparison.Ordinal);
        tab.Type("providerId", $"{_table.ProviderId}").Run("named('saveProvider').focus();");
        tab.PressIn("providerId", T("common.save"));
        Assert.Equal("", Waiting(tab));
        Assert.True(tab.IsUnfolded(T("part.settings")));
        Assert.Contains(T("part.settingsHost", ("name", "fake")), tab.Page);
        Assert.Equal($"button: {T("common.save")}", tab.Focused);
    }

    [Fact]
    public async Task A_turn_deadline_that_passed_with_nobody_acting_waits_for_the_host()
    {
        await StartedAsync();
        await OkAsync(_table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/turn-deadline", new { seconds = 600 }));
        _app.Execute("UPDATE rounds SET created_at = '2026-12-01T10:00:00.0000000Z', deadline_passed_at = '2026-12-01T10:10:00.0000000Z' WHERE adventure_id = $id AND number = 1", _table.Id);

        Assert.Equal($"{T("waits.deadline")} {T("waits.start")}", Waiting(Open(Adventure)));
        Assert.DoesNotContain(T("waits.deadline"), Open(Adventure, _table.Bob).Page);
    }

    // ---- The group

    [Fact]
    public async Task The_group_is_one_list_of_people_with_their_characters()
    {
        await _table.HostPlaysAsync();
        await BusyAsync();
        var rows = (BrowserTab tab) => tab.Run("return [...document.getElementById('app').querySelector('.group').childNodes].map((row) => visible(row).replace(/\\s+/g, ' ').trim()).join(' | ');");

        var played = (string name) => T("characters.playedBy", ("name", name));
        var departed = (string name) => $"Exiled cartographer {T("characters.writtenOut")} {T("characters.formerlyPlayedBy", ("name", name))}";
        Assert.Equal(
            $"Mira Exiled cartographer {played("bob")} {T("adventures.kickOpen")} | Corin Exiled cartographer {T("characters.yours")} {played("alice")} {T("adventures.role.host")}"
            + $" | carol {T("group.noCharacter")} {T("adventures.kickOpen")} | Ivo {departed("dave")} {T("characters.makeNpc")} | Nell {departed("erin")} {T("characters.makeNpc")}",
            rows(Open(Adventure)));
        Assert.Equal(
            $"Mira Exiled cartographer {T("characters.yours")} {played("bob")} | Corin Exiled cartographer {played("alice")} {T("adventures.role.host")} | carol {T("group.noCharacter")}"
            + $" | Ivo {departed("dave")} | Nell {departed("erin")}",
            rows(Open(Adventure, _table.Bob)));
    }

    [Fact]
    public async Task What_the_host_does_to_somebody_leaves_the_others_and_the_keyboard_has_a_place()
    {
        await BusyAsync();
        var tab = Open(Adventure).UnfoldAll();
        tab.Run("globalThis.miras = document.getElementById('app').querySelector('.kick'); pressable('Keep as NPC')[0].focus();");

        tab.Press(T("characters.makeNpc"));
        Assert.Equal($"button: {T("characters.writeOut")}", tab.Focused);
        Assert.Equal("true", tab.Run("return miras.isConnected && miras.open;"));

        tab.Run($"pressable('{T("adventures.kick")}')[1].focus();");
        tab.Press(T("adventures.kick"), 1).Press(T("adventures.kickConfirm", ("name", "carol")));
        Assert.Contains(T("adventures.kicked", ("name", "carol")), tab.Page);
        Assert.Equal($"h2: {Group(1)}", tab.Focused);
        Assert.Equal("true", tab.Run("return miras.isConnected && miras.open;"));
    }

    // ---- Folded parts stay as the user left them

    [Fact]
    public async Task Folded_parts_stay_as_the_host_left_them_through_an_action_a_visit_elsewhere_and_a_change_of_the_language()
    {
        await StartedAsync();
        var tab = Open(Adventure).Unfold(T("adventures.inviteTitle")).Unfold(T("usage.title"));
        var asLeft = Cards(tab);

        Click(tab, T("adventures.regenerate"));
        Assert.Equal(asLeft, Cards(tab));
        Assert.Equal($"button: {T("adventures.regenerate")}", tab.Focused);
        Assert.Equal((await _table.Alice.GetAdventure(_table.Id)).InviteCode, tab.Run("return document.getElementById('app').querySelector('.invite-code').textContent;"));

        Click(tab, T("lifecycle.pause"));
        Assert.Equal(asLeft, Cards(tab));
        Assert.Equal($"button: {T("lifecycle.resume")}", tab.Focused);

        tab.Hash = "#/account";
        tab.Hash = Adventure;
        Assert.Equal(asLeft, Cards(tab));
        tab.Fold(T("usage.title"));
        tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
        await Speak("de");
        Assert.True(tab.IsUnfolded(T("adventures.inviteTitle")));
        Assert.False(tab.IsUnfolded(T("usage.title")));
    }

    [Fact]
    public async Task What_the_host_is_writing_survives_an_action_as_it_stands()
    {
        await StartedAsync();
        await Ask((await User("carol")).Client);
        var tab = Open(Adventure).Unfold(T("bible.title")).Press(T("bible.reveal")).Press(T("common.edit")).Type("bible", "The king drowned twice.");
        Deadline(tab, "45");
        tab.Run("globalThis.box = named('bible'); box.focus(); scrollTo(0, 900);");

        // By a click, which some browsers leave the focus alone for.
        tab.Press(T("adventures.approve"));

        Assert.Contains(T("adventures.approved", ("name", "carol")), tab.Page);
        Assert.Equal("true|The king drowned twice.|900|45", tab.Run("return [document.activeElement === box, box.value, scrollY, named('turnDeadlineAmount').value].join('|');"));
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("true|The king drowned twice.|45", tab.Run("return [document.activeElement === box, box.value, named('turnDeadlineAmount').value].join('|');"));
        tab.PressIn("bible", T("common.save"));
        Assert.Contains(T("bible.saved"), tab.Page);
        Assert.Contains("The king drowned twice.", tab.Page);
    }

    [Fact]
    public async Task A_part_with_unsaved_text_never_comes_folded_and_says_so_when_the_host_folds_it()
    {
        await StartedAsync();
        var tab = Open(Adventure).Unfold(T("bible.title")).Press(T("bible.reveal")).Press(T("common.edit"));
        Assert.DoesNotContain(T("part.unsaved"), tab.Page);
        tab.Type("bible", "The king drowned twice.").Fold(T("bible.title"));
        Assert.Contains(T("part.unsaved"), tab.Page);
        Assert.DoesNotContain(T("draft.unsaved"), tab.Page);

        // Folded by the host, not by an action.
        tab.Unfold(T("bible.title")).Press(T("lifecycle.pause"));
        Assert.True(tab.IsUnfolded(T("bible.title")));
        Assert.Equal("The king drowned twice.", tab.Value("bible"));
        tab.Fold(T("bible.title"));

        tab.Hash = "#/account";
        tab.Hash = Adventure;
        Assert.True(tab.IsUnfolded(T("bible.title")));
        Assert.Contains(T("draft.waiting"), tab.Page);
        Assert.DoesNotContain("drowned", tab.Page);
        tab.Press(T("draft.continue")).Press(T("draft.discard")).Press(T("draft.discardConfirm"));
        Assert.DoesNotContain(T("part.unsaved"), tab.Page);
    }

    // ---- A join request that appears by itself

    [Fact]
    public async Task A_join_request_that_appears_by_itself_leaves_everything_the_host_is_at()
    {
        await StartedAsync();
        var (carol, _) = await User("carol");
        var tab = Open(Adventure).Unfold(T("usage.title")).Unfold(T("adventures.kickOpen")).Tick($"kick-{_table.BobMe.Id}-block");
        Deadline(tab, "45");
        tab.Run("globalThis.box = named('turnDeadlineAmount'); box.focus();");
        var before = Cards(tab);
        tab.Heard();

        await Ask(carol);
        tab.PassSeconds();

        Assert.Contains("carol", Waiting(tab));
        Assert.Equal($"{T("adventures.requestsTitle")}, {before}", Cards(tab));
        Assert.Equal(T("setup.check.requests", ("names", "carol")), tab.Heard());
        Assert.Equal("true|45|true", tab.Run($"return [document.activeElement === box, box.value, named('kick-{_table.BobMe.Id}-block').checked].join('|');"));
    }

    [Theory]
    [InlineData(300, 1, 120)] // at a control below what waits
    [InlineData(300, 0, 0)] // at the page's top, nothing focused: the request comes into view
    [InlineData(-100, 0, 120)] // scrolled past what waits
    public async Task What_the_host_looks_at_stays_in_its_place_when_a_request_appears(int playingAt, int focused, int scrolled)
    {
        await StartedAsync();
        var (carol, _) = await User("carol");
        var tab = Open(Adventure);
        // The request makes the page 120 px longer above "playing on".
        tab.Run($$"""
            const root = document.getElementById('app').childNodes[0];
            const waiting = root.querySelector('.waiting');
            const grown = () => waiting.childNodes.length * 120;
            const rect = (top, height) => ({ top, bottom: top + height, height });
            const at = {{playingAt}};
            for (const node of root.childNodes) node.getBoundingClientRect = () => rect(5000, 100);
            root.childNodes[0].getBoundingClientRect = () => rect(at - 200 - scrollY, 100);
            root.childNodes[1].getBoundingClientRect = () => rect(at - 100 - scrollY, 0);
            root.childNodes[3].getBoundingClientRect = () => rect(at - 100 + grown() - scrollY, 0);
            waiting.getBoundingClientRect = () => rect(at - 100 - scrollY, grown());
            const playing = root.querySelector('.playing');
            playing.getBoundingClientRect = () => rect(at + grown() - scrollY, 500);
            const button = pressable('Pause')[0];
            button.getBoundingClientRect = () => rect(at + 50 + grown() - scrollY, 40);
            if ({{focused}}) button.focus();
            """);

        await Ask(carol);
        tab.PassSeconds();

        Assert.Equal($"{scrolled}", tab.Run("return scrollY;"));
    }

    [Fact]
    public async Task When_the_last_request_is_decided_on_its_card_goes_and_the_focus_goes_to_the_pages_heading()
    {
        await StartedAsync();
        await Ask((await User("carol")).Client);
        var tab = Open(Adventure);

        Click(tab, T("adventures.approve"));

        Assert.Equal("", Waiting(tab));
        Assert.Equal("h1: The Sunken Crown", tab.Focused);
        Assert.Contains($"carol {T("group.noCharacter")}", tab.Page);
    }

    // ---- The address of a part

    [Fact]
    public async Task An_address_leads_to_the_open_part_and_going_back_behaves()
    {
        await StartedAsync();
        var tab = Open("#/");
        tab.Hash = $"{Adventure}/invite";

        Assert.True(tab.IsUnfolded(T("adventures.inviteTitle")));
        Assert.StartsWith($"summary: {T("adventures.inviteTitle")}", tab.Focused, StringComparison.Ordinal);
        Assert.True(tab.Offers(T("invite.copyLink")));
        // From then on it is the page's own address, so the same link works again on the open page.
        Assert.Equal(Adventure, tab.Hash);
        tab.Fold(T("adventures.inviteTitle"));
        tab.Hash = $"{Adventure}/invite";
        Assert.True(tab.IsUnfolded(T("adventures.inviteTitle")));
        Assert.StartsWith($"summary: {T("adventures.inviteTitle")}", tab.Focused, StringComparison.Ordinal);

        // Coming back is no new visit to the part.
        tab.Fold(T("adventures.inviteTitle"));
        tab.Hash = "#/account";
        tab.Run("history.back();");
        Assert.Equal(Adventure, tab.Hash);
        Assert.False(tab.IsUnfolded(T("adventures.inviteTitle")));
        Assert.Equal("h1: The Sunken Crown", tab.Focused);
        tab.Run("history.back(); history.back();");
        Assert.Equal("#/", tab.Hash);
    }

    [Fact]
    public async Task An_address_of_a_part_that_is_not_there_leads_to_the_page()
    {
        // In Setup the host has a step for it, which the checklist leads to.
        Assert.Contains(T("setup.startTitle"), Open($"{Adventure}/invite").Page);
        await StartedAsync();
        var tab = Open("#/", _table.Bob);
        tab.Hash = $"{Adventure}/invite";
        Assert.Equal("h1: The Sunken Crown", tab.Focused);
        Assert.DoesNotContain(T("adventures.inviteTitle"), tab.Page);

        await OkAsync(_table.Lifecycle("finish"));
        Assert.DoesNotContain(T("adventures.inviteTitle"), Open($"{Adventure}/invite").Page);
    }
}
