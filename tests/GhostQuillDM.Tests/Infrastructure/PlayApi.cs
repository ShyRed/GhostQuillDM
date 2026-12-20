using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record StartFailureRow(string Stage, string Error);
public sealed record AdventureStateRow(string State, DateTimeOffset At, StartFailureRow? Failure);
public sealed record DmTurnRow(long RoundId, int Round, int Attempt, string Text);
public sealed record BibleRow(string Status, string Text, string? Error, DateTimeOffset? EditedAt);
public sealed record StartedAdventure(long Id, string State, StartFailureRow? StartFailure);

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
        int maxParallel = 2)
    {
        var llm = await FakeLlmServer.StartAsync(script);
        var (admin, _) = await app.Admin();
        var created = await admin.PostAsJsonAsync("/api/admin/providers", new
        {
            name = "fake",
            baseUrl = providerUrl.Length > 0 ? providerUrl : llm.BaseUrl,
            narrationModel = "fake-7b",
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
            deathMode = "heroic",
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

    public async ValueTask DisposeAsync() => await Llm.DisposeAsync();
}

public static class PlayEvents
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static T Data<T>(this SseEvent e) => JsonSerializer.Deserialize<T>(e.Data, Web)!;

    /// <summary>Reads events until one of type <paramref name="type"/> arrives, returning it with the events skipped on the way.</summary>
    public static async Task<(SseEvent Event, List<SseEvent> Before)> UntilAsync(this FeedStream stream, string type)
    {
        var before = new List<SseEvent>();
        while (true)
        {
            var next = await stream.NextAsync() ?? throw new InvalidOperationException($"The stream ended before a {type} event.");
            if (next.Type == type)
            {
                return (next, before);
            }
            before.Add(next);
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds, at most 10 seconds.</summary>
    public static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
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
