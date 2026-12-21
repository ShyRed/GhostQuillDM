using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// Entity cards in the database (#18, migration 0016, ADR-0023): a card's identity in <c>entity_cards</c>, every value it was given in
/// <c>card_values</c> and its notes in <c>card_notes</c>, each with its round. Rows are only added (or dropped by a rebuild), so a card's state
/// is folded from its rows (<see cref="EntityCards.Fold"/>) and its state as of any round can be read.
/// </summary>
public sealed class EntityCardStore(Db db)
{
    /// <summary>A card's identity row with all its values and notes, in the order they were made.</summary>
    private sealed record CardRows(long Id, int Round, string Origin, long? CharacterId, List<CardValue> Values, List<CardNote> Notes)
    {
        public EntityCard? Fold(int? asOf = null) => EntityCards.Fold(Id, Round, Origin, CharacterId, Values, Notes, asOf);
    }

    /// <summary>
    /// The card <paramref name="cardId"/> of the adventure as it was once round <paramref name="round"/> was archived: each field's newest value
    /// up to that round, the notes up to it. Null if the card does not exist (in that adventure) or was created after that round.
    /// </summary>
    public async Task<EntityCard?> CardAsOfAsync(long adventureId, long cardId, int round, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return (await RowsAsync(connection, transaction, adventureId, ct)).Find(c => c.Id == cardId)?.Fold(round);
    }

    /// <summary>
    /// Seeds the entity card of the character <paramref name="characterId"/> turned into an NPC (#14, NPC conversion), in the caller's transaction, and returns
    /// its id: a card of kind npc named like the character, described by its concept and appearance (joined by "; "), public, created in round
    /// <paramref name="round"/>, linked to the character. Not derived by the Archivist, so a rebuild keeps it. Idempotent: a character that has
    /// a card keeps it; a card already named like the character (name or alias) is linked to it instead of a second one. Null if the
    /// character is not one of the adventure's.
    /// </summary>
    public static async Task<long?> SeedCharacterAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long characterId,
        int round, DateTimeOffset now, CancellationToken ct = default)
    {
        string name;
        string concept;
        string appearance;
        await using (var find = connection.Command("SELECT name, concept, appearance FROM characters WHERE id = $id AND adventure_id = $adventure", transaction)
            .With("$id", characterId).With("$adventure", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            (name, concept, appearance) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
        var cards = await RowsAsync(connection, transaction, adventureId, ct);
        if (cards.Find(c => c.CharacterId == characterId) is { } own)
        {
            return own.Id;
        }
        if (cards.Select(c => c.Fold()!).FirstOrDefault(c => c.Terms.Any(t => AliasMatcher.SameName(t, name))) is { } named)
        {
            await using var link = connection.Command("UPDATE entity_cards SET character_id = $character WHERE id = $id", transaction)
                .With("$character", characterId).With("$id", named.Id);
            await link.ExecuteNonQueryAsync(ct);
            return named.Id;
        }
        var at = AdventureStore.Timestamp(now);
        long id;
        await using (var insert = connection.Command(
            """
            INSERT INTO entity_cards (adventure_id, round, origin, character_id, created_at)
            VALUES ($adventure, $round, 'character', $character, $at) RETURNING id
            """, transaction)
            .With("$adventure", adventureId).With("$round", round).With("$character", characterId).With("$at", at))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        var description = DmPrompts.CutEnd(string.Join("; ", new[] { concept.Trim(), appearance.Trim() }.Where(p => p.Length > 0)), CardRules.DescriptionMax, "…");
        CardFieldValue[] values =
        [
            new(EntityCards.Name, name), new(EntityCards.Kind, EntityCards.Npc), new(EntityCards.Aliases, ""),
            new(EntityCards.Description, ArchivistRules.Clean(description, multiline: false)), new(EntityCards.Visibility, ArchivistSchema.Public),
            new(EntityCards.Status, EntityCards.Active),
        ];
        foreach (var value in values)
        {
            await InsertValueAsync(connection, transaction, id, null, round, value, EntityCards.FromCharacter, at, ct);
        }
        return id;
    }

    /// <summary>
    /// Seeds the cards of the adventure's NPC characters (#14) that the DM has been told about by round <paramref name="round"/> (their
    /// <c>left_round</c>) and that have none yet, in the transaction that stores that round's archive: by then the host can no longer switch
    /// them back to written out (ADR-0022), and the round's narration has brought them into the story as NPCs. Each card is created in the
    /// round the DM was told (<see cref="SeedCharacterAsync(SqliteConnection, SqliteTransaction, long, long, int, DateTimeOffset, CancellationToken)"/>).
    /// </summary>
    public static async Task SeedNpcsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round, DateTimeOffset now,
        CancellationToken ct = default)
    {
        var npcs = new List<(long Id, int Round)>();
        await using (var find = connection.Command(
            """
            SELECT c.id, COALESCE(c.left_round, 0) FROM characters c
            WHERE c.adventure_id = $adventure AND c.status = 'npc' AND COALESCE(c.left_round, 0) <= $round
            AND NOT EXISTS (SELECT 1 FROM entity_cards e WHERE e.character_id = c.id)
            ORDER BY c.created_at, c.id
            """, transaction).With("$adventure", adventureId).With("$round", round))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                npcs.Add((reader.GetInt64(0), reader.GetInt32(1)));
            }
        }
        foreach (var (id, told) in npcs)
        {
            await SeedCharacterAsync(connection, transaction, adventureId, id, told, now, ct);
        }
    }

    /// <summary>The seam in its own transaction (tests, tools); the Archivist seeds NPCs in its own (<see cref="SeedNpcsAsync"/>).</summary>
    public async Task<long?> SeedCharacterAsync(long adventureId, long characterId, int round, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var id = await SeedCharacterAsync(connection, transaction, adventureId, characterId, round, now, ct);
        await transaction.CommitAsync(ct);
        return id;
    }

    /// <summary>The adventure's cards now (retired ones included), oldest first.</summary>
    public static async Task<List<EntityCard>> CardsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct = default) =>
        [.. (await RowsAsync(connection, transaction, adventureId, ct)).Select(c => c.Fold()!)];

    /// <summary>
    /// Writes the valid card operations of the final turn <paramref name="turn"/>, in the transaction that stores its archived round: new cards,
    /// then every value and note, each with the round as provenance.
    /// </summary>
    public static async Task ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, TurnFinal turn, IReadOnlyList<ValidCardChange> changes,
        DateTimeOffset now, CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        var created = new Dictionary<int, long>();
        foreach (var change in changes)
        {
            long cardId;
            if (change.Op == CardRules.Create)
            {
                await using var insert = connection.Command(
                    "INSERT INTO entity_cards (adventure_id, round, origin, created_at) VALUES ($adventure, $round, 'archivist', $at) RETURNING id", transaction)
                    .With("$adventure", turn.AdventureId).With("$round", turn.Round).With("$at", at);
                cardId = (long)(await insert.ExecuteScalarAsync(ct))!;
                created[change.Card.New!.Value] = cardId;
            }
            else
            {
                cardId = change.Card.New is { } index ? created[index] : change.Card.Id!.Value;
            }
            foreach (var value in change.Values)
            {
                await InsertValueAsync(connection, transaction, cardId, turn.RoundId, turn.Round, value, EntityCards.FromArchivist, at, ct);
            }
            if (change.Note is { } note)
            {
                await using var insert = connection.Command(
                    """
                    INSERT INTO card_notes (card_id, round_id, round, text, visibility, source, created_at)
                    VALUES ($card, $round_id, $round, $text, $visibility, 'archivist', $at)
                    """, transaction)
                    .With("$card", cardId).With("$round_id", turn.RoundId).With("$round", turn.Round).With("$text", note)
                    .With("$visibility", change.NoteVisibility!).With("$at", at);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task InsertValueAsync(SqliteConnection connection, SqliteTransaction transaction, long cardId, long? roundId, int round,
        CardFieldValue value, string source, string at, CancellationToken ct)
    {
        await using var insert = connection.Command(
            """
            INSERT INTO card_values (card_id, round_id, round, field, value, source, created_at)
            VALUES ($card, $round_id, $round, $field, $value, $source, $at)
            """, transaction)
            .With("$card", cardId).With("$round_id", roundId).With("$round", round).With("$field", value.Field).With("$value", value.Value)
            .With("$source", source).With("$at", at);
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Part of a rebuild from round <paramref name="fromRound"/>, after the archived rounds from it on were deleted (their values and notes went
    /// with them): drops the cards the Archivist created from that round on, unless they hold a value no Archivist pass derived (the host's,
    /// #22), which a rebuild keeps (ADR-0001).
    /// </summary>
    public static async Task DropDerivedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int fromRound,
        CancellationToken ct = default)
    {
        await using var drop = connection.Command(
            """
            DELETE FROM entity_cards WHERE adventure_id = $id AND origin = 'archivist' AND round >= $from
            AND NOT EXISTS (SELECT 1 FROM card_values v WHERE v.card_id = entity_cards.id AND v.round_id IS NULL)
            """, transaction).With("$id", adventureId).With("$from", fromRound);
        await drop.ExecuteNonQueryAsync(ct);
    }

    /// <summary>The adventure's cards as admins see them: each card's state now, its pinned fields, its whole history and its notes.</summary>
    public static async Task<List<CardView>> ViewAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct = default) =>
        [.. (await RowsAsync(connection, transaction, adventureId, ct)).Select(rows =>
        {
            var card = rows.Fold()!;
            return new CardView(card.Id, card.Name, card.Kind, [.. card.Aliases], card.Description, card.Visibility, card.Status, card.Round, card.Origin,
                card.CharacterId, [.. EntityCards.Fields.Where(card.IsPinned)], rows.Values, rows.Notes);
        })];

    /// <summary>Every card of the adventure with its values and notes, in the order they were made (by round, then id).</summary>
    private static async Task<List<CardRows>> RowsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        var cards = new List<CardRows>();
        await using (var find = connection.Command(
            "SELECT id, round, origin, character_id FROM entity_cards WHERE adventure_id = $id ORDER BY round, id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                cards.Add(new CardRows(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3), [], []));
            }
        }
        var byId = cards.ToDictionary(c => c.Id);
        await using (var find = connection.Command(
            """
            SELECT v.card_id, v.round, v.field, v.value, v.pinned, v.source FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id ORDER BY v.card_id, v.round, v.id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                byId[reader.GetInt64(0)].Values.Add(new CardValue(reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4),
                    reader.GetString(5)));
            }
        }
        await using (var find = connection.Command(
            """
            SELECT n.card_id, n.round, n.text, n.visibility, n.source FROM card_notes n JOIN entity_cards c ON c.id = n.card_id
            WHERE c.adventure_id = $id ORDER BY n.card_id, n.round, n.id
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                byId[reader.GetInt64(0)].Notes.Add(new CardNote(reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
            }
        }
        return cards;
    }
}
