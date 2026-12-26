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
        _table = await Table.CreateAsync(_app, Sequence(Reply("The king never drowned. SECRET-BIBLE."), Reply("The tide turns.")));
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
}
