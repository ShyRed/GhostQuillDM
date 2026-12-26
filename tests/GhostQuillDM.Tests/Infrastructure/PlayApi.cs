using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record StartFailureRow(string Stage, string Error);
public sealed record AdventureStateRow(string State, DateTimeOffset At, StartFailureRow? Failure);
public sealed record DmTurnRow(long RoundId, int Round, int Attempt, string Text, string Kind = "generated", bool AutoRetry = false);
public sealed record DmTurnRetryingRow(long RoundId, int Round, int Attempt, int FailedAttempt, string Error, bool Regeneration = false);
public sealed record DmTurnLiveRow(long RoundId, int Round, int Attempt, string Text);
public sealed record BibleRow(string Status, string Text, string? Error, DateTimeOffset? EditedAt);
public sealed record StartedAdventure(long Id, string State, StartFailureRow? StartFailure);
public sealed record PhaseCharacterRow(long? Id, string Name, string? Player, bool Acted);
public sealed record CondensedRow(string State, string? Text, string? Error);
public sealed record OwnActionRow(string Text, DateTimeOffset UpdatedAt, CondensedRow? Condensed = null);
public sealed record EditWindowRow(int Round, int Attempt, string Kind, string? Mechanics = null, string? MechanicsError = null, string? Unresolved = null);
public sealed record RoundRow(long? RoundId, int? Round, string Phase, string? Error, List<PhaseCharacterRow> Characters, long? MyCharacterId,
    OwnActionRow? MyAction, int ActionMaxLength, int? ActionReadLimit = null, EditWindowRow? EditWindow = null, bool MyCharacterDead = false,
    List<CheckRow>? MyChecks = null, bool MyCharacterDown = false, TurnDeadlineRow? Deadline = null);
public sealed record RollRow(int Die, int Modifier, int Total, bool Success);
public sealed record CheckRow(string Id, int Index, string Attribute, int Difficulty, RollRow? Roll = null);
public sealed record ActionSubmittedRow(long RoundId, int Round, long CharacterId, string CharacterName);
public sealed record RevealedActionRow(long? CharacterId, string CharacterName, bool HoldingBack, string Text, bool Condensed = false);
public sealed record CondensedActionRow(long? CharacterId, string CharacterName, string State, string? Text, string? Error, string? Read = null);
public sealed record CondensedRoundRow(int Round, List<CondensedActionRow> Actions);
public sealed record LimitErrorBody(string Error, int? Limit);
public sealed record DmTurnStartedRow(long RoundId, int Round, int Attempt, bool Forced, List<RevealedActionRow> Actions, bool Deadline = false);
public sealed record DmTurnFailedRow(long RoundId, int Round, int Attempt, string Error, bool Regeneration = false, bool AutoRetry = false);
public sealed record DmTurnRegeneratingRow(long RoundId, int Round, int Attempt);
public sealed record DmTurnFinalRow(long RoundId, int Round, int Attempt);

/// <summary>
/// An adventure ready to start: alice hosts it with a provider pointing at <see cref="Llm"/>, bob plays Mira in it.
/// Dispose it to stop the fake LLM server.
/// </summary>
public sealed class Table(TestApp app, FakeLlmServer llm, long id, HttpClient admin, HttpClient alice, Me aliceMe, HttpClient bob, Me bobMe, long providerId)
    : IAsyncDisposable
{
    public const string Premise = "A drowned kingdom rises from the sea.";
    public const string Lines = "No harm to children";
    public const string Veils = "Torture";

    public TestApp App { get; } = app;
    public FakeLlmServer Llm { get; } = llm;
    public long Id { get; } = id;
    public HttpClient Admin { get; } = admin;
    public HttpClient Alice { get; } = alice;
    public Me AliceMe { get; } = aliceMe;
    public HttpClient Bob { get; } = bob;
    public Me BobMe { get; } = bobMe;
    public long ProviderId { get; } = providerId;

    /// <summary>Sets up the table; the fake LLM answers with <paramref name="script"/>.</summary>
    public static async Task<Table> CreateAsync(TestApp app, Func<HttpContext, Task> script, string language = "en", string providerUrl = "",
        int maxParallel = 2, string? utilityModel = null, string deathMode = "heroic")
    {
        var llm = await FakeLlmServer.StartAsync(script);
        var (admin, _) = await app.Admin();
        var created = await admin.PostAsJsonAsync("/api/admin/providers", new
        {
            name = "fake",
            baseUrl = providerUrl.Length > 0 ? providerUrl : llm.BaseUrl,
            narrationModel = "fake-7b",
            utilityModel,
            maxParallel,
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var providerId = (await created.Content.ReadFromJsonAsync<ProviderRow>())!.Id;
        var (alice, aliceMe) = await app.ActiveUser(admin, "alice");
        var (bob, bobMe) = await app.ActiveUser(admin, "bob");
        var adventure = await alice.CreateAdventureOk(language: language);
        var saved = await alice.PutAsJsonAsync($"/api/adventures/{adventure.Id}", new
        {
            title = adventure.Title,
            premise = Premise,
            genre = "Fantasy",
            tone = "Wistful",
            lines = Lines,
            veils = Veils,
            providerId,
            deathMode,
            attributes = new[] { "Strength", "Agility", "Wits", "Charm" },
            attributeMin = -2,
            attributeMax = 3,
            maxPlayers = 4,
            maxHp = 10,
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        await bob.JoinOk(alice, adventure, bobMe);
        await bob.CreateCharacterOk(adventure.Id, CharacterApi.Mira());
        return new Table(app, llm, adventure.Id, admin, alice, aliceMe, bob, bobMe, providerId);
    }

    public Task<HttpResponseMessage> Start(HttpClient? who = null) => (who ?? Alice).PostAsync($"/api/adventures/{Id}/start", null);

    public async Task StartOk()
    {
        var response = await Start();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("active", (await response.Content.ReadFromJsonAsync<StartedAdventure>())!.State);
    }

    public Task<HttpResponseMessage> Lifecycle(string action, HttpClient? who = null) =>
        (who ?? Alice).PostAsync($"/api/adventures/{Id}/{action}", null);

    public async Task<StartedAdventure> Adventure(HttpClient? who = null) =>
        (await (who ?? Alice).GetFromJsonAsync<StartedAdventure>($"/api/adventures/{Id}"))!;

    /// <summary>Waits until the adventure's opening has settled: its round-0 DM turn is stored, or the start failed.</summary>
    public async Task<StartedAdventure> WaitForOpeningAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var adventure = await Adventure();
            if (adventure.State == "setup" || App.Scalar("SELECT COUNT(*) FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND d.status = 'done'", Id) > 0)
            {
                return adventure;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException("The opening did not settle.");
    }

    public Task<FeedStream> Stream(HttpClient who, string? lastEventId = null) => FeedStream.OpenAsync(who, Id, lastEventId);

    /// <summary>The host builds their own character, Corin, so they play too.</summary>
    public Task<CharacterSheet> HostPlaysAsync() => Alice.CreateCharacterOk(Id, CharacterApi.Mira("Corin"));

    /// <summary>Submits or edits <paramref name="who"/>'s action for round <paramref name="round"/>.</summary>
    public Task<HttpResponseMessage> Act(HttpClient who, long? round, string? text) =>
        who.PutAsJsonAsync($"/api/adventures/{Id}/action", new { round, text });

    public async Task<RoundRow> ActOk(HttpClient who, int round, string text)
    {
        var response = await Act(who, round, text);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RoundRow>())!;
    }

    /// <summary>The author writes the condensed version of their action for round <paramref name="round"/> themselves.</summary>
    public Task<HttpResponseMessage> Condense(HttpClient who, long? round, string? text) =>
        who.PutAsJsonAsync($"/api/adventures/{Id}/action/condensed", new { round, text });

    /// <summary>The condensed versions of round <paramref name="round"/>'s actions, once its DM turn has started.</summary>
    public Task<HttpResponseMessage> CondensedOf(HttpClient who, int round) => who.GetAsync($"/api/adventures/{Id}/rounds/{round}/condensed");

    /// <summary>Whether an LLM request asks to condense an action (its system message is the condensing instruction).</summary>
    public static bool IsCondensing(System.Text.Json.JsonElement body)
    {
        var system = body.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
        return system.Contains("condense", StringComparison.OrdinalIgnoreCase) || system.Contains("verdicht", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether an LLM request asks the utility model to extract a DM turn's mechanical tags (#13).</summary>
    public static bool IsExtracting(System.Text.Json.JsonElement body)
    {
        var system = body.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
        return system.Contains("mechanical tag lines", StringComparison.Ordinal) || system.Contains("mechanischen Tag-Zeilen", StringComparison.Ordinal);
    }

    /// <summary>The LLM requests that condensed an action, in arrival order.</summary>
    public List<CapturedRequest> CondenseRequests => [.. Llm.Requests.Where(r => IsCondensing(r.Body))];

    /// <summary>The LLM requests of the DM (bible, opening, DM turns), in arrival order.</summary>
    public List<CapturedRequest> DmRequests => [.. Llm.Requests.Where(r => !IsCondensing(r.Body) && !IsExtracting(r.Body))];

    /// <summary>The messages of the <paramref name="index"/>th DM request, as (role, content).</summary>
    public List<(string Role, string Content)> DmMessages(int index) =>
        [.. DmRequests[index].Body.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!))];

    /// <summary>Waits until the user's own action in the newest round has left condensing (or never condensed).</summary>
    public async Task<RoundRow> WaitForCondensedAsync(HttpClient who, string state = "done")
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var current = await Round(who);
            if (current.MyAction?.Condensed?.State == state)
            {
                return current;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"The action did not reach the condensed state {state}.");
    }

    /// <summary>The host starts the DM turn of round <paramref name="round"/> now.</summary>
    public Task<HttpResponseMessage> ForceTurn(HttpClient? who = null, long? round = 1) =>
        (who ?? Alice).PostAsJsonAsync($"/api/adventures/{Id}/turn", new { round });

    /// <summary>The host regenerates the latest DM turn, of round <paramref name="round"/>.</summary>
    public Task<HttpResponseMessage> Regenerate(long? round, HttpClient? who = null) =>
        (who ?? Alice).PostAsJsonAsync($"/api/adventures/{Id}/turn/regenerate", new { round });

    /// <summary>
    /// The host replaces the text of the latest DM turn, of round <paramref name="round"/>, editing <paramref name="attempt"/> (by default
    /// the attempt that is the turn now, as the round's view says).
    /// </summary>
    public async Task<HttpResponseMessage> EditTurn(long? round, string? text, HttpClient? who = null, long? attempt = null) =>
        await (who ?? Alice).PutAsJsonAsync($"/api/adventures/{Id}/turn",
            new { round, attempt = attempt ?? (await Round(Alice)).EditWindow?.Attempt ?? 1, text });

    /// <summary>The text of the round's DM turn as the event log holds it now: its newest finished attempt.</summary>
    public string? TurnText(int round) => App.Text(
        $"SELECT d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $id AND r.number = {round} AND d.status = 'done' ORDER BY d.attempt DESC LIMIT 1",
        Id);

    public async Task<RoundRow> Round(HttpClient? who = null) =>
        (await (who ?? Alice).GetFromJsonAsync<RoundRow>($"/api/adventures/{Id}/round"))!;

    /// <summary>Waits until the adventure's newest round is <paramref name="round"/> and in <paramref name="phase"/>.</summary>
    public async Task<RoundRow> WaitForPhaseAsync(int round, string phase)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var current = await Round();
            if (current.Round == round && current.Phase == phase)
            {
                return current;
            }
            await Task.Delay(25);
        }
        throw new TimeoutException($"Round {round} did not reach {phase}.");
    }

    /// <summary>The messages of the <paramref name="index"/>th LLM request, as (role, content).</summary>
    public List<(string Role, string Content)> Messages(int index) =>
        [.. Llm.Requests[index].Body.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!))];

    public async ValueTask DisposeAsync() => await Llm.DisposeAsync();
}

public static class PlayEvents
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static T Data<T>(this SseEvent e) => JsonSerializer.Deserialize<T>(e.Data, Web)!;

    /// <summary>
    /// Reads events until one of type <paramref name="type"/> arrives, returning it with the events skipped on the way. Fails when the stream ends
    /// or brings no event for 10 seconds (or <paramref name="silence"/>), and then says what it brought before.
    /// </summary>
    public static async Task<(SseEvent Event, List<SseEvent> Before)> UntilAsync(this FeedStream stream, string type, TimeSpan? silence = null)
    {
        var before = new List<SseEvent>();
        while (true)
        {
            SseEvent next;
            try
            {
                next = await stream.NextAsync(silence)
                    ?? throw new InvalidOperationException($"The stream ended before a {type} event. {stream.History}");
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Waited in vain for {type}. {ex.Message}");
            }
            if (next.Type == type)
            {
                return (next, before);
            }
            before.Add(next);
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds, at most 10 seconds (or <paramref name="bound"/>).</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? bound = null)
    {
        var deadline = DateTime.UtcNow + (bound ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited in vain for {what}.");
            }
            await Task.Delay(10);
        }
    }

    /// <summary>Runs a query returning one number against the app's database, for effects no API shows.</summary>
    public static long Scalar(this TestApp app, string sql, long id = 0)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>Runs a query returning one text against the app's database.</summary>
    public static string? Text(this TestApp app, string sql, long id = 0)
    {
        using var connection = new SqliteConnection($"Data Source={app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string;
    }
}
