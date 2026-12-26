using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

public sealed class AdventureTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Creating_an_adventure_makes_the_creator_its_host_in_setup()
    {
        var (admin, _) = await _app.Admin();
        var (alice, aliceMe) = await _app.ActiveUser(admin, "alice");

        var response = await alice.CreateAdventure("The Sunken Crown", "de");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var adventure = (await response.Content.ReadFromJsonAsync<AdventureView>())!;
        Assert.Equal($"/api/adventures/{adventure.Id}", response.Headers.Location?.OriginalString);
        Assert.Equal("The Sunken Crown", adventure.Title);
        Assert.Equal("setup", adventure.State);
        Assert.Equal("de", adventure.Language);
        Assert.Equal("host", adventure.Role);
        Assert.Equal(aliceMe.Id, adventure.Host.Id);
        // The host takes a place among the players only once they create a character (#6).
        Assert.Empty(adventure.Players);
    }

    [Fact]
    public async Task A_new_adventure_starts_with_the_spec_defaults_in_its_language()
    {
        var (admin, _) = await _app.Admin();

        var german = await admin.CreateAdventureOk("Die versunkene Krone", "de");
        var english = await admin.CreateAdventureOk("The Sunken Crown", "en");

        Assert.Equal("heroic", german.DeathMode);
        Assert.Equal((-2, 3), (german.AttributeMin, german.AttributeMax));
        Assert.Equal(["Stärke", "Geschick", "Verstand", "Charisma"], german.Attributes);
        Assert.Equal(["Strength", "Agility", "Wits", "Charm"], english.Attributes);
        Assert.Equal(4, english.MaxPlayers);
        Assert.Equal(10, english.MaxHp);
        Assert.Null(english.ProviderId);
        Assert.Equal("", english.Premise);
    }

    private static Dictionary<string, object?> Settings(long? providerId = null) => new()
    {
        ["title"] = "The Sunken Crown",
        ["premise"] = "A drowned kingdom rises from the sea once a century.",
        ["genre"] = "Dark fantasy",
        ["tone"] = "Grim but hopeful",
        ["lines"] = "No harm to children",
        ["veils"] = "Torture",
        ["providerId"] = providerId,
        ["deathMode"] = "deadly",
        ["attributes"] = new[] { "Might", "Grace", "Lore" },
        ["attributeMin"] = -3,
        ["attributeMax"] = 4,
        ["maxPlayers"] = 5,
        ["maxHp"] = 14,
    };

    private static Dictionary<string, object?> With(string key, object? value)
    {
        var settings = Settings();
        settings[key] = value;
        return settings;
    }

    [Fact]
    public async Task The_host_configures_every_setup_setting()
    {
        var (admin, _) = await _app.Admin();
        var provider = await admin.PostAsJsonAsync("/api/admin/providers",
            new { name = "Local", baseUrl = "http://localhost:11434/v1", narrationModel = "qwen3:8b" });
        var providerId = (await provider.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var created = await alice.CreateAdventureOk();

        var choices = await alice.GetFromJsonAsync<List<ProviderChoiceRow>>("/api/adventures/providers");
        var response = await alice.PutAsJsonAsync($"/api/adventures/{created.Id}", Settings(providerId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([(providerId, "Local")], choices!.Select(c => (c.Id, c.Name)));
        var stored = await alice.GetAdventure(created.Id);
        Assert.Equal("A drowned kingdom rises from the sea once a century.", stored.Premise);
        Assert.Equal(("Dark fantasy", "Grim but hopeful"), (stored.Genre, stored.Tone));
        Assert.Equal(("No harm to children", "Torture"), (stored.Lines, stored.Veils));
        Assert.Equal(providerId, stored.ProviderId);
        Assert.Equal("deadly", stored.DeathMode);
        Assert.Equal(["Might", "Grace", "Lore"], stored.Attributes);
        Assert.Equal((-3, 4), (stored.AttributeMin, stored.AttributeMax));
        Assert.Equal(5, stored.MaxPlayers);
        Assert.Equal(14, stored.MaxHp);
        Assert.Equal("en", stored.Language);
    }

    public static TheoryData<string, object?, string> InvalidSettings() => new()
    {
        { "title", "  ", "invalid_title" },
        { "title", new string('x', 81), "invalid_title" },
        { "premise", new string('x', 4001), "premise_too_long" },
        { "genre", new string('x', 101), "genre_too_long" },
        { "tone", new string('x', 101), "tone_too_long" },
        { "lines", new string('x', 2001), "lines_too_long" },
        { "veils", new string('x', 2001), "veils_too_long" },
        { "providerId", 999L, "unknown_provider" },
        { "deathMode", "immortal", "invalid_death_mode" },
        { "deathMode", null, "invalid_death_mode" },
        { "attributes", Array.Empty<string>(), "invalid_attributes" },
        { "attributes", new[] { "Might", "might" }, "invalid_attributes" },
        { "attributes", new[] { "Might", " " }, "invalid_attributes" },
        { "attributes", new[] { new string('x', 33) }, "invalid_attributes" },
        { "attributes", Enumerable.Range(1, 13).Select(i => $"A{i}").ToArray(), "invalid_attributes" },
        { "attributeMin", 4, "invalid_attribute_range" },
        { "attributeMin", -11, "invalid_attribute_range" },
        { "attributeMax", 11, "invalid_attribute_range" },
        { "attributeMax", null, "invalid_attribute_range" },
        { "maxPlayers", 0, "invalid_max_players" },
        { "maxPlayers", 7, "invalid_max_players" },
        { "maxPlayers", null, "invalid_max_players" },
        { "maxHp", 0, "invalid_max_hp" },
        { "maxHp", 101, "invalid_max_hp" },
        { "maxHp", null, "invalid_max_hp" },
        { "language", "de", "adventure_language_fixed" },
        { "title", "Crown\u0000", "invalid_title" },
        { "genre", "Dark\u0007fantasy", "invalid_characters" },
        { "premise", "Line one\u001bLine two", "invalid_characters" },
        { "attributes", new[] { "Mi\u0000ght" }, "invalid_attributes" },
    };

    [Theory]
    [MemberData(nameof(InvalidSettings))]
    public async Task Invalid_settings_are_rejected_with_an_error_code(string key, object? value, string error)
    {
        var (admin, _) = await _app.Admin();
        var created = await admin.CreateAdventureOk(language: "en");

        var response = await admin.PutAsJsonAsync($"/api/adventures/{created.Id}", With(key, value));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, await response.ErrorCode());
        Assert.Equal(created.Title, (await admin.GetAdventure(created.Id)).Title);
    }

    [Fact]
    public async Task Sending_the_unchanged_language_back_is_fine()
    {
        var (admin, _) = await _app.Admin();
        var created = await admin.CreateAdventureOk(language: "en");

        var response = await admin.PutAsJsonAsync($"/api/adventures/{created.Id}", With("language", "en"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("", "en", "invalid_title")]
    [InlineData("Quest", "fr", "invalid_adventure_language")]
    [InlineData("Quest", null, "invalid_adventure_language")]
    public async Task Creating_needs_a_title_and_a_supported_adventure_language(string title, string? language, string error)
    {
        var (admin, _) = await _app.Admin();

        var response = await admin.PostAsJsonAsync("/api/adventures", new { title, language });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(error, await response.ErrorCode());
    }

    [Fact]
    public async Task Max_players_is_capped_by_the_admin_ceiling()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var created = await alice.CreateAdventureOk();

        (await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 8 })).EnsureSuccessStatusCode();
        var eight = await alice.PutAsJsonAsync($"/api/adventures/{created.Id}", With("maxPlayers", 8));
        var nine = await alice.PutAsJsonAsync($"/api/adventures/{created.Id}", With("maxPlayers", 9));
        var badCeiling = await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 0 });
        var tooHighCeiling = await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 21 });
        var forbidden = await alice.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 20 });

        Assert.Equal(HttpStatusCode.OK, eight.StatusCode);
        Assert.Equal("invalid_max_players", await nine.ErrorCode());
        Assert.Equal("invalid_max_players_ceiling", await badCeiling.ErrorCode());
        Assert.Equal("invalid_max_players_ceiling", await tooHighCeiling.ErrorCode());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var settings = await admin.GetFromJsonAsync<Dictionary<string, object>>("/api/admin/settings");
        Assert.Equal("8", settings!["maxPlayersCeiling"].ToString());
        Assert.Equal("True", settings["registrationOpen"].ToString(), ignoreCase: true);
    }

    [Fact]
    public async Task A_lower_ceiling_also_lowers_the_default_for_new_adventures()
    {
        var (admin, _) = await _app.Admin();

        (await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 2 })).EnsureSuccessStatusCode();
        var created = await admin.CreateAdventureOk();

        Assert.Equal(2, created.MaxPlayers);
    }

    private static Task<HttpResponseMessage> Join(HttpClient client, string? code) =>
        client.PostAsJsonAsync("/api/adventures/join", new { code });

    [Fact]
    public async Task Every_adventure_has_its_own_invite_code_shown_only_to_the_host()
    {
        var (admin, _) = await _app.Admin();
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        var first = await admin.CreateAdventureOk();
        var second = await admin.CreateAdventureOk();

        Assert.Matches("^[A-HJKMNP-Z2-9]{4}-[A-HJKMNP-Z2-9]{4}$", first.InviteCode);
        Assert.NotEqual(first.InviteCode, second.InviteCode);

        await Join(bob, first.InviteCode);
        await admin.PostAsync($"/api/adventures/{first.Id}/join-requests/{(await bob.MeOrNull())!.Id}/approve", null);
        Assert.Null((await bob.GetAdventure(first.Id)).InviteCode);
        Assert.Null((await bob.GetAdventure(first.Id)).JoinRequests);
    }

    [Fact]
    public async Task Regenerating_the_invite_code_makes_the_old_one_stop_working()
    {
        var (admin, _) = await _app.Admin();
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();

        var response = await admin.PostAsync($"/api/adventures/{adventure.Id}/invite-code", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var newCode = (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())!["inviteCode"];
        Assert.NotEqual(adventure.InviteCode, newCode);
        Assert.Equal(newCode, (await admin.GetAdventure(adventure.Id)).InviteCode);
        var old = await Join(bob, adventure.InviteCode);
        Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        Assert.Equal("invalid_invite_code", await old.ErrorCode());
        Assert.Equal(HttpStatusCode.OK, (await Join(bob, newCode)).StatusCode);
    }

    [Fact]
    public async Task A_valid_code_creates_a_pending_join_request_that_the_host_approves()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();

        // Codes are forgiving about case, spaces and the dash.
        var response = await Join(bob, $" {adventure.InviteCode!.Replace("-", "").ToLowerInvariant()} ");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var join = (await response.Content.ReadFromJsonAsync<JoinResult>())!;
        Assert.Equal((adventure.Id, adventure.Title, "requested"), (join.AdventureId, join.Title, join.Status));
        var requests = (await alice.GetAdventure(adventure.Id)).JoinRequests!;
        Assert.Equal([(bobMe.Id, "bob")], requests.Select(r => (r.UserId, r.Username)));
        // A join request alone does not make a player.
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/adventures/{adventure.Id}")).StatusCode);

        var approve = await alice.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null);

        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var afterwards = await alice.GetAdventure(adventure.Id);
        Assert.Empty(afterwards.JoinRequests!);
        Assert.Equal([bobMe.Id], afterwards.Players.Select(p => p.Id));
        Assert.Equal("player", (await bob.GetAdventure(adventure.Id)).Role);
    }

    [Fact]
    public async Task The_host_can_reject_a_join_request()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();
        await Join(bob, adventure.InviteCode);

        var reject = await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/reject", null);

        Assert.Equal(HttpStatusCode.NoContent, reject.StatusCode);
        var afterwards = await admin.GetAdventure(adventure.Id);
        Assert.Empty(afterwards.JoinRequests!);
        Assert.Empty(afterwards.Players);
        Assert.Empty((await bob.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null)).StatusCode);
    }

    [Fact]
    public async Task Asking_twice_is_harmless_but_players_and_the_host_cannot_ask()
    {
        var (admin, _) = await _app.Admin();
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();

        var first = await Join(bob, adventure.InviteCode);
        var second = await Join(bob, adventure.InviteCode);
        var host = await Join(admin, adventure.InviteCode);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Single((await admin.GetAdventure(adventure.Id)).JoinRequests!);
        Assert.Equal(HttpStatusCode.Conflict, host.StatusCode);
        // They may open it, so the answer says which adventure it is.
        Assert.Equal(new ErrorBody("already_joined", adventure.Id), await host.Content.ReadFromJsonAsync<ErrorBody>());
    }

    [Fact]
    public async Task The_list_tells_a_player_that_a_character_is_needed_until_there_is_one()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();
        async Task<bool?> Needed(HttpClient who) => (await who.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single().NeedsCharacter;

        (await Join(bob, adventure.InviteCode)).EnsureSuccessStatusCode();
        // Who only asked cannot build one yet; a host need not play.
        Assert.Null(await Needed(bob));
        (await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null)).EnsureSuccessStatusCode();
        Assert.True(await Needed(bob));
        Assert.Null(await Needed(admin));

        await bob.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        Assert.False(await Needed(bob));
    }

    [Fact]
    public async Task Nobody_needs_a_character_in_a_finished_adventure()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();
        await bob.JoinOk(admin, adventure, bobMe);
        _app.SetState(adventure.Id, "finished");

        Assert.False((await bob.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single().NeedsCharacter);
    }

    [Fact]
    public async Task The_list_tells_only_the_host_when_the_newest_join_request_came()
    {
        var (admin, _) = await _app.Admin();
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        var (carol, _) = await _app.ActiveUser(admin, "carol");
        var adventure = await admin.CreateAdventureOk();
        async Task<AdventureListItem> Item(HttpClient who) => (await who.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single();
        Assert.Null((await Item(admin)).NewestJoinRequestAt);

        await Join(bob, adventure.InviteCode);
        await Join(carol, adventure.InviteCode);

        var requests = (await admin.GetAdventure(adventure.Id)).JoinRequests!;
        Assert.Equal((2, requests[1].RequestedAt), ((await Item(admin)).JoinRequestCount, (await Item(admin)).NewestJoinRequestAt));
        Assert.Null((await Item(bob)).NewestJoinRequestAt);
    }

    [Fact]
    public async Task The_list_tells_only_the_host_who_is_in_the_group_with_which_character()
    {
        var (admin, adminMe) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var (dave, _) = await _app.ActiveUser(admin, "dave");
        var adventure = await admin.CreateAdventureOk();
        async Task<AdventureListItem> Item(HttpClient who) => (await who.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single();
        Assert.Empty((await Item(admin)).Players!);

        await carol.JoinOk(admin, adventure, carolMe);
        await bob.JoinOk(admin, adventure, bobMe);
        await Join(dave, adventure.InviteCode);
        var mira = await bob.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        Assert.Equal([new(bobMe.Id, mira.Id), new(carolMe.Id, null)], (await Item(admin)).Players!);
        var corin = await admin.CreateCharacterOk(adventure.Id, CharacterApi.Mira("Corin"));
        Assert.Equal([new(adminMe.Id, corin.Id), new(bobMe.Id, mira.Id), new(carolMe.Id, null)], (await Item(admin)).Players!.OrderBy(p => p.Id));

        // Neither the players nor who only asks learns it, not even that there is something.
        foreach (var who in new[] { bob, carol, dave })
        {
            Assert.DoesNotContain("\"players\"", await who.GetStringAsync("/api/adventures"));
        }
        // An admin who does not host sees it nowhere either.
        var theirs = await bob.CreateAdventureOk("Embers");
        await admin.JoinOk(bob, theirs, adminMe);
        Assert.Null((await admin.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single(a => a.Id == theirs.Id).Players);
        // Somebody whose character lost its player is out.
        (await admin.PostAsJsonAsync($"/api/adventures/{adventure.Id}/players/{bobMe.Id}/kick", new { npc = true, block = false })).EnsureSuccessStatusCode();
        Assert.Equal([adminMe.Id, carolMe.Id], (await admin.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!.Single(a => a.Id == adventure.Id).Players!.Select(p => p.Id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ABCD-EFG")]
    [InlineData("ABCD-EFGH")]
    public async Task Unknown_or_malformed_codes_are_rejected(string? code)
    {
        var (admin, _) = await _app.Admin();
        await admin.CreateAdventureOk();

        var response = await Join(admin, code);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("invalid_invite_code", await response.ErrorCode());
    }

    [Fact]
    public async Task Joining_fails_once_max_players_is_reached()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var (dave, _) = await _app.ActiveUser(admin, "dave");
        var (erin, erinMe) = await _app.ActiveUser(admin, "erin");
        var adventure = await admin.CreateAdventureOk();
        (await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", With("maxPlayers", 2))).EnsureSuccessStatusCode();
        await Join(bob, adventure.InviteCode);
        await Join(carol, adventure.InviteCode);
        await Join(erin, adventure.InviteCode);

        var approveBob = await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null);
        var approveCarol = await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{carolMe.Id}/approve", null);
        var approveErin = await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{erinMe.Id}/approve", null);
        var daveAsks = await Join(dave, adventure.InviteCode);
        var shrink = await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", With("maxPlayers", 1));

        // The host has no character, so both places go to other players.
        Assert.Equal(HttpStatusCode.NoContent, approveBob.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, approveCarol.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, approveErin.StatusCode);
        Assert.Equal("adventure_full", await approveErin.ErrorCode());
        Assert.Equal(HttpStatusCode.Conflict, daveAsks.StatusCode);
        Assert.Equal("adventure_full", await daveAsks.ErrorCode());
        Assert.Equal("max_players_below_players", await shrink.ErrorCode());
        Assert.Equal(2, (await admin.GetAdventure(adventure.Id)).Players.Count);
    }

    [Fact]
    public async Task Only_the_host_manages_invites_join_requests_and_settings()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var adventure = await alice.CreateAdventureOk();
        await Join(bob, adventure.InviteCode);
        await alice.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null);
        await Join(carol, adventure.InviteCode);

        HttpResponseMessage[] attempts =
        [
            await bob.PutAsJsonAsync($"/api/adventures/{adventure.Id}", Settings()),
            await bob.PostAsync($"/api/adventures/{adventure.Id}/invite-code", null),
            await bob.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{carolMe.Id}/approve", null),
            await bob.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{carolMe.Id}/reject", null),
            await bob.DeleteAsync($"/api/adventures/{adventure.Id}"),
        ];

        foreach (var attempt in attempts)
        {
            Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);
            Assert.Equal("not_host", await attempt.ErrorCode());
        }
        Assert.Single((await alice.GetAdventure(adventure.Id)).JoinRequests!);
    }

    [Fact]
    public async Task The_list_shows_adventures_the_user_hosts_plays_in_or_waits_for()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var hosted = await bob.CreateAdventureOk("Bob's own");
        var played = await alice.CreateAdventureOk("Alice's table");
        var waiting = await alice.CreateAdventureOk("Alice's other table");
        await alice.CreateAdventureOk("Not for Bob");
        await Join(bob, played.InviteCode);
        await alice.PostAsync($"/api/adventures/{played.Id}/join-requests/{bobMe.Id}/approve", null);
        await Join(bob, waiting.InviteCode);

        var bobs = (await bob.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!;
        var alices = (await alice.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!;

        Assert.Equal(
            [(waiting.Id, "requested", "alice"), (played.Id, "player", "alice"), (hosted.Id, "host", "bob")],
            bobs.Select(a => (a.Id, a.Role, a.HostName)));
        Assert.All(bobs.Where(a => a.Role != "host"), a => Assert.Null(a.JoinRequestCount));
        var alicesWaiting = alices.Single(a => a.Id == waiting.Id);
        Assert.Equal((1, 0, 4), (alicesWaiting.JoinRequestCount, alicesWaiting.PlayerCount, alicesWaiting.MaxPlayers));
        Assert.Equal(1, alices.Single(a => a.Id == played.Id).PlayerCount);
        Assert.Equal(3, alices.Count);
    }

    [Fact]
    public async Task Users_who_are_not_players_get_404_on_every_endpoint_of_another_adventure()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (mallory, _) = await _app.ActiveUser(admin, "mallory");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await Join(bob, adventure.InviteCode);
        var id = adventure.Id;

        // The admin is not a player either: they can delete any adventure, but not read or run it.
        foreach (var client in new[] { mallory, admin })
        {
            HttpResponseMessage[] attempts =
            [
                await client.GetAsync($"/api/adventures/{id}"),
                await client.PutAsJsonAsync($"/api/adventures/{id}", Settings()),
                await client.DeleteAsync($"/api/adventures/{id}"),
                await client.PostAsync($"/api/adventures/{id}/invite-code", null),
                await client.PostAsync($"/api/adventures/{id}/join-requests/{bobMe.Id}/approve", null),
                await client.PostAsync($"/api/adventures/{id}/join-requests/{bobMe.Id}/reject", null),
                await client.GetAsync("/api/adventures/999999"),
            ];
            foreach (var attempt in attempts)
            {
                Assert.Equal(HttpStatusCode.NotFound, attempt.StatusCode);
                Assert.Equal("not_found", await attempt.ErrorCode());
            }
        }
        Assert.Single((await alice.GetAdventure(id)).JoinRequests!);
    }

    [Fact]
    public async Task Users_who_are_not_unlocked_cannot_use_adventures()
    {
        var (admin, _) = await _app.Admin();
        var locked = _app.Browser();
        await locked.RegisterOk("newbie");
        var anonymous = _app.Browser();

        Assert.Equal(HttpStatusCode.Forbidden, (await locked.CreateAdventure()).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await locked.GetAsync("/api/adventures")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/adventures")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/api/adventures/join", new { code = "ABCD-EFGH" })).StatusCode);
        Assert.Empty((await admin.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!);
    }

    [Fact]
    public async Task The_host_can_delete_their_adventure()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk();
        await Join(bob, adventure.InviteCode);
        await alice.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/approve", null);

        var response = await alice.DeleteAsync($"/api/adventures/{adventure.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"/api/adventures/{adventure.Id}")).StatusCode);
        Assert.Empty((await bob.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!);
        Assert.Equal("invalid_invite_code", await (await Join(bob, adventure.InviteCode)).ErrorCode());
    }

    [Fact]
    public async Task An_admin_sees_and_can_delete_any_adventure()
    {
        var (admin, _) = await _app.Admin();
        var (alice, _) = await _app.ActiveUser(admin, "alice");
        var adventure = await alice.CreateAdventureOk("Alice's secret");

        var all = (await admin.GetFromJsonAsync<List<AdminAdventureRow>>("/api/admin/adventures"))!;
        var aliceTries = await alice.GetAsync("/api/admin/adventures");
        var response = await admin.DeleteAsync($"/api/admin/adventures/{adventure.Id}");
        var again = await admin.DeleteAsync($"/api/admin/adventures/{adventure.Id}");

        Assert.Equal([(adventure.Id, "Alice's secret", "alice", "setup", 0)], all.Select(a => (a.Id, a.Title, a.HostName, a.State, a.PlayerCount)));
        Assert.Equal(HttpStatusCode.Forbidden, aliceTries.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Empty((await alice.GetFromJsonAsync<List<AdventureListItem>>("/api/adventures"))!);
    }

    [Fact]
    public async Task Deleting_a_user_deletes_the_adventures_they_host_alone_and_takes_them_out_of_others()
    {
        var (admin, _) = await _app.Admin();
        var (alice, aliceMe) = await _app.ActiveUser(admin, "alice");
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        await alice.CreateAdventureOk("Alice alone");
        var bobs = await bob.CreateAdventureOk();
        await Join(alice, bobs.InviteCode);
        await bob.PostAsync($"/api/adventures/{bobs.Id}/join-requests/{aliceMe.Id}/approve", null);

        var response = await admin.DeleteAsync($"/api/admin/users/{aliceMe.Id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var remaining = (await admin.GetFromJsonAsync<List<AdminAdventureRow>>("/api/admin/adventures"))!;
        Assert.Equal([bobs.Id], remaining.Select(a => a.Id));
        Assert.Empty((await bob.GetAdventure(bobs.Id)).Players);
    }

    [Fact]
    public async Task Deleting_a_user_is_refused_while_they_host_an_adventure_with_others()
    {
        var (admin, _) = await _app.Admin();
        var (alice, aliceMe) = await _app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var withPlayer = await alice.CreateAdventureOk("With a player");
        await Join(bob, withPlayer.InviteCode);
        await alice.PostAsync($"/api/adventures/{withPlayer.Id}/join-requests/{bobMe.Id}/approve", null);
        var withRequest = await carol.CreateAdventureOk("With a join request");
        await Join(bob, withRequest.InviteCode);

        var aliceRefused = await admin.DeleteAsync($"/api/admin/users/{aliceMe.Id}");
        var carolRefused = await admin.DeleteAsync($"/api/admin/users/{carolMe.Id}");

        Assert.Equal(HttpStatusCode.Conflict, aliceRefused.StatusCode);
        Assert.Equal("user_hosts_adventures", await aliceRefused.ErrorCode());
        Assert.Equal("user_hosts_adventures", await carolRefused.ErrorCode());
        Assert.Equal(2, (await admin.GetFromJsonAsync<List<AdminAdventureRow>>("/api/admin/adventures"))!.Count);
        Assert.Equal("alice", (await alice.MeOrNull())!.Username);

        // Once the shared adventure is gone, the user can be deleted.
        (await admin.DeleteAsync($"/api/admin/adventures/{withPlayer.Id}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/admin/users/{aliceMe.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_host_takes_a_place_only_with_a_character_and_only_while_there_is_room()
    {
        // Hook for the character builder (#6): creating the host's character takes their place among the players.
        var (admin, adminMe) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var store = _app.Services.GetRequiredService<GhostQuillDM.Adventures.AdventureStore>();
        var solo = await admin.CreateAdventureOk("Solo");
        (await admin.PutAsJsonAsync($"/api/adventures/{solo.Id}", With("maxPlayers", 1))).EnsureSuccessStatusCode();
        var full = await admin.CreateAdventureOk("Full");
        (await admin.PutAsJsonAsync($"/api/adventures/{full.Id}", With("maxPlayers", 1))).EnsureSuccessStatusCode();
        await Join(bob, full.InviteCode);
        await admin.PostAsync($"/api/adventures/{full.Id}/join-requests/{bobMe.Id}/approve", null);

        var soloAdded = await store.AddHostAsPlayerAsync(solo.Id, DateTimeOffset.UtcNow);
        var fullAdded = await store.AddHostAsPlayerAsync(full.Id, DateTimeOffset.UtcNow);

        Assert.True(soloAdded);
        Assert.False(fullAdded);
        var soloView = await admin.GetAdventure(solo.Id);
        Assert.Equal([adminMe.Id], soloView.Players.Select(p => p.Id));
        Assert.Equal("host", soloView.Role);
        Assert.Equal([bobMe.Id], (await admin.GetAdventure(full.Id)).Players.Select(p => p.Id));
    }

    [Fact]
    public async Task Multi_line_text_keeps_its_line_breaks()
    {
        var (admin, _) = await _app.Admin();
        var created = await admin.CreateAdventureOk();

        var response = await admin.PutAsJsonAsync($"/api/adventures/{created.Id}", With("premise", "First line\r\n\tSecond line"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("First line\r\n\tSecond line", (await admin.GetAdventure(created.Id)).Premise);
    }

    [Fact]
    public async Task A_lowered_ceiling_does_not_lock_the_host_out_of_the_setup_form()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var (carol, carolMe) = await _app.ActiveUser(admin, "carol");
        var (dave, daveMe) = await _app.ActiveUser(admin, "dave");
        var adventure = await admin.CreateAdventureOk();
        (await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", With("maxPlayers", 3))).EnsureSuccessStatusCode();
        foreach (var (client, me) in new[] { (bob, bobMe), (carol, carolMe), (dave, daveMe) })
        {
            await Join(client, adventure.InviteCode);
            await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{me.Id}/approve", null);
        }

        (await admin.PutAsJsonAsync("/api/admin/settings", new { maxPlayersCeiling = 2 })).EnsureSuccessStatusCode();
        var keepThree = await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", With("maxPlayers", 3));
        var raiseToFour = await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", With("maxPlayers", 4));

        // Keeping the value the adventure already has stays allowed; going higher than both it and the ceiling does not.
        Assert.Equal(HttpStatusCode.OK, keepThree.StatusCode);
        Assert.Equal("invalid_max_players", await raiseToFour.ErrorCode());
        Assert.Equal(3, (await admin.GetAdventure(adventure.Id)).MaxPlayers);
    }

    [Fact]
    public async Task A_rejected_user_may_ask_again()
    {
        var (admin, _) = await _app.Admin();
        var (bob, bobMe) = await _app.ActiveUser(admin, "bob");
        var adventure = await admin.CreateAdventureOk();
        await Join(bob, adventure.InviteCode);
        await admin.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{bobMe.Id}/reject", null);

        var again = await Join(bob, adventure.InviteCode);

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal([bobMe.Id], (await admin.GetAdventure(adventure.Id)).JoinRequests!.Select(r => r.UserId));
    }

    [Fact]
    public async Task Adventure_ids_are_never_reused_after_a_delete()
    {
        var (admin, _) = await _app.Admin();
        var first = await admin.CreateAdventureOk();
        (await admin.DeleteAsync($"/api/adventures/{first.Id}")).EnsureSuccessStatusCode();

        var second = await admin.CreateAdventureOk();

        Assert.True(second.Id > first.Id);
    }

    [Fact]
    public async Task Settings_can_only_change_while_the_adventure_is_in_setup()
    {
        var (admin, _) = await _app.Admin();
        var adventure = await admin.CreateAdventureOk();
        // No API starts an adventure yet (#8), so move it out of Setup directly.
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE adventures SET state = 'active' WHERE id = $id";
            command.Parameters.AddWithValue("$id", adventure.Id);
            command.ExecuteNonQuery();
        }

        var response = await admin.PutAsJsonAsync($"/api/adventures/{adventure.Id}", Settings());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("not_in_setup", await response.ErrorCode());
    }
}

public sealed class JoinRateLimitTests : IDisposable
{
    private readonly TestApp _app = new(authRequestsPerMinute: 5, settings: new Dictionary<string, string>
    {
        ["GhostQuill:JoinRequestsPerMinute"] = "3",
    });

    public void Dispose() => _app.Dispose();

    [Fact]
    public async Task Join_attempts_are_limited_per_user_without_touching_sign_in()
    {
        var (admin, _) = await _app.Admin();
        var (bob, _) = await _app.ActiveUser(admin, "bob");
        var (carol, _) = await _app.ActiveUser(admin, "carol");

        var bobs = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            bobs.Add((await bob.PostAsJsonAsync("/api/adventures/join", new { code = "ABCD-EFGH" })).StatusCode);
        }
        var carols = await carol.PostAsJsonAsync("/api/adventures/join", new { code = "ABCD-EFGH" });
        var login = await _app.Browser().Login("carol");

        Assert.Equal([HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests], bobs);
        Assert.Equal(HttpStatusCode.NotFound, carols.StatusCode);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }
}
