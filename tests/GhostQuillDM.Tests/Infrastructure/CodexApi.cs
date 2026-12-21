using System.Net;
using System.Net.Http.Json;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record CodexCharacterRow(long Id, string Name, string Concept, string Appearance, string Status, bool Down, bool Dead, string? Player);
public sealed record CodexCardRow(long? Id, string Name, string Kind, List<string> Aliases, string Description, string Visibility, string Status, int Round,
    string Origin, long? CharacterId, List<string> Pinned, List<CardNoteRow> Notes);
public sealed record CodexChapterRow(int Number, int FirstRound, int LastRound, string Summary, bool Pinned);
public sealed record CodexSynopsisRow(int ThroughRound, int Chapters, string Text, bool Pinned);
public sealed record CodexThreadRow(long Id, string Title, int Round, string Status, string Note);
public sealed record CodexFactRow(int Round, string Text, int Importance);
public sealed record CodexRow(long AdventureId, string Title, string State, bool Host, bool CanEdit, bool Secrets, List<CodexCharacterRow> Characters,
    List<CodexCardRow> Cards, List<CodexChapterRow> Chapters, CodexSynopsisRow? Synopsis, List<CodexThreadRow>? Threads = null,
    List<CodexFactRow>? Facts = null);
public sealed record CodexChangedRow(string? Entry, string? Name, int? Chapter, DateTimeOffset At);

/// <summary>The Codex (#22): reading it and the host's edits.</summary>
public static class CodexApi
{
    public static Task<HttpResponseMessage> Codex(this HttpClient who, long adventureId, bool secrets = false) =>
        who.GetAsync($"/api/adventures/{adventureId}/codex{(secrets ? "?secrets=true" : "")}");

    public static async Task<CodexRow> CodexOk(this HttpClient who, long adventureId, bool secrets = false)
    {
        var response = await who.Codex(adventureId, secrets);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CodexRow>())!;
    }

    /// <summary>A whole card as the host sends it.</summary>
    public static object Card(string name, string kind = "npc", string[]? aliases = null, string description = "", string visibility = "public",
        string status = "active") => new { name, kind, aliases = aliases ?? [], description, visibility, status };

    public static Task<HttpResponseMessage> CreateCard(this HttpClient who, long adventureId, object card) =>
        who.PostAsJsonAsync($"/api/adventures/{adventureId}/codex/cards", card);

    public static async Task<CodexCardRow> CreateCardOk(this HttpClient who, long adventureId, object card)
    {
        var response = await who.CreateCard(adventureId, card);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CodexCardRow>())!;
    }

    public static Task<HttpResponseMessage> UpdateCard(this HttpClient who, long adventureId, long cardId, object card) =>
        who.PutAsJsonAsync($"/api/adventures/{adventureId}/codex/cards/{cardId}", card);

    public static async Task<CodexCardRow> UpdateCardOk(this HttpClient who, long adventureId, long cardId, object card)
    {
        var response = await who.UpdateCard(adventureId, cardId, card);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CodexCardRow>())!;
    }

    public static Task<HttpResponseMessage> AddNote(this HttpClient who, long adventureId, long cardId, string text, string visibility = "public",
        bool secrets = false) =>
        who.PostAsJsonAsync($"/api/adventures/{adventureId}/codex/cards/{cardId}/notes{(secrets ? "?secrets=true" : "")}", new { text, visibility });

    public static Task<HttpResponseMessage> UnpinCard(this HttpClient who, long adventureId, long cardId) =>
        who.PostAsync($"/api/adventures/{adventureId}/codex/cards/{cardId}/unpin", null);

    /// <summary>The host's summary of the chapter that begins with round <paramref name="firstRound"/>.</summary>
    public static Task<HttpResponseMessage> SetChapter(this HttpClient who, long adventureId, int firstRound, string text) =>
        who.PutAsJsonAsync($"/api/adventures/{adventureId}/codex/chapters/{firstRound}", new { text });

    public static Task<HttpResponseMessage> UnpinChapter(this HttpClient who, long adventureId, int firstRound) =>
        who.PostAsync($"/api/adventures/{adventureId}/codex/chapters/{firstRound}/unpin", null);

    public static Task<HttpResponseMessage> SetSynopsis(this HttpClient who, long adventureId, string text) =>
        who.PutAsJsonAsync($"/api/adventures/{adventureId}/codex/synopsis", new { text });

    public static Task<HttpResponseMessage> UnpinSynopsis(this HttpClient who, long adventureId) =>
        who.PostAsync($"/api/adventures/{adventureId}/codex/synopsis/unpin", null);
}
