using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// What is typed into the setup's steps, the campaign bible's editor and the character forms is kept in the browser until it is saved or
/// discarded (#91, #98, #99, spec §8, wwwroot/js/drafts.js): the real web UI in a <see cref="BrowserTab"/> against the real server. How the steps
/// are saved is in <see cref="SetupStepsTests"/>.
/// </summary>
public sealed class UnsavedChangesTests : IAsyncLifetime
{
    private const string Unsaved = "You have unsaved changes.";
    private const string Back = "Your unsaved changes are back.";
    private const string Newer = "has been saved in the meantime";
    private const string Waiting = "There are unsaved changes here.";
    private const string Discard = "Discard changes";
    private const string ReallyDiscard = "Really discard?";
    private const string Continue = "Continue editing";
    private const string Bible = "The king never drowned. SECRET-BIBLE.";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;
    // What the DM's model answers, in order, and what it waits for first.
    private Func<HttpContext, Task> _script = Sequence(Reply(Bible), Reply("The tide turns."));
    private Task _hold = Task.CompletedTask;

    private string Adventure => $"#/adventures/{_table.Id}";
    private string Builder => $"{Adventure}/characters/new";
    private string Story => $"{Adventure}/setup/story";
    private string Rules => $"{Adventure}/setup/rules";

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, async context =>
        {
            await _hold;
            await _script(context);
        });
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        }
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    /// <summary>A tab of the host's browser (or of <paramref name="browser"/>).</summary>
    private BrowserTab Open(string hash, SimulatedBrowser? browser = null)
    {
        var tab = new BrowserTab(browser ?? new SimulatedBrowser(_table.Alice), hash);
        _tabs.Add(tab);
        return tab;
    }

    private BrowserTab Reload(BrowserTab tab)
    {
        _tabs.Remove(tab);
        var fresh = tab.Reload();
        _tabs.Add(fresh);
        return fresh;
    }

    /// <summary>Everything that throws the page away and builds it again.</summary>
    private async Task<BrowserTab> Rebuild(BrowserTab tab, string how)
    {
        var here = tab.Hash;
        switch (how)
        {
            case "another page":
                tab.Hash = "#/account";
                Assert.DoesNotContain(Discard, tab.Page);
                tab.Hash = here;
                return tab;
            case "language":
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
                Assert.Contains("Änderungen", tab.Page);
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'en'; lang.dispatch('change');");
                return tab;
            case "host action":
                var (_, carol) = (0, await _app.ActiveUser(_table.Admin, "carol"));
                (await carol.Client.PostAsJsonAsync("/api/adventures/join", new { code = (await _table.Alice.GetAdventure(_table.Id)).InviteCode })).EnsureSuccessStatusCode();
                // Another host action first, so the page shows the request; both rebuild it.
                tab.Press("New code").Press("Approve");
                Assert.Contains("carol", tab.Page);
                Assert.DoesNotContain("Approve", tab.Page);
                return tab;
            default:
                return Reload(tab);
        }
    }

    private static BrowserTab DiscardIn(BrowserTab tab) => tab.Press(Discard).Press(ReallyDiscard);

    private async Task StartedAsync()
    {
        await _table.StartOk();
        await _table.WaitForOpeningAsync();
    }

    /// <summary>Mira's sheet in Bob's browser with its edit form open, and what saves the form from elsewhere.</summary>
    private async Task<(BrowserTab Tab, string Sheet, Func<string, Task> SaveElsewhere)> EditingMiraAsync()
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var sheet = $"{Adventure}/characters/{mira.Id}";
        return (Open(sheet, new SimulatedBrowser(_table.Bob)).Press("Edit character"), sheet, async concept =>
            (await _table.Bob.PutAsJsonAsync($"/api/adventures/{_table.Id}/characters/{mira.Id}", new { name = "Mira", concept, appearance = "", background = "" }))
                .EnsureSuccessStatusCode());
    }

    private async Task<string> ConceptAsync() => Assert.Single(await _table.Bob.Characters(_table.Id)).Concept;

    /// <summary>The names in the editor of the attributes.</summary>
    private static string AttributeRows(BrowserTab tab) =>
        tab.Run("return [...document.getElementById('app').querySelectorAll('[name=\"attribute\"]')].map((i) => i.value).join(',');");

    private static BrowserTab AddAttribute(BrowserTab tab, string name)
    {
        tab.Press("Add attribute");
        tab.Run($"const rows = [...document.getElementById('app').querySelectorAll('[name=\"attribute\"]')]; rows.at(-1).value = '{name}'; rows.at(-1).dispatch('input');");
        return tab;
    }

    // ---- Read out (the page is no live region)

    [Fact]
    public async Task Each_note_of_a_form_is_read_out_once_when_it_changes()
    {
        var (tab, _, saveElsewhere) = await EditingMiraAsync();
        Assert.Equal("", tab.Heard());

        tab.Type("concept", "Harbour");
        Assert.Equal(Unsaved, tab.Heard());
        tab.Type("concept", "Harbour master");
        Assert.Equal("", tab.Heard());

        // Save does not save over a version from elsewhere, and only the note says why.
        await saveElsewhere("Saved on the phone");
        tab.Press("Save");
        Assert.Contains(Newer, tab.Heard());

        tab.Press(Discard);
        Assert.Equal(ReallyDiscard, tab.Heard());
        tab.Press(ReallyDiscard);
        Assert.Equal("Changes discarded.", tab.Heard());
    }

    [Fact]
    public void The_notes_of_a_step_are_read_out_too_and_again_at_each_visit()
    {
        var tab = Open(Story).Type("premise", "A city");
        Assert.Equal(Unsaved, tab.Heard());
        tab.Type("premise", "A city under the ice.");
        Assert.Equal("", tab.Heard());

        foreach (var _ in new[] { 1, 2 })
        {
            tab.Hash = "#/account";
            Assert.Equal("", tab.Heard());
            tab.Hash = Story;
            Assert.Equal(Back, tab.Heard());
        }
    }

    [Fact]
    public async Task A_note_is_not_read_out_again_when_the_page_is_rebuilt()
    {
        await StartedAsync();
        var tab = Open(Adventure).Press("Show the campaign bible").Press("Edit").Type("bible", "The king drowned twice.");
        tab.Heard();
        tab.Hash = "#/account";
        tab.Hash = Adventure;
        Assert.Equal(Waiting, tab.Heard());

        tab.Press("New code");

        Assert.Equal((await _table.Alice.GetAdventure(_table.Id)).InviteCode, tab.Run("return document.getElementById('app').querySelector('.invite-code').textContent;"));
        Assert.DoesNotContain("unsaved", tab.Heard());
    }

    [Fact]
    public async Task A_sheet_reads_out_only_the_note_that_is_on_the_page()
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var sheet = $"{Adventure}/characters/{mira.Id}";
        var tab = Open(sheet, new SimulatedBrowser(_table.Bob)).Press("Edit character").Type("appearance", "Grey coat");
        Assert.Equal(Unsaved, tab.Heard());

        tab.Press("Back");
        Assert.Equal(Waiting, tab.Heard());

        tab.Hash = "#/account";
        tab.Hash = sheet;
        Assert.Equal(Waiting, tab.Heard());

        tab.Press(Continue);
        Assert.Equal(Back, tab.Heard());

        // Left open: the form is there again, and the sheet's note is not.
        tab.Type("appearance", "Grey coat, patched");
        tab.Hash = "#/account";
        tab.Heard();
        tab.Hash = sheet;
        Assert.Equal(Back, tab.Heard());
    }

    [Fact]
    public async Task The_bibles_note_is_read_out_only_while_its_editor_is_closed()
    {
        await StartedAsync();
        var tab = Open(Adventure).Press("Show the campaign bible").Press("Edit").Type("bible", "The king drowned twice.");
        Assert.Equal(Unsaved, tab.Heard());

        // The page is rebuilt under the open editor, which is there again once the server has sent the bible.
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}/bible';");
        tab.Press("Pause");
        Assert.DoesNotContain(Waiting, tab.Heard());
        tab.Run("release();");
        Assert.Equal("The king drowned twice.", tab.Value("bible"));
        Assert.Equal(Back, tab.Heard());

        tab.PressIn("bible", "Back");
        Assert.Equal(Waiting, tab.Heard());
        tab.Press(Continue);
        Assert.Equal(Back, tab.Heard());
        tab.PressIn("bible", "Back");
        Assert.Equal(Waiting, tab.Heard());
    }

    [Fact]
    public void The_character_builder_reads_out_that_it_uses_the_saved_settings()
    {
        var tab = Open(Rules).Type("maxHp", "14");
        tab.Heard();

        tab.Hash = Builder;

        Assert.StartsWith("The adventure's settings have unsaved changes.", tab.Heard(), StringComparison.Ordinal);
    }

    // ---- Kept until saved or discarded

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task The_settings_are_back_after_the_page_was_rebuilt_and_nothing_was_saved(string how)
    {
        var tab = Open(Story).Type("premise", "A city\nunder the ice.");

        tab = await Rebuild(tab, how);

        Assert.Equal(("A city\nunder the ice.", "Fantasy"), (tab.Value("premise"), tab.Value("genre")));
        Assert.Contains(Back, tab.Page);
        // Told once: typing on changes nothing on the page.
        tab.Run("domChanges = 0;");
        tab.Type("premise", "A city\nunder the ice").Type("premise", "A city\nunder the ice.");
        Assert.Equal("0", tab.Run("return domChanges;"));
        Assert.Equal(Table.Premise, (await _table.Alice.GetAdventure(_table.Id)).Premise);
        tab.Press("Save and continue: Boundaries");
        Assert.Equal("A city\nunder the ice.", (await _table.Alice.GetAdventure(_table.Id)).Premise);
        Assert.Empty(tab.SessionStorage);

        tab.Hash = Rules;
        tab.Type("maxHp", "14");
        tab.Run("const radios = document.getElementById('app').querySelectorAll('[name=\"deathMode\"]'); for (const r of radios) r.checked = r.value === 'deadly'; radios[1].dispatch('change');");
        AddAttribute(tab.Press("Change attributes").Press("Remove attribute", 1), "Lore");

        tab = await Rebuild(tab, how);

        Assert.Equal(("14", "Strength,Wits,Charm,Lore"), (tab.Value("maxHp"), AttributeRows(tab)));
        Assert.Equal("deadly", tab.Run("return [...document.getElementById('app').querySelectorAll('[name=\"deathMode\"]')].find((r) => r.checked).value;"));
        var before = await _table.Alice.GetAdventure(_table.Id);
        Assert.Equal((10, "heroic", 4), (before.MaxHp, before.DeathMode, before.Attributes.Count(a => a != "Lore")));
        tab.Press("Apply attributes").Press("Save and continue: Players");
        var saved = await _table.Alice.GetAdventure(_table.Id);
        Assert.Equal((14, "deadly"), (saved.MaxHp, saved.DeathMode));
        Assert.Equal(["Strength", "Wits", "Charm", "Lore"], saved.Attributes);
        Assert.DoesNotContain(Discard, tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task A_new_characters_form_is_back_after_the_page_was_rebuilt(string how)
    {
        var tab = Open(Builder).Type("name", "Corin").Type("background", "Born at sea.").Press("Raise Wits").Press("Raise Wits").Press("Lower Charm");

        tab = await Rebuild(tab, how);

        Assert.Equal(("Corin", "Born at sea."), (tab.Value("name"), tab.Value("background")));
        Assert.Contains(Back, tab.Page);
        tab.Press("Create character");
        var corin = Assert.Single(await _table.Alice.Characters(_table.Id), c => c.Name == "Corin");
        Assert.Equal([0, 0, 2, -1], corin.Attributes.Select(a => a.Value));
        Assert.Equal($"{Adventure}/setup/players", tab.Hash);
        Assert.Empty(tab.SessionStorage);
        // The next form starts empty.
        tab.Hash = Builder;
        Assert.Equal("", tab.Value("name"));
    }

    [Fact]
    public async Task A_character_refused_while_the_user_was_away_can_be_sent_again()
    {
        var tab = Open(Builder).Type("name", "Mira");
        tab.Type("background", "Born at sea.");
        tab.Run($"hold = 'POST /api/adventures/{_table.Id}/characters';");
        tab.Press("Create character");
        tab.Hash = "#/account";
        tab.Hash = Builder;
        // Pressed while the first request is under way: the button works again afterwards.
        tab.Press("Create character");
        Assert.Contains("still being saved", tab.Page);
        Assert.True(tab.Offers("Create character"));
        tab.Run("release();");
        Assert.Contains("Not saved: ", tab.Page);

        tab.Type("name", "Corin").Press("Create character");
        Assert.Single(await _table.Alice.Characters(_table.Id), c => c.Name == "Corin");
    }

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task The_sheets_edit_forms_are_open_again_with_the_text_after_the_page_was_rebuilt(string how)
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var bob = new SimulatedBrowser(_table.Bob);
        var tab = Open($"{Adventure}/characters/{mira.Id}", bob).Press("Edit character").Type("background", "She found the coast again.");

        tab = await Rebuild(tab, how);

        Assert.Equal(("Mira", "She found the coast again."), (tab.Value("name"), tab.Value("background")));
        Assert.Contains(Back, tab.Page);
        tab.Press("Save");
        Assert.Contains("Character saved.", tab.Page);
        Assert.Equal("She found the coast again.", Assert.Single(await _table.Bob.Characters(_table.Id)).Background);

        tab.Press("Change attribute values").Press("Raise Charm");
        tab = await Rebuild(tab, how);
        Assert.Contains("Attribute values", tab.Page);
        tab.Press("Save");
        Assert.Equal([-1, 2, 3, 1], Assert.Single(await _table.Bob.Characters(_table.Id)).Attributes.Select(a => a.Value));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Going_back_to_the_sheet_keeps_the_changes_and_says_so()
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var bob = new SimulatedBrowser(_table.Bob);
        var tab = Open($"{Adventure}/characters/{mira.Id}", bob).Press("Edit character").Press("Back");
        Assert.DoesNotContain(Waiting, tab.Page);

        tab.Press("Edit character").Type("concept", "Harbour master").Press("Back");

        Assert.Contains("Exiled cartographer", tab.Page);
        Assert.Contains(Waiting, tab.Page);
        // The user closed the form: the sheet stays a sheet when they come back to it.
        tab = Reload(tab);
        Assert.Contains(Waiting, tab.Page);
        Assert.Equal("Harbour master", tab.Press(Continue).Value("concept"));
    }

    [Theory]
    [InlineData("another page")]
    [InlineData("host action")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task The_bibles_text_is_kept_and_stays_hidden_until_the_host_asks_for_it(string how)
    {
        await StartedAsync();
        var tab = Open(Adventure).Press("Show the campaign bible").Press("Edit").Type("bible", "SECRET-EDIT: the king drowned twice.");

        tab = await Rebuild(tab, how);

        if (how != "host action")
        {
            Assert.Contains(Waiting, tab.Page);
            Assert.DoesNotContain("SECRET", tab.Page);
            Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('[name=\"bible\"]');"));
            tab.Press(Continue);
        }
        else
        {
            // Rebuilt under the open editor by something else on the page: the editor is there again, but does not take the focus.
            Assert.Equal("undefined", tab.Run("return document.activeElement?.attributes.name === 'bible' && document.activeElement.isConnected || undefined;"));
        }
        Assert.Equal("SECRET-EDIT: the king drowned twice.", tab.Value("bible"));
        Assert.Contains(Back, tab.Page);
        Assert.DoesNotContain(Waiting, tab.Page);
        Assert.Equal(Bible, (await BibleAsync()).Text);

        tab.PressIn("bible", "Save");

        Assert.Equal("SECRET-EDIT: the king drowned twice.", (await BibleAsync()).Text);
        Assert.Contains("Campaign bible saved.", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    private async Task<BibleRow> BibleAsync() => (await _table.Alice.GetFromJsonAsync<BibleRow>($"/api/adventures/{_table.Id}/bible"))!;

    // ---- The note and discarding

    [Fact]
    public void A_form_says_once_that_it_has_unsaved_changes_and_discarding_brings_back_the_saved_version()
    {
        var tab = Open(Story);
        Assert.DoesNotContain(Unsaved, tab.Page);
        Assert.False(tab.Offers(Discard));

        tab.Type("premise", "A");
        Assert.Contains(Unsaved, tab.Page);
        // Nothing on the page changes with further typing, so a screen reader has nothing to read out.
        tab.Run("domChanges = 0;");
        tab.Type("premise", "A c").Type("premise", "A city").Type("tone", "Grim");
        Assert.Equal("0", tab.Run("return domChanges;"));

        tab.Press(Discard);
        Assert.Equal("A city", tab.Value("premise"));
        tab.Press(ReallyDiscard);

        Assert.Equal((Table.Premise, "Wistful"), (tab.Value("premise"), tab.Value("tone")));
        Assert.DoesNotContain(Unsaved, tab.Page);
        Assert.Contains("Changes discarded.", tab.Page);
        Assert.False(tab.Offers(Discard));
        Assert.Empty(tab.SessionStorage);

        // Typing back to what is saved leaves nothing unsaved.
        tab.Type("tone", "Grim");
        Assert.Contains(Unsaved, tab.Page);
        tab.Type("tone", "Wistful");
        Assert.DoesNotContain(Unsaved, tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Discarding_empties_a_new_character_and_restores_a_sheet_its_attributes_and_the_bible()
    {
        var tab = DiscardIn(Open(Builder).Type("name", "Corin").Press("Raise Wits"));
        Assert.Equal("", tab.Value("name"));
        Assert.DoesNotContain("+1", tab.Page);

        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var sheet = Open($"{Adventure}/characters/{mira.Id}", new SimulatedBrowser(_table.Bob)).Press("Edit character");
        DiscardIn(sheet.Type("name", "Mirabel"));
        Assert.Equal("Mira", sheet.Value("name"));
        sheet.Press("Back").Press("Change attribute values");
        DiscardIn(sheet.Press("Lower Wits"));
        Assert.Contains("+3", sheet.Page);
        Assert.Empty(sheet.SessionStorage);

        await StartedAsync();
        var bible = Open(Adventure).Press("Show the campaign bible").Press("Edit");
        DiscardIn(bible.Type("bible", "Nothing."));
        Assert.Equal(Bible, bible.Value("bible"));
        Assert.Empty(bible.SessionStorage);
    }

    [Fact]
    public async Task The_notes_are_german_in_the_german_ui()
    {
        (await _table.Alice.PutAsJsonAsync("/api/auth/me/language", new { language = "de" })).EnsureSuccessStatusCode();
        var tab = Open(Story).Type("premise", "Eine Stadt im Eis.");

        Assert.Contains("Du hast ungespeicherte Änderungen.", tab.Page);
        Assert.True(tab.Offers("Änderungen verwerfen"));
    }

    // ---- Starting with unsaved settings

    [Fact]
    public async Task Once_the_opening_is_written_the_open_feed_forgets_unsaved_settings_within_a_minute()
    {
        var tab = Open(Story).Type("premise", "A city under the ice.");
        tab.Hash = $"{Adventure}/feed";
        // Started from another tab.
        await StartedAsync();
        Assert.True(tab.WarnsOnClosing);

        tab.PassMinute();

        Assert.Equal($"{Adventure}/feed", tab.Hash);
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public async Task Without_unsaved_settings_the_adventure_starts_at_once()
    {
        Open(Adventure).Press("Start the adventure");

        Assert.Equal("active", (await _table.Adventure()).State);
        await _table.WaitForOpeningAsync();
    }

    [Fact]
    public async Task Settings_that_cannot_be_saved_do_not_start_the_adventure()
    {
        var tab = Open($"{Adventure}/setup/basics").Type("title", "");
        tab.Hash = "#/";
        tab.Hash = Adventure;

        tab.Press("Save changes");
        Assert.Contains("Please enter a title", tab.Page);
        tab.Press("Start the adventure");

        Assert.Equal("setup", (await _table.Adventure()).State);
        Assert.Contains("Not yet. This is still open:", tab.Page);
    }

    [Fact]
    public async Task A_start_the_server_refuses_says_why_and_shows_what_is_missing()
    {
        var tab = Open(Adventure);
        tab.Run($"hold = 'POST /api/adventures/{_table.Id}/start';");
        tab.Press("Start the adventure");
        long? none = null;
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { providerId = new { from = _table.ProviderId, to = none } })).EnsureSuccessStatusCode();

        tab.Run("release();");

        Assert.Equal((Adventure, "setup"), (tab.Hash, (await _table.Adventure()).State));
        Assert.Equal("1", tab.Run("return document.getElementById('app').querySelectorAll('.msg-error').length;"));
        Assert.Contains("No provider", tab.Page);
        Assert.True(tab.Offers("Start the adventure"));
    }

    /// <summary>The DM's answers when the bible or the opening fails, on its first try and its automatic retry, and the next start succeeds.</summary>
    private static Func<HttpContext, Task> FailingAt(string stage) => stage == "bible"
        ? Sequence(Failing("http_500"), Failing("http_500"), Reply(Bible), Reply("The tide turns."))
        : Sequence(Reply(Bible), Failing("http_500"), Failing("http_500"), Reply("The tide turns."));

    [Theory]
    [InlineData("bible")]
    [InlineData("opening")]
    public async Task A_start_that_fails_later_brings_the_unsaved_settings_and_attribute_values_back(string stage)
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var bob = Open($"{Adventure}/characters/{mira.Id}", new SimulatedBrowser(_table.Bob)).Press("Change attribute values").Press("Raise Charm");
        var tab = Open(Story).Type("premise", "A city under the ice.");
        var opening = new TaskCompletionSource();
        _hold = opening.Task;
        _script = FailingAt(stage);

        // Started from another tab, which does not know of them.
        Open(Adventure).Press("Start the adventure");

        // While the start is under way nothing of them is shown, and nothing dropped, whatever page is visited.
        foreach (var page in new[] { "#/", $"{Adventure}/characters/{mira.Id}", Adventure })
        {
            tab.Hash = page;
            Assert.DoesNotContain("A city under the ice.", tab.Page);
            Assert.False(tab.Offers(Discard));
            bob.Hash = page;
            Assert.False(bob.Offers(Discard));
            Assert.DoesNotContain(Waiting, bob.Page);
        }
        tab.PassMinute();
        opening.SetResult();
        Assert.Equal("setup", (await _table.WaitForOpeningAsync()).State);

        tab.Hash = "#/";
        tab.Hash = Story;
        Assert.Equal("A city under the ice.", tab.Value("premise"));
        Assert.Contains(Back, tab.Page);
        bob.Hash = $"{Adventure}/characters/{mira.Id}";
        Assert.Contains("+1", bob.Page);
        Assert.Contains(Back, bob.Page);

        // Started again, now for good: they do not come back.
        Open(Adventure).Press("Start again");
        Assert.Equal("active", (await _table.WaitForOpeningAsync()).State);
        tab.Hash = Adventure;
        Assert.DoesNotContain("A city under the ice.", tab.Page);
        Assert.Empty(tab.SessionStorage);
        bob.Hash = "#/";
        bob.Hash = $"{Adventure}/characters/{mira.Id}";
        Assert.False(bob.Offers(Discard));
        Assert.Empty(bob.SessionStorage);
    }

    [Fact]
    public void The_start_drops_the_drafts_of_the_settings_and_attribute_values_and_no_other()
    {
        var tab = Open("#/account");
        Assert.Equal("true | 7/bible, 7/characters/3/details, 7/characters/new, 7/codex/attributes, 70/settings/story, admin/settings/story, new-adventure | false",
            tab.Run("""
                const { draftKeys, dropDrafts, hasSetupDraft, setDraft, settleDrafts } = await import('./js/drafts.js');
                for (const key of ['7/settings/story', '7/settings/attributes', '7/characters/3/attributes', '7/bible', '7/characters/3/details',
                  '7/characters/new', '7/codex/attributes', '70/settings/story', 'admin/settings/story', 'new-adventure']) setDraft(key, { base: {}, values: {} });
                const before = hasSetupDraft();
                settleDrafts({ id: 7, state: 'active', turn: { round: 0, attempt: 1 } });
                const left = draftKeys().sort().join(', ');
                dropDrafts('70/settings/story');
                return [before, left, hasSetupDraft()].join(' | ');
                """));
    }

    [Fact]
    public void Text_of_the_old_settings_form_which_no_step_could_show_is_dropped()
    {
        var tab = Open(Story).Type("premise", "Typed here.");
        var kept = tab.SessionStorage["gq.drafts"];
        tab.SessionStorage["gq.drafts"] = kept.Replace($"\"{_table.Id}/settings/story\"", $"\"{_table.Id}/settings\"", StringComparison.Ordinal);
        Assert.NotEqual(kept, tab.SessionStorage["gq.drafts"]);

        tab = Reload(tab);

        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public void Nothing_is_kept_for_a_page_that_has_gone_even_when_no_draft_changed_while_it_was_shown()
    {
        var tab = Open(Story);
        Assert.Equal("1 0", tab.Run("""
            const { whileShown } = await import('./js/drafts.js');
            const node = document.createElement('div');
            let calls = 0;
            document.body.append(node);
            whileShown(node, () => { calls++; });
            const seen = [];
            type('premise', 'Typed here.');
            seen.push(calls);
            const never = document.createElement('div');
            let later = 0;
            // As a page is built: what it watches is set up before it is shown.
            whileShown(never, () => { later++; });
            document.body.append(never);
            never.remove();
            type('premise', 'Typed here, too.');
            seen.push(later);
            return seen.join(' ');
            """));
    }

    // ---- Unsaved settings and the rest of the setup

    [Fact]
    public void The_character_builder_says_that_it_uses_the_saved_settings_and_leads_back_to_them()
    {
        var tab = Open(Builder);
        Assert.DoesNotContain("saved attributes and HP", tab.Page);
        tab.Hash = Rules;
        tab.Type("maxHp", "15");

        tab.Hash = Builder;

        Assert.Contains("The adventure's settings have unsaved changes. This character uses the saved attributes and HP.", tab.Page);
        Assert.Contains("10 HP", tab.Page);
        tab.Press("Go to the settings");
        Assert.Equal((Rules, "15"), (tab.Hash, tab.Value("maxHp")));
        DiscardIn(tab);
        AddAttribute(tab.Press("Change attributes"), "Lore");
        tab.Hash = Builder;
        Assert.True(tab.Offers("Go to the settings"));

        // What the character does not depend on is not mentioned.
        tab.Hash = Rules;
        tab.Press("Cancel");
        tab.Hash = Story;
        tab.Type("premise", "A city under the ice.");
        tab.Hash = Builder;
        Assert.False(tab.Offers("Go to the settings"));
    }

    // ---- Drafts of another version of the form

    [Theory]
    [InlineData("delete d.values.tone; delete d.base.tone; d.values.gone = 'x'; d.base.gone = 'x';", "A city under the ice.", false)]
    [InlineData("d.values.tone = null; d.values.genre = ['Lore'];", "A city under the ice.", false)]
    [InlineData("d.values = null; d.base = null;", Table.Premise, true)]
    [InlineData("d.values = 'text';", Table.Premise, true)]
    [InlineData("stored.drafts = null;", Table.Premise, true)]
    [InlineData("for (const key in stored.drafts) stored.drafts[key] = null;", Table.Premise, true)]
    public void A_draft_that_does_not_fit_the_form_takes_what_is_missing_from_the_saved_version(string change, string premise, bool dropped)
    {
        var tab = Open(Story).Type("premise", "A city under the ice.");
        ChangeStored(tab, change);

        tab = Reload(tab);

        Assert.Equal((premise, "Wistful", "Fantasy"), (tab.Value("premise"), tab.Value("tone"), tab.Value("genre")));
        Assert.False(tab.Offers("Keep mine"));
        Assert.Equal(dropped, tab.SessionStorage.Count == 0);
        tab.Type("genre", "Horror").Press("Save and continue: Boundaries");
        Assert.Equal($"{Adventure}/setup/boundaries", tab.Hash);
    }

    private static void ChangeStored(BrowserTab tab, string change) => tab.Run($$"""
        const stored = JSON.parse(sessionStorage.getItem('gq.drafts'));
        const d = Object.values(stored.drafts)[0];
        {{change}}
        sessionStorage.setItem('gq.drafts', JSON.stringify(stored));
        """);

    [Fact]
    public void Attributes_that_do_not_fit_are_the_saved_ones_again()
    {
        var tab = AddAttribute(Open(Rules).Press("Change attributes"), "Lore");
        ChangeStored(tab, "d.values.attributes = [{ name: 'Lore' }];");

        tab = Reload(tab);

        Assert.Equal("Strength,Agility,Wits,Charm", AttributeRows(tab));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task A_character_draft_that_does_not_fit_does_not_break_its_form()
    {
        var tab = Open(Builder).Type("name", "Corin").Press("Raise Wits");
        tab.Run("sessionStorage.setItem('gq.drafts', sessionStorage.getItem('gq.drafts').replace(/\"attributes\":\\[\\{.*?\\]/, '\"attributes\":[null,3]'));");
        tab = Reload(tab);
        Assert.Equal("Corin", tab.Value("name"));

        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var sheet = Open($"{Adventure}/characters/{mira.Id}", new SimulatedBrowser(_table.Bob)).Press("Change attribute values").Press("Lower Wits");
        sheet.Run("const s = JSON.parse(sessionStorage.getItem('gq.drafts')); Object.values(s.drafts)[0].values = { Wits: 1 }; sessionStorage.setItem('gq.drafts', JSON.stringify(s));");
        sheet = Reload(sheet);
        Assert.Contains("+3", sheet.Page);
        Assert.Empty(sheet.SessionStorage);
    }

    // ---- A newer saved version

    [Fact]
    public async Task A_newer_saved_version_does_not_replace_the_text_that_is_back()
    {
        var (tab, sheet, saveElsewhere) = await EditingMiraAsync();
        tab.Type("concept", "Typed here");
        tab.Hash = "#/account";
        await saveElsewhere("Saved on the phone");
        tab.Hash = sheet;

        Assert.Equal("Typed here", tab.Value("concept"));
        Assert.Contains(Newer, tab.Page);
        // Still so after another rebuild.
        tab = Reload(tab);
        Assert.Contains(Newer, tab.Page);
        Assert.Equal("Saved on the phone", await ConceptAsync());

        DiscardIn(tab);
        Assert.Equal(("Saved on the phone", ""), (tab.Value("concept"), tab.Value("background")));
    }

    [Fact]
    public async Task Saving_over_a_version_saved_meanwhile_is_stopped_once()
    {
        var (tab, _, saveElsewhere) = await EditingMiraAsync();
        tab.Type("concept", "Typed here");
        await saveElsewhere("Saved on the phone");

        tab.Press("Save");

        Assert.Contains(Newer, tab.Page);
        Assert.Equal("Typed here", tab.Value("concept"));
        Assert.Equal("Saved on the phone", await ConceptAsync());
        // Yet another version: the page says so again, in other words, each time.
        foreach (var (saved, says) in new[] { ("On the tablet", "Yet another version"), ("On the phone again", Newer) })
        {
            await saveElsewhere(saved);
            tab.Press("Save");
            Assert.Contains(says, tab.Page);
            Assert.Equal(saved, await ConceptAsync());
        }
        tab.Press("Save");
        Assert.Equal("Typed here", await ConceptAsync());
    }

    [Fact]
    public async Task A_character_and_the_bible_saved_elsewhere_are_not_overwritten_unnoticed_either()
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var url = $"/api/adventures/{_table.Id}/characters/{mira.Id}";
        var sheet = Open($"{Adventure}/characters/{mira.Id}", new SimulatedBrowser(_table.Bob)).Press("Edit character").Type("concept", "Typed here");
        (await _table.Bob.PutAsJsonAsync(url, new { name = "Mira", concept = "Saved on the phone", appearance = "", background = "" })).EnsureSuccessStatusCode();
        sheet.Press("Save");
        Assert.Contains(Newer, sheet.Page);
        DiscardIn(sheet);
        Assert.Equal("Saved on the phone", sheet.Value("concept"));

        sheet.Press("Back").Press("Change attribute values").Press("Lower Wits");
        (await _table.Bob.PutAsJsonAsync($"{url}/attributes", new { attributes = CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0), ("Charm", 0)) })).EnsureSuccessStatusCode();
        sheet.Press("Save");
        Assert.Contains(Newer, sheet.Page);
        Assert.Equal(0, Assert.Single(await _table.Bob.Characters(_table.Id)).Attributes[2].Value);

        await StartedAsync();
        var bible = Open(Adventure).Press("Show the campaign bible").Press("Edit").Type("bible", "Typed here.");
        (await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/bible", new { text = "Saved on the phone." })).EnsureSuccessStatusCode();
        bible.PressIn("bible", "Save");
        Assert.Contains(Newer, bible.Page);
        Assert.Equal("Typed here.", bible.Value("bible"));
        Assert.Equal("Saved on the phone.", (await BibleAsync()).Text);
    }

    [Fact]
    public async Task A_new_character_keeps_what_still_fits_when_the_host_changes_the_attributes()
    {
        var tab = Open(Builder).Type("name", "Corin").Press("Raise Wits").Press("Raise Agility");
        tab.Hash = "#/account";
        (await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}", new
        {
            title = "The Sunken Crown", deathMode = "heroic", attributes = new[] { "Wits", "Lore" }, attributeMin = -2, attributeMax = 3, maxPlayers = 4, maxHp = 10,
            providerId = _table.ProviderId,
        })).EnsureSuccessStatusCode();
        tab.Hash = Builder;

        Assert.DoesNotContain(Newer, tab.Page);
        tab.Press("Create character");
        var corin = Assert.Single(await _table.Alice.Characters(_table.Id), c => c.Name == "Corin");
        Assert.Equal([("Wits", 1), ("Lore", 0)], corin.Attributes.Select(a => (a.Name, a.Value)));
    }

    [Fact]
    public async Task What_is_typed_while_a_save_is_under_way_is_not_lost_and_a_double_click_saves_once()
    {
        var (tab, sheet, _) = await EditingMiraAsync();
        tab.Type("concept", "First.");
        tab.Run($"requests.length = 0; hold = 'PUT /api/{sheet[2..]}';");
        tab.Press("Save");
        tab.Run("formOf(named('concept')).dispatch('submit');");
        tab.Type("concept", "First. Second.");
        tab.Run("release();");

        Assert.Equal("1", tab.Run("return requests.filter((r) => r.startsWith('PUT')).length;"));
        Assert.Equal("First.", await ConceptAsync());
        Assert.Equal("First. Second.", tab.Value("concept"));
        Assert.Contains(Back, tab.Page);
        Assert.DoesNotContain(Newer, tab.Page);
    }

    [Fact]
    public async Task A_save_that_ends_after_the_user_left_and_came_back_is_known_to_the_form_that_is_back()
    {
        var (tab, sheet, _) = await EditingMiraAsync();
        tab.Type("concept", "First.");
        tab.Run($"hold = 'PUT /api/{sheet[2..]}';");
        tab.Press("Save");
        tab.Hash = "#/account";
        tab.Hash = sheet;
        Assert.Contains(Back, tab.Page);

        tab.Run("release();");

        Assert.DoesNotContain(Back, tab.Page);
        Assert.Empty(tab.SessionStorage);
        tab.Type("concept", "First. Second.").Press("Save");
        Assert.Equal("First. Second.", await ConceptAsync());
    }

    // ---- Drafts that can no longer be saved

    [Fact]
    public async Task An_adventure_that_has_started_or_was_deleted_brings_no_settings_back()
    {
        var tab = Open(Story).Type("premise", "Typed here.");
        tab.Hash = "#/account";
        await StartedAsync();
        tab.Hash = Story;
        Assert.DoesNotContain("Typed here.", tab.Page);
        Assert.DoesNotContain(Discard, tab.Page);
        Assert.Empty(tab.SessionStorage);

        var other = await _table.Alice.CreateAdventureOk("Deleted soon");
        tab.Hash = $"#/adventures/{other.Id}/setup/story";
        tab.Type("premise", "Typed here.");
        tab.Hash = "#/account";
        Assert.NotEmpty(tab.SessionStorage);
        (await _table.Alice.DeleteAsync($"/api/adventures/{other.Id}")).EnsureSuccessStatusCode();
        // The list no longer has it, so nothing is left to warn about.
        tab.Hash = "#/";
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public async Task A_page_of_an_adventure_that_is_gone_drops_its_drafts()
    {
        var other = await _table.Alice.CreateAdventureOk("Deleted soon");
        var tab = Open($"#/adventures/{other.Id}/setup/story").Type("premise", "Typed here.");
        tab.Hash = "#/account";
        (await _table.Alice.DeleteAsync($"/api/adventures/{other.Id}")).EnsureSuccessStatusCode();
        tab.Hash = $"#/adventures/{other.Id}";

        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task A_character_that_changed_hands_or_was_built_elsewhere_brings_no_text_back()
    {
        var mira = Assert.Single(await _table.Bob.Characters(_table.Id));
        var tab = Open($"{Adventure}/characters/{mira.Id}", new SimulatedBrowser(_table.Bob)).Press("Edit character").Type("background", "Typed here.");
        tab.Hash = "#/account";
        (await _table.Alice.PostAsJsonAsync($"/api/adventures/{_table.Id}/players/{_table.BobMe.Id}/kick", new { npc = true, block = false })).EnsureSuccessStatusCode();
        await _table.Bob.JoinOk(_table.Alice, await _table.Alice.GetAdventure(_table.Id), _table.BobMe);
        tab.Hash = $"{Adventure}/characters/{mira.Id}";
        Assert.Contains("Mira", tab.Page);
        Assert.DoesNotContain(Waiting, tab.Page);
        Assert.False(tab.Offers(Discard));
        Assert.Empty(tab.SessionStorage);

        tab.Hash = Builder;
        tab.Type("name", "Corin");
        tab.Hash = "#/account";
        await _table.Bob.CreateCharacterOk(_table.Id, CharacterApi.Mira("Tarn"));
        tab.Hash = Builder;
        Assert.Equal("", tab.Value("name"));
        Assert.Empty(tab.SessionStorage);
    }

    // ---- Closing the tab

    [Fact]
    public void Closing_the_tab_warns_while_anything_is_unsaved_also_from_another_page()
    {
        var tab = Open(Story);
        Assert.False(tab.WarnsOnClosing);

        tab.Type("premise", "Typed here.");
        Assert.True(tab.WarnsOnClosing);
        tab.Hash = "#/account";
        Assert.True(tab.WarnsOnClosing);
        tab = Reload(tab);
        Assert.True(tab.WarnsOnClosing);
        tab.Hash = Story;
        tab.Press("Save and continue: Boundaries");
        Assert.False(tab.WarnsOnClosing);

        tab.Type("lines", "Typed again.");
        Assert.True(tab.WarnsOnClosing);
        Assert.False(DiscardIn(tab).WarnsOnClosing);
    }

    // ---- Whose drafts they are

    [Fact]
    public void Signing_out_drops_the_drafts_in_every_tab_and_another_user_never_sees_them()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        BrowserTab SignIn(BrowserTab tab, string name)
        {
            tab.Type("username", name).Type("password", Api.Password).Press("Sign in");
            tab.TellOtherTabs();
            return tab;
        }
        var first = SignIn(Open(Builder, browser), "alice");
        first.Hash = Builder;
        first.Type("background", "ALICES-SECRET");
        var second = Open(Builder, browser).Type("background", "ALICES-OTHER-SECRET");

        first.Press("Sign out");
        first.TellOtherTabs();

        foreach (var tab in new[] { first, second })
        {
            Assert.Empty(tab.SessionStorage);
            Assert.False(tab.WarnsOnClosing);
            Assert.True(tab.Offers("Sign in"));
        }
        // Not hers either once she is back: signing out was the end of them.
        SignIn(first, "alice").Hash = Builder;
        Assert.Equal("", first.Value("background"));
        first.Press("Sign out");
        SignIn(first, "bob");
        first.Hash = "#/";
        first.Hash = Builder;
        Assert.DoesNotContain("SECRET", string.Concat(first.SessionStorage.Values) + first.Page);
        Assert.DoesNotContain("SECRET", string.Concat(browser.LocalStorage.Values));
    }

    /// <summary>A browser of alice's own cookies with a tab in which she has typed something secret.</summary>
    private async Task<(SimulatedBrowser Browser, BrowserTab Tab)> TypedByAliceAsync()
    {
        var browser = new SimulatedBrowser(_app.Browser());
        (await browser.Client.Login("alice")).EnsureSuccessStatusCode();
        return (browser, Open(Builder, browser).Type("background", "ALICES-SECRET"));
    }

    [Fact]
    public async Task A_tab_closed_before_the_sign_out_and_opened_again_after_it_keeps_nothing()
    {
        var (browser, typed) = await TypedByAliceAsync();
        var closed = new Dictionary<string, string>(typed.SessionStorage);
        var other = Open("#/", browser);
        _tabs.Remove(typed);
        typed.Dispose();
        other.Press("Sign out");
        Assert.NotEmpty(closed);

        var reopened = new BrowserTab(browser, Builder, closed);
        _tabs.Add(reopened);

        Assert.True(reopened.Offers("Sign in"));
        Assert.Empty(reopened.SessionStorage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_key_pressed_while_a_tab_learns_of_the_sign_out_stores_nothing(bool told)
    {
        var (browser, tab) = await TypedByAliceAsync();
        var other = Open("#/", browser).Press("Sign out");
        tab.Run("hold = 'GET /api/auth/me';");
        if (told)
        {
            other.TellOtherTabs();
        }

        if (told)
        {
            // Her page is gone, although the server has not said yet who is there now.
            Assert.DoesNotContain("SECRET", tab.Page);
            Assert.False(tab.Offers("Sign out"));
        }
        else
        {
            tab.Type("background", "ALICES-SECRET, more of it");
            Assert.DoesNotContain("more of it", string.Concat(tab.SessionStorage.Values));
            other.TellOtherTabs();
        }
        Assert.Empty(tab.SessionStorage);
        tab.Run("release();");
        Assert.True(tab.Offers("Sign in"));
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }

    [Fact]
    public async Task A_key_pressed_while_the_tab_itself_signs_out_stores_nothing()
    {
        var (_, tab) = await TypedByAliceAsync();
        tab.Run("hold = 'POST /api/auth/logout';");
        tab.Press("Sign out").Type("background", "ALICES-SECRET, more of it");

        tab.Run("const field = named('background'); release(); await Promise.resolve(); for (let i = 0; i < 20; i++) { field.dispatch('input'); await Promise.resolve(); }");

        Assert.True(tab.Offers("Sign in"));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Signing_out_reaches_the_other_tabs_when_the_browser_has_no_room_for_more_site_data()
    {
        var (browser, tab) = await TypedByAliceAsync();
        var other = Open("#/", browser);
        browser.LocalStorageFull = true;

        other.Press("Sign out").TellOtherTabs();

        Assert.Empty(tab.SessionStorage);
        Assert.True(tab.Offers("Sign in"));
    }

    [Fact]
    public async Task After_the_session_ended_the_same_user_finds_the_text_again_but_another_one_does_not()
    {
        async Task<BrowserTab> TypedThenSignedOutByTheServer()
        {
            var browser = new SimulatedBrowser(_app.Browser());
            (await browser.Client.Login("alice")).EnsureSuccessStatusCode();
            var tab = Open(Builder, browser).Type("background", "ALICES-SECRET");
            // The session ends without a sign-out in the browser.
            (await browser.Client.PostAsync("/api/auth/logout", null)).EnsureSuccessStatusCode();
            tab = Reload(tab);
            Assert.True(tab.Offers("Sign in"));
            return tab;
        }

        var back = await TypedThenSignedOutByTheServer();
        back.Type("username", "alice").Type("password", Api.Password).Press("Sign in");
        back.Hash = Builder;
        Assert.Equal("ALICES-SECRET", back.Value("background"));

        var other = await TypedThenSignedOutByTheServer();
        other.Type("username", "bob").Type("password", Api.Password).Press("Sign in");
        Assert.Empty(other.SessionStorage);
        other.Hash = Builder;
        Assert.Equal("", other.Value("background"));
    }

    [Fact]
    public void A_browser_that_keeps_no_site_data_keeps_the_text_while_the_page_is_open()
    {
        var tab = Open(Story, new SimulatedBrowser(_table.Alice) { KeepsNoSiteData = true }).Type("premise", "Typed here.");
        tab.Hash = "#/account";
        Assert.True(tab.WarnsOnClosing);
        tab.Hash = Story;
        Assert.Equal("Typed here.", tab.Value("premise"));
        Assert.Contains(Back, tab.Page);

        tab = Reload(tab);
        Assert.Equal(Table.Premise, tab.Value("premise"));
        tab.Type("premise", "Typed again.").Press("Save and continue: Boundaries");
        Assert.Contains("All changes saved", tab.Page);
    }
}
