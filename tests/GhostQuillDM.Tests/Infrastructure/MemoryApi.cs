using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record ArchivedRoundRow(int Round, bool SceneEnded, int Dropped, DateTimeOffset ArchivedAt);
public sealed record MemoryRow(long Id, int Round, string Kind, string Text, int Importance, string Visibility, List<string> Entities,
    List<long?>? EntityCards = null);
public sealed record CardValueRow(int Round, string Field, string Value, bool Pinned, string Source);
public sealed record CardNoteRow(int Round, string Text, string Visibility, string Source);
public sealed record CardRow(long Id, string Name, string Kind, List<string> Aliases, string Description, string Visibility, string Status, int Round,
    string Origin, long? CharacterId, List<string> Pinned, List<CardValueRow> History, List<CardNoteRow> Notes, bool SharedName = false);
public sealed record ThreadEntryRow(int Round, string Change, string Status, string Note);
public sealed record ThreadRow(long Id, string Title, int Round, string Status, List<ThreadEntryRow> Entries);
public sealed record ArchivistJobRow(int Round, string State, int Attempts, string? Error, DateTimeOffset? NextAttemptAt = null, bool WaitingForProvider = false);
public sealed record ChapterRow(int Number, int FirstRound, int LastRound, string ClosedBy, string Summary, int RoundsSummarized, bool Pinned);
public sealed record SynopsisRow(int ThroughRound, int Chapters, string Text, bool Pinned);
public sealed record MemoryViewRow(long AdventureId, string Title, List<ArchivedRoundRow> Rounds, List<MemoryRow> Memories, List<ThreadRow> Threads,
    List<ArchivistJobRow> Jobs, List<CardRow>? Cards = null, List<ChapterRow>? Chapters = null, List<SynopsisRow>? Synopses = null,
    List<ArchivistJobRow>? ChapterJobs = null);

/// <summary>The admins' view of an adventure's memory (#17) and the Archivist's requests to the fake LLM.</summary>
public static class MemoryApi
{
    public static async Task<MemoryViewRow> MemoryOk(this HttpClient admin, long adventureId)
    {
        var response = await admin.GetAsync($"/api/admin/adventures/{adventureId}/memory");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<MemoryViewRow>())!;
    }

    public static Task<HttpResponseMessage> Rebuild(this HttpClient admin, long adventureId, int? fromRound = null) =>
        admin.PostAsJsonAsync($"/api/admin/adventures/{adventureId}/memory/rebuild", new { fromRound });

    /// <summary>Waits until the adventure's memory satisfies <paramref name="condition"/>, at most 15 seconds, and returns it.</summary>
    public static async Task<MemoryViewRow> WaitForMemoryAsync(this HttpClient admin, long adventureId, Func<MemoryViewRow, bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (true)
        {
            var memory = await admin.MemoryOk(adventureId);
            if (condition(memory))
            {
                return memory;
            }
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Waited in vain for {what}.");
            }
            await Task.Delay(25);
        }
    }

    /// <summary>Waits until round <paramref name="round"/> is archived.</summary>
    public static Task<MemoryViewRow> WaitForArchivedAsync(this HttpClient admin, long adventureId, int round) =>
        admin.WaitForMemoryAsync(adventureId, m => m.Rounds.Exists(r => r.Round == round), $"round {round} to be archived");

    /// <summary>The messages of an Archivist request, as (role, content).</summary>
    public static List<(string Role, string Content)> MessagesOf(CapturedRequest request) =>
        [.. request.Body.GetProperty("messages").EnumerateArray()
            .Select(m => (m.GetProperty("role").GetString()!, m.GetProperty("content").GetString()!))];

    /// <summary>The user message of an Archivist request (the round's record).</summary>
    public static string UserOf(CapturedRequest request) => MessagesOf(request).Last(m => m.Role == "user").Content;

    /// <summary>
    /// An Archivist reply as JSON, built from an anonymous object with the schema's property names; the card operations (#18) it leaves out are
    /// empty.
    /// </summary>
    public static string Json(object reply)
    {
        var json = JsonSerializer.SerializeToNode(reply)!.AsObject();
        foreach (var name in new[] { "new_cards", "card_updates", "card_notes", "retired_cards" }.Where(n => !json.ContainsKey(n)))
        {
            json[name] = new JsonArray();
        }
        return json.ToJsonString();
    }
}
