using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Accounts;
using GhostQuillDM.Tests.Infrastructure;
using Jint;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The ready-made story ideas and the suggestions to tap in the setup (#112, ADR-0034, wwwroot/js/story-ideas.js and js/views/ideas.js): the real web
/// UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class StoryIdeasTests : IAsyncLifetime
{
    private const string SaltRoad = "The Salt Road A caravan, a dried-up sea, a traitor";
    private const string SaltPremise = "A caravan crosses a dried-up sea. Something is still alive under the salt, and someone in the caravan is selling the way to it. The characters have hired on as guards.";
    private const string NightShift = "Night Shift A space station with one voice too many";
    private const string NightPremise = "Six people keep an old station running through the long night. Since yesterday a seventh voice answers on the radio. It knows the characters’ names.";
    private const string Filled = "Filled in “The Salt Road”: premise, genre and tone. Change whatever you like.";
    private const string Undo = "Undo";
    private const string AlsoDrop = "Also drop what was changed since?";
    private const string Changed = "“The Salt Road” was filled in here and has been changed since.";
    private const string SaveNext = "Save and continue: Boundaries";

    private static readonly (string, string, string) Own = (Table.Premise, "Fantasy", "Wistful");
    private static readonly (string, string, string) Salt = (SaltPremise, "Fantasy", "Tense");
    private static readonly (string, string, string) Night = (NightPremise, "Science fiction", "Dark");

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;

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
    private string Story => $"{Adventure}/setup/story";
    private string Boundaries => $"{Adventure}/setup/boundaries";

    private async Task Speak(string language) =>
        (await _table.Alice.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();

    private BrowserTab Open(string hash)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_table.Alice), hash);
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

    private Task<AdventureView> Saved() => _table.Alice.GetAdventure(_table.Id);

    private async Task<(string, string, string)> SavedStory()
    {
        var saved = await Saved();
        return (saved.Premise, saved.Genre, saved.Tone);
    }

    private static (string, string, string) Fields(BrowserTab tab) => (tab.Value("premise"), tab.Value("genre"), tab.Value("tone"));

    /// <summary>Presses a button that has the focus, as a tap or the space bar does.</summary>
    private static void Tap(BrowserTab tab, string label) =>
        tab.Run($"pressable({JsonSerializer.Serialize(label)})[0].focus(); press({JsonSerializer.Serialize(label)});");

    /// <summary>An attribute of the button with this label, or "undefined".</summary>
    private static string Attribute(BrowserTab tab, string label, string name) =>
        tab.Run($"return pressable({JsonSerializer.Serialize(label)})[0].attributes['{name}'];");

    private static bool IsTaken(BrowserTab tab, string suggestion) => Attribute(tab, suggestion, "aria-disabled") == "true";

    private static string ErrorAt(BrowserTab tab, string setting) =>
        tab.Run($"return document.getElementById('app').querySelector('[id=\"setting-{setting}-error\"]').textContent;");

    // ---- An idea fills the story

    [Theory]
    [InlineData("en", "en", "The Salt Road A caravan, a dried-up sea, a traitor", SaltPremise, "Fantasy", "Tense")]
    [InlineData("de", "en", "The Village Without Winter A strange gift, and its price",
        "For ten years no snow has fallen in the village, and nobody there speaks about why. Now the first child has disappeared, and the characters are asked to look for it.",
        "Mystery", "Dark")]
    [InlineData("en", "de", "Der schlechteste Einbruch der Stadt Gute Freunde, schlechter Plan",
        "Die Charaktere schulden dem falschen Bäcker Geld. Heute Nacht brechen sie ins Zunfthaus ein, um ein Kuchenrezept zu stehlen. Sie sind nicht die einzigen Einbrecher dort.",
        "Fantasy", "Unbeschwert")]
    [InlineData("de", "de", "Nachtschicht Eine Raumstation mit einer Stimme zu viel",
        "Sechs Leute halten eine alte Station durch die lange Nacht am Laufen. Seit gestern antwortet im Funk eine siebte Stimme. Sie kennt die Namen der Charaktere.",
        "Science-Fiction", "Düster")]
    public async Task An_idea_fills_the_story_in_the_language_of_the_adventure_and_is_saved_on_going_on(
        string ui, string language, string card, string premise, string genre, string tone)
    {
        await Speak(ui);
        var texts = (await _table.Alice.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{ui}.json"))!;
        var id = (await _table.Alice.CreateAdventureOk("Second", language)).Id;
        var tab = Open($"#/adventures/{id}/setup/story");
        Assert.Equal(("", "", ""), Fields(tab));
        // A page in the other language says that these texts are not in it.
        Assert.Equal(ui == language ? "undefined" : language, Attribute(tab, card, "lang"));
        Assert.Equal(ui == language ? "undefined" : language, Attribute(tab, "Horror", "lang"));

        Tap(tab, card);

        Assert.Equal((premise, genre, tone), Fields(tab));
        Assert.Contains(texts["draft.unsaved"], tab.Page);
        Assert.DoesNotContain("setup.", tab.Page);
        Assert.Equal("", (await _table.Alice.GetAdventure(id)).Premise);
        tab.Press(texts["setup.saveNext"].Replace("{name}", texts["setup.name.boundaries"], StringComparison.Ordinal));
        Assert.Equal($"#/adventures/{id}/setup/boundaries", tab.Hash);
        var saved = await _table.Alice.GetAdventure(id);
        Assert.Equal((premise, genre, tone), (saved.Premise, saved.Genre, saved.Tone));
    }

    [Fact]
    public async Task A_filled_in_idea_is_a_draft_like_typed_text()
    {
        var tab = Open(Story);
        Assert.Equal(Own, Fields(tab));
        Tap(tab, SaltRoad);
        Assert.True(tab.WarnsOnClosing);

        tab.Hash = "#/";
        tab.Hash = Adventure;
        Assert.Contains("Not saved yet: Story", tab.Page);
        tab.Hash = Story;
        Assert.Equal(Salt, Fields(tab));
        tab = Reload(tab);
        Assert.Equal(Salt, Fields(tab));
        Assert.Contains("Your unsaved changes are back.", tab.Page);
        Assert.Equal(Own, await SavedStory());

        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Own, Fields(tab));
        Assert.DoesNotContain("Filled in", tab.Page);
        Assert.False(tab.WarnsOnClosing);
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData("Keep mine", SaltPremise)]
    [InlineData("Take the other one", "On the phone.")]
    public async Task A_filled_in_idea_takes_part_in_the_question_about_somebody_elses_change(string answer, string premise)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new { premise = new { from = Table.Premise, to = "On the phone." } })).EnsureSuccessStatusCode();

        tab.Press(SaveNext);

        Assert.Equal(Story, tab.Hash);
        Assert.Contains("The other version: On the phone.", tab.Page);
        Assert.Equal("On the phone.", (await Saved()).Premise);
        tab.Press(answer).Press(SaveNext);
        Assert.Equal((premise, "Fantasy", "Tense"), await SavedStory());
    }

    // ---- What the host is told

    [Fact]
    public void What_was_filled_in_is_said_and_read_out_and_the_focus_stays_on_the_idea()
    {
        var tab = Open(Story);
        Assert.False(tab.Offers(Undo));
        Assert.Equal("undefined", Attribute(tab, SaltRoad, "aria-current"));
        tab.Heard();

        Tap(tab, SaltRoad);

        Assert.Contains(Filled, tab.Page);
        Assert.Contains(Filled, tab.Heard());
        Assert.Equal($"button: {SaltRoad}", tab.Focused);
        Assert.Equal("true", Attribute(tab, SaltRoad, "aria-current"));
        // Only as long as it is true.
        tab.Type("tone", "Tense and slow");
        Assert.Equal("undefined", Attribute(tab, SaltRoad, "aria-current"));
        tab.Type("tone", "Tense");
        Assert.Equal("true", Attribute(tab, SaltRoad, "aria-current"));
    }

    [Fact]
    public void Ideas_and_suggestions_are_buttons_that_do_not_send_the_form()
    {
        var tab = Open(Story);

        Assert.Equal("4 button", tab.Run("const ideas = [...document.getElementById('app').querySelectorAll('.idea')]; return `${ideas.length} ${[...new Set(ideas.map((b) => b.attributes.type))]}`;"));
        Assert.Equal("10 button", tab.Run("const all = [...document.getElementById('app').querySelectorAll('.suggestion')]; return `${all.length} ${[...new Set(all.map((b) => b.attributes.type))]}`;"));
    }

    // ---- Undo

    [Fact]
    public async Task Undo_brings_back_the_hosts_own_text_with_what_was_not_saved_yet()
    {
        var tab = Open(Story).Type("premise", "A city under the ice.").Type("genre", "");
        Tap(tab, SaltRoad);
        tab.Heard();

        Tap(tab, Undo);

        Assert.Equal(("A city under the ice.", "", "Wistful"), Fields(tab));
        Assert.False(tab.Offers(Undo));
        Assert.DoesNotContain("Filled in", tab.Page);
        Assert.Contains("Undone: “The Salt Road” has been taken out again.", tab.Heard());
        Assert.Equal($"button: {SaltRoad}", tab.Focused);
        tab.Press(SaveNext);
        Assert.Equal(("A city under the ice.", "", "Wistful"), await SavedStory());
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData("reload")]
    [InlineData("leaving the setup")]
    [InlineData("language")]
    [InlineData("going on, which saves")]
    [InlineData("going on and a reload")]
    public async Task The_way_back_is_still_there_after(string what)
    {
        var tab = Open(Story).Type("premise", "A city under the ice.");
        Tap(tab, SaltRoad);

        switch (what)
        {
            case "reload":
                tab = Reload(tab);
                break;
            case "leaving the setup":
                tab.Hash = "#/";
                tab.Hash = Story;
                break;
            case "language":
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
                Assert.True(tab.Offers("Rückgängig"));
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'en'; lang.dispatch('change');");
                break;
            default:
                tab.Press(SaveNext);
                Assert.Equal(Salt, await SavedStory());
                // Everything is saved, so the browser has nothing to warn about.
                Assert.False(tab.WarnsOnClosing);
                Assert.Contains("All changes saved", tab.Page);
                tab = what == "going on, which saves" ? tab : Reload(tab);
                tab.Press("Back: Story");
                break;
        }

        Assert.Contains(Filled, tab.Page);
        tab.Press(Undo);
        Assert.Equal(("A city under the ice.", "Fantasy", "Wistful"), Fields(tab));
        tab.Press(SaveNext);
        Assert.Equal(("A city under the ice.", "Fantasy", "Wistful"), await SavedStory());
    }

    [Fact]
    public void Undo_asks_before_it_drops_what_was_typed_after_the_tap()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Type("premise", $"{SaltPremise} One of them is my sister.");
        tab.Heard();

        Tap(tab, Undo);

        Assert.Equal(($"{SaltPremise} One of them is my sister.", "Fantasy", "Tense"), Fields(tab));
        Assert.Equal(AlsoDrop, tab.Heard());
        Tap(tab, AlsoDrop);
        Assert.Equal(Own, Fields(tab));
    }

    [Fact]
    public void Trying_several_ideas_leads_back_to_the_hosts_own_text_at_once()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        Tap(tab, SaltRoad);
        Tap(tab, NightShift);
        Assert.Equal(Night, Fields(tab));
        Assert.Contains("Filled in “Night Shift”", tab.Page);

        tab.Press(Undo);

        Assert.Equal(Own, Fields(tab));
        Assert.False(tab.Offers(Undo));
    }

    [Fact]
    public void An_idea_over_a_changed_one_can_be_undone_step_by_step()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Type("tone", "Tense and slow");
        Tap(tab, NightShift);

        tab.Press(Undo);

        Assert.Equal((SaltPremise, "Fantasy", "Tense and slow"), Fields(tab));
        Assert.Contains(Changed, tab.Page);
        tab.Press(Undo).Press(AlsoDrop);
        Assert.Equal(Own, Fields(tab));
        Assert.False(tab.Offers(Undo));
    }

    [Fact]
    public void Discarding_a_change_of_a_saved_idea_keeps_the_way_back_to_what_was_there_before_it()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext).Press("Back: Story").Type("tone", "Grim").Press("Discard changes").Press("Really discard?");
        Assert.Equal(Salt, Fields(tab));

        tab.Press(Undo);

        Assert.Equal(Own, Fields(tab));
    }

    [Fact]
    public void Discarding_an_idea_tried_over_a_saved_one_keeps_the_way_back_behind_the_saved_one()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext).Press("Back: Story").Type("tone", "Grim");
        Tap(tab, NightShift);
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Salt, Fields(tab));
        Assert.Contains(Filled, tab.Page);

        tab.Press(Undo);

        Assert.Equal(Own, Fields(tab));
    }

    // The tone that is changed before the step is saved, and what is done afterwards; then only that is discarded.
    [Theory]
    [InlineData("", "another idea", "save")]
    [InlineData("Grim", "typing", "save")]
    [InlineData("Grim", "another idea", "save")]
    [InlineData("", "undo", "save")]
    [InlineData("", "another idea", "list")]
    [InlineData("Grim", "typing", "checklist")]
    [InlineData("", "another idea", "save and reload")]
    [InlineData("", "another idea and reload", "save")]
    [InlineData("", "undo and reload", "save")]
    public async Task Discarding_a_later_change_never_takes_the_way_back_behind_a_saved_idea(string tone, string then, string save)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        if (tone.Length > 0)
        {
            tab.Type("tone", tone);
        }
        var saved = (SaltPremise, "Fantasy", tone.Length > 0 ? tone : "Tense");
        switch (save)
        {
            case "list":
                tab.Hash = $"{Adventure}/setup/rules";
                break;
            case "checklist":
                tab.Hash = "#/";
                tab.Hash = Adventure;
                tab.Press("Save changes");
                break;
            default:
                tab.Press(SaveNext);
                break;
        }
        Assert.Equal(saved, await SavedStory());
        tab = save.EndsWith("reload", StringComparison.Ordinal) ? Reload(tab) : tab;
        tab.Hash = Story;

        if (then.StartsWith("another idea", StringComparison.Ordinal))
        {
            Tap(tab, NightShift);
        }
        else if (then.StartsWith("undo", StringComparison.Ordinal))
        {
            tab.Press(Undo);
            Assert.Equal(Own, Fields(tab));
        }
        else
        {
            tab.Type("genre", "Fantasy!");
        }
        tab = then.EndsWith("reload", StringComparison.Ordinal) ? Reload(tab) : tab;
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(saved, Fields(tab));

        tab.Press(Undo);
        if (tone.Length > 0)
        {
            tab.Press(AlsoDrop);
        }
        Assert.Equal(Own, Fields(tab));
    }

    [Theory]
    [InlineData("typing")]
    [InlineData("another idea")]
    [InlineData("undo")]
    public async Task What_is_done_while_the_idea_is_being_saved_can_be_discarded_without_losing_the_way_back(string meanwhile)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        tab.Press(SaveNext);
        switch (meanwhile)
        {
            case "typing": tab.Type("tone", "Grim"); break;
            case "another idea": Tap(tab, NightShift); break;
            default: tab.Press(Undo); break;
        }
        tab.Run("release();");
        Assert.Equal((Story, Salt), (tab.Hash, await SavedStory()));

        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Salt, Fields(tab));
        tab.Press(Undo);

        Assert.Equal(Own, Fields(tab));
    }

    /// <summary>The next save reaches the server, but its answer never comes, or the page is told that there is no connection.</summary>
    private static void LoseTheAnswer(BrowserTab tab, bool told) =>
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => {{ if (init?.method !== 'PATCH') return real(url, init); globalThis.fetch = real; real(url, init); return {(told ? "Promise.reject(new TypeError('x'))" : "new Promise(() => {})")}; }};");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_whose_answer_was_lost_counts_as_one_when_a_later_change_is_discarded(bool told)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        LoseTheAnswer(tab, told);
        tab.Press(SaveNext);
        Assert.Equal((Story, Salt), (tab.Hash, await SavedStory()));
        tab.Type("tone", "Grim");
        tab = Reload(tab);
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Salt, Fields(tab));

        tab.Press(Undo);

        Assert.Equal(Own, Fields(tab));
    }

    [Fact]
    public async Task Discarding_after_a_save_without_an_answer_shows_the_idea_the_server_has_with_the_way_back()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        LoseTheAnswer(tab, told: true);
        tab.Press(SaveNext);
        Assert.Equal((Story, Salt), (tab.Hash, await SavedStory()));

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal(Salt, Fields(tab));
        Assert.Contains(Filled, tab.Page);
        Assert.False(tab.WarnsOnClosing);
        tab.Press(Undo);
        Assert.Equal(Own, Fields(tab));
    }

    [Fact]
    public async Task An_idea_saved_from_the_checklist_without_an_answer_keeps_the_way_back_over_somebody_elses_change()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Hash = "#/";
        tab.Hash = Adventure;
        LoseTheAnswer(tab, told: true);
        tab.Press("Save changes");
        Assert.Equal(Salt, await SavedStory());
        await Elsewhere(("tone", "Tense", "Grim"));

        tab.Hash = Story;
        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal((SaltPremise, "Fantasy", "Grim"), Fields(tab));
        UndoesAll(tab, Own);
    }

    [Theory]
    [InlineData(NightShift)]
    [InlineData(Undo)]
    public async Task No_idea_and_no_undo_can_be_tapped_while_a_discard_waits(string what)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        LoseTheAnswer(tab, told: true);
        tab.Press(SaveNext).Type("tone", "Not for the players");
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}';");
        tab.Press("Discard changes").Press("Really discard?");
        Assert.False(tab.Offers(what));

        tab.Run("release();");

        Assert.Equal((Salt, Salt), (Fields(tab), await SavedStory()));
        Assert.True(tab.Offers(what));
        tab.Press(Undo);
        Assert.Equal(Own, Fields(tab));
    }

    // The page last knew the host's own text as the saved one, but the server has the idea.
    [Theory]
    [InlineData("save")]
    [InlineData("list")]
    [InlineData("checklist")]
    [InlineData("reload")]
    public async Task Undo_after_a_save_without_an_answer_is_a_change_that_is_saved(string how)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        LoseTheAnswer(tab, told: true);
        tab.Press(SaveNext).Press(Undo);
        Assert.Equal((Own, Salt), (Fields(tab), await SavedStory()));
        Assert.True(tab.WarnsOnClosing);

        switch (how)
        {
            case "list":
                tab.Hash = $"{Adventure}/setup/rules";
                break;
            case "checklist":
                tab.Hash = "#/";
                tab.Hash = Adventure;
                tab.Press("Save changes");
                break;
            case "reload":
                tab = Reload(tab);
                Assert.Equal(Own, Fields(tab));
                tab.Press(SaveNext);
                break;
            default:
                tab.Press(SaveNext);
                break;
        }

        Assert.Equal(Own, await SavedStory());
        tab.Hash = Story;
        Assert.Equal(Own, Fields(tab));
        Assert.Empty(tab.SessionStorage);
    }

    // Neither what was sent nor what was there before is on the server any more, but the host has changed the premise twice.
    [Theory]
    [InlineData("undo", "save")]
    [InlineData("typing", "save")]
    [InlineData("undo", "checklist")]
    [InlineData("undo", "reload")]
    public async Task The_hosts_own_text_put_back_after_a_save_without_an_answer_is_not_replaced_without_a_question(string back, string how)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        LoseTheAnswer(tab, told: true);
        tab.Press(SaveNext);
        if (back == "undo")
        {
            tab.Press(Undo);
        }
        else
        {
            tab.Type("premise", Own.Item1).Type("tone", Own.Item3);
        }
        await Elsewhere(("premise", SaltPremise, "From the phone."));

        switch (how)
        {
            case "checklist":
                tab.Hash = "#/";
                tab.Hash = Adventure;
                tab.Press("Save changes");
                Assert.Contains("“Story” was not saved.", tab.Page);
                tab.Hash = Story;
                break;
            case "reload":
                tab = Reload(tab);
                break;
            default:
                tab.Press(SaveNext);
                break;
        }

        Assert.Contains("“Premise” was changed in another tab or on another device.", tab.Page);
        Assert.Contains("The other version: From the phone.", tab.Page);
        Assert.Equal((Own, "From the phone."), (Fields(tab), (await SavedStory()).Item1));
        tab.Press("Keep mine").Press(SaveNext);
        Assert.Equal(Own, await SavedStory());
    }

    [Fact]
    public async Task After_a_save_that_failed_and_a_discard_nothing_the_host_typed_is_lost()
    {
        var tab = Open(Story).Type("premise", "Typed.");
        Tap(tab, SaltRoad);
        tab.Run("offline = true;");
        tab.Press(SaveNext);
        tab.Run("offline = false;");
        Assert.Equal((Story, Salt), (tab.Hash, Fields(tab)));

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal((Own, Own), (Fields(tab), await SavedStory()));
        // The page cannot know that the server did not get it, so the way back stays.
        Assert.Contains(Changed, tab.Page);
        Assert.False(tab.WarnsOnClosing);
        tab.Press(Undo).Press(AlsoDrop);
        Assert.Equal(("Typed.", "Fantasy", "Wistful"), Fields(tab));
    }

    [Fact]
    public void After_a_save_that_failed_the_way_back_behind_the_saved_idea_is_there_too()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext).Press("Back: Story").Press(Undo).Type("premise", "Typed.");
        Tap(tab, NightShift);
        tab.Run("offline = true;");
        tab.Press(SaveNext).Press(SaveNext);
        tab.Run("offline = false;");
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Salt, Fields(tab));

        tab.Press(Undo).Press(AlsoDrop);
        Assert.Equal(("Typed.", "Fantasy", "Wistful"), Fields(tab));
        tab.Press(Undo).Press(AlsoDrop);

        Assert.Equal(Own, Fields(tab));
        Assert.False(tab.Offers(Undo));
    }

    [Fact]
    public void After_a_reload_and_a_save_that_failed_each_tap_is_undone_once()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Type("tone", "Grim");
        Tap(tab, NightShift);
        // The first try is kept over the reload, the second one after it.
        foreach (var reload in new[] { true, false })
        {
            tab.Run("offline = true;");
            tab.Press(SaveNext);
            tab.Run("offline = false;");
            tab = reload ? Reload(tab) : tab;
        }
        tab.Type("genre", "Western").Press("Discard changes").Press("Really discard?");
        Assert.Equal(Own, Fields(tab));

        tab.Press(Undo).Press(AlsoDrop);
        Assert.Equal((SaltPremise, "Fantasy", "Grim"), Fields(tab));
        tab.Press(Undo).Press(AlsoDrop);

        Assert.Equal(Own, Fields(tab));
        Assert.False(tab.Offers(Undo));
    }

    [Fact]
    public async Task An_undo_that_was_saved_ends_the_way_back()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext).Press("Back: Story").Press(Undo).Press(SaveNext);

        Assert.Equal(Own, await SavedStory());
        Assert.Empty(tab.SessionStorage);
        tab.Press("Back: Story");
        Assert.False(tab.Offers(Undo));
    }

    // ---- Undo and somebody else's change

    private async Task Elsewhere(params (string Setting, string From, string To)[] changes) =>
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", changes.ToDictionary(c => c.Setting, c => new { from = c.From, to = c.To })))
            .EnsureSuccessStatusCode();

    /// <summary>Undo asks first, and then every field is as it was before the tap.</summary>
    private static void UndoesAll(BrowserTab tab, (string, string, string) before)
    {
        var now = Fields(tab);
        Assert.Contains(Changed, tab.Page);
        tab.Press(Undo);
        Assert.Equal(now, Fields(tab));
        tab.Press(AlsoDrop);
        Assert.Equal(before, Fields(tab));
        Assert.False(tab.Offers(Undo));
    }

    [Theory]
    [InlineData("before the idea was saved")]
    [InlineData("before the idea was saved, and a reload")]
    [InlineData("after the idea was saved")]
    public async Task Undo_asks_before_it_replaces_what_somebody_else_has_changed(string when)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        if (when.StartsWith("after", StringComparison.Ordinal))
        {
            tab.Press(SaveNext);
        }
        await Elsewhere(("genre", "Fantasy", "Horror"));
        if (when.EndsWith("reload", StringComparison.Ordinal))
        {
            tab = Reload(tab);
        }
        else
        {
            if (when.StartsWith("before", StringComparison.Ordinal))
            {
                tab.Press(SaveNext);
            }
            tab.Press("Back: Story");
        }
        Assert.Equal((SaltPremise, "Horror", "Tense"), Fields(tab));

        UndoesAll(tab, Own);
        tab.Press(SaveNext);
        Assert.Equal(Own, await SavedStory());
    }

    [Theory]
    [InlineData("Wistful")]
    [InlineData("Tense")]
    public async Task A_word_added_elsewhere_does_not_end_the_way_back_to_the_hosts_own_premise(string tone)
    {
        // With "Tense", genre and tone are the idea's from the beginning.
        var tab = Open(Story).Type("tone", tone).Press(SaveNext).Press("Back: Story");
        Tap(tab, SaltRoad);
        tab.Press(SaveNext);
        await Elsewhere(("premise", SaltPremise, $"{SaltPremise} Beware."));

        tab.Press("Back: Story");

        Assert.Equal(($"{SaltPremise} Beware.", "Fantasy", "Tense"), Fields(tab));
        UndoesAll(tab, (Table.Premise, "Fantasy", tone));
    }

    [Theory]
    [InlineData("Keep mine")]
    [InlineData("Take the other one")]
    public async Task An_answer_about_somebody_elses_change_does_not_end_the_way_back_to_what_was_typed(string answer)
    {
        var tab = Open(Story).Type("premise", "Typed.");
        Tap(tab, SaltRoad);
        await Elsewhere(("premise", Table.Premise, "On the phone."));
        tab.Press(SaveNext).Press(answer);

        tab.Press(Undo);
        if (answer != "Keep mine")
        {
            tab.Press(AlsoDrop);
        }

        Assert.Equal(("Typed.", "Fantasy", "Wistful"), Fields(tab));
    }

    [Fact]
    public async Task The_way_back_is_there_when_nothing_of_the_idea_is_left()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext);
        await Elsewhere(("premise", SaltPremise, "On the phone."), ("genre", "Fantasy", "Horror"), ("tone", "Tense", "Grim"));

        tab.Press("Back: Story");

        Assert.Equal(("On the phone.", "Horror", "Grim"), Fields(tab));
        Assert.DoesNotContain("Filled in", tab.Page);
        UndoesAll(tab, Own);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discarding_instead_of_answering_keeps_the_way_back_over_somebody_elses_change(bool keptMineFirst)
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext).Press("Back: Story").Type("tone", "Slow");
        await Elsewhere(("tone", "Tense", "Grim"));
        tab.Press(SaveNext);
        Assert.Contains("The other version: Grim", tab.Page);
        if (keptMineFirst)
        {
            tab.Press("Keep mine");
        }

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal((SaltPremise, "Fantasy", "Grim"), Fields(tab));
        UndoesAll(tab, Own);
    }

    [Fact]
    public void The_note_says_only_what_is_true_after_a_change()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        Assert.DoesNotContain(Changed, tab.Page);

        tab.Type("premise", "Something else.").Type("genre", "Western").Type("tone", "Grim");

        Assert.Contains(Changed, tab.Page);
        Assert.DoesNotContain("premise, genre and tone", tab.Page);
        tab.Press(Undo).Press(AlsoDrop);
        Assert.Equal(Own, Fields(tab));
    }

    [Fact]
    public async Task What_an_idea_replaced_is_forgotten_with_the_start_and_with_the_sign_out()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.Press(SaveNext);
        Assert.Contains("drowned kingdom", tab.SessionStorage["gq.drafts"]);

        var other = Open(Story);
        Tap(other, SaltRoad);
        other.Run("const real = fetch; globalThis.fetch = (url, init) => (url.endsWith('/logout') ? Promise.resolve({ status: 204, ok: true, headers: { get: () => null } }) : real(url, init));");
        other.Press("Sign out");
        Assert.DoesNotContain("drowned kingdom", string.Concat(other.SessionStorage.Values));

        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        tab.Hash = "#/";
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void A_kept_way_back_that_cannot_be_read_does_no_harm()
    {
        var tab = Open(Story);
        Tap(tab, SaltRoad);
        tab.SessionStorage["gq.drafts"] = tab.SessionStorage["gq.drafts"].Replace("\"before\"", "\"earlier\"", StringComparison.Ordinal);

        tab = Reload(tab);

        Assert.Equal(Salt, Fields(tab));
        Assert.False(tab.Offers(Undo));
        Tap(tab, NightShift);
        tab.Press(Undo);
        Assert.Equal(Salt, Fields(tab));
    }

    // ---- Suggestions for genre and tone

    [Fact]
    public async Task A_suggestion_replaces_another_one_and_stands_beside_the_hosts_own_words()
    {
        var tab = Open(Story).Type("genre", "").Type("tone", "Slow and strange.");
        tab.Heard();

        Tap(tab, "Horror");
        Assert.Equal("Horror", tab.Value("genre"));
        Assert.Equal("“Horror” is now in “Genre”.", tab.Heard());
        Assert.Equal("button: Horror", tab.Focused);
        Tap(tab, "Western");
        Assert.Equal("Western", tab.Value("genre"));
        Tap(tab, "Dark");
        Assert.Equal("Slow and strange, Dark", tab.Value("tone"));
        Tap(tab, "Dry humour");

        tab.Press(SaveNext);
        Assert.Equal((Table.Premise, "Western", "Slow and strange, Dry humour"), await SavedStory());
    }

    [Theory]
    [InlineData("", "Dark")]
    [InlineData("  ", "Dark")]
    [InlineData("heroic", "Dark")]
    [InlineData("Heroic;", "Dark")]
    [InlineData("Slow", "Slow, Dark")]
    [InlineData("Slow,", "Slow, Dark")]
    [InlineData("Slow; ", "Slow, Dark")]
    [InlineData("Slow, Heroic", "Slow, Dark")]
    [InlineData("Slow, Tense, Heroic.", "Slow, Tense, Dark")]
    [InlineData("Heroic, slow", "Heroic, slow, Dark")]
    [InlineData("Slow, not heroic", "Slow, not heroic, Dark")]
    [InlineData("Slow and heroic", "Slow and heroic, Dark")]
    [InlineData("Slow!", "Slow!, Dark")]
    public void Only_a_suggestion_at_the_end_gives_way_to_the_next_one(string tone, string then)
    {
        var tab = Open(Story).Type("tone", tone);

        Tap(tab, "Dark");

        Assert.Equal(then, tab.Value("tone"));
    }

    [Fact]
    public void A_suggestion_that_does_not_fit_is_not_added_and_the_page_says_so_without_calling_the_field_wrong()
    {
        const string notAdded = "“Western” was not added: at most 100 characters fit in here.";
        var own = new string('x', 95);
        var tab = Open(Story).Type("genre", own);
        tab.Heard();

        Tap(tab, "Western");

        Assert.Equal((own, "", notAdded), (tab.Value("genre"), ErrorAt(tab, "genre"), tab.Heard()));
        Assert.Contains(notAdded, tab.Page);
        Assert.Equal("undefined", tab.Run("return named('genre').attributes['aria-invalid'];"));
        tab.Type("genre", "x");
        Assert.DoesNotContain("not added", tab.Page);
        Tap(tab, "Western");
        Assert.Equal("x, Western", tab.Value("genre"));
    }

    // ---- Suggestions for the boundaries

    [Fact]
    public async Task A_boundary_is_added_as_a_line_and_leaves_what_is_there()
    {
        var tab = Open(Boundaries).Type("lines", "No spiders\n");
        Assert.Contains("Ask your group.", tab.Page);
        Assert.Contains("Tap to add:", tab.Page);
        tab.Heard();

        Tap(tab, "Harm to children");
        Assert.Contains("“Harm to children” is now in “Never in the story (lines)”.", tab.Heard());
        Tap(tab, "Cruelty to animals");
        Tap(tab, "Sex");

        Assert.Equal("No spiders\nHarm to children\nCruelty to animals", tab.Value("lines"));
        Assert.Equal("Torture\nSex", tab.Value("veils"));
        Assert.Equal("button: Sex", tab.Focused);
        tab.Press("Save and continue: Rules");
        Assert.Equal(("No spiders\nHarm to children\nCruelty to animals", "Torture\nSex"), ((await Saved()).Lines, (await Saved()).Veils));
    }

    [Fact]
    public void What_is_in_the_text_already_cannot_be_added_again_until_it_is_gone()
    {
        // Saved as "No harm to children" and "Torture".
        var tab = Open(Boundaries);
        Assert.True(IsTaken(tab, "Harm to children"));
        Assert.True(IsTaken(tab, "Torture"));
        Assert.False(IsTaken(tab, "Sexual violence"));
        tab.Heard();

        Tap(tab, "Torture");
        Assert.Equal(("Torture", ""), (tab.Value("veils"), tab.Heard()));
        Assert.DoesNotContain("You have unsaved changes.", tab.Page);

        // Part of a word is not the word.
        tab.Type("veils", "sexual violence");
        Assert.False(IsTaken(tab, "Sex"));
        Assert.False(IsTaken(tab, "Torture"));
        tab.Type("veils", "nothing of SEX, please");
        Assert.True(IsTaken(tab, "Sex"));
        tab.Press("Discard changes").Press("Really discard?");
        Assert.True(IsTaken(tab, "Torture"));
        Assert.False(IsTaken(tab, "Sex"));
    }

    [Fact]
    public async Task An_umlaut_typed_as_letter_and_mark_is_the_same_letter()
    {
        var id = (await _table.Alice.CreateAdventureOk("Second", "de")).Id;
        var tab = Open($"#/adventures/{id}/setup/story");
        // Without globalization data, as in these tests, .NET and so the script engine cannot do what every browser does here.
        tab.Run("String.prototype.normalize = function (form) { return form === 'NFC' ? this.replace(/u\\u0308/g, 'ü') : String(this); };");
        tab.Type("tone", "du\u0308ster");

        Assert.True(IsTaken(tab, "Düster"));
    }

    [Fact]
    public void A_boundary_that_does_not_fit_is_not_added()
    {
        var own = new string('x', 1990);
        var tab = Open(Boundaries).Type("veils", own);

        Tap(tab, "Detailed gore");

        Assert.Equal((own, ""), (tab.Value("veils"), ErrorAt(tab, "veils")));
        Assert.Contains("“Detailed gore” was not added: at most 2000 characters fit in here.", tab.Page);
    }

    // ---- The texts

    [Fact]
    public void Every_adventure_language_has_the_same_set_of_ideas_and_suggestions()
    {
        using var engine = new Engine(options => options.EnableModules(BrowserModules.WwwRoot()));
        var json = engine.Modules.Import("./js/story-ideas.js").Get("STORY_IDEAS");
        var sets = JsonSerializer.Deserialize<Dictionary<string, IdeaSet>>(
            engine.SetValue("ideas", json).Evaluate("JSON.stringify(ideas)").AsString(), JsonSerializerOptions.Web)!;

        Assert.Equal(Languages.Supported.Order(StringComparer.Ordinal), sets.Keys.Order(StringComparer.Ordinal));
        var english = sets["en"];
        Assert.Equal((4, 5, 5, 4, 3), (english.Ideas.Count, english.Genre.Count, english.Tone.Count, english.Lines.Count, english.Veils.Count));
        Assert.All(sets.Values, set =>
        {
            // Idea by idea and suggestion by suggestion, in the same order: the same genre and tone in each language.
            Assert.Equal(english.Ideas.Select(i => (english.Genre.IndexOf(i.Genre), english.Tone.IndexOf(i.Tone))),
                set.Ideas.Select(i => (set.Genre.IndexOf(i.Genre), set.Tone.IndexOf(i.Tone))));
            Assert.Equal((5, 5, 4, 3), (set.Genre.Count, set.Tone.Count, set.Lines.Count, set.Veils.Count));
            Assert.All(set.Ideas, idea =>
            {
                Assert.Contains(idea.Genre, set.Genre);
                Assert.Contains(idea.Tone, set.Tone);
                Assert.InRange(idea.Premise.Length, 1, 4000);
                Assert.False(string.IsNullOrWhiteSpace(idea.Title) || string.IsNullOrWhiteSpace(idea.Line));
            });
            Assert.All([.. set.Genre, .. set.Tone, .. set.Lines, .. set.Veils], text => Assert.Equal(text.Trim(), Assert.IsType<string>(text)));
            Assert.All([set.Genre, set.Tone, set.Lines, set.Veils, [.. set.Ideas.Select(i => i.Title)]], list => Assert.Equal(list.Count, list.Distinct().Count()));
        });
    }

    private sealed record Idea(string Title, string Line, string Premise, string Genre, string Tone);

    private sealed record IdeaSet(List<Idea> Ideas, List<string> Genre, List<string> Tone, List<string> Lines, List<string> Veils);
}
