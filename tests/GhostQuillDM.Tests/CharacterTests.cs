using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Characters;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace GhostQuillDM.Tests;

public sealed class CharacterTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    /// <summary>An English adventure hosted by the admin, with bob as an approved player.</summary>
    private async Task<(HttpClient Host, Me HostMe, HttpClient Player, Me PlayerMe, AdventureView Adventure)> AdventureWithPlayer(
        int maxPlayers = 4, int maxHp = 10)
    {
        var (host, hostMe) = await _app.Admin();
        var (player, playerMe) = await _app.ActiveUser(host, "bob");
        var adventure = await host.CreateAdventureOk();
        await host.ConfigureOk(adventure.Id, maxPlayers: maxPlayers, maxHp: maxHp);
        await player.JoinOk(host, adventure, playerMe);
        return (host, hostMe, player, playerMe, await host.GetAdventure(adventure.Id));
    }

    [Fact]
    public async Task An_approved_player_creates_one_character_and_a_second_is_rejected()
    {
        var (_, _, player, playerMe, adventure) = await AdventureWithPlayer(maxHp: 12);

        var response = await player.PostAsJsonAsync($"/api/adventures/{adventure.Id}/characters", CharacterApi.Mira());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var sheet = (await response.Content.ReadFromJsonAsync<CharacterSheet>())!;
        Assert.Equal($"/api/adventures/{adventure.Id}/characters/{sheet.Id}", response.Headers.Location?.OriginalString);
        Assert.Equal(playerMe.Id, sheet.Player!.Id);
        Assert.Equal("bob", sheet.Player!.Username);
        Assert.Equal("Mira", sheet.Name);
        Assert.Equal("Exiled cartographer", sheet.Concept);
        Assert.Equal("Ink-stained fingers, a scar across one brow.", sheet.Appearance);
        Assert.Equal("Mapped the drowned coast\nand lost her guild for it.", sheet.Background);
        Assert.Equal([("Strength", -1), ("Agility", 2), ("Wits", 3), ("Charm", 0)], sheet.Attributes.Select(a => (a.Name, a.Value)));
        Assert.Equal((12, 12), (sheet.Hp, sheet.MaxHp));
        Assert.Empty(sheet.Conditions);
        Assert.Empty(sheet.Inventory);
        Assert.Equal("", sheet.Notes);

        var second = await player.PostAsJsonAsync($"/api/adventures/{adventure.Id}/characters", CharacterApi.Mira(name: "Mira Two"));

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("character_exists", await second.ErrorCode());
        Assert.Equal(["Mira"], (await player.Characters(adventure.Id)).Select(c => c.Name));
    }

    public static TheoryData<string, object?> InvalidAttributeValues() => new()
    {
        { "one missing", CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0)) },
        { "one extra", CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0), ("Charm", 0), ("Luck", 0)) },
        { "unknown name", CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0), ("Luck", 0)) },
        { "other spelling", CharacterApi.Values(("strength", 0), ("Agility", 0), ("Wits", 0), ("Charm", 0)) },
        { "duplicate", CharacterApi.Values(("Strength", 0), ("Strength", 1), ("Wits", 0), ("Charm", 0)) },
        { "below range", CharacterApi.Values(("Strength", -3), ("Agility", 0), ("Wits", 0), ("Charm", 0)) },
        { "above range", CharacterApi.Values(("Strength", 4), ("Agility", 0), ("Wits", 0), ("Charm", 0)) },
        { "no value", new object[] { new { name = "Strength" }, new { name = "Agility", value = 0 }, new { name = "Wits", value = 0 }, new { name = "Charm", value = 0 } } },
        { "null entry", new object?[] { null, new { name = "Agility", value = 0 }, new { name = "Wits", value = 0 }, new { name = "Charm", value = 0 } } },
        { "no list", null },
    };

    [Theory]
    [MemberData(nameof(InvalidAttributeValues))]
    public async Task Attribute_values_must_cover_exactly_the_attribute_list_within_its_range(string _, object? attributes)
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();
        var character = CharacterApi.Mira();
        character["attributes"] = attributes;

        var response = await player.CreateCharacter(adventure.Id, character);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_attribute_values", await response.ErrorCode());
        Assert.Empty(await player.Characters(adventure.Id));
    }

    [Fact]
    public async Task Attribute_values_follow_the_hosts_own_list_and_range_in_its_order()
    {
        var (host, _) = await _app.Admin();
        var adventure = await host.CreateAdventureOk();
        var settings = await host.PutAsJsonAsync($"/api/adventures/{adventure.Id}", new
        {
            title = "Custom", deathMode = "heroic", attributes = new[] { "Might", "Lore" }, attributeMin = -5, attributeMax = 5,
            maxPlayers = 2, maxHp = 10,
        });
        settings.EnsureSuccessStatusCode();
        var character = CharacterApi.Mira();
        character["attributes"] = CharacterApi.Values(("Lore", 5), ("Might", -5));

        var sheet = await host.CreateCharacterOk(adventure.Id, character);

        Assert.Equal([("Might", -5), ("Lore", 5)], sheet.Attributes.Select(a => (a.Name, a.Value)));
    }

    public static TheoryData<string, object?, string> InvalidDetails() => new()
    {
        { "name", null, "invalid_character_name" },
        { "name", "   ", "invalid_character_name" },
        { "name", new string('x', 61), "invalid_character_name" },
        { "name", "Mi\u0000ra", "invalid_character_name" },
        { "concept", new string('x', 121), "concept_too_long" },
        { "appearance", new string('x', 1001), "appearance_too_long" },
        { "background", new string('x', 4001), "background_too_long" },
        { "concept", "Exiled\ncartographer", "invalid_characters" },
        { "background", "Lost\u001bher guild", "invalid_characters" },
    };

    [Theory]
    [MemberData(nameof(InvalidDetails))]
    public async Task Invalid_sheet_fields_are_rejected_when_building_and_when_editing(string key, object? value, string error)
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();
        var invalid = CharacterApi.Mira();
        invalid[key] = value;

        var create = await player.CreateCharacter(adventure.Id, invalid);
        var sheet = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var update = await player.PutAsJsonAsync($"/api/adventures/{adventure.Id}/characters/{sheet.Id}", invalid);

        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(error, await create.ErrorCode());
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        Assert.Equal(error, await update.ErrorCode());
        Assert.Equal("Mira", (await player.Characters(adventure.Id)).Single().Name);
    }

    [Fact]
    public async Task Only_name_is_required_and_text_is_trimmed()
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();
        var character = new Dictionary<string, object?>
        {
            ["name"] = "  Mira  ",
            ["attributes"] = CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0), ("Charm", 0)),
        };

        var sheet = await player.CreateCharacterOk(adventure.Id, character);

        Assert.Equal(("Mira", "", "", ""), (sheet.Name, sheet.Concept, sheet.Appearance, sheet.Background));
    }

    [Fact]
    public async Task The_player_edits_only_the_fields_they_own()
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();
        var created = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());

        // HP, attributes, conditions, inventory and notes belong to the DM: sending them along changes nothing.
        var response = await player.PutAsJsonAsync($"/api/adventures/{adventure.Id}/characters/{created.Id}", new
        {
            name = "Mira Vell",
            concept = "Cartographer in exile",
            appearance = "Grey cloak.",
            background = "Born in Eldmoor.",
            hp = 99,
            maxHp = 99,
            attributes = CharacterApi.Values(("Strength", 3), ("Agility", 3), ("Wits", 3), ("Charm", 3)),
            conditions = new[] { "blessed" },
            inventory = new[] { "Crown" },
            notes = "Wins every fight.",
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sheet = await player.GetFromJsonAsync<CharacterSheet>($"/api/adventures/{adventure.Id}/characters/{created.Id}");
        Assert.Equal(("Mira Vell", "Cartographer in exile", "Grey cloak.", "Born in Eldmoor."),
            (sheet!.Name, sheet.Concept, sheet.Appearance, sheet.Background));
        Assert.Equal((10, 10), (sheet.Hp, sheet.MaxHp));
        Assert.Equal(created.Attributes, sheet.Attributes);
        Assert.Empty(sheet.Conditions);
        Assert.Empty(sheet.Inventory);
        Assert.Equal("", sheet.Notes);
    }

    [Fact]
    public async Task Nobody_but_the_characters_player_edits_it_not_even_the_host()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var (carol, carolMe) = await _app.ActiveUser(host, "carol");
        await carol.JoinOk(host, adventure, carolMe);
        var sheet = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var url = $"/api/adventures/{adventure.Id}/characters/{sheet.Id}";

        var byHost = await host.PutAsJsonAsync(url, CharacterApi.Mira(name: "Hijacked"));
        var byPlayer = await carol.PutAsJsonAsync(url, CharacterApi.Mira(name: "Hijacked"));

        Assert.Equal(HttpStatusCode.Forbidden, byHost.StatusCode);
        Assert.Equal("not_your_character", await byHost.ErrorCode());
        Assert.Equal(HttpStatusCode.Forbidden, byPlayer.StatusCode);
        Assert.Equal("not_your_character", await byPlayer.ErrorCode());
        Assert.Equal("Mira", (await player.Characters(adventure.Id)).Single().Name);
    }

    [Fact]
    public async Task Starting_hp_comes_from_the_adventure_and_follows_its_max_hp_during_setup()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer(maxHp: 8);
        var sheet = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());

        await host.ConfigureOk(adventure.Id, maxHp: 15);

        Assert.Equal((8, 8), (sheet.Hp, sheet.MaxHp));
        var after = (await player.Characters(adventure.Id)).Single();
        Assert.Equal((15, 15), (after.Hp, after.MaxHp));
    }

    [Fact]
    public async Task The_host_and_every_player_view_every_sheet_but_nobody_else_does()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var (carol, carolMe) = await _app.ActiveUser(host, "carol");
        await carol.JoinOk(host, adventure, carolMe);
        var (dave, _) = await _app.ActiveUser(host, "dave");
        var (erin, _) = await _app.ActiveUser(host, "erin");
        (await erin.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode })).EnsureSuccessStatusCode();
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var url = $"/api/adventures/{adventure.Id}/characters/{mira.Id}";

        // The other player and the host (who has no character) see it.
        Assert.Equal("Mira", (await carol.GetFromJsonAsync<CharacterSheet>(url))!.Name);
        Assert.Equal(["Mira"], (await carol.Characters(adventure.Id)).Select(c => c.Name));
        Assert.Equal(["Mira"], (await host.Characters(adventure.Id)).Select(c => c.Name));

        // A stranger and a user still waiting for approval learn nothing, not even that the adventure exists.
        foreach (var outsider in new[] { dave, erin })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/adventures/{adventure.Id}/characters")).StatusCode);
            var create = await outsider.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Intruder"));
            Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await outsider.PutAsJsonAsync(url, CharacterApi.Mira(name: "Intruder"))).StatusCode);
            var attributes = await outsider.PutAsJsonAsync($"{url}/attributes", new { attributes = mira.Attributes });
            Assert.Equal(HttpStatusCode.NotFound, attributes.StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task A_character_is_only_reachable_through_its_own_adventure()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var other = await host.CreateAdventureOk("Other");
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());

        var response = await host.GetAsync($"/api/adventures/{other.Id}/characters/{mira.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Solo_play_the_host_builds_a_character_and_becomes_the_only_player()
    {
        var (host, hostMe) = await _app.Admin();
        var adventure = await host.CreateAdventureOk("Solo");
        await host.ConfigureOk(adventure.Id, maxPlayers: 1);

        var sheet = await host.CreateCharacterOk(adventure.Id, CharacterApi.Mira());

        Assert.Equal(hostMe.Id, sheet.Player!.Id);
        var view = await host.GetAdventure(adventure.Id);
        Assert.Equal("host", view.Role);
        Assert.Equal([hostMe.Id], view.Players.Select(p => p.Id));
        var second = await host.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Again"));
        Assert.Equal("character_exists", await second.ErrorCode());
    }

    [Fact]
    public async Task The_hosts_character_is_refused_while_the_adventure_is_full()
    {
        var (host, _, _, playerMe, adventure) = await AdventureWithPlayer(maxPlayers: 1);

        var response = await host.CreateCharacter(adventure.Id, CharacterApi.Mira());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("adventure_full", await response.ErrorCode());
        Assert.Empty(await host.Characters(adventure.Id));
        Assert.Equal([playerMe.Id], (await host.GetAdventure(adventure.Id)).Players.Select(p => p.Id));

        // Once there is room again, the host can join in.
        await host.ConfigureOk(adventure.Id, maxPlayers: 2);
        Assert.Equal(HttpStatusCode.Created, (await host.CreateCharacter(adventure.Id, CharacterApi.Mira())).StatusCode);
    }

    [Fact]
    public async Task A_finished_adventure_is_read_only_for_characters()
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();
        var sheet = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        // No API finishes an adventure yet (#8), so do it directly.
        _app.SetState(adventure.Id, "finished");

        var update = await player.PutAsJsonAsync($"/api/adventures/{adventure.Id}/characters/{sheet.Id}", CharacterApi.Mira(name: "Late"));

        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        Assert.Equal("adventure_finished", await update.ErrorCode());
        Assert.Equal("Mira", (await player.Characters(adventure.Id)).Single().Name);
    }

    [Fact]
    public async Task Characters_can_be_built_after_setup_but_not_once_the_adventure_is_finished()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        _app.SetState(adventure.Id, "active");

        // Joining mid-adventure is allowed (spec §3), so building a character is too.
        Assert.Equal(HttpStatusCode.Created, (await player.CreateCharacter(adventure.Id, CharacterApi.Mira())).StatusCode);

        _app.SetState(adventure.Id, "finished");
        var response = await host.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Host"));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("adventure_finished", await response.ErrorCode());
    }

    /// <summary>Saves the default English setup with another attribute list and range.</summary>
    private static async Task SetAttributes(HttpClient host, long adventureId, string[] attributes, int min = -2, int max = 3)
    {
        var response = await host.PutAsJsonAsync($"/api/adventures/{adventureId}", new
        {
            title = "The Sunken Crown", deathMode = "heroic", attributes, attributeMin = min, attributeMax = max, maxPlayers = 4, maxHp = 10,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Characters_whose_values_no_longer_fit_the_attribute_list_are_flagged()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        Assert.False(mira.AttributesNeedUpdating);

        // Reordering keeps every value valid; the sheet follows the host's new order.
        await SetAttributes(host, adventure.Id, ["Charm", "Wits", "Agility", "Strength"]);
        var reordered = (await player.Characters(adventure.Id)).Single();
        Assert.False(reordered.AttributesNeedUpdating);
        Assert.Equal(["Charm", "Wits", "Agility", "Strength"], reordered.Attributes.Select(a => a.Name));

        // A renamed attribute, a new one, or a narrower range each leave values that no longer fit.
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charisma"]);
        Assert.True((await player.Characters(adventure.Id)).Single().AttributesNeedUpdating);
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charm", "Luck"]);
        Assert.True((await player.Characters(adventure.Id)).Single().AttributesNeedUpdating);
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charm"], min: -1, max: 2);
        var narrowed = await player.GetFromJsonAsync<CharacterSheet>($"/api/adventures/{adventure.Id}/characters/{mira.Id}");
        Assert.True(narrowed!.AttributesNeedUpdating);
        // The stored values stay as they were until the character's player re-sets them.
        Assert.Equal([("Strength", -1), ("Agility", 2), ("Wits", 3), ("Charm", 0)], narrowed.Attributes.Select(a => (a.Name, a.Value)));
    }

    [Fact]
    public async Task The_characters_player_re_sets_attribute_values_during_setup_which_clears_the_flag()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        await SetAttributes(host, adventure.Id, ["Might", "Lore"]);
        var url = $"/api/adventures/{adventure.Id}/characters/{mira.Id}/attributes";

        var invalid = await player.PutAsJsonAsync(url, new { attributes = CharacterApi.Values(("Strength", 0), ("Agility", 0)) });
        var response = await player.PutAsJsonAsync(url, new { attributes = CharacterApi.Values(("Lore", 1), ("Might", 3)) });

        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_attribute_values", await invalid.ErrorCode());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sheet = (await response.Content.ReadFromJsonAsync<CharacterSheet>())!;
        Assert.False(sheet.AttributesNeedUpdating);
        Assert.Equal([("Might", 3), ("Lore", 1)], sheet.Attributes.Select(a => (a.Name, a.Value)));
        Assert.Equal("Mira", sheet.Name);
    }

    [Fact]
    public async Task Only_the_characters_player_re_sets_attribute_values_and_only_during_setup()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var url = $"/api/adventures/{adventure.Id}/characters/{mira.Id}/attributes";
        var values = new { attributes = CharacterApi.Values(("Strength", 3), ("Agility", 3), ("Wits", 3), ("Charm", 3)) };

        var byHost = await host.PutAsJsonAsync(url, values);
        _app.SetState(adventure.Id, "active");
        var afterSetup = await player.PutAsJsonAsync(url, values);

        Assert.Equal(HttpStatusCode.Forbidden, byHost.StatusCode);
        Assert.Equal("not_your_character", await byHost.ErrorCode());
        Assert.Equal(HttpStatusCode.Conflict, afterSetup.StatusCode);
        Assert.Equal("attributes_fixed", await afterSetup.ErrorCode());
        Assert.Equal(mira.Attributes, (await player.Characters(adventure.Id)).Single().Attributes);
        var (dave, _) = await _app.ActiveUser(host, "dave");
        Assert.Equal(HttpStatusCode.NotFound, (await dave.PutAsJsonAsync(url, values)).StatusCode);
    }

    [Fact]
    public async Task The_adventure_knows_whether_every_character_has_valid_attribute_values()
    {
        // For #8: starting the adventure is refused while any character is flagged.
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        var characters = _app.Services.GetRequiredService<CharacterService>();

        Assert.True(await characters.AllCharactersValidAsync(adventure.Id));
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var aldric = CharacterApi.Mira(name: "Aldric");
        aldric["attributes"] = CharacterApi.Values(("Strength", 2), ("Agility", 0), ("Wits", 0), ("Charm", 1));
        await host.CreateCharacterOk(adventure.Id, aldric);
        Assert.True(await characters.AllCharactersValidAsync(adventure.Id));

        // Only Mira's Wits +3 falls outside the narrower range.
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charm"], min: -2, max: 2);
        Assert.False(await characters.AllCharactersValidAsync(adventure.Id));

        var reset = await player.PutAsJsonAsync($"/api/adventures/{adventure.Id}/characters/{mira.Id}/attributes",
            new { attributes = CharacterApi.Values(("Strength", -1), ("Agility", 2), ("Wits", 2), ("Charm", 0)) });
        reset.EnsureSuccessStatusCode();
        Assert.True(await characters.AllCharactersValidAsync(adventure.Id));
    }

    [Fact]
    public async Task An_admin_who_is_not_in_the_adventure_gets_404_on_its_characters()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await bob.JoinOk(alice, adventure, bobMe);
        var mira = await bob.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var url = $"/api/adventures/{adventure.Id}/characters/{mira.Id}";

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/adventures/{adventure.Id}/characters")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync(url, CharacterApi.Mira(name: "Admin"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"{url}/attributes", new { attributes = mira.Attributes })).StatusCode);
    }

    [Fact]
    public async Task A_character_cannot_be_changed_through_another_adventure_its_player_is_in()
    {
        var (host, _, player, playerMe, adventure) = await AdventureWithPlayer();
        var other = await host.CreateAdventureOk("Other");
        await player.JoinOk(host, other, playerMe);
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        var wrongUrl = $"/api/adventures/{other.Id}/characters/{mira.Id}";

        var update = await player.PutAsJsonAsync(wrongUrl, CharacterApi.Mira(name: "Moved"));
        var attributes = await player.PutAsJsonAsync($"{wrongUrl}/attributes",
            new { attributes = CharacterApi.Values(("Strength", 3), ("Agility", 3), ("Wits", 3), ("Charm", 3)) });

        Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, attributes.StatusCode);
        var stored = (await player.Characters(adventure.Id)).Single();
        Assert.Equal("Mira", stored.Name);
        Assert.Equal(mira.Attributes, stored.Attributes);
    }

    [Fact]
    public async Task Of_many_simultaneous_builds_by_one_player_exactly_one_succeeds()
    {
        var (_, _, player, _, adventure) = await AdventureWithPlayer();

        var responses = await Task.WhenAll(Enumerable.Range(1, 10)
            .Select(i => player.CreateCharacter(adventure.Id, CharacterApi.Mira(name: $"Mira {i}"))));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(await player.Characters(adventure.Id));
    }

    [Fact]
    public async Task The_hosts_character_and_an_approval_racing_for_the_last_place_never_both_win()
    {
        var (host, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(host, "bob");
        var (carol, carolMe) = await _app.ActiveUser(host, "carol");
        for (var round = 0; round < 5; round++)
        {
            var adventure = await host.CreateAdventureOk($"Race {round}");
            await host.ConfigureOk(adventure.Id, maxPlayers: 2);
            await bob.JoinOk(host, adventure, bobMe);
            (await carol.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode })).EnsureSuccessStatusCode();

            var build = host.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Host"));
            var approve = host.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{carolMe.Id}/approve", null);
            var results = await Task.WhenAll(build, approve);

            var built = results[0].StatusCode == HttpStatusCode.Created;
            var approved = results[1].StatusCode == HttpStatusCode.NoContent;
            Assert.True(built ^ approved, $"round {round}: built {results[0].StatusCode}, approved {results[1].StatusCode}");
            Assert.Equal(2, (await host.GetAdventure(adventure.Id)).Players.Count);
        }
    }

    [Fact]
    public async Task Deleting_a_user_keeps_their_character_without_a_player_and_frees_the_place()
    {
        var (host, _, player, playerMe, adventure) = await AdventureWithPlayer(maxPlayers: 1);
        var mira = await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());

        (await host.DeleteAsync($"/api/admin/users/{playerMe.Id}")).EnsureSuccessStatusCode();

        // The story still knows Mira (#14 writes her out or turns her into an NPC), but nobody plays her.
        var sheet = await host.GetFromJsonAsync<CharacterSheet>($"/api/adventures/{adventure.Id}/characters/{mira.Id}");
        Assert.Equal("Mira", sheet!.Name);
        Assert.Null(sheet.Player);
        Assert.Equal(mira.Attributes, sheet.Attributes);
        Assert.Empty((await host.GetAdventure(adventure.Id)).Players);
        // She no longer counts toward max players: the host's own character takes the only place.
        Assert.Equal(HttpStatusCode.Created, (await host.CreateCharacter(adventure.Id, CharacterApi.Mira(name: "Aldric"))).StatusCode);
    }

    [Fact]
    public async Task Deleting_an_adventure_deletes_its_characters_with_everything_on_their_sheets()
    {
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        await host.CreateCharacterOk(adventure.Id, CharacterApi.Mira(name: "Aldric"));

        (await host.DeleteAsync($"/api/adventures/{adventure.Id}")).EnsureSuccessStatusCode();

        // No API can reach a deleted adventure's characters, so look at the tables directly.
        Assert.Equal(0, _app.Count("characters"));
        Assert.Equal(0, _app.Count("character_attributes"));
    }

    [Fact]
    public async Task The_validity_check_runs_inside_the_callers_write_transaction()
    {
        // #8 checks inside its start transaction, so a settings change at the same moment cannot slip past.
        var (host, _, player, _, adventure) = await AdventureWithPlayer();
        await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charisma"]);
        var db = _app.Services.GetRequiredService<GhostQuillDM.Data.Db>();

        await using var connection = await db.OpenAsync();
        await using var transaction = connection.BeginTransaction(deferred: false);
        var valid = await CharacterStore.AllCharactersValidAsync(connection, transaction, adventure.Id);
        await transaction.CommitAsync();

        Assert.False(valid);
    }

    [Fact]
    public async Task A_flagged_character_without_a_player_does_not_block_the_start()
    {
        // Nobody can re-set its values any more, and it will be written out (#14), so only characters with a player count.
        var (host, _, player, playerMe, adventure) = await AdventureWithPlayer();
        await player.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        (await host.DeleteAsync($"/api/admin/users/{playerMe.Id}")).EnsureSuccessStatusCode();
        var characters = _app.Services.GetRequiredService<CharacterService>();

        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charm", "Luck"]);

        Assert.True((await host.Characters(adventure.Id)).Single().AttributesNeedUpdating);
        Assert.True(await characters.AllCharactersValidAsync(adventure.Id));

        // A flagged character that still has a player does block it.
        var aldric = CharacterApi.Mira(name: "Aldric");
        aldric["attributes"] = CharacterApi.Values(("Strength", 0), ("Agility", 0), ("Wits", 0), ("Charm", 0), ("Luck", 0));
        await host.CreateCharacterOk(adventure.Id, aldric);
        await SetAttributes(host, adventure.Id, ["Strength", "Agility", "Wits", "Charm"]);
        Assert.False(await characters.AllCharactersValidAsync(adventure.Id));
    }
}
