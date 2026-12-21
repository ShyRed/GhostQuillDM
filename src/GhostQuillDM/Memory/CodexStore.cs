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
    /// <summary>What one edit did: its answer, what the feed may say of it (null: nothing public), and whether it changed anything at all.</summary>
    private readonly record struct Edit<T>(Outcome<T> Outcome, CodexChangedEvent? Entry = null, bool Changed = true);

    /// <summary>
    /// The adventure's Codex; null when the adventure does not exist. Without <paramref name="secrets"/> only what players may see: public cards with
    /// their public notes, the chapters and the synopsis (both public, ADR-0027) and the characters. With it, the host's view: every card and note,
    /// the threads and the DM-only facts too. <paramref name="host"/> says whether the viewer is the host (who may edit while the adventure runs, and
    /// gets the cards' ids for that).
    /// </summary>
    public async Task<CodexResponse?> ReadAsync(long adventureId, bool host, bool secrets, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        string title;
        AdventureState state;
        await using (var find = connection.Command("SELECT title, state FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            (title, state) = (reader.GetString(0), AdventureText.ParseState(reader.GetString(1)));
        }
        var characters = (await CharacterStore.ListAsync(connection, transaction, adventureId, ct))
            .Select(c => new CodexCharacter(c.Id, c.Details.Name, c.Details.Concept, c.Details.Appearance, c.CastOrPlaying.Status, c.Down, c.Dead, c.Username))
            .ToList();
        var versions = host ? await VersionsAsync(connection, transaction, adventureId, ct) : [];
        var cards = (await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct))
            .Where(c => secrets || c.Visibility == ArchivistSchema.Public)
            .Select(c => View(c, secrets, host ? versions.GetValueOrDefault(c.Id) : null))
            .ToList();
        var chapters = (await ChapterStore.ChaptersAsync(connection, transaction, adventureId, ct)).Select(CodexChapter.From).ToList();
        var synopsis = await ChapterStore.CurrentSynopsisAsync(connection, transaction, adventureId, ct) is { } current ? CodexSynopsis.From(current) : null;
        var canEdit = host && Editable(state);
        return secrets
            ? new CodexResponse(adventureId, title, state.ToDb(), host, canEdit, true, characters, cards, chapters, synopsis,
                await MemoryStore.CodexThreadsAsync(connection, transaction, adventureId, ct), await MemoryStore.SecretFactsAsync(connection, transaction, adventureId, ct))
            : new CodexResponse(adventureId, title, state.ToDb(), host, canEdit, false, characters, cards, chapters, synopsis);
    }

    /// <summary>Whether the host may edit the Codex in <paramref name="state"/>: while the adventure is played (Active or Paused).</summary>
    private static bool Editable(AdventureState state) => state is AdventureState.Active or AdventureState.Paused;

    /// <summary>
    /// Why the adventure's Codex takes no edit now: <c>not_started</c> in Setup, <c>adventure_finished</c> once finished, NotFound when it is gone;
    /// null while it may be edited. Edits answer with it before anything about their body.
    /// </summary>
    public async Task<(Failure Failure, string Error)?> RefusedAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await RefusedAsync(connection, null, adventureId, ct);
    }

    private static async Task<(Failure Failure, string Error)?> RefusedAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        CancellationToken ct)
    {
        await using var find = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) is not string state ? (Failure.NotFound, ErrorCodes.NotFound)
            : AdventureText.ParseState(state) switch
            {
                AdventureState.Setup => (Failure.Conflict, TurnErrors.NotStarted),
                AdventureState.Finished => (Failure.Conflict, AdventureErrors.AdventureFinished),
                _ => null,
            };
    }

    /// <summary>
    /// A card as the Codex shows it; without <paramref name="secrets"/> its public notes only. Its id and <paramref name="version"/> only for the host
    /// (null for players), whose tools name the card and the version an edit was made from.
    /// </summary>
    private static CodexCard View(EntityCard card, bool secrets, long? version) =>
        new(version is null ? null : card.Id, card.Name, card.Kind, [.. card.Aliases], card.Description, card.Visibility, card.Status, card.Round,
            card.Origin, card.CharacterId, [.. EntityCards.Fields.Where(card.IsPinned)],
            [.. card.Notes.Where(n => secrets || n.Visibility == ArchivistSchema.Public)], version);

    /// <summary>
    /// Each card's version: the row id of its newest value. Values are only added (or dropped by a rebuild), so any change of a field, by the Archivist,
    /// a rebuild or the host, gives the card another version; a note does not, as an edit cannot overwrite one.
    /// </summary>
    private static async Task<Dictionary<long, long>> VersionsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var versions = new Dictionary<long, long>();
        await using var find = connection.Command(
            "SELECT v.card_id, MAX(v.id) FROM card_values v JOIN entity_cards e ON e.id = v.card_id WHERE e.adventure_id = $id GROUP BY v.card_id",
            transaction).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            versions[reader.GetInt64(0)] = reader.GetInt64(1);
        }
        return versions;
    }

    /// <summary>
    /// The host makes a card: checked by the Archivist's rules for a new card, then written whole as pinned host values. The answer shows the card as
    /// the host's view does (<paramref name="secrets"/>: with its DM-only notes).
    /// </summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> CreateCardAsync(long adventureId, HostCardInput card, bool secrets, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardErrorAsync(connection, transaction, adventureId, card, null, ct) is { } error)
            {
                return new(error);
            }
            var id = await EntityCardStore.CreateHostCardAsync(connection, transaction, adventureId, round, card, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, id, secrets, ct);
        }, ct);

    /// <summary>
    /// The host's edit of a whole card, made from its version <paramref name="version"/>: refused (<c>card_changed</c>) when the card has changed
    /// since, in the same transaction as the write, so a stale form never overwrites a newer value (above all a visibility the Archivist set to
    /// DM-only while a host who stays surprised had it open, which would make the secret public, pinned). Checked like a new card (the names it has
    /// already are not checked again), written as pinned host values.
    /// </summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> UpdateCardAsync(long adventureId, long cardId, long version, HostCardInput card, bool secrets,
        DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is not { } self)
            {
                return new(Outcome<CodexCard>.NotFound());
            }
            if ((await VersionsAsync(connection, transaction, adventureId, ct)).GetValueOrDefault(cardId) != version)
            {
                return new(Outcome<CodexCard>.Fail(Failure.Conflict, CodexErrors.CardChanged));
            }
            if (await CardErrorAsync(connection, transaction, adventureId, card, self, ct) is { } error)
            {
                return new(error);
            }
            await EntityCardStore.WriteHostCardAsync(connection, transaction, cardId, round, card, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, cardId, secrets, ct);
        }, ct);

    /// <summary>The host appends a note to a card (a retired one too). The feed names the card only if both card and note are public.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> AddNoteAsync(long adventureId, long cardId, string text, string visibility, bool secrets,
        DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is null)
            {
                return new(Outcome<CodexCard>.NotFound());
            }
            await EntityCardStore.AddHostNoteAsync(connection, transaction, cardId, round, text, visibility, now, ct);
            var edit = await CardChangedAsync(connection, transaction, adventureId, cardId, secrets, ct);
            return visibility == ArchivistSchema.Public ? edit : edit with { Entry = null };
        }, ct);

    /// <summary>The host gives a card back to the Archivist: its pinned fields get their values again, unpinned; a card with none changes nothing.</summary>
    public Task<(Outcome<CodexCard> Outcome, FeedEvent? Event)> UnpinCardAsync(long adventureId, long cardId, bool secrets, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexCard>(adventureId, now, async (connection, transaction, round) =>
        {
            if (await CardAsync(connection, transaction, adventureId, cardId, ct) is not { } card)
            {
                return new(Outcome<CodexCard>.NotFound());
            }
            var changed = await EntityCardStore.UnpinAsync(connection, transaction, card, round, now, ct);
            return await CardChangedAsync(connection, transaction, adventureId, cardId, secrets, ct) with { Changed = changed };
        }, ct);

    /// <summary>
    /// The host's summary of the closed chapter that begins with round <paramref name="firstRound"/> and, as the host read it, ends with
    /// <paramref name="lastRound"/>, pinned. A chapter a rebuild closed again with the same first round but another last round is refused
    /// (<c>chapter_changed</c>): the text was written for other rounds.
    /// </summary>
    public Task<(Outcome<CodexChapter> Outcome, FeedEvent? Event)> SetChapterAsync(long adventureId, int firstRound, int lastRound, string summary,
        DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexChapter>(adventureId, now, async (connection, transaction, _) =>
        {
            var chapter = (await ChapterStore.ChaptersAsync(connection, transaction, adventureId, ct)).Find(c => c.FirstRound == firstRound);
            if (chapter is not null && chapter.LastRound != lastRound)
            {
                return new(Outcome<CodexChapter>.Fail(Failure.Conflict, CodexErrors.ChapterChanged));
            }
            return Chapter(await ChapterStore.SetSummaryAsync(connection, transaction, adventureId, firstRound, summary, ct), changed: true);
        }, ct);

    /// <summary>The host gives a chapter back to the Archivist: no longer pinned, so a rebuild may close it again.</summary>
    public Task<(Outcome<CodexChapter> Outcome, FeedEvent? Event)> UnpinChapterAsync(long adventureId, int firstRound, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexChapter>(adventureId, now, async (connection, transaction, _) =>
            await ChapterStore.UnpinChapterAsync(connection, transaction, adventureId, firstRound, ct) is { } before
                ? Chapter(before with { Pinned = false }, changed: before.Pinned)
                : Chapter(null, changed: false), ct);

    /// <summary>The host's synopsis, pinned as the current one; refused while there is none.</summary>
    public Task<(Outcome<CodexSynopsis> Outcome, FeedEvent? Event)> SetSynopsisAsync(long adventureId, string text, DateTimeOffset now,
        CancellationToken ct = default) =>
        EditAsync<CodexSynopsis>(adventureId, now, async (connection, transaction, _) =>
            Synopsis(await ChapterStore.SetSynopsisAsync(connection, transaction, adventureId, text, now, ct), changed: true), ct);

    /// <summary>The host gives the synopsis back to the Archivist: the next chapter close refreshes it.</summary>
    public Task<(Outcome<CodexSynopsis> Outcome, FeedEvent? Event)> UnpinSynopsisAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default) =>
        EditAsync<CodexSynopsis>(adventureId, now, async (connection, transaction, _) =>
        {
            var (current, wasPinned) = await ChapterStore.UnpinSynopsisAsync(connection, transaction, adventureId, ct);
            return Synopsis(current, wasPinned);
        }, ct);

    private static Edit<CodexChapter> Chapter(ChapterView? chapter, bool changed) =>
        chapter is null
            ? new(Outcome<CodexChapter>.NotFound())
            : new(Outcome<CodexChapter>.Ok(CodexChapter.From(chapter)), new CodexChangedEvent(CodexEvents.Chapter, null, chapter.FirstRound, chapter.LastRound, default), changed);

    private static Edit<CodexSynopsis> Synopsis(SynopsisView? synopsis, bool changed) =>
        synopsis is null
            ? new(Outcome<CodexSynopsis>.Fail(Failure.Conflict, CodexErrors.NoSynopsis))
            : new(Outcome<CodexSynopsis>.Ok(CodexSynopsis.From(synopsis)), new CodexChangedEvent(CodexEvents.Synopsis, null, null, null, default), changed);

    /// <summary>
    /// Runs one host edit in its own transaction: refused while the adventure is in Setup (<c>not_started</c>) or finished (<c>adventure_finished</c>);
    /// otherwise <paramref name="edit"/> gets the round host values are dated with (the newest final round, 0 before there is one: the passes of
    /// that round and every later one see the edit, and their values come after it), and what it names for the feed (null: nothing public) becomes a
    /// <see cref="CodexEvents.CodexChanged"/> event in the same transaction; an edit that changed nothing (an unpin of what was not pinned) writes
    /// none. A refused edit writes nothing.
    /// </summary>
    private async Task<(Outcome<T> Outcome, FeedEvent? Event)> EditAsync<T>(long adventureId, DateTimeOffset now,
        Func<SqliteConnection, SqliteTransaction, int, Task<Edit<T>>> edit, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (await RefusedAsync(connection, transaction, adventureId, ct) is { } refused)
        {
            return (Outcome<T>.Fail(refused.Failure, refused.Error), null);
        }
        int round;
        await using (var newest = connection.Command(
            "SELECT COALESCE(MAX(number), 0) FROM rounds WHERE adventure_id = $id AND final_dm_turn_id IS NOT NULL", transaction)
            .With("$id", adventureId))
        {
            round = (int)(long)(await newest.ExecuteScalarAsync(ct))!;
        }
        var (outcome, entry, changed) = await edit(connection, transaction, round);
        if (outcome.Failure != Failure.None)
        {
            return (outcome, null);
        }
        FeedEvent? appended = null;
        if (changed)
        {
            var data = JsonSerializer.Serialize((entry ?? new CodexChangedEvent(null, null, null, null, default)) with { At = now },
                AppJsonContext.Default.CodexChangedEvent);
            appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CodexEvents.CodexChanged, data, now, null, ct);
        }
        await transaction.CommitAsync(ct);
        return (outcome, appended);
    }

    /// <summary>The adventure's card <paramref name="cardId"/> as it is now; null when it has none of that id.</summary>
    private static async Task<EntityCard?> CardAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long cardId,
        CancellationToken ct) =>
        (await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct)).Find(c => c.Id == cardId);

    /// <summary>
    /// The card after an edit, as the host's view shows it (<paramref name="secrets"/>: with its DM-only notes), and what the feed may say of it: its
    /// name while it is public, else nothing.
    /// </summary>
    private static async Task<Edit<CodexCard>> CardChangedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long cardId,
        bool secrets, CancellationToken ct)
    {
        var card = (await CardAsync(connection, transaction, adventureId, cardId, ct))!;
        var version = (await VersionsAsync(connection, transaction, adventureId, ct))[cardId];
        return new(Outcome<CodexCard>.Ok(View(card, secrets, version)),
            card.Visibility == ArchivistSchema.Public ? new CodexChangedEvent(CodexEvents.Card, card.Name, null, null, default) : null);
    }

    /// <summary>Why the host's card is refused (<see cref="CardRules.HostCard"/> against every card now and today's player characters), or null.</summary>
    private static async Task<Outcome<CodexCard>?> CardErrorAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        HostCardInput card, EntityCard? self, CancellationToken ct)
    {
        var cards = await EntityCardStore.CardsAsync(connection, transaction, adventureId, ct: ct);
        var players = await MemoryStore.CurrentPlayersAsync(connection, transaction, adventureId, ct);
        var language = await MemoryStore.LanguageAsync(connection, transaction, adventureId, ct);
        if (CardRules.HostCard(card, self, cards, players, language) is not { } code)
        {
            return null;
        }
        int? limit = code == ArchivistDrops.CardDescription ? CardRules.DescriptionMax : null;
        return Outcome<CodexCard>.Fail(Failure.Invalid, CodexErrors.ForCard(code), limit);
    }
}
