using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The page of an adventure that has started (#126, spec §8), sorted by what matters now: what waits for the user, playing on, the group, and the rest
/// folded. The tests under "Everything is still there" name everything the page could do and say before it was sorted, and where it leads. The real web
/// UI in a <see cref="BrowserTab"/> against the real server. Alice hosts, bob plays Mira.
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

    private BrowserTab Open(string hash, HttpClient? who = null, string before = "")
    {
        var browser = new SimulatedBrowser(who ?? _table.Alice);
        browser.LocalStorage.TryAdd("gq.lang", _language);
        var tab = new BrowserTab(browser, hash, before: before);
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

    /// <summary>Where the page's link with this label leads.</summary>
    private static string LinkTo(BrowserTab tab, string label) => tab.Run($"return pressable({System.Text.Json.JsonSerializer.Serialize(label)})[0]?.attributes.href;");

    /// <summary>
    /// A script for <see cref="Open"/>: what the server answers to GET <paramref name="path"/> of the adventure, and to its other methods, is changed by
    /// <paramref name="alter"/> (`body`, `method`), for states that take many rounds to reach.
    /// </summary>
    private string Altered(string path, string alter) => $$"""
        const real = fetch;
        globalThis.fetch = async (url, init) => {
          if (!url.startsWith('/api/adventures/{{_table.Id}}/{{path}}')) return real(url, init);
          const method = init?.method ?? 'GET';
          if (method !== 'GET') requests.push(`${method} ${url}`);
          const answer = await real(`/api/adventures/{{_table.Id}}/{{path}}`);
          const body = await answer.json();
          {{alter}}
          return { ...answer, json: async () => body };
        };
        """;

    /// <summary>The turn deadline of round 1 is over, and nobody has acted.</summary>
    private void DeadlinePasses() => _app.Execute(
        "UPDATE rounds SET created_at = '2026-12-01T10:00:00.0000000Z', deadline_passed_at = '2026-12-01T10:10:00.0000000Z' WHERE adventure_id = $id AND number = 1", _table.Id);

    /// <summary>The provider's context is that many tokens larger than the least the adventure needs.</summary>
    private async Task ContextFits(int beyondTheMinimum)
    {
        var needed = (await _table.Alice.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/adventures/{_table.Id}/dm-context")).GetProperty("minimum").GetInt32();
        _app.Execute($"UPDATE providers SET context_size = {needed + beyondTheMinimum} WHERE id = $id", _table.ProviderId);
    }

    private Task SetDeadline(int? seconds) => OkAsync(_table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/turn-deadline", new { seconds }));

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
            says.AddRange([T("adventures.blockedTitle"), T("adventures.blockedHint.one"), "erin", T("usage.hostHint"), T("usage.total"), T("usage.calls"), T("export.hint"),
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
                T("deadline.hint"), T("chapter.open.one", ("number", "1"), ("from", "0"), ("rounds", "1")), T("chapter.justStarted"), T("chapter.hint", ("fallback", "10")),
                T("adventures.kickCharacter", ("name", "Mira")), T("adventures.kickWrittenOut"), T("adventures.kickNpc"), T("adventures.kickBlock"),
                T("characters.departureHint"), T("characters.hostBuildHint")]);
            says.Add(T(state == "paused" ? "lifecycle.pausedHint" : "lifecycle.activeHint"));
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

        // Where it all leads.
        Assert.Equal((await _table.Alice.Characters(_table.Id)).ToDictionary(c => c.Name, c => $"{Adventure}/characters/{c.Id}"),
            new[] { "Mira", "Ivo", "Nell" }.ToDictionary(name => name, name => LinkTo(tab, name)));
        List<(string Label, string Leads)> links = [(T("feed.open"), $"{Adventure}/feed"), (T("codex.open"), $"{Adventure}/codex"), (T("adventures.back"), "#/")];
        if (host)
        {
            links.AddRange([(T("export.story"), $"/api/adventures/{_table.Id}/export/markdown"), (T("export.data"), $"/api/adventures/{_table.Id}/export/json")]);
        }
        if (host && open)
        {
            links.Add((T("characters.build"), $"{Adventure}/characters/new"));
        }
        if (!host && state == "active")
        {
            links.Add((T("phase.goWrite", ("number", "1")), $"{Adventure}/feed"));
        }
        Assert.Equal(links, links.Select(link => (link.Label, LinkTo(tab, link.Label))));

        // The forms: the host's until the end, never a player's.
        foreach (var name in new[] { "providerId", "turnDeadline" })
        {
            Assert.Equal(host && open ? "true" : "false", Field(tab, name));
        }
        // And what is the host's alone stays theirs.
        string[] hostsOnly = [T("lifecycle.pause"), T("lifecycle.resume"), T("lifecycle.finish"), T("export.story"), T("export.data"), T("adventures.delete"), T("bible.reveal"),
            T("adventures.copy"), T("adventures.approve"), T("adventures.kick"), T("adventures.unblock"), T("characters.makeNpc"), T("chapter.end")];
        string[] hostsWords = [T("lifecycle.activeHint"), T("bible.title"), T("usage.title"), T("chapter.title"), T("adventures.blockedTitle"), "frank", T("lifecycle.providerHint")];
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
            if (open)
            {
                Assert.Contains(T("bible.editHint"), tab.Press(T("common.edit")).Page);
            }
        }
    }

    [Theory]
    [InlineData("active", "en")]
    [InlineData("paused", "de")]
    public async Task What_has_become_of_a_character_stands_beside_it_and_whoever_lost_theirs_builds_a_new_one(string state, string language)
    {
        await Speak(language);
        await _table.HostPlaysAsync();
        await StartedAsync();
        var dave = await Join("dave", "Ivo");
        await OkAsync(_table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{dave.Id}/kick", new { npc = true, block = false }));
        await OkAsync(_table.Admin.DeleteAsync($"/api/admin/users/{dave.Id}"));
        _app.Execute("UPDATE characters SET dead = 1, hp = 0 WHERE adventure_id = $id AND name = 'Corin'", _table.Id);
        _app.Execute("UPDATE characters SET hp = 0 WHERE adventure_id = $id AND name = 'Mira'", _table.Id);
        if (state == "paused")
        {
            await OkAsync(_table.Lifecycle("pause"));
        }

        var host = Open(Adventure);
        var player = Open(Adventure, _table.Bob);
        foreach (var tab in new[] { host, player })
        {
            var rows = tab.Run("return [...document.getElementById('app').querySelector('.group').childNodes].map((row) => visible(row)).join('|');").Split('|');
            Assert.Contains(T("characters.down"), rows[0]);
            Assert.Contains(T("characters.dead"), rows[1]);
            Assert.Contains(T("characters.npc"), rows[2]);
            Assert.Contains(T("characters.noPlayer"), rows[2]);
        }
        Assert.Equal($"{Adventure}/characters/new", LinkTo(host, T("characters.buildNew")));
        Assert.Contains(T("phase.dead", ("name", "Corin")), Waiting(host));
        Assert.True(host.Offers(T("characters.writeOut")));
        Assert.False(player.Offers(T("characters.buildNew")));
        Assert.False(player.Offers(T("characters.writeOut")));
    }

    [Fact]
    public async Task Without_players_and_without_a_place_left_the_page_says_so()
    {
        await StartedAsync();
        _app.Execute("UPDATE adventures SET max_players = 1 WHERE id = $id", _table.Id);
        var tab = Open(Adventure);
        Assert.Contains(T("characters.hostFullLaterHint"), tab.Page);
        Assert.False(tab.Offers(T("characters.build")));

        await Kick(_table.BobMe);
        tab = Open(Adventure);
        Assert.Contains(T("adventures.playersNone"), tab.Page);
        Assert.Equal($"{Adventure}/characters/new", LinkTo(tab, T("characters.build")));
    }

    [Fact]
    public async Task A_player_sees_during_the_setup_that_their_attributes_need_updating()
    {
        _app.Execute("UPDATE adventures SET attribute_max = 0 WHERE id = $id", _table.Id);
        Assert.Contains(T("characters.needsUpdatingBadge"), Open(Adventure, _table.Bob).Page);
    }

    [Theory]
    [InlineData("running", "deadline.remaining", "en")]
    [InlineData("paused", "deadline.paused", "de")]
    [InlineData("regenerating", "deadline.regenerating", "en")]
    [InlineData("waiting", "deadline.waiting", "de")]
    public async Task A_turn_deadline_is_explained_and_its_clock_says_how_it_stands(string state, string line, string language)
    {
        await Speak(language);
        await StartedAsync();
        await SetDeadline(3600);
        if (state == "paused")
        {
            await OkAsync(_table.Lifecycle("pause"));
        }
        if (state == "waiting")
        {
            DeadlinePasses();
        }
        foreach (var who in new[] { _table.Alice, _table.Bob })
        {
            var tab = Open(Adventure, who, state == "regenerating" ? Altered("round", "body.deadline.state = 'regenerating';") : "");
            Assert.Contains(T("deadline.setHint", ("duration", "1")), tab.Page);
            Assert.Contains(T(line).Split('{')[0], tab.Page);
        }
    }

    [Theory]
    [InlineData("en", "days|hours|minutes", "day|hour|minute")]
    [InlineData("de", "Tage|Stunden|Minuten", "Tag|Stunde|Minute")]
    public async Task The_units_of_a_turn_deadline_go_with_its_number(string language, string many, string one)
    {
        await Speak(language);
        await StartedAsync();
        var tab = Open(Adventure);
        string Units() => tab.Run("return named('turnDeadlineUnit').childNodes.map((o) => o.textContent).join('|');");

        Deadline(tab, "1");
        Assert.Equal(one, Units());
        Deadline(tab, "5");
        Assert.Equal(many, Units());
        Deadline(tab, "");
        Assert.Equal(many, Units());
    }

    [Fact]
    public async Task The_host_saves_a_turn_deadline_and_removes_it()
    {
        await StartedAsync();
        var tab = Open(Adventure).Type("turnDeadline", "3600").PressIn("turnDeadline", T("common.save"));
        Assert.Contains(T("deadline.saved"), tab.Page);
        Assert.Contains(T("deadline.setHint", ("duration", "1")), tab.Page);
        Assert.NotNull((await _table.Round()).Deadline);

        tab.Type("turnDeadline", "").PressIn("turnDeadline", T("common.save"));
        Assert.Contains(T("deadline.cleared"), tab.Page);
        Assert.Contains(T("deadline.noneHint"), tab.Page);
        Assert.Null((await _table.Round()).Deadline);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_host_ends_the_chapter_and_the_keyboard_keeps_its_place(string language)
    {
        await Speak(language);
        await StartedAsync();
        var tab = Open(Adventure, before: Altered("chapter", "Object.assign(body, method === 'POST' ? { endsWith: 1, canEnd: false } : { canEnd: true });"));

        Click(tab, T("chapter.end"));
        tab.Press(T("chapter.endConfirm"));

        Assert.Contains(T("chapter.ending", ("round", "1")), tab.Page);
        Assert.False(tab.Offers(T("chapter.end")));
        Assert.Equal($"h3: {T("chapter.title")}", tab.Focused);
        Assert.Contains($"POST /api/adventures/{_table.Id}/chapter/end", Asked(tab));
    }

    [Fact]
    public async Task The_bible_says_when_it_is_not_there_yet()
    {
        await StartedAsync();
        _app.Execute("UPDATE campaign_bibles SET status = 'pending' WHERE adventure_id = $id", _table.Id);
        var tab = Open(Adventure).Unfold(T("bible.title")).Press(T("bible.reveal"));
        Assert.Contains(T("bible.status.pending"), tab.Page);
        _app.Execute("UPDATE campaign_bibles SET status = 'done' WHERE adventure_id = $id", _table.Id);
        Assert.Contains("SECRET-BIBLE", tab.Press(T("bible.refresh")).Page);

        _app.Execute("UPDATE campaign_bibles SET status = 'failed', error = 'http_error' WHERE adventure_id = $id", _table.Id);
        Assert.Contains(T("error.http_error"), Open(Adventure).Unfold(T("bible.title")).Press(T("bible.reveal")).Page);
        _app.Execute("DELETE FROM campaign_bibles WHERE adventure_id = $id", _table.Id);
        Assert.Contains(T("bible.status.none"), Open(Adventure).Unfold(T("bible.title")).Press(T("bible.reveal")).Page);
    }

    [Theory]
    [InlineData(-100, "adventures.contextTooSmall", "en")]
    [InlineData(100, "adventures.contextCramped", "de")]
    public async Task A_context_that_is_too_small_waits_for_the_host_with_the_way_to_another_provider(int beyondTheMinimum, string warning, string language)
    {
        await Speak(language);
        await StartedAsync();
        await ContextFits(beyondTheMinimum);

        var tab = Open(Adventure);

        Assert.StartsWith(T(warning).Split('{')[0], Waiting(tab), StringComparison.Ordinal);
        Assert.Contains(T("adventures.contextMeans"), Waiting(tab));
        tab.Press(T("waits.chooseProvider"));
        Assert.True(tab.IsUnfolded(T("part.settings")));
        Assert.StartsWith($"summary: {T("part.settings")}", tab.Focused, StringComparison.Ordinal);
        Assert.Equal("", Waiting(Open(Adventure, _table.Bob)).Replace($"{T("phase.yourTurn")} {T("phase.goWrite", ("number", "1"))}", "", StringComparison.Ordinal));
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
        await SetDeadline(600);
        DeadlinePasses();

        Assert.Equal($"{T("waits.deadline")} {T("waits.start")}", Waiting(Open(Adventure)));
        Assert.DoesNotContain(T("waits.deadline"), Open(Adventure, _table.Bob).Page);
    }

    private static string Asked(BrowserTab tab) => tab.Run("return requests.join('\\n');");

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task What_waits_follows_the_round_the_page_asks_for_and_moves_nothing_the_host_is_at(string language)
    {
        await Speak(language);
        await StartedAsync();
        await SetDeadline(600);
        var tab = Open(Adventure);
        Deadline(tab, "45");
        // What waits makes the page 90 px longer above "playing on".
        tab.Run("""
            globalThis.box = named('turnDeadlineAmount');
            const waiting = document.getElementById('app').querySelector('.waiting');
            const rect = (top, height) => ({ top, bottom: top + height, height });
            box.getBoundingClientRect = () => rect(400 + waiting.childNodes.filter((n) => n.textContent).length * 90 - scrollY, 40);
            box.focus();
            requests.length = 0;
            """);
        Assert.Equal("", Waiting(tab));
        tab.Heard();
        DeadlinePasses();

        tab.PassMinute();

        Assert.Equal($"{T("waits.deadline")} {T("waits.start")}", Waiting(tab));
        Assert.Contains(T("deadline.waiting"), tab.Page);
        Assert.Equal($"{T("waits.deadline")} {T("waits.start")}", tab.Heard());
        Assert.Equal("true|45|90", tab.Run("return [document.activeElement === box, box.value, scrollY].join('|');"));
        // No more than it asked for anyway, and said once.
        Assert.DoesNotContain("dm-context", Asked(tab));
        Assert.DoesNotContain("/chapter", Asked(tab));
        tab.PassMinute();
        Assert.Equal("", tab.Heard());

        await _table.ActOk(_table.Bob, 1, "Mira climbs the tower.");
        await _table.WaitForPhaseAsync(1, "failed");
        tab.PassMinute();

        Assert.StartsWith(T("phase.failedHost", ("reason", T("error.http_error"))), Waiting(tab), StringComparison.Ordinal);
        Assert.DoesNotContain(T("waits.deadline"), tab.Page);
        Assert.Equal("true|45|90", tab.Run("return [document.activeElement === box, box.value, scrollY].join('|');"));
    }

    [Fact]
    public async Task A_player_who_waits_on_the_page_learns_that_it_is_their_turn()
    {
        await StartedAsync();
        await SetDeadline(3600);
        var tab = Open(Adventure, _table.Bob, Altered("round", "if (!globalThis.next) body.phase = 'dm';"));
        Assert.Equal("", Waiting(tab));
        tab.Heard();

        tab.Run("globalThis.next = true;");
        tab.PassMinute();

        Assert.Equal($"{T("phase.yourTurn")} {T("phase.goWrite", ("number", "1"))}", Waiting(tab));
        Assert.Equal(Waiting(tab), tab.Heard());
    }

    [Fact]
    public async Task An_answer_about_the_round_from_before_a_host_action_changes_nothing_any_more()
    {
        await StartedAsync();
        await SetDeadline(600);
        var tab = Open(Adventure).Unfold(T("adventures.inviteTitle"));
        DeadlinePasses();
        tab.Run($$"""
            const real = fetch;
            globalThis.fetch = (url, init) => {
              if (!url.endsWith('/round')) return real(url, init);
              globalThis.fetch = real;
              const made = real(url, init);
              return new Promise((resolve) => { globalThis.late = () => resolve(made); });
            };
            """);
        tab.PassMinute();
        await SetDeadline(null);
        tab.Press(T("adventures.regenerate"));

        tab.Run("late();");

        Assert.Equal("", Waiting(tab));
        Assert.DoesNotContain(T("deadline.waiting"), tab.Page);
    }

    [Fact]
    public async Task What_waits_stands_in_the_order_of_its_urgency_with_the_join_requests_last()
    {
        await _table.HostPlaysAsync();
        await StartedAsync();
        await SetDeadline(600);
        await Ask((await User("carol")).Client);
        await Ask((await User("frank")).Client);
        DeadlinePasses();
        _app.Execute("UPDATE characters SET dead = 1, hp = 0 WHERE adventure_id = $id AND name = 'Corin'", _table.Id);
        _app.Execute("UPDATE providers SET context_size = 1000 WHERE id = $id", _table.ProviderId);

        var waiting = Waiting(Open(Adventure));

        string[] order = [T("waits.deadline"), T("adventures.contextTooSmall").Split('{')[0], T("phase.dead", ("name", "Corin")), T("adventures.requestsTitle")];
        var places = order.Select(text => waiting.IndexOf(text, StringComparison.Ordinal)).ToList();
        Assert.DoesNotContain(-1, places);
        Assert.Equal(places.Order(), places);

        _app.Execute("UPDATE adventures SET provider_id = NULL WHERE id = $id", _table.Id);
        waiting = Waiting(Open(Adventure));
        Assert.StartsWith(T("waits.noProvider"), waiting, StringComparison.Ordinal);
    }

    [Theory]
    // At the page's top, where its title is in full, the warning comes into view.
    [InlineData(0, 0, "en")]
    [InlineData(15, 0, "de")]
    // From then on nothing the host can see moves: with the title half gone, with everything above "playing on" behind the header, and further down.
    [InlineData(60, 250, "en")]
    [InlineData(120, 250, "de")]
    [InlineData(150, 250, "en")]
    [InlineData(200, 250, "en")]
    [InlineData(240, 250, "de")]
    [InlineData(400, 250, "en")]
    public async Task A_warning_about_the_context_that_comes_late_moves_nothing_the_host_sees(int scrolled, int moved, string language)
    {
        await Speak(language);
        await StartedAsync();
        await ContextFits(language == "en" ? -100 : 100);
        var tab = Open(Adventure, before: $"hold = 'GET /api/adventures/{_table.Id}/dm-context';");
        // As on a phone: the header covers the upper 129 px. Nothing waits, so "playing on" follows the page's head; the focus is nowhere.
        tab.Run($$"""
            {{Header}}
            const root = document.getElementById('app').childNodes[0];
            const waiting = root.querySelector('.waiting');
            const grown = () => (waiting.textContent ? 250 : 0);
            for (const node of root.childNodes) node.getBoundingClientRect = () => rect(1100 + grown() - scrollY, 100);
            root.childNodes[0].getBoundingClientRect = () => rect(149 - scrollY, 113);
            waiting.getBoundingClientRect = () => rect(262 - scrollY, grown());
            root.querySelector('.playing').getBoundingClientRect = () => rect(278 + grown() - scrollY, 800);
            document.activeElement = null;
            scrollTo(0, {{scrolled}});
            """);
        Assert.Equal("", Waiting(tab));

        tab.Run("release();");

        Assert.StartsWith(T(language == "en" ? "adventures.contextTooSmall" : "adventures.contextCramped").Split('{')[0], Waiting(tab), StringComparison.Ordinal);
        Assert.Equal($"{scrolled + moved}", tab.Run("return scrollY;"));
    }

    [Theory]
    [InlineData(150, 180)] // it ends behind the header: what stands below it is what the host sees
    [InlineData(50, 0)] // its end can be seen
    public async Task The_chapter_that_comes_late_is_made_up_for_only_where_it_ends_behind_the_header(int scrolled, int moved)
    {
        await StartedAsync();
        var tab = Open(Adventure, before: $"hold = 'GET /api/adventures/{_table.Id}/chapter';");
        tab.Run($$"""
            {{Header}}
            const [, chapter, below] = document.getElementById('app').querySelector('.chapter-panel').childNodes;
            const grown = () => (chapter.childNodes.length > 0 ? 180 : 0);
            chapter.getBoundingClientRect = () => rect(200 - scrollY, grown());
            below.getBoundingClientRect = () => rect(200 + grown() - scrollY, 20);
            document.activeElement = null;
            scrollTo(0, {{scrolled}});
            release();
            """);

        Assert.Contains(T("chapter.open.one", ("number", "1"), ("from", "0"), ("rounds", "1")), tab.Page);
        Assert.Equal($"{scrolled + moved}", tab.Run("return scrollY;"));
    }

    /// <summary>A script: `rect`, and the page's header as on a phone.</summary>
    private const string Header = """
        const rect = (top, height) => ({ top, bottom: top + height, height });
        const header = document.querySelector('.topbar');
        header.getBoundingClientRect = () => rect(0, 129);
        """;

    // ---- The answer to an action

    /// <summary>What the bar at the lower edge of the screen says.</summary>
    private static string Said(BrowserTab tab) => tab.Run("return visible(document.getElementById('app').querySelector('.answer')).trim();");

    /// <summary>The server refuses this request from now on.</summary>
    private static void Refuse(BrowserTab tab, string request, string code) => tab.Run($$"""
        const real = fetch;
        globalThis.fetch = (url, init) => (`${init?.method ?? 'GET'} ${url}`.startsWith('{{request}}')
          ? Promise.resolve({ status: 409, ok: false, headers: { get: () => 'application/json' }, json: async () => ({ error: '{{code}}' }) }) : real(url, init));
        """);

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_answer_to_every_action_stands_in_a_bar_on_the_screen_and_is_announced_once(string language)
    {
        await Speak(language);
        await BusyAsync();
        var tab = Open(Adventure).UnfoldAll();
        List<(string Says, Action Act)> actions =
        [
            (T("deadline.saved"), () => tab.Type("turnDeadline", "3600").PressIn("turnDeadline", T("common.save"))),
            (T("lifecycle.providerSaved"), () => tab.PressIn("providerId", T("common.save"))),
            (T("adventures.regenerated"), () => tab.Press(T("adventures.regenerate"))),
            (T("characters.madeNpc", ("name", "Ivo")), () => tab.Press(T("characters.makeNpc"))),
            (T("bible.saved"), () => tab.Press(T("bible.reveal")).Press(T("common.edit")).PressIn("bible", T("common.save"))),
            (T("lifecycle.pausedNote"), () => tab.Press(T("lifecycle.pause"))),
            (T("lifecycle.resumed"), () => tab.Press(T("lifecycle.resume"))),
            // Here what was pressed goes with the action.
            (T("adventures.approved", ("name", "frank")), () => tab.Press(T("adventures.approve"))),
            (T("adventures.unblocked", ("name", "erin")), () => tab.Press(T("adventures.unblock"))),
            (T("adventures.kicked", ("name", "bob")), () => { tab.Press(T("adventures.kick")).Heard(); tab.Press(T("adventures.kickConfirm", ("name", "bob"))); }),
            (T("lifecycle.finishedNote"), () => { tab.Press(T("lifecycle.finish")).Heard(); tab.Press(T("lifecycle.confirmFinish")); }),
        ];
        tab.Heard();
        foreach (var (says, act) in actions)
        {
            act();
            Assert.Equal(says, Said(tab));
            Assert.Equal(says, tab.Heard());
            Assert.Equal("undefined", tab.Run("return document.getElementById('app').querySelector('.answer').childNodes[0].getAttribute('role');"));
        }
    }

    [Fact]
    public async Task What_a_success_says_goes_by_itself_and_a_refusal_stays_until_the_next_action_or_until_it_is_closed()
    {
        await StartedAsync();
        var tab = Open(Adventure).UnfoldAll();
        tab.Press(T("lifecycle.pause"));
        Assert.Equal(T("lifecycle.pausedNote"), Said(tab));
        Assert.Equal("", Said(tab.PassWhile()));

        Refuse(tab, $"POST /api/adventures/{_table.Id}/invite-code", "too_many_requests");
        Refuse(tab, $"PUT /api/adventures/{_table.Id}/provider", "unknown_provider");
        Refuse(tab, $"POST /api/adventures/{_table.Id}/players", "not_found");
        Refuse(tab, $"DELETE /api/adventures/{_table.Id}", "not_found");
        tab.Heard();
        tab.Press(T("adventures.regenerate"));
        Assert.Equal(T("error.too_many_requests"), Said(tab.PassWhile()));
        // An alert is read out by itself.
        Assert.Equal("alert|", tab.Run("return document.getElementById('app').querySelector('.answer').childNodes[0].getAttribute('role') + '|';") + tab.Heard());
        tab.PressIn("providerId", T("common.save"));
        Assert.Equal(T("error.unknown_provider"), Said(tab));
        tab.Press(T("adventures.kick")).Press(T("adventures.kickConfirm", ("name", "bob")));
        Assert.Equal(T("error.not_found"), Said(tab));
        tab.Press(T("common.close"));
        Assert.Equal("", Said(tab));
        tab.Press(T("adventures.delete")).Press(T("common.confirmDelete"));
        Assert.Equal(T("error.not_found"), Said(tab));
        tab.Press(T("lifecycle.resume"));
        Assert.Equal(T("lifecycle.resumed"), Said(tab));

        // The time of an older line does not end a newer one.
        Refuse(tab, $"POST /api/adventures/{_table.Id}/pause", "not_active");
        tab.Press(T("lifecycle.pause"));
        Assert.Equal(T("error.not_active"), Said(tab.PassWhile()));
    }

    [Fact]
    public async Task Why_a_player_cannot_leave_stands_in_the_bar_too()
    {
        await StartedAsync();
        var tab = Open(Adventure, _table.Bob);
        Refuse(tab, $"POST /api/adventures/{_table.Id}/leave", "server_error");
        tab.Press(T("adventures.leave")).Press(T("adventures.leaveConfirm"));
        Assert.Equal(T("error.server_error"), Said(tab));
    }

    [Fact]
    public async Task In_the_setup_an_answer_stands_in_the_bar_as_well()
    {
        var tab = Open($"{Adventure}/setup/players").UnfoldAll();
        tab.Heard();
        tab.Press(T("adventures.regenerate"));
        Assert.Equal(T("adventures.regenerated"), Said(tab));
        Assert.Equal(T("adventures.regenerated"), tab.Heard());
        Assert.Equal("", Said(tab.PassWhile()));

        Refuse(tab, $"POST /api/adventures/{_table.Id}/players", "not_found");
        tab.UnfoldAll().Press(T("adventures.kick")).Press(T("adventures.kickConfirm", ("name", "bob")));
        Assert.Equal(T("error.not_found"), Said(tab.PassWhile()));
        tab.Press(T("common.close"));
        Assert.Equal("", Said(tab));
    }

    [Fact]
    public async Task The_page_gives_the_bar_the_room_it_needs_and_a_long_answer_scrolls_within_it()
    {
        await StartedAsync();
        var tab = Open(Adventure, before: "globalThis.innerHeight = 256;");
        tab.Run($$"""
            {{Header}}
            globalThis.bar = document.getElementById('app').querySelector('.answer-bar');
            globalThis.said = bar.querySelector('.answer');
            globalThis.tall = 120;
            bar.getBoundingClientRect = () => rect(256 - tall, tall);
            Object.defineProperty(said, 'scrollHeight', { get: () => tall - 26 });
            Object.defineProperty(said, 'clientHeight', { get: () => Math.min(tall - 26, parseInt(said.style.maxHeight, 10)) });
            """);
        string Room() => tab.Run("return `${document.documentElement.style['--answer-room']}|${said.style.maxHeight}|${said.tabIndex ?? said.attributes.tabindex}`;");

        // Between the header and the bar a button has room; what does not fit can be scrolled, by keyboard too.
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("120px|56px|0", Room());
        // The room stays while the page does: it would move with it.
        tab.Run("tall = 50;");
        tab.Press(T("lifecycle.resume"));
        Assert.StartsWith("120px|", Room(), StringComparison.Ordinal);
        Assert.Equal("false|", tab.Run("return `${bar.classes.has('answer-bar-over')}|${bar.style.top}`;"));

        // A header that takes most of the screen: no room for both below it.
        tab.Run("document.body.querySelector('.topbar').getBoundingClientRect = () => ({ top: 0, bottom: 190, height: 190 });");
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("true|0px|auto|164px", tab.Run("return `${bar.classes.has('answer-bar-over')}|${bar.style.top}|${bar.style.bottom}|${said.style.maxHeight}`;"));

        tab.Hash = "#/account";
        Assert.Equal("undefined", tab.Run("return document.documentElement.style['--answer-room'];"));
    }

    [Fact]
    public async Task Looking_at_the_bible_takes_nothing_away_from_the_bar_but_what_the_bible_has_said()
    {
        await StartedAsync();
        var tab = Open(Adventure).UnfoldAll().Press(T("bible.reveal"));
        Refuse(tab, $"DELETE /api/adventures/{_table.Id}", "server_error");
        tab.Press(T("adventures.delete")).Press(T("common.confirmDelete"));
        Assert.Equal(T("error.server_error"), Said(tab));
        tab.Press(T("bible.hide")).Press(T("bible.reveal")).Press(T("common.edit")).Press(T("common.back"));
        Assert.Contains("SECRET-BIBLE", tab.Page);
        Assert.Equal(T("error.server_error"), Said(tab));

        await OkAsync(_table.Alice.PostAsync("/api/auth/logout", null));
        tab.PassSeconds();
        tab.Press(T("bible.hide"));
        Assert.StartsWith(T("error.unauthorized"), Said(tab), StringComparison.Ordinal);
        // Also when the next action is refused for the same reason: it is said once.
        tab.Press(T("bible.reveal"));
        tab.Press(T("lifecycle.pause"));
        Assert.Equal(T("error.unauthorized"), Said(tab));
        await OkAsync(_table.Alice.PostAsJsonAsync("/api/auth/login", new { username = "alice", password = Api.Password }));
        tab.Run("fire('focus');");
        Assert.Equal("", Said(tab));

        tab.Run("offline = true;");
        tab.Press(T("bible.reveal"));
        Assert.Equal(T("error.network"), Said(tab));
        tab.Run("offline = false;");
        tab.Press(T("bible.reveal"));
        Assert.Contains("SECRET-BIBLE", tab.Page);
        Assert.Equal("", Said(tab));
    }

    [Fact]
    public async Task An_action_that_answers_beside_its_control_leaves_no_older_error_in_the_bar()
    {
        await StartedAsync();
        var tab = Open(Adventure, before: Altered("chapter", "Object.assign(body, method === 'POST' ? { endsWith: 1, canEnd: false } : { canEnd: true });")).UnfoldAll();
        Refuse(tab, $"DELETE /api/adventures/{_table.Id}", "server_error");
        void IsRefused()
        {
            tab.Press(T("adventures.delete")).Press(T("common.confirmDelete"));
            Assert.Equal(T("error.server_error"), Said(tab));
        }

        IsRefused();
        tab.Press(T("chapter.end")).Press(T("chapter.endConfirm"));
        Assert.Contains(T("chapter.ending", ("round", "1")), tab.Page);
        Assert.Equal("", Said(tab));

        IsRefused();
        Refuse(tab, $"GET /api/adventures/{_table.Id}/export", "server_error");
        tab.Run("globalThis.fetch = ((plain) => async (url, init) => (url.includes('/export/') ? { ok: false, status: 404, headers: { get: () => 'text/plain' } } : plain(url, init)))(fetch);");
        tab.Press(T("export.story"));
        Assert.Contains(T("error.not_found"), tab.Page);
        Assert.Equal("", Said(tab));
    }

    [Fact]
    public void In_the_setup_a_start_that_is_not_ready_leaves_no_older_error_in_the_bar()
    {
        _app.Execute("UPDATE adventures SET provider_id = NULL WHERE id = $id", _table.Id);
        var tab = Open(Adventure).UnfoldAll();
        Refuse(tab, $"DELETE /api/adventures/{_table.Id}", "server_error");
        tab.Press(T("adventures.delete")).Press(T("common.confirmDelete"));
        Assert.Equal(T("error.server_error"), Said(tab));

        tab.Press(T("lifecycle.start"));

        Assert.Contains(T("setup.missing"), tab.Page);
        Assert.Equal("", Said(tab));
    }

    [Fact]
    public void That_a_step_was_not_saved_stays_in_the_bar_until_it_is()
    {
        var tab = Open($"{Adventure}/setup/boundaries").Type("lines", "No spiders");
        tab.Run("""
            globalThis.real = fetch;
            globalThis.fetch = (url, init) => (init?.method === 'PATCH' ? Promise.reject(new TypeError('Failed to fetch')) : real(url, init));
            """);
        tab.Hash = $"{Adventure}/setup/start";
        var note = T("setup.saveFailed", ("name", T("setup.name.boundaries")), ("reason", T("error.network")));
        Assert.Equal(note, Said(tab));

        // Something else that is refused and something that works stand below it.
        tab.UnfoldAll();
        Refuse(tab, $"DELETE /api/adventures/{_table.Id}", "server_error");
        tab.Press(T("adventures.delete")).Press(T("common.confirmDelete"));
        Assert.Equal($"{note} {T("error.server_error")}", Said(tab));
        tab.Press(T("lifecycle.start"));
        Assert.Equal(note, Said(tab));

        tab.Run("globalThis.fetch = real;");
        tab.Press(T("setup.saveNow"));
        Assert.Equal(T("setup.allSaved"), Said(tab));
    }

    [Fact]
    public async Task An_older_success_does_not_take_the_place_of_a_newer_error()
    {
        await StartedAsync();
        var tab = Open(Adventure).UnfoldAll();
        Refuse(tab, $"PUT /api/adventures/{_table.Id}/provider", "unknown_provider");
        HoldAnswer(tab, "/round", "late");
        tab.Press(T("lifecycle.pause"));
        tab.PressIn("providerId", T("common.save"));
        tab.Heard();

        tab.Run("late();");

        Assert.True(tab.Offers(T("lifecycle.resume")));
        Assert.Equal(T("error.unknown_provider"), Said(tab));
        Assert.Equal(T("lifecycle.pausedNote"), tab.Heard());
        // The next action is a newer one.
        tab.Press(T("lifecycle.resume"));
        Assert.Equal(T("lifecycle.resumed"), Said(tab));
    }

    [Fact]
    public async Task Closing_the_answer_gives_the_keyboard_back_its_place()
    {
        await StartedAsync();
        var tab = Click(Open(Adventure), T("lifecycle.pause"));
        tab.Run($$"""
            const from = document.activeElement;
            const close = pressable('{{T("common.close")}}')[0];
            close.focus();
            close.dispatch('focus', { relatedTarget: from });
            """);
        // It is not taken away from under the keyboard, but goes with it.
        Assert.Equal(T("lifecycle.pausedNote"), Said(tab.PassWhile()));
        tab.Run("document.getElementById('app').querySelector('.answer-box').querySelector('button').dispatch('focusout');");
        Assert.Equal("", Said(tab));

        // Back to where the host was when it came, however they got to the bar; from anywhere else on the page the key leaves the focus alone.
        foreach (var (label, says) in new[] { (T("lifecycle.resume"), T("lifecycle.resumed")), (T("lifecycle.pause"), T("lifecycle.pausedNote")) })
        {
            Click(tab, label);
            var at = tab.Focused;
            tab.Run($$"""
                const close = pressable('{{T("common.close")}}')[0];
                close.focus();
                close.dispatch('focus', { relatedTarget: pressable('{{T("feed.open")}}')[0] });
                """);
            Assert.Equal(says, Said(tab));
            tab.Run("fire('keydown', { key: 'a' });");
            Assert.Equal(says, Said(tab));
            tab.Run("fire('keydown', { key: 'Escape' });");
            Assert.Equal("", Said(tab));
            Assert.Equal(at, tab.Focused);
        }
        Click(tab, T("lifecycle.resume"));
        // A key that something else has used, or that takes back what an input method is composing, leaves it.
        foreach (var used in new[] { "defaultPrevented", "isComposing" })
        {
            tab.Run($"named('turnDeadline').focus(); fire('keydown', {{ key: 'Escape', {used}: true }});");
            Assert.Equal(T("lifecycle.resumed"), Said(tab));
        }
        tab.Run("fire('keydown', { key: 'Escape' });");
        Assert.Equal("", Said(tab));
        Assert.Equal("true", tab.Run("return document.activeElement === named('turnDeadline');"));
        // The press of a mouse or a finger does not take the focus, so what the host types into keeps it, and the phone its keyboard.
        Assert.Equal("true", tab.Run("return document.getElementById('app').querySelector('.answer-box').querySelector('button').dispatch('mousedown').defaultPrevented;"));
    }

    /// <summary>A script for <see cref="Open"/>: `keyboard(height, offsetTop)` opens or closes a phone's keyboard, which leaves less of the page to be seen.</summary>
    private const string Keyboard = """
        const listeners = {};
        globalThis.visualViewport = {
          offsetTop: 0, height: innerHeight,
          addEventListener: (type, fn) => { (listeners[type] ??= []).push(fn); },
          removeEventListener: (type, fn) => { listeners[type] = listeners[type].filter((l) => l !== fn); },
        };
        globalThis.keyboard = (height, offsetTop = 0) => { Object.assign(visualViewport, { height: innerHeight - height, offsetTop }); (listeners.resize ?? []).forEach((fn) => fn()); };
        globalThis.watched = () => Object.values(listeners).flat().length;
        """;

    [Fact]
    public async Task The_bar_moves_nothing_and_stands_above_the_phones_keyboard()
    {
        await StartedAsync();
        var tab = Open(Adventure, before: Keyboard);
        tab.Run("""
            globalThis.bar = document.getElementById('app').querySelector('.answer-bar');
            bar.getBoundingClientRect = () => { const bottom = 800 - parseInt(bar.style.bottom ?? '0', 10); return { top: bottom - 50, bottom, height: 50 }; };
            scrollTo(0, 700);
            """);
        string Above() => tab.Run("return `${bar.style.bottom}|${scrollY}`;");

        tab.Run("keyboard(300);");
        Assert.Equal("300px|700", Above());
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("300px|700", Above());
        // The screen shows a lower part of the page, as iOS does it for a field that the keyboard would cover.
        tab.Run("keyboard(300, 120);");
        Assert.Equal("180px|700", Above());
        tab.Run("keyboard(0);");
        Assert.Equal("0px|700", Above());

        tab.Hash = "#/account";
        Assert.Equal("0", tab.Run("return watched();"));
    }

    [Theory]
    [InlineData(160, 0, true)] // the header and the bar would leave 35 px between them
    [InlineData(240, 0, false)] // room for a field and the bar below the header
    [InlineData(120, 56, false)] // the header is not in what can be seen
    public async Task Above_the_keyboard_of_a_phone_held_sideways_the_field_has_the_room(int seen, int offsetTop, bool isOver)
    {
        await StartedAsync();
        var tab = Open(Adventure, before: "globalThis.innerHeight = 360;" + Keyboard);
        tab.Run($$"""
            {{Header}}
            header.getBoundingClientRect = () => rect(0, 56);
            globalThis.bar = document.getElementById('app').querySelector('.answer-bar');
            bar.getBoundingClientRect = () => rect(bar.style.bottom === 'auto' ? parseInt(bar.style.top, 10) : 291 - parseInt(bar.style.bottom || '0', 10), 69);
            globalThis.stands = () => (bar.style.bottom === 'auto' ? `over the header, ${bar.style.top}` : `at the end, ${bar.style.bottom}`);
            """);
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("at the end, 0px", tab.Run("return stands();"));

        tab.Run($"keyboard({360 - seen}, {offsetTop});");

        // A field needs at least 44 px. With the bar over the header, everything below the bar is left for it.
        Assert.Equal(isOver ? "over the header, 0px" : $"at the end, {360 - seen - offsetTop}px", tab.Run("return stands();"));
        tab.Run("keyboard(0);");
        Assert.Equal("at the end, 0px", tab.Run("return stands();"));
    }

    [Fact]
    public async Task That_the_host_has_to_sign_in_again_stands_in_the_bar_until_they_have()
    {
        await StartedAsync();
        var tab = Open(Adventure);
        await OkAsync(_table.Alice.PostAsync("/api/auth/logout", null));
        tab.PassSeconds();
        Assert.Equal(T("error.unauthorized"), Said(tab.PassWhile()));

        await OkAsync(_table.Alice.PostAsJsonAsync("/api/auth/login", new { username = "alice", password = Api.Password }));
        tab.Run("fire('focus');");

        Assert.Equal("", Said(tab));
    }

    // ---- The chapter

    /// <summary>Holds the answer to the page's next request for <paramref name="path"/> back, once the server has given it, until `<paramref name="name"/>()`.</summary>
    private static void HoldAnswer(BrowserTab tab, string path, string name) => tab.Run($$"""
        const real = fetch;
        let held = false;
        globalThis.fetch = (url, init) => {
          const made = real(url, init);
          if (held || !url.endsWith('{{path}}')) return made;
          held = true;
          return new Promise((resolve) => { globalThis.{{name}} = () => resolve(made); });
        };
        """);

    [Theory]
    [InlineData(false)] // it comes right after the one that says the chapter ends
    [InlineData(true)] // it comes long after that
    public async Task An_older_answer_about_the_chapter_does_not_bring_back_the_way_to_end_it(bool later)
    {
        await StartedAsync();
        var tab = Open(Adventure, before: "globalThis.asks = 0;"
            + Altered("chapter", "Object.assign(body, method === 'POST' ? { endsWith: 1, canEnd: false } : { canEnd: true, rounds: ++globalThis.asks });"));
        HoldAnswer(tab, "/chapter", "late");
        tab.Press(T("lifecycle.pause"));
        HoldAnswer(tab, "/chapter/end", "ended");
        tab.Press(T("chapter.end")).Press(T("chapter.endConfirm"));

        tab.Run(later ? "ended();" : "ended(); late();");
        tab.Run("late();");

        Assert.Contains(T("chapter.ending", ("round", "1")), tab.Page);
        Assert.False(tab.Offers(T("chapter.end")));
    }

    // ---- The group

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_group_follows_when_a_place_is_taken_or_given_up_elsewhere_and_leaves_what_the_host_is_at(string language)
    {
        await Speak(language);
        await StartedAsync();
        var (carol, carolMe) = await User("carol");
        await Ask(carol);
        var kick = $"kick-{_table.BobMe.Id}";
        var tab = Open(Adventure).Unfold(T("adventures.kickOpen")).Tick($"{kick}-block");
        Deadline(tab, "45");
        tab.Run($$"""
            for (const radio of document.getElementById('app').querySelectorAll('[name="{{kick}}"]')) radio.checked = radio.attributes.value === 'npc';
            globalThis.box = named('turnDeadlineAmount'); box.focus(); scrollTo(0, 300);
            """);
        string Names() => tab.Run("return [...document.getElementById('app').querySelector('.group').childNodes].map((row) => visible(row.querySelector('.character-name')).trim()).join(', ');");
        void IsAsLeft() => Assert.Equal("true|45|300|true|npc|true", tab.Run($$"""
            const kick = document.getElementById('app').querySelector('.kick');
            const choice = [...kick.querySelectorAll('[name="{{kick}}"]')].find((r) => r.checked)?.attributes.value;
            return [document.activeElement === box, box.value, scrollY, kick.open, choice, named('{{kick}}-block').checked].join('|');
            """));
        IsAsLeft();
        tab.Heard();

        // On the host's phone.
        await OkAsync(_table.Alice.PostAsync($"/api/adventures/{_table.Id}/join-requests/{carolMe.Id}/approve", null));
        tab.PassSeconds();
        Assert.Contains(Group(2), tab.Page);
        Assert.Contains($"carol {T("group.noCharacter")}", tab.Page);
        Assert.Equal("", Waiting(tab));
        Assert.Equal(Group(2), tab.Heard());
        IsAsLeft();

        // By the time somebody else comes she has a character, and Mira is down: what the host has begun with either of them stays.
        await carol.CreateCharacterOk(_table.Id, CharacterApi.Mira("Nell"));
        _app.Execute("UPDATE characters SET hp = 0 WHERE adventure_id = $id AND name = 'Mira'", _table.Id);
        tab.Run("globalThis.carols = document.getElementById('app').querySelectorAll('.kick')[1]; carols.open = true;");
        var dave = await Join("dave", "Ivo");
        tab.PassSeconds();
        Assert.Contains(Group(3), tab.Page);
        Assert.Equal("Mira, Nell, Ivo", Names());
        Assert.Contains(T("characters.down"), tab.Page);
        Assert.Contains(T("adventures.kickCharacter", ("name", "Nell")), tab.Page);
        Assert.Equal("true", tab.Run("return carols.isConnected && carols.open;"));
        IsAsLeft();

        // Somebody who goes leaves their character behind.
        await Kick(dave);
        tab.Heard();
        tab.PassSeconds();
        Assert.Contains(Group(2), tab.Page);
        Assert.Contains(T("characters.formerlyPlayedBy", ("name", "dave")), tab.Page);
        Assert.Equal("Mira, Nell, Ivo", Names());
        Assert.Equal(Group(2), tab.Heard());
        IsAsLeft();

        // While nothing changes, the page asks for no more than the list.
        tab.Run("requests.length = 0;");
        tab.PassSeconds();
        Assert.Equal("GET /api/adventures", Asked(tab));
    }

    [Theory]
    [InlineData(true)] // the adventure list has told the page
    [InlineData(false)] // the action's own answer is the first to tell it
    public async Task Somebody_who_goes_while_an_action_is_under_way_is_noticed_and_their_character_stays(bool listed)
    {
        await StartedAsync();
        var dave = await Join("dave", "Ivo");
        var tab = Open(Adventure);
        tab.Heard();
        // The page has asked for the characters before he goes, or, as nothing tells it about him, for nothing yet.
        if (listed) HoldAnswer(tab, "/characters", "late");
        else tab.Run($"hold = 'POST /api/adventures/{_table.Id}/pause';");
        tab.Press(T("lifecycle.pause"));
        await Kick(dave);
        if (listed) tab.PassSeconds();

        tab.Run(listed ? "late();" : "release();");

        Assert.Contains(Group(1), tab.Page);
        Assert.Contains(T("characters.formerlyPlayedBy", ("name", "dave")), tab.Page);
        Assert.Equal($"{T("lifecycle.pausedNote")} | {Group(1)}", tab.Heard());
        // Once.
        tab.PassSeconds();
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task What_the_host_does_to_a_player_is_said_without_the_number_unless_somebody_else_went_too()
    {
        await StartedAsync();
        var carol = await Join("carol");
        await Ask((await User("frank")).Client);
        var tab = Open(Adventure).UnfoldAll();

        tab.Heard();
        tab.Press(T("adventures.approve"));
        Assert.Equal(T("adventures.approved", ("name", "frank")), tab.Heard());

        await Kick(carol);
        tab.Press(T("adventures.kick")).Heard();
        tab.Press(T("adventures.kickConfirm", ("name", "bob")));
        Assert.Equal($"{T("adventures.kicked", ("name", "bob"))} | {Group(1)}", tab.Heard());
    }

    [Fact]
    public async Task The_group_follows_when_one_player_takes_the_place_of_another()
    {
        await StartedAsync();
        var carol = await Join("carol");
        var tab = Open(Adventure);
        tab.Heard();

        // As many as before.
        await Kick(carol);
        await Join("dave");
        tab.PassSeconds();

        Assert.Contains($"dave {T("group.noCharacter")}", tab.Page);
        Assert.DoesNotContain("carol", tab.Page);
        Assert.Equal(Group(2), tab.Heard());
    }

    [Fact]
    public async Task The_group_follows_when_a_player_has_built_their_character()
    {
        await StartedAsync();
        var (carol, me) = await User("carol");
        await carol.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), me);
        var tab = Open(Adventure).UnfoldAll();
        tab.Heard();

        await carol.CreateCharacterOk(_table.Id, CharacterApi.Mira("Nell"));
        tab.PassSeconds();

        Assert.Contains(T("adventures.kickCharacter", ("name", "Nell")), tab.Page);
        Assert.DoesNotContain(T("group.noCharacter"), tab.Page);
        // Nobody came or went.
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public async Task What_the_host_has_chosen_for_a_player_stays_when_they_have_another_character()
    {
        await StartedAsync();
        var kick = $"kick-{_table.BobMe.Id}";
        _app.Execute("UPDATE characters SET dead = 1, hp = 0 WHERE adventure_id = $id AND name = 'Mira'", _table.Id);
        var tab = Open(Adventure).Unfold(T("adventures.kickOpen")).Tick($"{kick}-block");
        tab.Run($$"""
            globalThis.chosen = () => [...document.getElementById('app').querySelectorAll('[name="{{kick}}"]')].find((r) => r.checked)?.attributes.value;
            for (const radio of document.getElementById('app').querySelectorAll('[name="{{kick}}"]')) radio.checked = radio.attributes.value === 'npc';
            """);

        await _table.Bob.CreateCharacterOk(_table.Id, CharacterApi.Mira("Tobin"));
        await Join("carol");
        tab.PassSeconds();

        Assert.Contains(T("adventures.kickCharacter", ("name", "Tobin")), tab.Page);
        Assert.Equal("npc|true", tab.Run($"return `${{chosen()}}|${{named('{kick}-block').checked}}`;"));
    }

    [Fact]
    public async Task Of_a_dead_character_the_host_is_offered_only_what_the_server_does()
    {
        await StartedAsync();
        var kick = $"kick-{_table.BobMe.Id}";
        var tab = Open(Adventure).Unfold(T("adventures.kickOpen"));
        Assert.Contains(T("adventures.kickNpc"), tab.Page);
        // The host has begun already when the character dies.
        tab.Run($"for (const radio of document.getElementById('app').querySelectorAll('[name=\"{kick}\"]')) radio.checked = radio.attributes.value === 'npc';");
        _app.Execute("UPDATE characters SET dead = 1, hp = 0 WHERE adventure_id = $id AND name = 'Mira'", _table.Id);
        tab.Press(T("lifecycle.pause"));

        Assert.Contains(T("adventures.kickCharacter", ("name", "Mira")), tab.Page);
        Assert.Contains(T("adventures.kickWrittenOut"), tab.Page);
        Assert.DoesNotContain(T("adventures.kickNpc"), tab.Page);
        Assert.Equal("written_out", tab.Run($"return [...document.getElementById('app').querySelectorAll('[name=\"{kick}\"]')].filter((r) => r.checked).map((r) => r.attributes.value).join();"));

        tab.Run("const real = fetch; globalThis.fetch = (url, init) => { if (url.endsWith('/kick')) globalThis.sent = init.body; return real(url, init); };");
        tab.Press(T("adventures.kick")).Press(T("adventures.kickConfirm", ("name", "bob")));

        Assert.Equal("{\"npc\":false,\"block\":false}", tab.Run("return sent;"));
        Assert.Contains(T("characters.formerlyPlayedBy", ("name", "bob")), tab.Page);
        // Nor afterwards.
        Assert.False(tab.Offers(T("characters.makeNpc")));
    }

    [Fact]
    public async Task What_the_host_has_chosen_and_not_saved_stays_when_something_else_was_saved_elsewhere()
    {
        await StartedAsync();
        await OkAsync(_table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "second", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "m" }));
        var other = (await _table.Alice.GetFromJsonAsync<List<ProviderChoiceRow>>("/api/adventures/providers"))!.Single(p => p.Name == "second").Id;
        var tab = Open(Adventure).UnfoldAll();
        Deadline(tab, "45");
        tab.Type("providerId", $"{other}");
        tab.Run("globalThis.box = named('turnDeadlineAmount'); box.focus(); scrollTo(0, 250);");

        await SetDeadline(3600);
        await OkAsync(_table.Admin.PostAsJsonAsync("/api/admin/providers", new { name = "third", baseUrl = "http://127.0.0.1:9/v1", narrationModel = "m" }));
        await Join("carol");
        tab.PassSeconds();

        Assert.Contains(Group(2), tab.Page);
        Assert.Contains(T("deadline.setHint", ("duration", "1")), tab.Page);
        Assert.Equal($"true|45|custom|250|{other}", tab.Run("return [document.activeElement === box, box.value, named('turnDeadline').value, scrollY, named('providerId').value].join('|');"));
        Assert.Contains("third", tab.Run("return named('providerId').textContent;"));

        // What was saved is no choice of the host's any more, and follows.
        tab.PressIn("turnDeadline", T("common.save"));
        await SetDeadline(null);
        tab.Press(T("lifecycle.pause"));
        Assert.Equal("", tab.Value("turnDeadline"));
    }

    [Fact]
    public async Task What_is_hidden_after_an_action_does_not_move_the_page()
    {
        await StartedAsync();
        await SetDeadline(45 * 60);
        var tab = Open(Adventure);
        // The host is in the field for the minutes, which goes when the deadline is one of the usual ones.
        tab.Run("""
            const rect = (top, height) => ({ top, bottom: top + height, height });
            const amount = named('turnDeadlineAmount');
            amount.getBoundingClientRect = () => (shown(amount) ? rect(500 - scrollY, 40) : rect(0, 0));
            amount.focus();
            scrollTo(0, 250);
            """);

        await SetDeadline(3600);
        tab.Press(T("lifecycle.pause"));

        Assert.Equal("3600", tab.Value("turnDeadline"));
        Assert.Equal("250", tab.Run("return scrollY;"));
    }

    [Fact]
    public async Task Somebody_who_comes_or_goes_elsewhere_takes_neither_the_focus_nor_a_question_from_the_host()
    {
        await BusyAsync();
        var tab = Open(Adventure);
        tab.Run($"globalThis.at = pressable('{T("adventures.unblock")}')[0]; at.focus();");
        var gina = await Join("gina");
        tab.PassSeconds();
        Assert.Contains(Group(3), tab.Page);
        Assert.Equal("true", tab.Run("return document.activeElement === at;"));

        tab.Unfold(T("adventures.kickOpen")).Press(T("adventures.kick"));
        await Kick(gina);
        tab.PassSeconds();
        Assert.Contains(Group(2), tab.Page);
        Assert.True(tab.Offers(T("adventures.kickConfirm", ("name", "bob"))));
    }

    [Fact]
    public async Task The_group_is_asked_for_again_when_a_try_fails_and_an_action_still_says_what_it_did()
    {
        await StartedAsync();
        var tab = Open(Adventure);
        await Join("carol");
        tab.Run("""
            const real = fetch;
            globalThis.fetch = (url, init) => {
              if (!url.endsWith('/characters')) return real(url, init);
              globalThis.fetch = real;
              return Promise.reject(new TypeError('Failed to fetch'));
            };
            """);
        tab.PassSeconds();
        Assert.Contains(Group(1), tab.Page);
        Assert.Equal("", Said(tab));
        Assert.Contains(Group(2), tab.PassSeconds().Page);

        // The page learns of somebody new while an action is under way.
        HoldAnswer(tab, "/round", "late");
        tab.Press(T("lifecycle.pause"));
        await Join("dave");
        tab.PassSeconds();
        tab.Run("late();");
        Assert.Equal(T("lifecycle.pausedNote"), Said(tab));
        Assert.Contains(Group(3), tab.Page);
    }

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
    public async Task The_settings_a_player_read_during_the_setup_are_folded_once_the_adventure_runs()
    {
        var tab = Open(Adventure, _table.Bob);
        Assert.True(tab.IsUnfolded(T("part.settings")));
        tab.Hash = "#/account";
        await StartedAsync();
        tab.Hash = Adventure;
        Assert.False(tab.IsUnfolded(T("part.settings")));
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

    [Fact]
    public async Task Saving_the_deadline_leaves_its_button_where_it_was_pressed()
    {
        await StartedAsync();
        var tab = Open(Adventure).Type("turnDeadline", "3600");
        // The button stands 70 px further down then: the deadline's explanation and its clock need more room.
        tab.Run("""
            const first = named('saveDeadline');
            const [, , clock] = document.getElementById('app').querySelector('.deadline-panel').childNodes;
            const plain = Element.prototype.getBoundingClientRect;
            Element.prototype.getBoundingClientRect = function () {
              if (this.attributes?.name !== 'saveDeadline') return plain.call(this);
              const top = (clock.hidden ? 500 : 570) - scrollY;
              return { top, bottom: top + 40, height: 40 };
            };
            first.focus();
            """);

        tab.PressIn("turnDeadline", T("common.save"));

        Assert.Contains(T("deadline.saved"), tab.Page);
        Assert.Equal($"button: {T("common.save")}|70", tab.Focused + tab.Run("return `|${scrollY}`;"));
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

    [Fact]
    public async Task When_the_setup_turns_into_the_adventures_page_the_focus_goes_to_its_heading()
    {
        var tab = Open($"{Adventure}/setup/players");
        await StartedAsync();

        Click(tab, T("adventures.regenerate"));

        Assert.Contains(T("play.title"), tab.Page);
        Assert.Equal("h1: The Sunken Crown", tab.Focused);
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
    public async Task What_comes_later_does_not_push_the_part_an_address_leads_to_away()
    {
        await StartedAsync();
        var tab = Open($"{Adventure}/invite", before: $"hold = 'GET /api/adventures/{_table.Id}/chapter';");
        tab.Run("""
            const app = document.getElementById('app');
            const chapter = app.querySelector('.chapter-panel').childNodes[1];
            const rect = (top, height) => ({ top, bottom: top + height, height });
            const grown = () => (chapter.childNodes.length > 0 ? 180 : 0);
            chapter.getBoundingClientRect = () => rect(300 - scrollY, grown());
            document.activeElement.getBoundingClientRect = () => rect(600 + grown() - scrollY, 40);
            """);
        Assert.StartsWith($"summary: {T("adventures.inviteTitle")}", tab.Focused, StringComparison.Ordinal);

        tab.Run("const before = scrollY; release(); await null; globalThis.scrolled = () => scrollY - before;");

        Assert.Contains(T("chapter.justStarted"), tab.Page);
        Assert.Equal("180", tab.Run("return scrolled();"));
    }

    [Fact]
    public async Task An_address_survives_signing_in_again()
    {
        await StartedAsync();
        var tab = Open("#/");
        await OkAsync(_table.Alice.PostAsync("/api/auth/logout", null));

        tab.Hash = $"{Adventure}/invite";
        Assert.True(tab.Offers(T("auth.login.submit")));
        tab.Type("username", "alice").Type("password", Api.Password).PressIn("username", T("auth.login.submit"));

        Assert.True(tab.IsUnfolded(T("adventures.inviteTitle")));
        Assert.StartsWith($"summary: {T("adventures.inviteTitle")}", tab.Focused, StringComparison.Ordinal);
        Assert.Equal(Adventure, tab.Hash);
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

    // ---- The style

    [Fact]
    public void An_answer_lies_over_the_page_and_can_be_seen_only_while_there_is_one()
    {
        // The browser of these tests has no style, so it is read here.
        var css = File.ReadAllText(Path.Join(BrowserModules.WwwRoot(), "css", "app.css"));
        Assert.Contains(".answer-bar { position: fixed;", css, StringComparison.Ordinal);
        Assert.Contains(".answer-box:has(> .answer:empty) { display: none; }", css, StringComparison.Ordinal);
        Assert.Contains(".adventure-page, .setup, .table-page { padding-bottom: max(3rem, var(--answer-room, 0px)); }", css, StringComparison.Ordinal);
        Assert.Contains(".topbar:has(> .menu-button[aria-expanded=\"true\"]) { z-index: 12; }", css, StringComparison.Ordinal);
        // Else the gap would push it down where it lies over the header.
        Assert.Contains(".adventure-page > :not(:first-child, :empty, .answer-bar) { margin-top: 1rem; }", css, StringComparison.Ordinal);
    }

    [Fact]
    public void The_style_of_what_waits_stays_on_this_page()
    {
        // Other pages have a class "waiting" of their own: the wait for the host, and for the approval of an account.
        var css = File.ReadAllLines(Path.Join(BrowserModules.WwwRoot(), "css", "app.css"));
        var rules = css.Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"\.waiting(?![\w-])")).ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, line => Assert.StartsWith(".adventure-page > .waiting", line, StringComparison.Ordinal));
    }
}
