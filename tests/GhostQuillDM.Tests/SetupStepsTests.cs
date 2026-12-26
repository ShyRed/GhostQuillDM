using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The host's setup in six steps with a checklist (#99, ADR-0034, wwwroot/js/views/setup.js and js/settings-draft.js): the real web UI in a
/// <see cref="BrowserTab"/> against the real server. What a draft survives is in <see cref="UnsavedChangesTests"/>.
/// </summary>
public sealed class SetupStepsTests : IAsyncLifetime
{
    private const string Bible = "The king never drowned.";
    private const string Asked = "was changed in another tab or on another device.";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private Table _table = null!;
    private Dictionary<string, string> _texts = null!;
    private Func<Microsoft.AspNetCore.Http.HttpContext, Task> _script = Sequence(Reply(Bible), Reply("The tide turns."));

    public async Task InitializeAsync()
    {
        _table = await Table.CreateAsync(_app, context => _script(context));
        await Speak("en");
    }

    public async Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        await _table.DisposeAsync();
        _app.Dispose();
    }

    private string Adventure => $"#/adventures/{_table.Id}";
    private string Step(string name) => $"{Adventure}/setup/{name}";

    /// <summary>Sets the UI language of alice and bob, and the texts <see cref="T"/> looks up.</summary>
    private async Task Speak(string language)
    {
        foreach (var user in new[] { _table.Alice, _table.Bob })
        {
            (await user.PutAsJsonAsync("/api/auth/me/language", new { language })).EnsureSuccessStatusCode();
        }
        _texts = (await _table.Alice.GetFromJsonAsync<Dictionary<string, string>>($"/i18n/{language}.json"))!;
    }

    /// <summary>A text of the UI in the chosen language, its placeholders filled in.</summary>
    private string T(string key, params (string Name, string Value)[] values) =>
        values.Aggregate(_texts[key], (text, value) => text.Replace($"{{{value.Name}}}", value.Value, StringComparison.Ordinal));

    private string SaveNext(string step) => T("setup.saveNext", ("name", T($"setup.name.{step}")));

    private BrowserTab Open(string hash, HttpClient? who = null)
    {
        var tab = new BrowserTab(new SimulatedBrowser(who ?? _table.Alice), hash);
        _tabs.Add(tab);
        return tab;
    }

    private Task<AdventureView> Saved() => _table.Alice.GetAdventure(_table.Id);

    /// <summary>Another tab or device saves one setting.</summary>
    private async Task Elsewhere(string setting, object? from, object? to) =>
        (await _table.Alice.PatchAsJsonAsync($"/api/adventures/{_table.Id}", new Dictionary<string, object> { [setting] = new { from, to } })).EnsureSuccessStatusCode();

    /// <summary>Clicks the step's link in the list of steps.</summary>
    private static void GoTo(BrowserTab tab, string step) =>
        tab.Run($"const link = [...document.getElementById('app').querySelector('.steps').querySelectorAll('a')].find((a) => a.attributes.href.endsWith('/{step}')); location.hash = link.attributes.href;");

    private static string StepLink(BrowserTab tab, string step) =>
        tab.Run($"return [...document.getElementById('app').querySelector('.steps').querySelectorAll('a')].find((a) => a.attributes.href.endsWith('/{step}')).textContent;");

    /// <summary>Enter in a field: the browser first tells the change, then submits its form.</summary>
    private static void PressEnter(BrowserTab tab, string name) =>
        tab.Run($"const f = named('{name}'); f.focus(); f.dispatch('change'); formOf(f).dispatch('submit');");

    /// <summary>What the page says is wrong with a setting, at its field.</summary>
    private static string ErrorAt(BrowserTab tab, string setting) =>
        tab.Run($"return document.getElementById('app').querySelector('[id=\"setting-{setting}-error\"]').textContent;");

    private static string AttributeNames(BrowserTab tab) =>
        tab.Run("return [...document.getElementById('app').querySelectorAll('[name=\"attribute\"]')].map((i) => i.value).join(',');");

    /// <summary>The next request with this method fails as without a connection.</summary>
    private static void FailNext(BrowserTab tab, string method) =>
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => {{ if (init?.method === '{method}') {{ globalThis.fetch = real; return Promise.reject(new TypeError('x')); }} return real(url, init); }};");

    /// <summary>The next request with this method reaches the server, but its answer does not reach the page.</summary>
    private static void LoseAnswer(BrowserTab tab, string method) =>
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => {{ if (init?.method !== '{method}') return real(url, init); globalThis.fetch = real; return real(url, init).then(() => {{ throw new TypeError('x'); }}); }};");

    /// <summary>The next request with this method waits, and fails as without a connection when the script calls <c>lose()</c>.</summary>
    private static void LoseNext(BrowserTab tab, string method) =>
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => {{ if (init?.method !== '{method}') return real(url, init); globalThis.fetch = real; return new Promise((_, reject) => {{ globalThis.lose = () => reject(new TypeError('x')); }}); }};");

    /// <summary>The checklist's lines of one kind: ok, miss or note.</summary>
    private static string Lines(BrowserTab tab, string kind) =>
        tab.Run($"return [...document.getElementById('app').querySelectorAll('li')].filter((li) => li.classes.has('check-{kind}')).map((li) => li.textContent).join(' | ');");

    // ---- Through the steps

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task A_new_adventure_goes_step_by_step_to_its_start(string language)
    {
        await Speak(language);
        var tab = Open("#/adventures/new");
        Assert.Contains(T("setup.step", ("number", "1"), ("all", "6"), ("name", T("setup.name.basics"))), tab.Page);
        tab.Type("title", "The Salt Road").Press(T("setup.create"));

        var id = (await _table.Alice.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Max(a => a.Id);
        string At(string step) => $"#/adventures/{id}/setup/{step}";
        Assert.Equal(At("story"), tab.Hash);
        tab.Type("premise", "A caravan crosses a dried-up sea.").Type("genre", "Fantasy").Press(SaveNext("boundaries"));
        Assert.Equal(At("boundaries"), tab.Hash);
        tab.Type("lines", "Harm to children").Press(SaveNext("rules"));
        Assert.Equal(At("rules"), tab.Hash);
        // The only provider was chosen for the host.
        Assert.Contains(T("setup.providerOnly"), tab.Page);
        tab.Type("maxHp", "12").Press(SaveNext("players"));
        Assert.Equal(At("players"), tab.Hash);
        tab.Press(T("characters.build")).Type("name", "Corin").Press(T("characters.create"));
        Assert.Equal(At("players"), tab.Hash);
        Assert.Contains("Corin", tab.Page);
        tab.Press(T("setup.next", ("name", T("setup.name.start"))));
        Assert.Equal(At("start"), tab.Hash);
        Assert.Equal("", Lines(tab, "miss"));
        Assert.DoesNotContain("setup.", tab.Page);

        tab.Press(T("lifecycle.start"));

        Assert.Equal($"#/adventures/{id}/feed", tab.Hash);
        var started = await _table.Alice.GetAdventure(id);
        Assert.Equal(("active", "The Salt Road", "A caravan crosses a dried-up sea.", "Fantasy", "Harm to children", 12, _table.ProviderId),
            (started.State, started.Title, started.Premise, started.Genre, started.Lines, started.MaxHp, started.ProviderId!.Value));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void After_creating_an_adventure_back_leads_to_the_list_and_not_to_the_form()
    {
        var tab = Open("#/");
        tab.Hash = "#/adventures/new";
        tab.Type("title", "The Salt Road").Press(T("setup.create"));

        tab.Run("history.back();");

        Assert.Equal("#/", tab.Hash);
    }

    [Fact]
    public void Each_step_names_itself_in_the_title_and_starts_at_its_heading()
    {
        var tab = Open(Step("story"));

        tab.Press(SaveNext("boundaries"));

        Assert.Equal($"h1: {T("setup.boundariesTitle")}", tab.Focused);
        Assert.Equal("Step 3 of 6: Boundaries · The Sunken Crown · GhostQuillDM", tab.Run("return document.title;"));
        Assert.Equal("step", tab.Run("return document.getElementById('app').querySelector('.steps').querySelectorAll('a')[2].attributes['aria-current'];"));
        tab.Hash = "#/account";
        Assert.Equal("Account · GhostQuillDM", tab.Run("return document.title;"));
    }

    [Fact]
    public void An_adventure_in_setup_opens_at_the_checklist_and_the_list_says_so()
    {
        var tab = Open("#/").Press("Continue setup");

        Assert.Equal(Adventure, tab.Hash);
        Assert.Contains("Ready to start?", tab.Page);
        Assert.Contains("Provider: fake", Lines(tab, "ok"));
        Assert.Contains("Characters: Mira", Lines(tab, "ok"));
    }

    [Theory]
    [InlineData("/dragons")]
    [InlineData("/Story")]
    [InlineData("/constructor")]
    [InlineData("/story/2")]
    [InlineData("/")]
    [InlineData("")]
    public void An_address_with_an_unknown_step_opens_the_checklist(string step)
    {
        var tab = Open($"{Adventure}/setup{step}");

        Assert.Contains("Ready to start?", tab.Page);
        Assert.StartsWith("Step 6 of 6: Start", tab.Run("return document.title;"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_player_and_a_started_adventure_have_no_steps()
    {
        var bob = Open(Step("story"), _table.Bob);
        Assert.Contains(Table.Premise, bob.Page);
        Assert.Contains("The host is still preparing this adventure.", bob.Page);
        Assert.False(bob.Offers(SaveNext("boundaries")));

        await _table.StartOk();
        await _table.WaitForOpeningAsync();
        var alice = Open(Step("story"));
        Assert.True(alice.Offers("Pause"));
        Assert.False(alice.Offers(SaveNext("boundaries")));
    }

    // ---- What is saved when

    [Theory]
    [InlineData("list")]
    [InlineData("back link")]
    [InlineData("browser back")]
    [InlineData("checklist")]
    public async Task Going_to_another_step_saves_the_one_that_is_left(string how)
    {
        var tab = Open(Step("boundaries"));
        GoTo(tab, "story");
        tab.Type("premise", "A city under the ice.");

        switch (how)
        {
            case "list": GoTo(tab, "rules"); break;
            case "back link": tab.Press("Back: Basics"); break;
            case "browser back": tab.Run("history.back();"); break;
            default: tab.Hash = Adventure; break;
        }

        Assert.Equal("A city under the ice.", (await Saved()).Premise);
        Assert.Contains("All changes saved", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task The_next_step_waits_for_the_save_so_it_never_shows_the_old_version()
    {
        var tab = Open(Step("story")).Type("premise", "");
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        GoTo(tab, "start");
        Assert.DoesNotContain("Ready to start?", tab.Page);

        tab.Run("release();");

        Assert.Contains("No premise", Lines(tab, "note"));
        Assert.Equal("", (await Saved()).Premise);
    }

    [Fact]
    public async Task Leaving_the_setup_saves_nothing_and_the_text_is_there_again()
    {
        var tab = Open(Step("story")).Type("premise", "A city under the ice.");

        tab.Hash = "#/";

        Assert.Equal(Table.Premise, (await Saved()).Premise);
        tab.Press("Continue setup");
        Assert.Contains("Not saved yet: Story", Lines(tab, "miss"));
        Assert.Contains("not saved", StepLink(tab, "story"));
        GoTo(tab, "story");
        Assert.Equal("A city under the ice.", tab.Value("premise"));
        Assert.Contains("Your unsaved changes are back.", tab.Page);
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(Table.Premise, tab.Value("premise"));
        Assert.DoesNotContain("not saved", StepLink(tab, "story"));
    }

    [Fact]
    public async Task Only_changed_settings_are_sent()
    {
        var tab = Open(Step("story"));
        tab.Run("requests.length = 0;");
        tab.Press(SaveNext("boundaries"));
        Assert.Equal("0", tab.Run("return requests.filter((r) => !r.startsWith('GET')).length;"));

        // Changed elsewhere, but not here: it stays.
        await Elsewhere("lines", Table.Lines, "No spiders");
        tab.Type("veils", "Gore").Press(SaveNext("rules"));
        Assert.Equal(("No spiders", "Gore"), ((await Saved()).Lines, (await Saved()).Veils));
    }

    [Fact]
    public async Task What_is_typed_while_the_step_is_being_saved_is_not_lost()
    {
        var tab = Open(Step("story")).Type("premise", "First.");
        tab.Run($"requests.length = 0; hold = 'PATCH /api/adventures/{_table.Id}';");
        tab.Press(SaveNext("boundaries")).Press("Saving…");
        Assert.True(tab.Offers("Saving…"));
        tab.Type("premise", "First. Second.");

        tab.Run("release();");

        Assert.Equal("1", tab.Run("return requests.filter((r) => r.startsWith('PATCH')).length;"));
        Assert.Equal("First.", (await Saved()).Premise);
        // Still on the step, as there is something unsaved again.
        Assert.Equal((Step("story"), "First. Second."), (tab.Hash, tab.Value("premise")));
        tab.Press(SaveNext("boundaries"));
        Assert.Equal((Step("boundaries"), "First. Second."), (tab.Hash, (await Saved()).Premise));
    }

    [Theory]
    [InlineData("save", false)]
    [InlineData("save", true)]
    [InlineData("list", true)]
    public async Task Going_on_while_a_step_is_being_saved_ends_where_the_host_went_with_all_of_the_text(string how, bool typesOn)
    {
        var tab = Open(Step("story")).Type("premise", "First.");
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        if (how == "save")
        {
            tab.Press(SaveNext("boundaries"));
        }
        else
        {
            GoTo(tab, "players");
        }
        if (typesOn)
        {
            tab.Type("premise", "First. Second.");
        }
        GoTo(tab, "players");

        tab.Run("release();");

        Assert.Equal(Step("players"), tab.Hash);
        Assert.Contains("Who plays?", tab.Page);
        Assert.DoesNotContain("was not saved", tab.Page);
        Assert.Equal(typesOn ? "First. Second." : "First.", (await Saved()).Premise);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void A_step_says_that_it_is_being_saved()
    {
        var tab = Open(Step("story")).Type("premise", "First.");
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        tab.Press(SaveNext("boundaries"));
        Assert.Equal("Saving…", tab.Run("return document.getElementById('app').querySelector('.setup-saved').textContent;"));
        Assert.True(tab.Offers("Saving…"));
        tab.Run("release();");

        tab.Type("lines", "No spiders");
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        GoTo(tab, "rules");
        Assert.Equal("Saving…", tab.Run("return document.getElementById('app').querySelector('.setup-saved').textContent;"));
        tab.Run("release();");
        Assert.Contains("All changes saved", tab.Page);
    }

    [Theory]
    [InlineData("/setup")]
    [InlineData("/setup/dragons")]
    [InlineData("/setup/story/2")]
    public async Task Every_address_of_the_checklist_is_another_step(string address)
    {
        var tab = Open(Step("story")).Type("premise", "A city under the ice.");

        tab.Hash = Adventure + address;

        Assert.Equal("A city under the ice.", (await Saved()).Premise);
        Assert.Equal("", Lines(tab, "miss"));
    }

    [Fact]
    public void A_host_action_shows_the_step_again_with_the_focus_on_its_heading()
    {
        var tab = Open(Step("players")).Press("New code");

        Assert.Equal("h1: Who plays?", tab.Focused);
    }

    // ---- Problems

    [Fact]
    public void A_wrong_value_is_read_out_when_the_focus_is_already_there()
    {
        const string wrong = "Max HP must be between 1 and 100.";
        var tab = Open(Step("rules")).Type("maxHp", "500");
        tab.Heard();

        PressEnter(tab, "maxHp");
        Assert.Equal(wrong, tab.Heard());
        PressEnter(tab, "maxHp");
        Assert.Equal(wrong, tab.Heard());
        // Leaving the field, with the focus on its way to the next one.
        tab.Run("named('maxPlayers').focus(); named('maxHp').dispatch('change');");
        Assert.Equal(wrong, tab.Heard());
        // Not with each key.
        tab.Type("maxHp", "50000");
        Assert.Equal("", tab.Heard());
        // The focus goes to the field, which has the message as its description.
        tab.Press(SaveNext("players"));
        Assert.Equal("", tab.Heard());
    }

    [Fact]
    public void Discarding_leaves_the_focus_on_the_main_button()
    {
        var tab = Open(Step("story")).Type("premise", "Typed.").Press("Discard changes").Press("Really discard?");
        Assert.Equal($"button: {SaveNext("boundaries")}", tab.Focused);

        GoTo(tab, "rules");
        tab.Press("Change attributes");
        TypeAttribute(tab, 0, "Might");
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal("button: Apply attributes", tab.Focused);
        Assert.Equal("Strength,Agility,Wits,Charm", AttributeNames(tab));
    }

    [Fact]
    public async Task A_new_adventure_without_a_title_says_so_at_the_field()
    {
        var tab = Open("#/adventures/new");
        tab.Run("requests.length = 0;");

        tab.Press("Create and continue");

        Assert.Equal(T("error.invalid_title"), ErrorAt(tab, "title"));
        Assert.Equal("true", tab.Run("return named('title').attributes['aria-invalid'];"));
        Assert.Equal("title", tab.Run("return document.activeElement.attributes.name;"));
        Assert.Equal("0", tab.Run("return requests.length;"));
        tab.Heard();
        PressEnter(tab, "title");
        Assert.Equal(T("error.invalid_title"), tab.Heard());

        tab.Type("title", "The Risen Crown");
        Assert.Equal("", ErrorAt(tab, "title"));
        tab.Run("offline = true;");
        PressEnter(tab, "title");
        Assert.Contains(T("error.network"), tab.Page);
        tab.Run("offline = false;");
        PressEnter(tab, "title");
        Assert.EndsWith("/setup/story", tab.Hash, StringComparison.Ordinal);
        Assert.Equal(2, (await _table.Alice.GetFromJsonAsync<List<JsonElement>>("/api/adventures"))!.Count);
    }

    [Fact]
    public void A_wrong_value_that_comes_back_is_still_marked()
    {
        var tab = Open(Step("rules")).Type("maxHp", "500");
        tab.Hash = "#/";

        tab.Hash = Step("rules");

        Assert.Equal("500", tab.Value("maxHp"));
        Assert.Equal("Max HP must be between 1 and 100.", ErrorAt(tab, "maxHp"));
        Assert.Equal("true", tab.Run("return named('maxHp').attributes['aria-invalid'];"));
        Assert.Equal("", ErrorAt(tab, "maxPlayers"));

        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal(("10", ""), (tab.Value("maxHp"), ErrorAt(tab, "maxHp")));
    }

    [Fact]
    public async Task A_half_saved_step_never_shows_a_value_that_is_not_stored()
    {
        var tab = Open(Step("rules")).Type("maxHp", "20").Type("turnDeadline", "3600");
        FailNext(tab, "PUT");
        tab.Press(SaveNext("players"));
        Assert.Equal((Step("rules"), 20), (tab.Hash, (await Saved()).MaxHp));
        Assert.Null(await Deadline());

        tab.Type("maxHp", "10").Type("turnDeadline", "");

        Assert.Contains("Not saved yet: Rules", tab.Page);
        tab.Press(SaveNext("players"));
        Assert.Equal((Step("players"), 10), (tab.Hash, (await Saved()).MaxHp));
    }

    [Fact]
    public async Task A_step_the_host_has_left_says_nothing_about_a_save_that_failed()
    {
        var tab = Open(Step("story")).Type("premise", "A city under the ice.");
        LoseNext(tab, "PATCH");
        tab.Press(SaveNext("boundaries"));
        GoTo(tab, "players");
        // What is unsaved is sent again on leaving; the old step stands until that is answered.
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}'; lose();");
        Assert.Contains("What is the story about?", tab.Page);
        Assert.DoesNotContain(T("error.network"), tab.Page);

        tab.Run("release();");

        Assert.Contains("Who plays?", tab.Page);
        Assert.DoesNotContain("was not saved", tab.Page);
        Assert.Equal("A city under the ice.", (await Saved()).Premise);
    }

    [Fact]
    public void Save_changes_that_fails_after_the_host_went_on_says_why_on_the_next_step()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.");
        tab.Hash = "#/";
        tab.Hash = Adventure;
        LoseNext(tab, "PATCH");
        tab.Press("Save changes");
        GoTo(tab, "rules");

        tab.Run("lose();");

        Assert.Contains("How do you want to play?", tab.Page);
        Assert.Contains($"“Story” was not saved. {T("error.network")}", tab.Page);
        GoTo(tab, "players");
        Assert.DoesNotContain("was not saved", tab.Page);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("changed elsewhere")]
    public async Task Attributes_that_cannot_be_applied_after_the_host_went_on_say_why_on_the_next_step(string why)
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        TypeAttribute(tab, 0, why == "refused" ? "Wits" : "Might");
        if (why != "refused")
        {
            await Elsewhere("attributes", new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Lore", "Wits" });
        }
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        tab.Press("Apply attributes");
        GoTo(tab, "players");

        tab.Run("release();");

        Assert.Contains("Who plays?", tab.Page);
        Assert.Contains($"“Rules” was not saved. {T(why == "refused" ? "error.invalid_attributes" : "setup.changedElsewhere")}", tab.Page);
        Assert.Contains("not saved", StepLink(tab, "rules"));
    }

    [Fact]
    public async Task What_the_server_refused_stays_marked_until_it_is_changed()
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        TypeAttribute(tab, 0, "Wits");
        tab.Press("Apply attributes");
        Assert.Equal(T("error.invalid_attributes"), ErrorAt(tab, "attributes"));

        // Enter tells no change; leaving the field does.
        tab.Run("document.getElementById('app').querySelector('[name=\"attribute\"]').dispatch('change');");
        Assert.Equal(T("error.invalid_attributes"), ErrorAt(tab, "attributes"));
        TypeAttribute(tab, 0, "Might");
        Assert.Equal("", ErrorAt(tab, "attributes"));
        tab.Press("Cancel");

        // The same value may be right by the next time, so it is asked about again.
        await _table.HostPlaysAsync();
        tab.Type("maxPlayers", "1").Press(SaveNext("players"));
        tab.Run("named('maxPlayers').dispatch('change');");
        Assert.Equal(T("error.max_players_below_players"), ErrorAt(tab, "maxPlayers"));
        tab.Run("requests.length = 0;");
        tab.Press(SaveNext("players"));
        Assert.Equal("1", tab.Run("return requests.filter((r) => r.startsWith('PATCH')).length;"));
        Assert.Equal(T("error.max_players_below_players"), ErrorAt(tab, "maxPlayers"));
    }

    [Fact]
    public async Task The_reason_waits_for_a_page_that_is_shown()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.");
        await Elsewhere("premise", Table.Premise, "On the phone.");
        tab.Press(SaveNext("boundaries"));
        tab.Run($"hold = 'GET /api/adventures/{_table.Id}';");
        GoTo(tab, "rules");
        GoTo(tab, "players");
        Assert.Equal("Step 5 of 6: Players · The Sunken Crown · GhostQuillDM", tab.Run("return document.title;"));

        tab.Run("release();");

        Assert.Contains("“Story” was not saved. Someone changed the same setting elsewhere", tab.Page);
        Assert.Contains("Who plays?", tab.Page);
        Assert.Equal("Step 5 of 6: Players · The Sunken Crown · GhostQuillDM", tab.Run("return document.title;"));
    }

    [Theory]
    [InlineData("basics", "title", " ", "Please enter a title")]
    [InlineData("rules", "maxHp", "0", "Max HP must be between 1 and 100.")]
    [InlineData("rules", "maxHp", "12.5", "Max HP must be between 1 and 100.")]
    [InlineData("rules", "maxPlayers", "", "Max players is out of range.")]
    public async Task A_wrong_value_keeps_the_host_on_the_step_with_the_message_at_the_field(string step, string name, string value, string says)
    {
        var before = JsonSerializer.Serialize(await Saved());
        var tab = Open(Step(step)).Type(name, value);

        tab.Press(SaveNext(step == "basics" ? "story" : "players"));

        Assert.Equal((Step(step), value), (tab.Hash, tab.Value(name)));
        Assert.Contains(says, tab.Run($"return document.getElementById('app').querySelector('[id=\"setting-{name}-error\"]').textContent;"));
        Assert.Equal("true", tab.Run($"return named('{name}').attributes['aria-invalid'];"));
        Assert.Equal("input", tab.Focused.Split(':')[0]);
        Assert.Equal(before, JsonSerializer.Serialize(await Saved()));
        // Gone as soon as it is right.
        tab.Type(name, step == "basics" ? "The Risen Crown" : "5");
        Assert.DoesNotContain(says, tab.Page);
    }

    [Fact]
    public async Task What_only_the_server_can_refuse_is_said_at_the_field_too()
    {
        // Bob plays; the host's own character makes two.
        await _table.HostPlaysAsync();
        var tab = Open(Step("rules")).Type("maxPlayers", "1").Press(SaveNext("players"));

        Assert.Equal(Step("rules"), tab.Hash);
        Assert.Equal("true", tab.Run("return named('maxPlayers').attributes['aria-invalid'];"));
        Assert.Contains("Max players cannot be lower", tab.Page);
    }

    [Fact]
    public async Task Without_a_connection_the_step_stays_and_going_on_says_what_was_not_saved()
    {
        var tab = Open(Step("story")).Type("premise", "A city under the ice.");
        tab.Run("offline = true;");
        tab.Press(SaveNext("boundaries"));
        Assert.Equal((Step("story"), "A city under the ice."), (tab.Hash, tab.Value("premise")));
        Assert.Contains(T("error.network"), tab.Page);

        // The connection is back by the time the next step loads.
        tab.Run("const real = fetch; offline = false; globalThis.fetch = (url, init) => { if (init?.method === 'PATCH') { globalThis.fetch = real; return Promise.reject(new TypeError('x')); } return real(url, init); };");
        GoTo(tab, "rules");

        Assert.Contains("“Story” was not saved.", tab.Page);
        Assert.Contains("not saved", StepLink(tab, "story"));
        Assert.Equal(Table.Premise, (await Saved()).Premise);
        GoTo(tab, "boundaries");
        Assert.DoesNotContain("“Story” was not saved.", tab.Page);
    }

    [Fact]
    public async Task A_step_saved_after_the_start_says_so_and_leads_to_the_adventure()
    {
        var tab = Open(Step("story")).Type("premise", "Too late.");
        await _table.StartOk();
        await _table.WaitForOpeningAsync();

        tab.Press(SaveNext("boundaries"));

        Assert.Contains(T("error.not_in_setup"), tab.Page);
        tab.Press("Story & chat");
        Assert.Equal($"{Adventure}/feed", tab.Hash);
    }

    // ---- Two tabs

    [Fact]
    public async Task Two_tabs_that_change_different_settings_both_keep_their_change()
    {
        var one = Open(Step("story")).Type("premise", "From tab one.");
        var two = Open(Step("story")).Type("genre", "From tab two");

        one.Press(SaveNext("boundaries"));
        two.Press(SaveNext("boundaries"));

        Assert.Equal((Step("boundaries"), Step("boundaries")), (one.Hash, two.Hash));
        Assert.Equal(("From tab one.", "From tab two"), ((await Saved()).Premise, (await Saved()).Genre));
    }

    [Theory]
    [InlineData("Keep mine", "From tab two.")]
    [InlineData("Take the other one", "From tab one.")]
    public async Task The_same_setting_changed_in_two_tabs_is_asked_about_and_nothing_is_overwritten_before(string answer, string premise)
    {
        var one = Open(Step("story")).Type("premise", "From tab one.").Type("tone", "Grim");
        var two = Open(Step("story")).Type("premise", "From tab two.").Type("genre", "Horror");
        one.Press(SaveNext("boundaries"));

        two.Press(SaveNext("boundaries"));

        Assert.Equal(Step("story"), two.Hash);
        Assert.Contains($"“Premise” {Asked}", two.Page);
        Assert.Contains("The other version: From tab one.", two.Page);
        // What only the other tab changed is taken over without a word.
        Assert.Equal(("From tab two.", "Grim", "Horror"), (two.Value("premise"), two.Value("tone"), two.Value("genre")));
        Assert.DoesNotContain("“Tone”", two.Page);
        Assert.Equal("button: Keep mine", two.Focused);
        // Not by pressing again, not by going on, not by a reload either.
        two.Press(SaveNext("boundaries"));
        GoTo(two, "rules");
        Assert.Contains("“Story” was not saved.", two.Page);
        Assert.Equal(("From tab one.", "Fantasy"), ((await Saved()).Premise, (await Saved()).Genre));
        GoTo(two, "story");
        _tabs.Remove(two);
        two = two.Reload();
        _tabs.Add(two);
        Assert.Contains($"“Premise” {Asked}", two.Page);

        two.Press(answer);

        Assert.DoesNotContain(Asked, two.Page);
        two.Press(SaveNext("boundaries"));
        var saved = await Saved();
        Assert.Equal((Step("boundaries"), premise, "Grim", "Horror"), (two.Hash, saved.Premise, saved.Tone, saved.Genre));
    }

    [Fact]
    public async Task A_version_saved_while_the_question_stands_is_asked_about_again()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.");
        await Elsewhere("premise", Table.Premise, "On the phone.");
        tab.Press(SaveNext("boundaries"));
        await Elsewhere("premise", "On the phone.", "On the tablet.");

        tab.Press("Keep mine").Press(SaveNext("boundaries"));

        Assert.Contains("The other version: On the tablet.", tab.Page);
        Assert.Equal("On the tablet.", (await Saved()).Premise);
        tab.Press("Keep mine").Press(SaveNext("boundaries"));
        Assert.Equal("Mine.", (await Saved()).Premise);
    }

    [Fact]
    public async Task A_draft_that_comes_back_beside_a_newer_version_asks_only_about_the_same_setting()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.").Type("genre", "Horror");
        tab.Hash = "#/";
        await Elsewhere("premise", Table.Premise, "On the phone.");
        await Elsewhere("tone", "Wistful", "Grim");

        tab.Hash = Step("story");

        Assert.Contains($"“Premise” {Asked}", tab.Page);
        Assert.Equal(("Mine.", "Horror", "Grim"), (tab.Value("premise"), tab.Value("genre"), tab.Value("tone")));
        // Both wrote the same: nothing to ask.
        tab.Type("premise", "On the phone.");
        Assert.DoesNotContain(Asked, tab.Page);
    }

    [Fact]
    public async Task An_unset_provider_is_a_value_like_any_other()
    {
        var (from, second) = (_table.ProviderId, await AddProvider("second"));
        await Elsewhere("providerId", from, null);
        var tab = Open(Step("rules"));
        Assert.Equal("", tab.Value("providerId"));
        Assert.Contains("1 open", StepLink(tab, "rules"));

        tab.Type("providerId", $"{second}").Press(SaveNext("players"));
        Assert.Equal((Step("players"), second), (tab.Hash, (await Saved()).ProviderId));

        GoTo(tab, "rules");
        tab.Type("providerId", "").Press(SaveNext("players"));
        Assert.Null((await Saved()).ProviderId);
    }

    private async Task<long> AddProvider(string name)
    {
        var response = await _table.Admin.PostAsJsonAsync("/api/admin/providers", new { name, baseUrl = _table.Llm.BaseUrl, narrationModel = "fake-7b" });
        return (await response.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    [Fact]
    public async Task An_open_question_stays_as_it_is_when_another_one_is_answered()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.").Type("tone", "Bright");
        await Elsewhere("premise", Table.Premise, "On the phone.");
        await Elsewhere("tone", "Wistful", "Grim");
        tab.Press(SaveNext("boundaries"));

        Assert.Equal("2 1 true", tab.Run("""
            const questions = () => document.getElementById('app').querySelectorAll('.conflict');
            const [first, second] = questions();
            const before = questions().length;
            press('Keep mine');
            return [before, questions().length, questions()[0] === second].join(' ');
            """));
        tab.Press("Take the other one").Press(SaveNext("boundaries"));
        Assert.Equal(("Mine.", "Grim"), ((await Saved()).Premise, (await Saved()).Tone));
    }

    // ---- Rules

    [Fact]
    public async Task The_rules_step_saves_the_death_mode_and_the_turn_deadline_too()
    {
        var tab = Open(Step("rules"));
        tab.Run("const radios = document.getElementById('app').querySelectorAll('[name=\"deathMode\"]'); for (const r of radios) r.checked = r.value === 'deadly'; radios[1].dispatch('change');");
        tab.Type("turnDeadline", "86400").Press(SaveNext("players"));

        Assert.Equal("deadly", (await Saved()).DeathMode);
        Assert.Equal(86400, await Deadline());

        // The deadline has no `from` on the server; the page asks all the same.
        GoTo(tab, "rules");
        tab.Type("turnDeadline", "3600");
        (await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/turn-deadline", new { seconds = 604800 })).EnsureSuccessStatusCode();
        tab.Press(SaveNext("players"));
        Assert.Contains($"“Turn deadline” {Asked}", tab.Page);
        Assert.Equal(604800, await Deadline());
        tab.Press("Keep mine").Press(SaveNext("players"));
        Assert.Equal(3600, await Deadline());

        GoTo(tab, "rules");
        tab.Type("turnDeadline", "custom");
        tab.Type("turnDeadlineAmount", "1");
        tab.Run("named('turnDeadlineUnit').value = 'minute'; named('turnDeadlineUnit').dispatch('change');");
        tab.Press(SaveNext("players"));
        Assert.Equal(Step("rules"), tab.Hash);
        Assert.Contains(T("error.invalid_turn_deadline"), tab.Page);
        Assert.Equal(3600, await Deadline());
    }

    // 99999 days are more seconds than any number the page sends (#117).
    [Theory]
    [InlineData("button", 3600)]
    [InlineData("list", 3600)]
    [InlineData("list", null)]
    [InlineData("back link", 3600)]
    [InlineData("checklist", 3600)]
    [InlineData("checklist", null)]
    [InlineData("reload and list", 3600)]
    public async Task A_far_too_long_turn_deadline_is_never_saved_as_none(string how, int? saved)
    {
        (await _table.Alice.PutAsJsonAsync($"/api/adventures/{_table.Id}/turn-deadline", new { seconds = saved })).EnsureSuccessStatusCode();
        var tab = Open(Step("rules")).Type("turnDeadline", "custom");
        tab.Run("named('turnDeadline').dispatch('change');");
        tab.Type("turnDeadlineAmount", "99999");
        tab.Run("named('turnDeadlineUnit').value = 'day'; named('turnDeadlineUnit').dispatch('change');");
        Assert.Equal(T("error.invalid_turn_deadline"), ErrorAt(tab, "turnDeadlineSeconds"));

        switch (how)
        {
            case "button":
                tab.Press(SaveNext("players"));
                Assert.Equal(Step("rules"), tab.Hash);
                break;
            case "back link":
                tab.Press(T("setup.back", ("name", T("setup.name.boundaries"))));
                break;
            case "checklist":
                tab.Hash = "#/";
                tab.Hash = Adventure;
                tab.Press("Save changes");
                break;
            case "reload and list":
                _tabs.Remove(tab);
                tab = tab.Reload();
                _tabs.Add(tab);
                Assert.Equal(T("error.invalid_turn_deadline"), ErrorAt(tab, "turnDeadlineSeconds"));
                GoTo(tab, "players");
                break;
            default:
                GoTo(tab, "players");
                break;
        }

        Assert.Equal(saved, await Deadline());
        Assert.DoesNotContain("All changes saved", tab.Page);
        Assert.Contains("not saved", StepLink(tab, "rules"));
        if (how != "button")
        {
            Assert.Contains($"“Rules” was not saved. {T("error.invalid_turn_deadline")}", tab.Page);
            GoTo(tab, "rules");
        }
        Assert.Equal((T("error.invalid_turn_deadline"), "99999"), (ErrorAt(tab, "turnDeadlineSeconds"), tab.Value("turnDeadlineAmount")));
    }

    // The other numbers of the setup have no "none", so the server refuses what the page cannot send.
    [Theory]
    [InlineData("maxHp")]
    [InlineData("maxPlayers")]
    public async Task A_far_too_large_number_is_refused_on_going_on_by_the_list(string name)
    {
        var before = await Saved();
        var tab = Open(Step("rules")).Type(name, "99999999999");

        GoTo(tab, "players");

        var code = name == "maxHp" ? "error.invalid_max_hp" : "error.invalid_max_players";
        Assert.Contains($"“Rules” was not saved. {T(code)}", tab.Page);
        var after = await Saved();
        Assert.Equal((before.MaxHp, before.MaxPlayers), (after.MaxHp, after.MaxPlayers));
    }

    [Theory]
    [InlineData("attributeMin", "-99999999999")]
    [InlineData("attributeMax", "99999999999")]
    public async Task A_far_too_large_attribute_bound_is_refused_at_its_field(string name, string value)
    {
        var before = await Saved();
        var tab = Open(Step("rules")).Press("Change attributes").Type(name, value).Press("Apply attributes");

        Assert.Equal(T("error.invalid_attribute_range"), ErrorAt(tab, "attributeMin"));
        var after = await Saved();
        Assert.Equal((before.AttributeMin, before.AttributeMax), (after.AttributeMin, after.AttributeMax));
    }

    private async Task<int?> Deadline() =>
        (await _table.Alice.GetFromJsonAsync<JsonElement>($"/api/adventures/{_table.Id}")).TryGetProperty("turnDeadlineSeconds", out var seconds) ? seconds.GetInt32() : null;

    private static void TypeAttribute(BrowserTab tab, int index, string name) =>
        tab.Run($"const rows = [...document.getElementById('app').querySelectorAll('[name=\"attribute\"]')]; const row = rows.at({index}); row.value = '{name}'; row.dispatch('input');");

    [Fact]
    public async Task Attributes_are_changed_only_by_applying_them_and_the_page_names_who_needs_new_values()
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        Assert.Contains("These characters already have values: Mira.", tab.Page);
        tab.Press("Add attribute");
        TypeAttribute(tab, -1, "Lore");

        // Going on is no decision to change them.
        tab.Press(SaveNext("players"));
        Assert.Equal(Step("rules"), tab.Hash);
        Assert.Contains("The changed attributes are not applied yet.", tab.Page);
        GoTo(tab, "start");
        Assert.DoesNotContain("Lore", (await Saved()).Attributes);
        Assert.Contains("Changed attributes are not applied", Lines(tab, "miss"));
        Assert.Contains("not saved", StepLink(tab, "rules"));
        Assert.False(tab.Offers("Save changes"));

        // The editor is open again with the change.
        GoTo(tab, "rules");
        tab.Press("Apply attributes");
        Assert.Contains("Lore", (await Saved()).Attributes);
        Assert.Contains("Attributes changed. These characters need new values: Mira.", tab.Page);
        Assert.Contains("1 open", StepLink(tab, "players"));
        Assert.Equal("button: Change attributes", tab.Focused);
        GoTo(tab, "start");
        Assert.Contains("Attribute values out of date: Mira", Lines(tab, "miss"));
        tab.Press("Start the adventure");
        Assert.Equal("Not yet. This is still open:Attribute values out of date: Mira ", Missing(tab));
        Assert.Equal("setup", (await _table.Adventure()).State);
    }

    [Fact]
    public async Task Cancelling_the_attributes_and_wrong_ones_change_nothing()
    {
        var tab = Open(Step("rules")).Type("maxHp", "14").Press("Change attributes");
        TypeAttribute(tab, 0, "Wits");
        tab.Press("Apply attributes");
        Assert.Equal(T("error.invalid_attributes"), ErrorAt(tab, "attributes"));
        TypeAttribute(tab, 0, "Might");
        Assert.Equal("", ErrorAt(tab, "attributes"));
        tab.Type("attributeMin", "5").Press("Apply attributes");
        Assert.Equal(T("error.invalid_attribute_range"), ErrorAt(tab, "attributeMin"));
        Assert.Equal("attributeMin", tab.Run("return document.activeElement.attributes.name;"));
        Assert.Equal(["Strength", "Agility", "Wits", "Charm"], (await Saved()).Attributes);

        tab.Press("Cancel");
        Assert.Equal("14", tab.Value("maxHp"));
        tab.Press(SaveNext("players"));
        Assert.Equal((Step("players"), 14), (tab.Hash, (await Saved()).MaxHp));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Attributes_changed_in_two_tabs_are_asked_about()
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        TypeAttribute(tab, 0, "Might");
        await Elsewhere("attributes", new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Lore", "Wits" });

        tab.Press("Apply attributes");

        Assert.Contains($"“Attributes” {Asked}", tab.Page);
        Assert.Contains("The other version: Lore, Wits", tab.Page);
        tab.Press("Take the other one");
        Assert.Equal("Lore,Wits", AttributeNames(tab));
        Assert.Empty(tab.SessionStorage);
        tab.Press("Apply attributes");
        Assert.Contains("Attributes changed. These characters need new values: Mira.", tab.Page);
        Assert.Contains("Lore, Wits", tab.Page);
        Assert.DoesNotContain("Strength", tab.Page);
    }

    [Fact]
    public async Task Cancelling_after_a_question_shows_the_attributes_there_are_now()
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        TypeAttribute(tab, 0, "Might");
        await Elsewhere("attributes", new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Lore", "Wits" });
        tab.Press("Apply attributes").Press("Cancel");

        Assert.Contains("Lore, Wits", tab.Page);
        Assert.DoesNotContain("Strength", tab.Page);
    }

    [Fact]
    public void The_notes_of_the_step_and_of_its_attributes_can_be_told_apart()
    {
        var tab = Open(Step("rules")).Press("Change attributes").Type("maxHp", "14");
        tab.Heard();
        TypeAttribute(tab, 0, "Might");
        Assert.Equal("The attributes have unsaved changes.", tab.Heard());
        Assert.Contains("You have unsaved changes.", tab.Page);

        tab.Hash = "#/";
        tab.Hash = Step("rules");
        Assert.Contains("Your unsaved changes to the attributes are back.", tab.Page);
        Assert.Contains("Your unsaved changes are back.", tab.Page);
    }

    // ---- A save without an answer (#114): the server may have it or not

    private static string Note(BrowserTab tab) =>
        tab.Run("return [...document.getElementById('app').querySelectorAll('.draft-note')].filter((n) => shown(n)).map((n) => n.querySelector('p').textContent).join(' | ');");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discarding_after_a_save_without_an_answer_shows_what_the_server_has(bool reached)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        if (reached)
        {
            LoseAnswer(tab, "PATCH");
        }
        else
        {
            FailNext(tab, "PATCH");
        }
        tab.Press(SaveNext("rules")).Type("veils", "Gore");
        Assert.Contains(T("error.network"), tab.Page);
        Assert.Equal(reached ? "No spiders" : Table.Lines, (await Saved()).Lines);

        tab.Press("Discard changes").Press("Really discard?");

        var saved = await Saved();
        Assert.Equal((saved.Lines, saved.Veils), (tab.Value("lines"), tab.Value("veils")));
        Assert.Equal("Changes discarded.", Note(tab));
        Assert.DoesNotContain("not saved", StepLink(tab, "boundaries"));
        Assert.Equal($"button: {SaveNext("rules")}", tab.Focused);
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task When_the_saved_version_cannot_be_loaded_nothing_is_discarded_and_the_page_says_so(string language)
    {
        await Speak(language);
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("rules")).Type("lines", "No spiders, no snakes");
        tab.Run("offline = true;");
        tab.Heard();

        tab.Press(T("draft.discard")).Press(T("draft.discardConfirm"));

        Assert.Equal((T("draft.notLoaded"), "No spiders, no snakes"), (Note(tab), tab.Value("lines")));
        Assert.Contains(T("draft.notLoaded"), tab.Heard());
        Assert.True(tab.WarnsOnClosing);
        tab.Run("offline = false;");
        tab.Press(T("draft.discard")).Press(T("draft.discardConfirm"));
        Assert.Equal((T("draft.discarded"), "No spiders"), (Note(tab), tab.Value("lines")));
    }

    [Fact]
    public async Task A_refused_save_has_its_answer_so_discarding_needs_no_connection()
    {
        // Two players, so the server refuses fewer.
        await _table.HostPlaysAsync();
        var tab = Open(Step("rules")).Type("maxPlayers", "1").Press(SaveNext("players"));
        Assert.Contains("Max players cannot be lower", tab.Page);
        tab.Run("offline = true;");

        tab.Press("Discard changes").Press("Really discard?");

        Assert.NotEqual("1", tab.Value("maxPlayers"));
        Assert.Equal("Changes discarded.", Note(tab));
        Assert.Empty(tab.SessionStorage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Discarding_while_a_step_is_being_saved_waits_for_its_end(bool answered)
    {
        var tab = Open(Step("rules")).Type("maxHp", "14");
        tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
        if (!answered)
        {
            tab.Run("const real = fetch; globalThis.fetch = (url, init) => init?.method === 'PATCH' ? real(url, init).then(() => { throw new TypeError('x'); }) : real(url, init);");
        }
        tab.Press(SaveNext("players")).Type("maxPlayers", "5").Press("Discard changes").Press("Really discard?");
        Assert.Equal((T("draft.loading"), "14"), (Note(tab), tab.Value("maxHp")));

        tab.Run("release();");

        Assert.Equal((14, "14"), ((await Saved()).MaxHp, tab.Value("maxHp")));
        Assert.NotEqual("5", tab.Value("maxPlayers"));
        Assert.Equal("Changes discarded.", Note(tab));
        Assert.Empty(tab.SessionStorage);
    }

    // While the page waits, whether for an answer that was lost or for one that is slow, nothing can be changed: what is typed then could not be told
    // from what the host wanted to discard.
    [Theory]
    [InlineData("lost", false)]
    [InlineData("lost", true)]
    [InlineData("slow", false)]
    [InlineData("slow", true)]
    public async Task What_is_typed_while_a_discard_waits_never_brings_the_discarded_text_back(string answer, bool leavesFirst)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        if (answer == "lost")
        {
            LoseAnswer(tab, "PATCH");
            tab.Press(SaveNext("rules"));
            tab.Run($"hold = 'GET /api/adventures/{_table.Id}';");
        }
        else
        {
            tab.Run($"hold = 'PATCH /api/adventures/{_table.Id}';");
            tab.Press(SaveNext("rules"));
        }
        tab.Type("lines", "Not for the players");
        tab.Press("Discard changes").Press("Really discard?").Type("veils", "Gore");
        Assert.Equal(T("draft.loading"), Note(tab));

        if (leavesFirst)
        {
            GoTo(tab, "players");
            tab.Run("release();");
        }
        else
        {
            tab.Run("release();");
            Assert.Equal(("No spiders", Table.Veils, "Changes discarded."), (tab.Value("lines"), tab.Value("veils"), Note(tab)));
            GoTo(tab, "players");
        }

        Assert.Equal(("No spiders", Table.Veils), ((await Saved()).Lines, (await Saved()).Veils));
        Assert.Contains("All changes saved", tab.Page);
        GoTo(tab, "boundaries");
        tab.Type("veils", "Gore").Press(SaveNext("rules"));
        Assert.Equal(("No spiders", "Gore"), ((await Saved()).Lines, (await Saved()).Veils));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void After_a_discard_that_had_to_wait_the_step_can_be_used_again_and_has_the_focus(bool loaded)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("rules")).Type("lines", "No snakes");
        if (loaded)
        {
            tab.Run($"hold = 'GET /api/adventures/{_table.Id}';");
        }
        else
        {
            LoseNext(tab, "GET");
        }
        tab.Run("press('Discard changes'); pressable('Really discard?')[0].focus(); press('Really discard?');");
        Assert.False(tab.Offers(SaveNext("rules")));

        tab.Run(loaded ? "release();" : "lose();");

        Assert.Equal(loaded ? $"button: {SaveNext("rules")}" : "button: Discard changes", tab.Focused);
        tab.Type("veils", "Gore");
        Assert.Equal("Gore", tab.Value("veils"));
    }

    [Theory]
    [InlineData("page", "First. Second.")]
    [InlineData("reload", "First. Second.")]
    [InlineData("page", Table.Premise)]
    [InlineData("reload", Table.Premise)]
    public async Task What_is_typed_after_a_save_without_an_answer_is_saved_without_a_question(string where, string then)
    {
        var tab = Open(Step("story")).Type("premise", "First.");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("boundaries")).Type("premise", then);
        Assert.Contains("Not saved yet: Story", tab.Page);
        if (where == "reload")
        {
            _tabs.Remove(tab);
            tab = tab.Reload();
            _tabs.Add(tab);
            Assert.Equal(then, tab.Value("premise"));
        }

        tab.Press(SaveNext("boundaries"));

        Assert.Equal((Step("boundaries"), then), (tab.Hash, (await Saved()).Premise));
        Assert.Empty(tab.SessionStorage);
    }

    // The discarding fails while the host is on the way to another step, or before; the connection is back at once.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task What_the_host_wanted_to_discard_is_not_saved_on_going_to_another_step(bool sawIt)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("rules")).Type("lines", "Not for the players");
        LoseNext(tab, "GET");
        tab.Press("Discard changes").Press("Really discard?");
        if (sawIt)
        {
            tab.Run("lose();");
            Assert.Equal(T("draft.notLoaded"), Note(tab));
            GoTo(tab, "rules");
        }
        else
        {
            GoTo(tab, "rules");
            tab.Run("lose();");
        }

        Assert.Equal("No spiders", (await Saved()).Lines);
        Assert.Contains($"“Boundaries” was not saved. {T("error.network")}", tab.Page);
        Assert.Contains("not saved", StepLink(tab, "boundaries"));
        GoTo(tab, "boundaries");
        Assert.Equal("Not for the players", tab.Value("lines"));
        tab.Press("Discard changes").Press("Really discard?");
        Assert.Equal("No spiders", tab.Value("lines"));
    }

    [Theory]
    [InlineData("typing")]
    [InlineData("saving")]
    public async Task After_a_failed_discard_the_host_can_change_their_mind(string how)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("rules")).Type("lines", "No snakes");
        FailNext(tab, "GET");
        tab.Press("Discard changes").Press("Really discard?");
        if (how == "typing")
        {
            tab.Type("lines", "No snakes, no spiders");
        }
        else
        {
            FailNext(tab, "GET");
            tab.Press(SaveNext("rules"));
        }

        GoTo(tab, "players");

        Assert.Equal(how == "typing" ? "No snakes, no spiders" : "No snakes", (await Saved()).Lines);
        Assert.DoesNotContain("was not saved", tab.Page);
    }

    [Theory]
    [InlineData("014", 14)]
    [InlineData("15", 15)]
    public async Task A_number_written_differently_is_the_same_after_a_save_without_an_answer(string then, int saved)
    {
        var tab = Open(Step("rules")).Type("maxHp", "014");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("players")).Type("maxHp", then);
        Assert.Equal(14, (await Saved()).MaxHp);

        tab.Press(SaveNext("players"));

        Assert.Equal((Step("players"), saved), (tab.Hash, (await Saved()).MaxHp));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(502)]
    public async Task An_error_of_a_proxy_or_a_crash_does_not_say_that_nothing_was_saved(int status)
    {
        var tab = Open(Step("boundaries")).Type("lines", "No spiders");
        tab.Run($"const real = fetch; globalThis.fetch = (url, init) => {{ if (init?.method !== 'PATCH') return real(url, init); globalThis.fetch = real; return real(url, init).then(() => ({{ status: {status}, ok: false, headers: {{ get: () => 'text/html' }} }})); }};");
        tab.Press(SaveNext("rules"));
        Assert.Equal((Step("boundaries"), "No spiders"), (tab.Hash, (await Saved()).Lines));

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal("No spiders", tab.Value("lines"));
    }

    [Fact]
    public async Task A_step_refused_from_the_checklist_can_be_discarded_without_a_connection()
    {
        await _table.HostPlaysAsync();
        var tab = Open(Step("rules")).Type("maxPlayers", "1").Type("maxHp", "14");
        tab.Hash = "#/";
        tab.Hash = Adventure;
        tab.Press("Save changes");
        Assert.Contains("“Rules” was not saved.", tab.Page);
        GoTo(tab, "rules");
        tab.Run("offline = true;");

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal(("10", "Changes discarded."), (tab.Value("maxHp"), Note(tab)));
        Assert.NotEqual("1", tab.Value("maxPlayers"));
    }

    [Fact]
    public async Task Somebody_elses_change_after_a_save_without_an_answer_is_asked_about()
    {
        var tab = Open(Step("story")).Type("premise", "First.");
        LoseAnswer(tab, "PATCH");
        tab.Press(SaveNext("boundaries")).Type("premise", "First. Second.");
        await Elsewhere("premise", "First.", "From the phone.");

        tab.Press(SaveNext("boundaries"));

        Assert.Contains($"“Premise” {Asked}", tab.Page);
        Assert.Equal((Step("story"), "First. Second.", "From the phone."), (tab.Hash, tab.Value("premise"), (await Saved()).Premise));
    }

    [Fact]
    public async Task Discarding_after_a_turn_deadline_saved_without_an_answer_shows_it()
    {
        var tab = Open(Step("rules")).Type("maxHp", "20").Type("turnDeadline", "3600");
        LoseAnswer(tab, "PUT");
        tab.Press(SaveNext("players"));
        Assert.Equal(3600, await Deadline());

        tab.Press("Discard changes").Press("Really discard?");

        Assert.Equal(("20", "3600"), (tab.Value("maxHp"), tab.Value("turnDeadline")));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Cancelling_attributes_applied_without_an_answer_shows_what_the_server_has()
    {
        var tab = Open(Step("rules")).Press("Change attributes");
        TypeAttribute(tab, 0, "Might");
        LoseAnswer(tab, "PATCH");
        tab.Press("Apply attributes");
        Assert.Contains("Might", (await Saved()).Attributes);
        tab.Run("offline = true;");
        tab.Press("Cancel");
        Assert.Equal((T("draft.notLoaded"), "Might,Agility,Wits,Charm"), (Note(tab), AttributeNames(tab)));
        tab.Run("offline = false;");

        tab.Press("Cancel");

        Assert.True(tab.Offers("Change attributes"));
        Assert.Contains("Might, Agility, Wits, Charm", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    // ---- The checklist

    /// <summary>What "Start" says is missing.</summary>
    private static string Missing(BrowserTab tab) =>
        tab.Run("const box = document.getElementById('app').querySelector('.missing'); return box.querySelector('p').textContent + [...box.querySelectorAll('li')].map((li) => `${li.textContent} `).join('');");

    [Fact]
    public async Task The_checklist_says_what_is_missing_and_start_says_so_instead_of_trying()
    {
        await AddProvider("second");
        var fresh = await _table.Admin.CreateAdventureOk("Fresh");
        (await _table.Admin.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        await _table.Bob.PostAsJsonAsync("/api/adventures/join", new { code = fresh.InviteCode });
        var tab = Open($"#/adventures/{fresh.Id}", _table.Admin);

        Assert.Contains("No provider", Lines(tab, "miss"));
        Assert.Contains("No character yet", Lines(tab, "miss"));
        Assert.Contains("No premise", Lines(tab, "note"));
        Assert.Contains("No boundaries", Lines(tab, "note"));
        Assert.Contains("Asking to join: bob", Lines(tab, "note"));
        Assert.Contains("1 open", StepLink(tab, "rules"));
        tab.Run("requests.length = 0;");
        tab.Press("Start the adventure");
        Assert.Equal("Not yet. This is still open:No provider No character yet ", Missing(tab));
        Assert.Equal($"#/adventures/{fresh.Id}/setup/rules #/adventures/{fresh.Id}/setup/players",
            tab.Run("return [...document.getElementById('app').querySelector('.missing').querySelectorAll('a')].map((a) => a.attributes.href).join(' ');"));
        Assert.Equal("0", tab.Run("return requests.filter((r) => r.startsWith('POST')).length;"));

        // Approved, but without a character: a hint.
        GoTo(tab, "players");
        tab.Press("Approve");
        Assert.Contains("bob has joined.", tab.Page);
        GoTo(tab, "start");
        Assert.Contains("No character yet: bob", Lines(tab, "note"));
    }

    [Fact]
    public async Task Start_looks_again_so_what_others_did_meanwhile_counts()
    {
        var other = await _table.Alice.CreateAdventureOk("Second");
        var tab = Open($"#/adventures/{other.Id}");
        Assert.Contains("No character yet", Lines(tab, "miss"));
        await _table.Alice.CreateCharacterOk(other.Id, CharacterApi.Mira("Corin"));

        tab.Press("Start the adventure");

        Assert.Equal($"#/adventures/{other.Id}/feed", tab.Hash);
    }

    [Theory]
    [InlineData("setup/story")]
    [InlineData("feed")]
    public async Task Leaving_the_checklist_before_it_has_looked_again_stops_the_start(string to)
    {
        var tab = Open(Adventure);
        tab.Run($"requests.length = 0; hold = 'GET /api/adventures/{_table.Id}';");
        tab.Press("Start the adventure");
        tab.Hash = $"{Adventure}/{to}";
        var title = tab.Run("return document.title;");

        tab.Run("release();");

        Assert.Equal($"{Adventure}/{to}", tab.Hash);
        Assert.Equal("0", tab.Run("return requests.filter((r) => r.startsWith('POST')).length;"));
        Assert.Equal("setup", (await _table.Adventure()).State);
        Assert.Equal(title, tab.Run("return document.title;"));
    }

    [Theory]
    [InlineData("#/account", "#/account")]
    [InlineData("story", "feed")]
    public async Task A_start_on_its_way_takes_only_a_host_who_is_still_in_the_setup_to_the_story(string to, string end)
    {
        var tab = Open(Adventure);
        tab.Run($"hold = 'POST /api/adventures/{_table.Id}/start';");
        tab.Press("Start the adventure");
        tab.Hash = to == "story" ? Step("story") : to;

        tab.Run("release();");

        Assert.Equal(end == "feed" ? $"{Adventure}/feed" : end, tab.Hash);
        Assert.NotEqual("setup", (await _table.Adventure()).State);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task The_note_after_a_failed_start_names_the_button_that_leads_back(string language)
    {
        await Speak(language);
        _script = Failing("http_500");
        var tab = Open(Adventure).Press(T("lifecycle.start"));
        Assert.Equal("setup", (await _table.WaitForOpeningAsync()).State);

        Assert.Contains(T("feed.details"), T("story.startFailedHost"));
        tab.Hash = $"{Adventure}/feed";
        tab.Press(T("feed.details"));
        Assert.True(tab.Offers(T("lifecycle.startAgain")));
    }

    [Fact]
    public async Task Unsaved_steps_hold_the_start_back_and_can_be_saved_from_the_checklist()
    {
        var tab = Open(Step("story")).Type("premise", "A city under the ice.");
        tab.Hash = "#/";
        tab.Hash = Step("rules");
        tab.Type("maxHp", "15");
        tab.Hash = "#/";
        tab.Hash = Adventure;
        // One line for each, with the way to it.
        Assert.StartsWith("!Not saved yet: Story", Lines(tab, "miss"), StringComparison.Ordinal);
        Assert.Contains(" | !Not saved yet: Rules", Lines(tab, "miss"));
        Assert.Contains("Not saved yet: Story, Rules", tab.Run("return document.getElementById('app').querySelector('.setup-saved').textContent;"));
        tab.Press("Start the adventure");
        Assert.Equal("setup", (await _table.Adventure()).State);

        tab.Press("Save changes");

        Assert.Equal(("A city under the ice.", 15), ((await Saved()).Premise, (await Saved()).MaxHp));
        Assert.Equal("", Lines(tab, "miss"));
        Assert.False(tab.Offers("Save changes"));
        tab.Press("Start the adventure");
        Assert.Equal("active", (await _table.Adventure()).State);
    }

    [Fact]
    public async Task Saving_from_the_checklist_never_replaces_what_was_changed_elsewhere()
    {
        var tab = Open(Step("story")).Type("premise", "Mine.");
        tab.Hash = "#/";
        tab.Hash = Adventure;
        await Elsewhere("premise", Table.Premise, "On the phone.");

        tab.Press("Save changes");

        Assert.Equal("On the phone.", (await Saved()).Premise);
        Assert.Contains("“Story” was not saved.", tab.Page);
        GoTo(tab, "story");
        Assert.Contains("The other version: On the phone.", tab.Page);
        Assert.Equal("Mine.", tab.Value("premise"));
    }

    [Fact]
    public async Task A_failed_start_says_why_and_the_story_step_keeps_the_finished_bible()
    {
        _script = Sequence(Reply(Bible), Failing("http_500"), Failing("http_500"), Reply("The tide turns."));
        var tab = Open(Adventure).Press("Start the adventure");
        Assert.Equal("setup", (await _table.WaitForOpeningAsync()).State);

        tab.Hash = Adventure;
        Assert.Contains("The last start failed:", tab.Page);
        GoTo(tab, "story");
        Assert.Contains("the next start uses it", tab.Page);
        tab.Press("Show the campaign bible").Press("Edit").Type("bible", "The king drowned twice.");
        Assert.Contains("Not saved yet: Campaign bible", tab.Page);
        GoTo(tab, "start");
        Assert.Contains("The campaign bible has unsaved changes", Lines(tab, "miss"));
        tab.Press("Start again");
        Assert.Equal("setup", (await _table.Adventure()).State);

        GoTo(tab, "story");
        tab.Press("Continue editing").PressIn("bible", "Save");
        GoTo(tab, "start");
        tab.Press("Start again");
        Assert.Equal("active", (await _table.WaitForOpeningAsync()).State);
    }

    [Fact]
    public void Everything_the_host_could_do_in_setup_is_still_there()
    {
        var tab = Open(Adventure).UnfoldAll();
        Assert.Contains("Token usage", tab.Page);
        Assert.True(tab.Offers("All data (JSON)"));
        Assert.True(tab.Offers("Delete adventure"));
        Assert.True(tab.Offers("Chat with the players"));
        GoTo(tab, "players");
        Assert.True(tab.Offers("New code"));
        Assert.True(tab.UnfoldAll().Offers("Kick"));
        Assert.True(tab.Offers("Build your character"));
        Assert.Contains("Join requests", tab.Page);
    }

    [Fact]
    public async Task A_character_sheet_opened_in_setup_leads_back_to_the_players()
    {
        var mira = Assert.Single(await _table.Alice.Characters(_table.Id));
        var tab = Open($"{Adventure}/characters/{mira.Id}").Press("Back to the adventure");

        Assert.Equal(Step("players"), tab.Hash);
        var bob = Open($"{Adventure}/characters/{mira.Id}", _table.Bob).Press("Back to the adventure");
        Assert.Equal(Adventure, bob.Hash);
    }
}
