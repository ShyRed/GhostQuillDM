using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record Me(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword, string UiLanguage);
public sealed record UserRow(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword);
public sealed record ErrorBody(string Error, long? AdventureId = null);
public sealed record TempPassword(string TemporaryPassword);
public sealed record ProviderRow(long Id, string Name, string BaseUrl, bool HasApiKey, string NarrationModel, string? UtilityModel, int ContextSize, int MaxParallel,
    int? UtilityContextSize = null, int DmContextMinimum = 0, int DmMaxTokens = 0, List<CalibrationRow>? Calibrations = null);
public sealed record CalibrationRow(string Model, string Language, double PromptCharsPerToken, int PromptSamples, double? OutputCharsPerToken, int OutputSamples);
public sealed record SseEvent(string Type, string Data, string? Id = null);

public static class Api
{
    public const string Password = "correct horse battery";

    public static Task<HttpResponseMessage> Register(this HttpClient client, string username, string password = Password) =>
        client.PostAsJsonAsync("/api/auth/register", new { username, password, uiLanguage = "de" });

    public static Task<HttpResponseMessage> Login(this HttpClient client, string username, string password = Password) =>
        client.PostAsJsonAsync("/api/auth/login", new { username, password });

    public static async Task<Me> RegisterOk(this HttpClient client, string username, string password = Password)
    {
        var response = await client.Register(username, password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Me>())!;
    }

    public static async Task<Me?> MeOrNull(this HttpClient client)
    {
        var response = await client.GetAsync("/api/auth/me");
        return response.StatusCode == HttpStatusCode.Unauthorized ? null : (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Me>())!;
    }

    public static async Task<string> ErrorCode(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Error;

    /// <summary>Signs up the first user, who becomes the admin.</summary>
    public static async Task<(HttpClient Client, Me Me)> Admin(this TestApp app)
    {
        var client = app.Browser();
        return (client, await client.RegisterOk("admin"));
    }

    public static async Task<List<SseEvent>> ReadEvents(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return text.Replace("\r\n", "\n")
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(ParseEvent)
            .ToList();
    }

    /// <summary>
    /// Reads events as they arrive (request the response with <see cref="HttpCompletionOption.ResponseHeadersRead"/>).
    /// <paramref name="onEvent"/> runs for each event before the next is read, so a test can react mid-stream.
    /// </summary>
    public static async Task<List<SseEvent>> ReadEvents(this HttpResponseMessage response, Action<SseEvent> onEvent)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        var events = new List<SseEvent>();
        await foreach (var item in SseParser.Create(stream).EnumerateAsync())
        {
            var received = new SseEvent(item.EventType, item.Data);
            events.Add(received);
            onEvent(received);
        }
        return events;
    }

    private static SseEvent ParseEvent(string block)
    {
        var lines = block.Split('\n');
        var type = lines.Where(l => l.StartsWith("event:", StringComparison.Ordinal)).Select(l => l[6..].Trim()).LastOrDefault() ?? "message";
        var data = string.Concat(lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].TrimStart()));
        return new SseEvent(type, data);
    }
}

public sealed record UserRef(long Id, string Username);
public sealed record ProviderChoiceRow(long Id, string Name);
public sealed record AdventureView(
    long Id, string Title, string State, string Language, string Role, UserRef Host,
    string Premise, string Genre, string Tone, string Lines, string Veils, long? ProviderId, string DeathMode,
    List<string> Attributes, int AttributeMin, int AttributeMax, int MaxPlayers, int MaxHp, string? InviteCode,
    List<UserRef> Players, List<JoinRequestRow>? JoinRequests);
public sealed record JoinRequestRow(long UserId, string Username, DateTimeOffset RequestedAt = default);
public sealed record AdventureListItem(long Id, string Title, string State, string Language, string Role, string HostName, int PlayerCount, int MaxPlayers, int? JoinRequestCount,
    bool? YourTurn = null, List<string>? Needs = null, bool? EditWindow = null, TurnMarkerRow? Turn = null, bool? NeedsCharacter = null, DateTimeOffset? NewestJoinRequestAt = null,
    List<PlayerMarkRow>? Players = null);
public sealed record PlayerMarkRow(long Id, long? CharacterId);
public sealed record TurnMarkerRow(int Round, int Attempt);
public sealed record AdminAdventureRow(long Id, string Title, string State, string HostName, int PlayerCount);
public sealed record JoinResult(long AdventureId, string Title, string Status);

public static class AdventureApi
{
    /// <summary>Registers a user and has the admin unlock them, returning their own browser.</summary>
    public static async Task<(HttpClient Client, Me Me)> ActiveUser(this TestApp app, HttpClient admin, string username)
    {
        var client = app.Browser();
        var me = await client.RegisterOk(username);
        (await admin.PostAsync($"/api/admin/users/{me.Id}/unlock", null)).EnsureSuccessStatusCode();
        return (client, me);
    }

    public static Task<HttpResponseMessage> CreateAdventure(this HttpClient client, string title = "The Sunken Crown", string language = "en") =>
        client.PostAsJsonAsync("/api/adventures", new { title, language });

    public static async Task<AdventureView> CreateAdventureOk(this HttpClient client, string title = "The Sunken Crown", string language = "en")
    {
        var response = await client.CreateAdventure(title, language);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AdventureView>())!;
    }

    /// <summary>The player asks to join with the invite code and the host approves.</summary>
    public static async Task AddPlayer(HttpClient host, long adventureId, HttpClient player, Me playerMe)
    {
        var code = (await host.GetAdventure(adventureId)).InviteCode;
        (await player.PostAsJsonAsync("/api/adventures/join", new { code })).EnsureSuccessStatusCode();
        (await host.PostAsync($"/api/adventures/{adventureId}/join-requests/{playerMe.Id}/approve", null)).EnsureSuccessStatusCode();
    }

    public static async Task<AdventureView> GetAdventure(this HttpClient client, long id)
    {
        var response = await client.GetAsync($"/api/adventures/{id}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AdventureView>())!;
    }
}

public sealed record AttributeValueRow(string Name, int Value);
public sealed record CharacterSheet(
    long Id, long AdventureId, UserRef? Player, string Name, string Concept, string Appearance, string Background,
    List<AttributeValueRow> Attributes, bool AttributesNeedUpdating, int Hp, int MaxHp, List<string> Conditions, List<string> Inventory,
    string Notes, bool Down = false, bool Dead = false);

public static class CharacterApi
{
    /// <summary>A valid character for an English adventure with the default attributes (Strength, Agility, Wits, Charm, −2…+3).</summary>
    public static Dictionary<string, object?> Mira(string name = "Mira") => new()
    {
        ["name"] = name,
        ["concept"] = "Exiled cartographer",
        ["appearance"] = "Ink-stained fingers, a scar across one brow.",
        ["background"] = "Mapped the drowned coast\nand lost her guild for it.",
        ["attributes"] = Values(("Strength", -1), ("Agility", 2), ("Wits", 3), ("Charm", 0)),
    };

    public static object[] Values(params (string Name, int Value)[] values) =>
        values.Select(v => (object)new { name = v.Name, value = v.Value }).ToArray();

    /// <summary>Saves the default English setup with the given max players and max HP.</summary>
    public static async Task ConfigureOk(this HttpClient host, long adventureId, int maxPlayers = 4, int maxHp = 10)
    {
        var adventure = await host.GetAdventure(adventureId);
        var response = await host.PutAsJsonAsync($"/api/adventures/{adventureId}", new
        {
            title = adventure.Title,
            deathMode = "heroic",
            attributes = adventure.Attributes,
            attributeMin = adventure.AttributeMin,
            attributeMax = adventure.AttributeMax,
            maxPlayers,
            maxHp,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Asks to join with the invite code and has the host approve.</summary>
    public static async Task JoinOk(this HttpClient player, HttpClient host, AdventureView adventure, Me playerMe)
    {
        (await player.PostAsJsonAsync("/api/adventures/join", new { code = adventure.InviteCode })).EnsureSuccessStatusCode();
        var approve = await host.PostAsync($"/api/adventures/{adventure.Id}/join-requests/{playerMe.Id}/approve", null);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
    }

    public static Task<HttpResponseMessage> CreateCharacter(this HttpClient client, long adventureId, object character) =>
        client.PostAsJsonAsync($"/api/adventures/{adventureId}/characters", character);

    public static async Task<CharacterSheet> CreateCharacterOk(this HttpClient client, long adventureId, object character)
    {
        var response = await client.CreateCharacter(adventureId, character);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CharacterSheet>())!;
    }

    public static async Task<List<CharacterSheet>> Characters(this HttpClient client, long adventureId)
    {
        var response = await client.GetAsync($"/api/adventures/{adventureId}/characters");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<List<CharacterSheet>>())!;
    }
}
