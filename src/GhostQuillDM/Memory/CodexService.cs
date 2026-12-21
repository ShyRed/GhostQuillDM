using GhostQuillDM.Adventures;
using GhostQuillDM.Feed;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>
/// The Codex (#22, spec §6 Codex and §8, ADR-0030): the host and the players read it, everyone else (a user who only asked to join included) gets
/// NotFound, as for any of the adventure's endpoints. The host's view of everything DM-only is asked for explicitly, so a host who stays surprised
/// sees what the players see; players asking for it get <c>not_host</c>. Only the host edits, each edit a command of the adventure (ADR-0010),
/// written with its feed event and published after the commit (ADR-0013). An edit answers in the order: who asks (NotFound, <c>not_host</c>), the
/// adventure's state (<c>not_started</c>, <c>adventure_finished</c>), then the body. A card edit answers with the card as the host's view shows it
/// (<c>secrets</c>), so a host who stays surprised is sent no DM-only note.
/// </summary>
public sealed class CodexService(CodexStore store, AdventureStore adventures, AdventureCommandQueue queue, FeedHub hub, TimeProvider clock)
{
    /// <summary>The Codex, for the host and the players; <paramref name="secrets"/> (the host only) adds everything DM-only.</summary>
    public async Task<Outcome<CodexResponse>> GetAsync(long userId, long id, bool secrets, CancellationToken ct = default)
    {
        var role = await adventures.RoleAsync(id, userId, ct);
        if (role is not (AdventureRole.Host or AdventureRole.Player))
        {
            return Outcome<CodexResponse>.NotFound();
        }
        if (secrets && role != AdventureRole.Host)
        {
            return Outcome<CodexResponse>.NotHost();
        }
        return await store.ReadAsync(id, role == AdventureRole.Host, secrets, ct) is { } codex ? Outcome<CodexResponse>.Ok(codex) : Outcome<CodexResponse>.NotFound();
    }

    /// <summary>The host makes a card (active, every field pinned).</summary>
    public Task<Outcome<CodexCard>> CreateCardAsync(long userId, long id, CodexCardRequest request, bool secrets, CancellationToken ct = default) =>
        request is not { Name: { } name, Kind: { } kind, Visibility: { } visibility }
            ? RefuseAsync<CodexCard>(userId, id, CodexErrors.InvalidRequest, ct)
            : EditAsync(userId, id, () => store.CreateCardAsync(id,
                CardRules.CleanHost(name, kind, request.Aliases ?? [], request.Description ?? "", visibility, EntityCards.Active), secrets, clock.GetUtcNow()), ct);

    /// <summary>The host's edit of a whole card (every field given, and the version it was made from), pinned.</summary>
    public Task<Outcome<CodexCard>> UpdateCardAsync(long userId, long id, long cardId, CodexCardRequest request, bool secrets, CancellationToken ct = default) =>
        request is not
        {
            Name: { } name, Kind: { } kind, Aliases: { } aliases, Description: { } description, Visibility: { } visibility, Status: { } status,
            Version: { } version,
        }
            ? RefuseAsync<CodexCard>(userId, id, CodexErrors.InvalidRequest, ct)
            : EditAsync(userId, id, () => store.UpdateCardAsync(id, cardId, version, CardRules.CleanHost(name, kind, aliases, description, visibility, status),
                secrets, clock.GetUtcNow()), ct);

    /// <summary>The host appends a note (1–400 code points, public or dm_only) to a card.</summary>
    public Task<Outcome<CodexCard>> AddNoteAsync(long userId, long id, long cardId, CodexNoteRequest request, bool secrets, CancellationToken ct = default)
    {
        var text = CardRules.CleanNote(request.Text ?? "");
        if (!CardRules.ValidNote(text))
        {
            return RefuseAsync<CodexCard>(userId, id, CodexErrors.InvalidNote, ct, ArchivistRules.NoteMax);
        }
        return request.Visibility is not (ArchivistSchema.Public or ArchivistSchema.DmOnly)
            ? RefuseAsync<CodexCard>(userId, id, CodexErrors.InvalidVisibility, ct)
            : EditAsync(userId, id, () => store.AddNoteAsync(id, cardId, text, request.Visibility, secrets, clock.GetUtcNow()), ct);
    }

    /// <summary>The host gives a card back to the Archivist.</summary>
    public Task<Outcome<CodexCard>> UnpinCardAsync(long userId, long id, long cardId, bool secrets, CancellationToken ct = default) =>
        EditAsync(userId, id, () => store.UnpinCardAsync(id, cardId, secrets, clock.GetUtcNow()), ct);

    /// <summary>
    /// The host's summary (1–3,000 code points) of the chapter that begins with round <paramref name="firstRound"/> and ends with the request's last
    /// round (required: <c>invalid_request</c>), pinned.
    /// </summary>
    public Task<Outcome<CodexChapter>> SetChapterAsync(long userId, long id, int firstRound, CodexTextRequest request, CancellationToken ct = default)
    {
        if (request.LastRound is not { } lastRound)
        {
            return RefuseAsync<CodexChapter>(userId, id, CodexErrors.InvalidRequest, ct);
        }
        return HostText(request, ChapterPrompts.MaxChapterSummary) is { } text
            ? EditAsync(userId, id, () => store.SetChapterAsync(id, firstRound, lastRound, text, clock.GetUtcNow()), ct)
            : RefuseAsync<CodexChapter>(userId, id, CodexErrors.InvalidSummary, ct, ChapterPrompts.MaxChapterSummary);
    }

    /// <summary>The host gives the chapter that begins with round <paramref name="firstRound"/> back to the Archivist.</summary>
    public Task<Outcome<CodexChapter>> UnpinChapterAsync(long userId, long id, int firstRound, CancellationToken ct = default) =>
        EditAsync(userId, id, () => store.UnpinChapterAsync(id, firstRound, clock.GetUtcNow()), ct);

    /// <summary>The host's synopsis (1–6,000 code points), pinned as the current one.</summary>
    public Task<Outcome<CodexSynopsis>> SetSynopsisAsync(long userId, long id, CodexTextRequest request, CancellationToken ct = default) =>
        HostText(request, ChapterPrompts.MaxSynopsis) is { } text
            ? EditAsync(userId, id, () => store.SetSynopsisAsync(id, text, clock.GetUtcNow()), ct)
            : RefuseAsync<CodexSynopsis>(userId, id, CodexErrors.InvalidSynopsis, ct, ChapterPrompts.MaxSynopsis);

    /// <summary>The host gives the synopsis back to the Archivist.</summary>
    public Task<Outcome<CodexSynopsis>> UnpinSynopsisAsync(long userId, long id, CancellationToken ct = default) =>
        EditAsync(userId, id, () => store.UnpinSynopsisAsync(id, clock.GetUtcNow()), ct);

    /// <summary>The host's text for a chapter summary or the synopsis, cleaned like the Archivist's; null when it is empty or longer than <paramref name="most"/>.</summary>
    private static string? HostText(CodexTextRequest request, int most)
    {
        var text = ArchivistRules.Clean(request.Text ?? "", multiline: true).Trim();
        return text.Length == 0 || DmPrompts.Length(text) > most ? null : text;
    }

    /// <summary>A host edit as a command of the adventure: the host only, then the edit, then its feed event published after the commit.</summary>
    private Task<Outcome<T>> EditAsync<T>(long userId, long id, Func<Task<(Outcome<T> Outcome, FeedEvent? Event)>> edit, CancellationToken ct) =>
        queue.RunAsync(id, async () =>
        {
            var host = await RequireHostAsync<T>(userId, id);
            if (host.Failure != Failure.None)
            {
                return host;
            }
            var (outcome, appended) = await edit();
            if (appended is not null)
            {
                hub.Publish(id, appended);
            }
            return outcome;
        }, ct);

    /// <summary>
    /// A request refused for its body (<paramref name="error"/>), answered as a valid one would be first: players get <c>not_host</c>, everyone else
    /// NotFound, and while the Codex takes no edits (Setup, finished) the host gets that state's error, not one about the body.
    /// </summary>
    private async Task<Outcome<T>> RefuseAsync<T>(long userId, long id, string error, CancellationToken ct, int? limit = null)
    {
        var host = await RequireHostAsync<T>(userId, id, ct);
        if (host.Failure != Failure.None)
        {
            return host;
        }
        return await store.RefusedAsync(id, ct) is { } refused ? Outcome<T>.Fail(refused.Failure, refused.Error) : Outcome<T>.Fail(Failure.Invalid, error, limit);
    }

    private async Task<Outcome<T>> RequireHostAsync<T>(long userId, long id, CancellationToken ct = default) =>
        await adventures.RoleAsync(id, userId, ct) switch
        {
            AdventureRole.Host => new Outcome<T>(),
            AdventureRole.Player => Outcome<T>.NotHost(),
            _ => Outcome<T>.NotFound(),
        };
}
