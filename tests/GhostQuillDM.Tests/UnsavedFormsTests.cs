using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// The forms outside an adventure keep what is typed into them too (#98, spec §8): providers (but never a key), the server settings and a new
/// adventure. The real web UI in a <see cref="BrowserTab"/> against the real server.
/// </summary>
public sealed class UnsavedFormsTests : IAsyncLifetime
{
    private const string Providers = "#/admin/providers";
    private const string Settings = "#/admin/settings";
    private const string NewAdventure = "#/adventures/new";
    private const string Unsaved = "You have unsaved changes.";
    private const string Back = "Your unsaved changes are back.";
    private const string Newer = "has been saved in the meantime";
    private const string Discard = "Discard changes";
    private const string Continue = "Continue editing";
    private const string KeyAgain = "please enter it again";

    private readonly TestApp _app = new();
    private readonly List<BrowserTab> _tabs = [];
    private HttpClient _admin = null!;
    private long _first;
    private long _second;

    public async Task InitializeAsync()
    {
        (_admin, _) = await _app.Admin();
        (await _admin.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        _first = await AddProviderAsync("first");
        _second = await AddProviderAsync("second");
    }

    public Task DisposeAsync()
    {
        _tabs.ForEach(tab => tab.Dispose());
        _app.Dispose();
        return Task.CompletedTask;
    }

    private static object Provider(string name, string model = "fake-7b") => new { name, baseUrl = "http://127.0.0.1:9/v1", narrationModel = model, contextSize = 8192, maxParallel = 1 };

    private async Task<long> AddProviderAsync(string name)
    {
        var created = await _admin.PostAsJsonAsync("/api/admin/providers", Provider(name));
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    private async Task<ProviderRow> ProviderAsync(long id) => (await _admin.GetFromJsonAsync<List<ProviderRow>>("/api/admin/providers"))!.Single(p => p.Id == id);

    private Task<HttpResponseMessage> SaveSettingsAsync(object settings) => _admin.PutAsJsonAsync("/api/admin/settings", settings);

    private async Task<int> SettingAsync(string name) => (await _admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/admin/settings")).GetProperty(name).GetInt32();

    private BrowserTab Open(string hash)
    {
        var tab = new BrowserTab(new SimulatedBrowser(_admin), hash);
        _tabs.Add(tab);
        return tab;
    }

    private BrowserTab Rebuild(BrowserTab tab, string how)
    {
        var here = tab.Hash;
        switch (how)
        {
            case "another page":
                tab.Hash = "#/account";
                Assert.True(tab.WarnsOnClosing);
                // The adventure list drops what belongs to adventures the user does not have, and nothing else.
                tab.Hash = "#/";
                tab.Hash = here;
                return tab;
            case "language":
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'de'; lang.dispatch('change');");
                Assert.Contains("Änderungen", tab.Page);
                tab.Run("const lang = document.getElementById('lang'); lang.value = 'en'; lang.dispatch('change');");
                return tab;
            default:
                _tabs.Remove(tab);
                tab = tab.Reload();
                _tabs.Add(tab);
                return tab;
        }
    }

    private static BrowserTab DiscardIn(BrowserTab tab) => tab.Press(Discard).Press("Really discard?");

    private static string Focused(BrowserTab tab) => tab.Run("return document.activeElement?.isConnected ? document.activeElement.attributes.id ?? document.activeElement.attributes.name ?? document.activeElement.textContent : 'nothing';");

    // ---- Providers

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task A_provider_form_is_back_with_everything_but_the_keys(string how)
    {
        var tab = Open(Providers).Press("Edit", 1).Type("name", "renamed").Type("contextSize", "16384").Type("embeddingPrefix", "nomic")
            .Type("apiKey", "SECRET-KEY").Type("embeddingApiKey", "SECRET-EMBEDDING-KEY");
        Assert.Contains(Unsaved, tab.Page);
        Assert.DoesNotContain(KeyAgain, tab.Page);
        Assert.DoesNotContain("SECRET", string.Concat(tab.SessionStorage.Values));

        tab = Rebuild(tab, how);

        Assert.Equal(("renamed", "16384", "nomic"), (tab.Value("name"), tab.Value("contextSize"), tab.Value("embeddingPrefix")));
        Assert.Contains(Back, tab.Page);
        Assert.Equal(("", ""), (tab.Value("apiKey"), tab.Value("embeddingApiKey")));
        Assert.Contains(KeyAgain, tab.Page);
        Assert.Equal("second", (await ProviderAsync(_second)).Name);
        // Still so when the form comes back once more.
        tab = Rebuild(tab, "reload");
        Assert.Contains(KeyAgain, tab.Page);

        tab.Type("apiKey", "SECRET-KEY").Type("embeddingApiKey", "x");
        Assert.DoesNotContain(KeyAgain, tab.Page);
        tab.PressIn("name", "Save");

        var saved = await ProviderAsync(_second);
        Assert.Equal(("renamed", 16384, true), (saved.Name, saved.ContextSize, saved.HasApiKey));
        Assert.Equal("fake-7b", saved.NarrationModel);
        Assert.Empty(tab.SessionStorage);
        Assert.Equal($"admin/providers/{_second}", Focused(tab));
    }

    [Fact]
    public void Only_a_typed_key_counts_as_unsaved_too_and_no_key_is_asked_for_when_none_was_typed()
    {
        var tab = Open(Providers).Press("Edit").Type("apiKey", "SECRET-KEY");
        Assert.Contains(Unsaved, tab.Page);
        tab.Type("apiKey", "");
        Assert.DoesNotContain(Unsaved, tab.Page);
        Assert.Empty(tab.SessionStorage);

        tab = Rebuild(tab.Type("name", "renamed"), "reload");
        Assert.Contains(Back, tab.Page);
        Assert.DoesNotContain(KeyAgain, tab.Page);
        DiscardIn(tab.Type("apiKey", "SECRET-KEY"));
        Assert.Equal(("first", ""), (tab.Value("name"), tab.Value("apiKey")));
    }

    [Fact]
    public async Task Edit_on_another_provider_the_test_and_back_keep_the_text()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "first, renamed").Press("Edit", 1);
        Assert.Equal("second", tab.Value("name"));
        Assert.Contains("Unsaved changes: first", tab.Page);
        tab.Type("name", "second, renamed").Press("Add provider").Type("name", "third").Press("Test");
        foreach (var name in new[] { "first", "second", "Add provider" })
        {
            Assert.Contains($"Unsaved changes: {name}", tab.Page);
        }

        // Closed forms stay closed on the next visit.
        tab = Rebuild(tab, "reload");
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        Assert.Equal("first, renamed", tab.Press(Continue).Value("name"));
        tab.PressIn("name", "Back");
        Assert.Equal($"admin/providers/{_first}", Focused(tab));
        tab.Press(Continue).PressIn("name", "Save");
        Assert.Equal("first, renamed", (await ProviderAsync(_first)).Name);
        DiscardIn(DiscardIn(tab));
        Assert.DoesNotContain("Unsaved changes", tab.Page);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Each_note_of_the_provider_page_is_read_out_once_and_not_again_when_the_page_is_rebuilt()
    {
        static void RebuildInPlace(BrowserTab tab) => tab.Run("document.getElementById('lang').dispatch('change');");
        var tab = Open(Providers).Press("Edit").Type("name", "first, renamed");
        Assert.Equal(Unsaved, tab.Heard());
        tab.Press("Edit", 1);
        Assert.Equal("Unsaved changes: first", tab.Heard());
        tab.Type("name", "second, renamed").Type("apiKey", "SECRET-KEY");
        Assert.Equal(Unsaved, tab.Heard());

        RebuildInPlace(tab);
        Assert.Equal(Back, tab.Heard());
        RebuildInPlace(tab);
        Assert.Equal("", tab.Heard());

        // On the next visit the page waits for the statistics after it has the providers: told when it is there.
        tab.Hash = "#/account";
        tab.Run("hold = 'GET /api/admin/usage';");
        tab.Hash = Providers;
        Assert.Equal("", tab.Heard());
        tab.Run("release();");
        Assert.Equal(["Unsaved changes: first", Back], tab.Heard().Split(" | ").Order(StringComparer.Ordinal));

        (await _admin.PutAsJsonAsync($"/api/admin/providers/{_second}", Provider("elsewhere"))).EnsureSuccessStatusCode();
        tab.PressIn("name", "Save");
        Assert.EndsWith("Saving replaces the newer version, discarding shows it.", tab.Heard(), StringComparison.Ordinal);
        tab.PressIn("name", "Back");
        Assert.StartsWith("Unsaved changes: ", tab.Heard(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_provider_saved_elsewhere_is_only_overwritten_knowingly_and_the_typed_key_survives_the_question()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "typed").Type("apiKey", "SECRET-KEY");
        (await _admin.PutAsJsonAsync($"/api/admin/providers/{_first}", Provider("elsewhere", "other-7b"))).EnsureSuccessStatusCode();

        tab.PressIn("name", "Save");

        Assert.Contains(Newer, tab.Page);
        Assert.Equal("elsewhere", (await ProviderAsync(_first)).Name);
        Assert.Equal(("typed", "SECRET-KEY"), (tab.Value("name"), tab.Value("apiKey")));
        Assert.DoesNotContain(KeyAgain, tab.Page);
        tab.PressIn("name", "Save");
        Assert.Equal(("typed", true), ((await ProviderAsync(_first)).Name, (await ProviderAsync(_first)).HasApiKey));
    }

    [Fact]
    public async Task Saving_one_provider_leaves_the_keyboard_in_the_form_opened_meanwhile()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "first, renamed");
        tab.Run($"hold = 'PUT /api/admin/providers/{_first}';");
        tab.PressIn("name", "Save").Press("Edit", 1).Type("apiKey", "SECRET-KEY");
        tab.Run("named('apiKey').focus(); release();");

        Assert.Equal("first, renamed", (await ProviderAsync(_first)).Name);
        Assert.Equal("apiKey", Focused(tab));
        Assert.Equal(("second", "SECRET-KEY"), (tab.Value("name"), tab.Value("apiKey")));
        Assert.DoesNotContain("Unsaved changes: ", tab.Page);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_save_that_failed_is_told_with_its_name_when_another_form_is_open(bool newer)
    {
        var tab = Open(Providers).Press("Edit").Type("name", newer ? "typed" : "");
        if (newer)
        {
            (await _admin.PutAsJsonAsync($"/api/admin/providers/{_first}", Provider("elsewhere"))).EnsureSuccessStatusCode();
        }
        tab.Run(newer ? "hold = 'GET /api/admin/providers';" : $"hold = 'PUT /api/admin/providers/{_first}';");
        tab.PressIn("name", "Save").Press("Edit", 1);
        tab.Run("release();");

        var told = tab.Run("return visible(document.getElementById('app').querySelector('.msg-error'));");
        Assert.StartsWith("first: ", told, StringComparison.Ordinal);
        Assert.Equal(newer, told.Contains("a newer version has been saved in the meantime", StringComparison.Ordinal));
        Assert.Equal("second", tab.Value("name"));
    }

    [Fact]
    public async Task A_new_provider_saved_while_the_user_was_away_is_neither_unsaved_nor_saved_twice()
    {
        var tab = Open(Providers).Press("Add provider").Type("name", "third").Type("baseUrl", "http://127.0.0.1:9/v1").Type("narrationModel", "fake-7b");
        tab.Run("hold = 'POST /api/admin/providers';");
        tab.PressIn("name", "Save");
        tab.Hash = "#/account";
        tab.Hash = Providers;
        Assert.Equal("third", tab.Value("name"));
        tab.PressIn("name", "Save");
        tab.Run("release();");

        Assert.Single((await _admin.GetFromJsonAsync<List<ProviderRow>>("/api/admin/providers"))!, p => p.Name == "third");
        Assert.Contains("third", tab.Page);
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
        Assert.False(tab.Offers(Continue));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task What_is_typed_for_another_provider_while_one_is_being_added_stays_as_unsaved_changes()
    {
        var tab = Open(Providers).Press("Add provider").Type("name", "third").Type("baseUrl", "http://127.0.0.1:9/v1").Type("narrationModel", "fake-7b");
        tab.Run("hold = 'POST /api/admin/providers';");
        tab.PressIn("name", "Save").PressIn("name", "Back").Press("Add provider").Type("name", "fourth").PressIn("name", "Save");
        tab.Run("release();");

        Assert.Equal("fourth", tab.Value("name"));
        Assert.Contains(Unsaved, tab.Page);
        tab.PressIn("name", "Save");
        var names = (await _admin.GetFromJsonAsync<List<ProviderRow>>("/api/admin/providers"))!.Select(p => p.Name);
        Assert.Equal(["first", "fourth", "second", "third"], names.Order(StringComparer.Ordinal));
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public void Back_during_a_save_leaves_the_keyboard_at_the_provider()
    {
        var tab = Open(Providers).Press("Edit", 1).Type("name", "second, renamed").PressIn("name", "Back");
        var opener = Focused(tab);
        tab.Press(Continue);
        tab.Run($"hold = 'PUT /api/admin/providers/{_second}';");
        tab.PressIn("name", "Save").PressIn("name", "Back");
        tab.Run("release();");

        Assert.Contains("second, renamed", tab.Page);
        Assert.Equal(opener, Focused(tab));
    }

    [Fact]
    public async Task Back_during_a_save_that_a_newer_version_stops_leaves_the_keyboard_at_the_provider()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "typed");
        (await _admin.PutAsJsonAsync($"/api/admin/providers/{_first}", Provider("elsewhere", "other-7b"))).EnsureSuccessStatusCode();
        tab.Run("hold = 'GET /api/admin/providers';");
        tab.PressIn("name", "Save").PressIn("name", "Back");
        var opener = Focused(tab);
        Assert.NotEqual("", opener);
        tab.Run("release();");

        Assert.Equal("elsewhere", (await ProviderAsync(_first)).Name);
        Assert.Equal(opener, Focused(tab));
    }

    [Fact]
    public async Task A_refused_save_keeps_the_typed_key_in_its_field()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "").Type("apiKey", "SECRET-KEY").PressIn("name", "Save");

        Assert.Equal("1", tab.Run("return document.getElementById('app').querySelectorAll('.msg-error').length;"));
        Assert.Equal("SECRET-KEY", tab.Value("apiKey"));
        Assert.False((await ProviderAsync(_first)).HasApiKey);
    }

    [Fact]
    public async Task A_deleted_providers_text_does_not_come_back()
    {
        var tab = Open(Providers).Press("Edit").Type("name", "typed");
        tab.Hash = "#/account";
        (await _admin.DeleteAsync($"/api/admin/providers/{_first}")).EnsureSuccessStatusCode();
        tab.Hash = Providers;

        Assert.False(tab.Offers(Continue));
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);

        // Deleted on this page while its form is open.
        tab.Press("Edit").Type("name", "typed").Press("Delete").Press("Really delete?");
        Assert.Empty(tab.SessionStorage);
        Assert.Equal("null", tab.Run("return document.getElementById('app').querySelector('form');"));
    }

    // ---- Server settings

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task The_server_settings_are_back_after_the_page_was_rebuilt(string how)
    {
        var before = await SettingAsync("callLogRetentionDays");
        var tab = Open(Settings).Type("setting-callLogRetentionDays", "77").Tick("setting-registrationOpen");
        var open = tab.Run("return named('setting-registrationOpen').checked;");

        tab = Rebuild(tab, how);

        Assert.Equal("77", tab.Value("setting-callLogRetentionDays"));
        Assert.Equal(open, tab.Run("return named('setting-registrationOpen').checked;"));
        Assert.Contains(Back, tab.Page);
        Assert.Equal(before, await SettingAsync("callLogRetentionDays"));
        tab.Press("Save");
        Assert.Equal(77, await SettingAsync("callLogRetentionDays"));
        Assert.Empty(tab.SessionStorage);

        DiscardIn(tab.Type("setting-callLogRetentionDays", "5"));
        Assert.Equal("77", tab.Value("setting-callLogRetentionDays"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_admins_setting_is_kept_and_only_the_same_setting_stops_the_save(bool away)
    {
        var tab = Open(Settings).Type("setting-callLogRetentionDays", "77");
        async Task Meanwhile(object settings)
        {
            if (away)
            {
                tab.Hash = "#/account";
            }
            (await SaveSettingsAsync(settings)).EnsureSuccessStatusCode();
            tab.Hash = Settings;
        }

        await Meanwhile(new { chapterFallbackRounds = 33 });
        tab.Press("Save");
        Assert.DoesNotContain(Newer, tab.Page);
        Assert.Equal((77, 33), (await SettingAsync("callLogRetentionDays"), await SettingAsync("chapterFallbackRounds")));
        Assert.Equal("33", tab.Value("setting-chapterFallbackRounds"));

        tab.Type("setting-callLogRetentionDays", "88");
        await Meanwhile(new { callLogRetentionDays = 55 });
        if (!away)
        {
            tab.Press("Save");
        }
        Assert.Contains(Newer, tab.Page);
        // Which setting, and what it is now; not the ones only this admin or only the other one changed.
        Assert.Equal("Currently saved (your changes are not yet) Keep call log entries for (days): 55", tab.Run("return visible(document.getElementById('app').querySelector('.draft-newer')).replace(/\\s+/g, ' ').trim();"));
        Assert.Equal(55, await SettingAsync("callLogRetentionDays"));
        tab.Press("Save");
        Assert.Equal(88, await SettingAsync("callLogRetentionDays"));
    }

    [Fact]
    public async Task What_only_admins_can_save_goes_when_the_user_is_no_admin_any_more()
    {
        var (carol, me) = await _app.ActiveUser(_admin, "carol");
        (await _admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = true })).EnsureSuccessStatusCode();
        (await carol.PutAsJsonAsync("/api/auth/me/language", new { language = "en" })).EnsureSuccessStatusCode();
        var tab = new BrowserTab(new SimulatedBrowser(carol), Settings);
        _tabs.Add(tab);
        tab.Type("setting-callLogRetentionDays", "77");
        Assert.Contains("callLogRetentionDays", tab.SessionStorage["gq.drafts"]);
        tab.Hash = NewAdventure;
        tab.Type("title", "Kept");
        (await _admin.PostAsJsonAsync($"/api/admin/users/{me.Id}/admin", new { isAdmin = false })).EnsureSuccessStatusCode();

        tab = Rebuild(tab, "reload");

        Assert.Equal("Kept", tab.Value("title"));
        // Not the value: the session's random id may hold the same digits.
        Assert.DoesNotContain("callLogRetentionDays", tab.SessionStorage["gq.drafts"]);
    }

    // ---- A new adventure

    [Theory]
    [InlineData("another page")]
    [InlineData("language")]
    [InlineData("reload")]
    public async Task A_new_adventures_title_and_language_are_back(string how)
    {
        var tab = Open(NewAdventure).Type("title", "The Sunken Crown").Type("language", "de");

        tab = Rebuild(tab, how);

        Assert.Equal(("The Sunken Crown", "de"), (tab.Value("title"), tab.Value("language")));
        Assert.Contains(Back, tab.Page);
        tab.Press("Create and continue");
        var created = Assert.Single((await _admin.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/adventures"))!);
        Assert.Equal("The Sunken Crown", created.GetProperty("title").GetString());
        Assert.Equal($"#/adventures/{created.GetProperty("id").GetInt64()}/setup/story", tab.Hash);
        Assert.Empty(tab.SessionStorage);
        tab.Hash = NewAdventure;
        Assert.Equal(("", "en"), (tab.Value("title"), tab.Value("language")));
    }

    [Fact]
    public async Task A_new_adventure_created_while_the_user_was_away_is_not_created_twice()
    {
        var tab = Open(NewAdventure).Type("title", "The Sunken Crown");
        tab.Run("hold = 'POST /api/adventures';");
        tab.Press("Create and continue");
        tab.Hash = "#/account";
        tab.Hash = NewAdventure;
        tab.Press("Create and continue");
        Assert.True(tab.Offers("Create and continue"));
        tab.Run("release();");

        var created = Assert.Single((await _admin.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/adventures"))!);
        Assert.Equal($"#/adventures/{created.GetProperty("id").GetInt64()}/setup/story", tab.Hash);
        Assert.Empty(tab.SessionStorage);
    }

    [Fact]
    public async Task Going_back_from_a_new_adventure_skips_the_form_but_no_page_the_user_went_to_meanwhile()
    {
        var tab = Open("#/account");
        tab.Hash = NewAdventure;
        tab.Type("title", "The Sunken Crown").Press("Create and continue").Run("history.back();");
        Assert.Equal("#/account", tab.Hash);

        tab.Hash = NewAdventure;
        tab.Type("title", "The Risen Crown").Run("hold = 'POST /api/adventures';");
        tab.Press("Create and continue");
        tab.Hash = "#/join";
        tab.Run("release();");
        Assert.EndsWith("/setup/story", tab.Hash, StringComparison.Ordinal);
        tab.Run("history.back();");
        Assert.Equal("#/join", tab.Hash);
        Assert.Equal(2, (await _admin.GetFromJsonAsync<List<System.Text.Json.JsonElement>>("/api/adventures"))!.Count);
    }

    [Fact]
    public void Signing_out_drops_these_too()
    {
        var tab = Open(NewAdventure).Type("title", "SECRET-TITLE");
        tab.Hash = Settings;
        tab.Type("setting-callLogRetentionDays", "77");
        tab.Hash = Providers;
        tab.Press("Add provider").Type("name", "SECRET-PROVIDER").Press("Sign out");

        Assert.True(tab.Offers("Sign in"));
        Assert.Empty(tab.SessionStorage);
        Assert.False(tab.WarnsOnClosing);
    }
}
