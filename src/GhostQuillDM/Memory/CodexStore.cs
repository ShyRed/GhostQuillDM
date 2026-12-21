using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The Codex in the database (#22, spec §6 Codex, ADR-0030): what it shows, read in one snapshot, and the host's edits, each in one transaction with
/// the feed event that tells the table (ADR-0013). Free of roles: <see cref="CodexService"/> decides who may read or edit. Every host edit is a
/// pinned host value (cards, ADR-0023) or a pinned chapter or synopsis (ADR-0027), which the Archivist treats as canon and a rebuild keeps.
/// </summary>
public sealed class CodexStore(Db db)
{
    /// <summary>
    /// The adventure's Codex; null when the adventure does not exist. Without <paramref name="secrets"/> only what players may see: public cards with
    /// their public notes, the chapters and the synopsis (both public, ADR-0027) and the characters. With it, the host's view: every card and note,
    /// the threads and the DM-only facts too. <paramref name="host"/> says whether the viewer is the host (who may edit while the adventure runs).
    /// </summary>
    public async Task<CodexResponse?> ReadAsync(long adventureId, bool host, bool secrets, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        string title;
        string state;
        await using (var find = connection.Command("SELECT title, state FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            (title, state) = (reader.GetString(0), reader.GetString(1));
        }
        var characters = (await CharacterStore.ListAsync(connection, transaction, adventureId, ct))
            .Select(c => new CodexCharacter(c.Id, c.Details.Name, c.Details.Concept, c.Details.Appearance, c.CastOrPlaying.Status, c.Down, c.Dead, c.Username))
            .ToList();
        var cards = (await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct))
            .Where(c => secrets || c.Visibility == ArchivistSchema.Public)
            .Select(c => View(c, secrets))
            .ToList();
        var chapters = (await ChapterStore.ChaptersAsync(connection, transaction, adventureId, ct))
            .Select(c => new CodexChapter(c.Number, c.FirstRound, c.LastRound, c.Summary, c.Pinned)).ToList();
        var synopsis = await ChapterStore.CurrentSynopsisAsync(connection, transaction, adventureId, ct) is { } current
            ? new CodexSynopsis(current.ThroughRound, current.Chapters, current.Text, current.Pinned)
            : null;
        var canEdit = host && (state is "active" or "paused");
        return secrets
            ? new CodexResponse(adventureId, title, state, host, canEdit, true, characters, cards, chapters, synopsis,
                await MemoryStore.CodexThreadsAsync(connection, transaction, adventureId, ct), await MemoryStore.SecretFactsAsync(connection, transaction, adventureId, ct))
            : new CodexResponse(adventureId, title, state, host, canEdit, false, characters, cards, chapters, synopsis);
    }

    /// <summary>A card as the Codex shows it; without <paramref name="secrets"/> its public notes only.</summary>
    private static CodexCard View(EntityCard card, bool secrets) =>
        new(card.Id, card.Name, card.Kind, [.. card.Aliases], card.Description, card.Visibility, card.Status, card.Round, card.Origin, card.CharacterId,
            [.. EntityCards.Fields.Where(card.IsPinned)], [.. card.Notes.Where(n => secrets || n.Visibility == ArchivistSchema.Public)]);

    /// <summary>The host makes a card: checked by the Archivist's rules for a new card, then written whole as pinned host values.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> CreateCardAsync(long adventureId, HostCardInput card, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardErrorAsync(connection, transaction, adventureId, card, null, ct) is { } error)
            {
                return error;
            }
            var id = await EntityCardStore.CreateHostCardAsync(connection, transaction, adventureId, round, card, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, id, ct);
        }, ct);

    /// <summary>The host's edit of a whole card: checked like a new card (the names it has already are not checked again), written as pinned host values.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> UpdateCardAsync(long adventureId, long cardId, HostCardInput card, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is not { } self)
            {
                return (Outcome<CodexCard>.NotFound(), null);
            }
            if (await CardErrorAsync(connection, transaction, adventureId, card, self, ct) is { } error)
            {
                return error;
            }
            await EntityCardStore.WriteHostCardAsync(connection, transaction, cardId, round, card, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, cardId, ct);
        }, ct);

    /// <summary>The host appends a note to a card (a retired one too). The feed names the card only if both card and note are public.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> AddNoteAsync(long adventureId, long cardId, string text, string visibility, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is null)
            {
                return (Outcome<CodexCard>.NotFound(), null);
            }
            await EntityCardStore.AddHostNoteAsync(connection, transaction, cardId, round, text, visibility, now, ct);
            var (outcome, entry) = await CardChangedAsync(connection, transaction, adventureId, cardId, ct);
            return (outcome, visibility == ArchivistSchema.Public ? entry : null);
        }, ct);

    /// <summary>The host gives a card back to the Archivist: its pinned fields get their values again, unpinned.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> UnpinCardAsync(long adventureId, long cardId, DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is not { } card)
            {
                return (Outcome<CodexCard>.NotFound(), null);
            }
            await EntityCardStore.UnpinAsync(connection, transaction, card, round, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, cardId, ct);
        }, ct);

    /// <summary>The host's summary of a closed chapter, pinned.</summary>
    public Task<(Outcome<CodexChapter> Outcome, FeedEvent? Event)> SetChapterAsync(long adventureId, int number, string summary, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexChapter>(adventureId, now, async (connection, transaction, _) =>
            Chapter(await ChapterStore.SetSummaryAsync(connection, transaction, adventureId, number, summary, ct)), ct);

    /// <summary>The host gives a chapter back to the Archivist: no longer pinned, so a rebuild may close it again.</summary>
    public Task<(Outcome<CodexChapter> Outcome, FeedEvent? Event)> UnpinChapterAsync(long adventureId, int number, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexChapter>(adventureId, now, async (connection, transaction, _) =>
            Chapter(await ChapterStore.UnpinChapterAsync(connection, transaction, adventureId, number, ct)), ct);

    /// <summary>The host's synopsis, pinned as the current one; refused while there is none.</summary>
    public Task<(Outcome<CodexSynopsis> Outcome, FeedEvent? Event)> SetSynopsisAsync(long adventureId, string text, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexSynopsis>(adventureId, now, async (connection, transaction, _) =>
            Synopsis(await ChapterStore.SetSynopsisAsync(connection, transaction, adventureId, text, now, ct)), ct);

    /// <summary>The host gives the synopsis back to the Archivist: the next chapter close refreshes it.</summary>
    public Task<(Outcome<CodexSynopsis> Outcome, FeedEvent? Event)> UnpinSynopsisAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexSynopsis>(adventureId, now, async (connection, transaction, _) =>
            Synopsis(await ChapterStore.UnpinSynopsisAsync(connection, transaction, adventureId, ct)), ct);

    private static (Outcome<CodexChapter>, CodexChangedEvent?) Chapter(ChapterView? chapter) =>
        chapter is null
            ? (Outcome<CodexChapter>.NotFound(), null)
            : (Outcome<CodexChapter>.Ok(new CodexChapter(chapter.Number, chapter.FirstRound, chapter.LastRound, chapter.Summary, chapter.Pinned)),
                new CodexChangedEvent(CodexEvents.Chapter, null, chapter.Number, default));

    private static (Outcome<CodexSynopsis>, CodexChangedEvent?) Synopsis(SynopsisView? synopsis) =>
        synopsis is null
            ? (Outcome<CodexSynopsis>.Fail(Failure.Conflict, CodexErrors.NoSynopsis), null)
            : (Outcome<CodexSynopsis>.Ok(new CodexSynopsis(synopsis.ThroughRound, synopsis.Chapters, synopsis.Text, synopsis.Pinned)),
                new CodexChangedEvent(CodexEvents.Synopsis, null, null, default));

    /// <summary>
    /// Runs one host edit in its own transaction: refused while the adventure is in Setup (<c>not_started</c>) or finished (<c>adventure_finished</c>);
    /// otherwise <paramref name="edit"/> gets the round host values are dated with (the newest final round, 0 before there is one: the passes of
    /// that round and every later one see the edit, and their values come after it), and what it names
    /// for the feed (null: nothing public) becomes a <see cref="CodexEvents.CodexChanged"/> event in the same transaction. A refused edit writes
    /// nothing.
    /// </summary>
    private async Task<(Outcome<T> Outcome, FeedEvent? Event)> EditAsync<T>(long adventureId, DateTimeOffset now,
        Func<SqliteConnection, SqliteTransaction, int, Task<(Outcome<T> Outcome, CodexChangedEvent? Entry)>> edit, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var find = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        {
            switch (await find.ExecuteScalarAsync(ct) as string)
            {
                case null:
                    return (Outcome<T>.NotFound(), null);
                case "setup":
                    return (Outcome<T>.Fail(Failure.Conflict, TurnErrors.NotStarted), null);
                case "finished":
                    return (Outcome<T>.Fail(Failure.Conflict, AdventureErrors.AdventureFinished), null);
            }
        }
        int round;
        await using (var newest = connection.Command(
            "SELECT COALESCE(MAX(number), 0) FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL", transaction)
            .With("$id", adventureId))
        {
            round = (int)(long)(await newest.ExecuteScalarAsync(ct))!;
        }
        var (outcome, entry) = await edit(connection, transaction, round);
        if (outcome.Failure != Failure.None)
        {
            return (outcome, null);
        }
        var data = JsonSerializer.Serialize((entry ?? new CodexChangedEvent(null, null, null, default)) with { At = now },
            AppJsonContext.Default.CodexChangedEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CodexEvents.CodexChanged, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (outcome, appended);
    }

    /// <summary>The adventure's card <paramref name="cardId"/> as it is now; null when it has none of that id.</summary>
    private static async Task<EntityCard?> CardAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long cardId,
        CancellationToken ct) =>
        (await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct)).Find(c => c.Id == cardId);

    /// <summary>The card after an edit, as the host sees it, and what the feed may say of it: its name while it is public, else nothing.</summary>
    private static async Task<(Outcome<CodexCard>, CodexChangedEvent?)> CardChangedAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, long cardId, CancellationToken ct)
    {
        var card = (await CardAsync(connection, transaction, adventureId, cardId, ct))!;
        return (Outcome<CodexCard>.Ok(View(card, secrets: true)),
            card.Visibility == ArchivistSchema.Public ? new CodexChangedEvent(CodexEvents.Card, card.Name, null, default) : null);
    }

    /// <summary>Why the host's card is refused (<see cref="CardRules.HostCard"/> against every card now and today's player characters), or null.</summary>
    private static async Task<(Outcome<CodexCard>, CodexChangedEvent?)?> CardErrorAsync(SqliteConnection connection, SqliteTransaction transaction,
        long adventureId, HostCardInput card, EntityCard? self, CancellationToken ct)
    {
        var cards = await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct);
        var players = await MemoryStore.CurrentPlayersAsync(connection, transaction, adventureId, ct);
        var language = await MemoryStore.LanguageAsync(connection, transaction, adventureId, ct);
        if (CardRules.HostCard(card, self, cards, players, language) is not { } code)
        {
            return null;
        }
        int? limit = code == ArchivistDrops.CardDescription ? CardRules.DescriptionMax : null;
        return (Outcome<CodexCard>.Fail(Failure.Invalid, CodexErrors.ForCard(code), limit), null);
    }
}
