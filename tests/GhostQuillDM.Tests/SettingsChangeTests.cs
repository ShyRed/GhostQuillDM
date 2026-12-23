using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GhostQuillDM.Tests.Infrastructure;

namespace GhostQuillDM.Tests;

/// <summary>
/// Changing single settings (<c>PATCH /api/adventures/{id}</c>, #95, ADR-0033): two people who edit different settings both keep their change, and
/// the provider a new adventure starts with.
/// </summary>
public sealed class SettingsChangeTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private static object Set(object? from, object? to) => new { from, to };

    private static Task<HttpResponseMessage> Change(HttpClient client, long id, params (string Name, object Change)[] changes) =>
        client.PatchAsJsonAsync($"/api/adventures/{id}", changes.ToDictionary(c => c.Name, c => c.Change));

    private static async Task<HttpResponseMessage> ChangeRaw(HttpClient client, long id, string json)
    {
        using var body = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PatchAsync($"/api/adventures/{id}", body);
    }

    private static async Task<AdventureView> Saved(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AdventureView>())!;
    }

    private static async Task<string[]> ConflictFields(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("settings_changed", body.GetProperty("error").GetString());
        return [.. body.GetProperty("fields").EnumerateArray().Select(f => f.GetString()!)];
    }

    private static async Task<long> AddProvider(HttpClient admin, string name)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/providers", new { name, baseUrl = "http://localhost:11434/v1", narrationModel = "qwen3:8b" });
        return (await response.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
    }

    [Fact]
    public async Task Only_the_named_settings_change()
    {
        var (admin, _) = await _app.Admin();
        var before = await admin.CreateAdventureOk();

        var after = await Saved(await Change(admin, before.Id, ("premise", Set("", "  A drowned kingdom rises.  ")), ("maxHp", Set(10, 14))));

        Assert.Equal(("A drowned kingdom rises.", 14), (after.Premise, after.MaxHp));
        Assert.Equal(
            JsonSerializer.Serialize(before with { Premise = after.Premise, MaxHp = after.MaxHp }),
            JsonSerializer.Serialize(after));
        Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(await admin.GetAdventure(before.Id)));
    }

    [Fact]
    public async Task Every_setting_can_be_changed()
    {
        var (admin, _) = await _app.Admin();
        var providerId = await AddProvider(admin, "Local");
        await AddProvider(admin, "Remote");
        var id = (await admin.CreateAdventureOk()).Id;

        var after = await Saved(await Change(admin, id,
            ("title", Set("The Sunken Crown", "The Salt Road")), ("premise", Set("", "A caravan.")), ("genre", Set("", "Fantasy")), ("tone", Set("", "Tense")),
            ("lines", Set("", "Harm to children")), ("veils", Set("", "Torture")), ("providerId", Set(null, providerId)), ("deathMode", Set("heroic", "deadly")),
            ("attributes", Set(new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Might", "Lore" })), ("attributeMin", Set(-2, -3)),
            ("attributeMax", Set(3, 4)), ("maxPlayers", Set(4, 5)), ("maxHp", Set(10, 14))));

        Assert.Equal(("The Salt Road", "A caravan.", "Fantasy", "Tense"), (after.Title, after.Premise, after.Genre, after.Tone));
        Assert.Equal(("Harm to children", "Torture", providerId, "deadly"), (after.Lines, after.Veils, after.ProviderId, after.DeathMode));
        Assert.Equal(["Might", "Lore"], after.Attributes);
        Assert.Equal((-3, 4, 5, 14), (after.AttributeMin, after.AttributeMax, after.MaxPlayers, after.MaxHp));

        // The provider may be unset again; a null has to be said, a field left out changes nothing.
        Assert.Null((await Saved(await Change(admin, id, ("providerId", Set(providerId, null))))).ProviderId);
    }

    [Fact]
    public async Task Two_tabs_that_change_different_settings_both_keep_their_change()
    {
        var (admin, _) = await _app.Admin();
        var id = (await admin.CreateAdventureOk()).Id;

        await Saved(await Change(admin, id, ("premise", Set("", "From tab one"))));
        var after = await Saved(await Change(admin, id, ("genre", Set("", "From tab two"))));

        Assert.Equal(("From tab one", "From tab two"), (after.Premise, after.Genre));
    }

    [Fact]
    public async Task A_setting_changed_by_someone_else_is_named_and_nothing_is_saved()
    {
        var (admin, _) = await _app.Admin();
        var id = (await admin.CreateAdventureOk()).Id;
        await Saved(await Change(admin, id, ("premise", Set("", "First")), ("attributes", Set(new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Might" }))));

        var late = await Change(admin, id, ("genre", Set("", "Horror")), ("premise", Set("", "Second")),
            ("attributes", Set(new[] { "Strength", "Agility", "Wits", "Charm" }, new[] { "Lore" })));

        Assert.Equal(["premise", "attributes"], await ConflictFields(late));
        var stored = await admin.GetAdventure(id);
        Assert.Equal(("First", ""), (stored.Premise, stored.Genre));
        Assert.Equal(["Might"], stored.Attributes);
        // Named with the value it has now, the same change goes through.
        Assert.Equal("Second", (await Saved(await Change(admin, id, ("premise", Set("First", "Second"))))).Premise);
    }

    [Fact]
    public async Task Repeating_a_change_whose_answer_was_lost_is_no_conflict()
    {
        var (admin, _) = await _app.Admin();
        var id = (await admin.CreateAdventureOk()).Id;

        await Saved(await Change(admin, id, ("premise", Set("", "One\nTwo")), ("maxPlayers", Set(4, 3))));
        var again = await Saved(await Change(admin, id, ("premise", Set("", "One\nTwo")), ("maxPlayers", Set(4, 3))));
        // A browser may send a line break back differently than it is stored.
        var edited = await Saved(await Change(admin, id, ("premise", Set("One\r\nTwo", "Three"))));

        Assert.Equal(("One\nTwo", 3), (again.Premise, again.MaxPlayers));
        Assert.Equal("Three", edited.Premise);
    }

    [Fact]
    public async Task Of_two_changes_of_the_same_setting_at_the_same_moment_exactly_one_is_saved()
    {
        var (admin, _) = await _app.Admin();
        var id = (await admin.CreateAdventureOk()).Id;

        var responses = await Task.WhenAll(Enumerable.Range(1, 8).Select(n =>
            Change(admin, id, ("premise", Set("", $"Premise {n}")))));

        var saved = await Saved(Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(saved.Premise, (await admin.GetAdventure(id)).Premise);
        foreach (var refused in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            Assert.Equal(["premise"], await ConflictFields(refused));
        }
    }

    [Theory]
    [InlineData("title", "The Sunken Crown", " ", "invalid_title")]
    [InlineData("genre", "", "Dark\u0007", "invalid_characters")]
    [InlineData("deathMode", "heroic", "sometimes", "invalid_death_mode")]
    [InlineData("maxHp", 10, 0, "invalid_max_hp")]
    [InlineData("maxHp", 10, null, "invalid_max_hp")]
    [InlineData("maxPlayers", 4, 7, "invalid_max_players")]
    [InlineData("attributeMin", -2, 3, "invalid_attribute_range")]
    [InlineData("providerId", null, 999, "unknown_provider")]
    public async Task The_rules_of_the_settings_form_hold(string name, object? from, object? to, string error)
    {
        var (admin, _) = await _app.Admin();
        var id = (await admin.CreateAdventureOk()).Id;

        var response = await Change(admin, id, (name, Set(from, to)), ("premise", Set("", "Not saved either")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, await response.ErrorCode());
        Assert.Equal("", (await admin.GetAdventure(id)).Premise);
    }

    [Theory]
    [InlineData("""{"premisse":{"from":"","to":"x"}}""")]
    [InlineData("""{"language":{"from":"en","to":"de"}}""")]
    [InlineData("""{"premise":{"to":"x"}}""")]
    [InlineData("""{"providerId":{"from":null}}""")]
    [InlineData("""{"premise":"x"}""")]
    [InlineData("""{"premise":null}""")]
    [InlineData("""{"providerId":null}""")]
    [InlineData("""{"premise":{"from":"","to":"x","form":"y"}}""")]
    public async Task A_misspelt_setting_or_half_a_change_is_refused(string json)
    {
        var (admin, _) = await _app.Admin();
        var providerId = await AddProvider(admin, "Local");
        var id = (await admin.CreateAdventureOk()).Id;

        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeRaw(admin, id, json)).StatusCode);
        var after = await admin.GetAdventure(id);
        Assert.Equal(("", "en", providerId), (after.Premise, after.Language, after.ProviderId));
    }

    [Fact]
    public async Task Only_the_host_changes_settings_and_only_in_setup()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        (await bob.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode })).EnsureSuccessStatusCode();
        (await alice.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null)).EnsureSuccessStatusCode();
        var change = ("premise", Set("", "x"));

        var player = await Change(bob, adventure.Id, change);
        var outsider = await Change(admin, adventure.Id, change);
        _app.SetState(adventure.Id, "active");
        var started = await Change(alice, adventure.Id, change);

        Assert.Equal((HttpStatusCode.Forbidden, "not_host"), (player.StatusCode, await player.ErrorCode()));
        Assert.Equal((HttpStatusCode.NotFound, "not_found"), (outsider.StatusCode, await outsider.ErrorCode()));
        Assert.Equal((HttpStatusCode.Conflict, "not_in_setup"), (started.StatusCode, await started.ErrorCode()));
    }

    [Fact]
    public async Task A_new_adventure_takes_the_only_provider_or_the_one_its_host_used_last()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        Assert.Null((await alice.CreateAdventureOk()).ProviderId);

        var first = await AddProvider(admin, "Local");
        var only = await alice.CreateAdventureOk();
        Assert.Equal(first, only.ProviderId);

        var second = await AddProvider(admin, "Remote");
        await Saved(await Change(alice, only.Id, ("providerId", Set(first, second))));
        Assert.Equal(second, (await alice.CreateAdventureOk()).ProviderId);
        // Several to choose from, and nothing to go by: another host's choice says nothing.
        Assert.Null((await admin.CreateAdventureOk()).ProviderId);

        // A deleted provider is no longer anyone's last one.
        (await admin.DeleteAsync($"/api/admin/providers/{second}")).EnsureSuccessStatusCode();
        Assert.Equal(first, (await alice.CreateAdventureOk()).ProviderId);
    }

    [Fact]
    public async Task A_new_adventure_takes_the_provider_of_its_hosts_newest_adventure_that_has_one()
    {
        var (admin, _) = await _app.Admin();
        var first = await AddProvider(admin, "Local");
        var older = await admin.CreateAdventureOk();
        var second = await AddProvider(admin, "Remote");
        var newer = await admin.CreateAdventureOk();
        await Saved(await Change(admin, newer.Id, ("providerId", Set(first, second))));

        var newest = await admin.CreateAdventureOk();
        Assert.Equal((first, second), ((await admin.GetAdventure(older.Id)).ProviderId, newest.ProviderId));

        // The newest one has none now, so the one before it counts.
        await Saved(await Change(admin, newest.Id, ("providerId", Set(second, null))));
        Assert.Equal(second, (await admin.CreateAdventureOk()).ProviderId);
    }
}
