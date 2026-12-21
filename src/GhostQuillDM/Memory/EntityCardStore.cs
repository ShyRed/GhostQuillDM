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
    private sealed record CardRows(long Id, int Round, string Origin, long? CharacterId, int? LinkedRound, List<CardValue> Values, List<CardNote> Notes)
    {
        public EntityCard? Fold(int? asOf = null) => EntityCards.Fold(Id, Round, Origin, CharacterId, LinkedRound, Values, Notes, asOf);
    }

    /// <summary>
    /// The card <paramref name="cardId"/> of the adventure as it was once round <paramref name="round"/> was archived: each field's newest value
    /// up to that round, the notes up to it, its character link if made by then. Null if the card does not exist (in that adventure) or was
    /// created after that round.
    /// </summary>
    public async Task<EntityCard?> CardAsOfAsync(long adventureId, long cardId, int round, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return (await RowsAsync(connection, transaction, adventureId, ct)).Find(c => c.Id == cardId)?.Fold(round);
    }

    /// <summary>
    /// Seeds the entity card of the character <paramref name="characterId"/> turned into an NPC (#14, NPC conversion), in the caller's
    /// transaction, and returns its id. A character that has a card keeps it. Otherwise an active npc card already named like the character (its
    /// name or an alias) and linked to no character is linked to it, from round <paramref name="round"/>; any other card of that name (retired,
    /// of another kind, or another character's) is left alone, and a new card is seeded: kind npc, named like the character, described by its
    /// concept and appearance (joined by "; "), public, created in round <paramref name="round"/>, linked to the character. Not derived by the
    /// Archivist, so a rebuild keeps it. Null if the character is not one of the adventure's.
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
        if (cards.Select(c => c.Fold()!).Where(c => c.CharacterId is null && c.Status == EntityCards.Active && c.Kind == EntityCards.Npc)
            .OrderByDescending(c => c.Id).FirstOrDefault(c => c.Terms.Any(t => StoryNames.Same(t, name))) is { } named)
        {
            await using var link = connection.Command("UPDATE entity_cards SET character_id = $character, linked_round = $round WHERE id = $id", transaction)
                .With("$character", characterId).With("$round", round).With("$id", named.Id);
            await link.ExecuteNonQueryAsync(ct);
            return named.Id;
        }
        var at = AdventureStore.Timestamp(now);
        long id;
        await using (var insert = connection.Command(
            """
            INSERT INTO entity_cards (adventure_id, round, origin, character_id, linked_round, created_at)
            VALUES ($adventure, $round, 'character', $character, $round, $at) RETURNING id
            """, transaction)
            .With("$adventure", adventureId).With("$round", round).With("$character", characterId).With("$at", at))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        var description = DmPrompts.CutEnd(string.Join("; ", new[] { concept.Trim(), appearance.Trim() }.Where(p => p.Length > 0)), CardRules.DescriptionMax, "…");
        CardFieldValue[] values =
        [
            new(EntityCards.Name, StoryNames.Normalize(name)), new(EntityCards.Kind, EntityCards.Npc), new(EntityCards.Aliases, ""),
            new(EntityCards.Description, ArchivistRules.Clean(description, multiline: false)), new(EntityCards.Visibility, ArchivistSchema.Public),
            new(EntityCards.Status, EntityCards.Active),
        ];
        foreach (var value in values)
        {
            await InsertValueAsync(connection, transaction, id, round, value, EntityCards.FromCharacter, at, ct);
        }
        return id;
    }

    /// <summary>
    /// Seeds the cards of the adventure's NPC characters (#14) that the DM has been told about by round <paramref name="round"/> (their
    /// <c>left_round</c>) and that have none yet, in the transaction that stores that round's archive: by then the host can no longer switch
    /// them back to written out (ADR-0022), and the round's narration has brought them into the story as NPCs. Each card is created (or linked)
    /// in the round the DM was told (<see cref="SeedCharacterAsync(SqliteConnection, SqliteTransaction, long, long, int, DateTimeOffset, CancellationToken)"/>).
    /// </summary>
    public static async Task SeedNpcsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round, DateTimeOffset now,
        ILogger? logger = null, CancellationToken ct = default)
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
            if (await SeedCharacterAsync(connection, transaction, adventureId, id, told, now, ct) is not { } card)
            {
                continue;
            }
            // A conversion cannot be refused, so an NPC's card may share another active card's name: logged by code and ids, never the name.
            var cards = await CardsAsync(connection, transaction, adventureId, ct: ct);
            var seeded = cards.Find(c => c.Id == card)!;
            foreach (var other in cards.Where(c => c.Id != card && SharesName(c, seeded)))
            {
                logger?.LogWarning("card_name_shared: the card {Card} of an NPC of adventure {Adventure} shares a name with the active card {Other}.", card,
                    adventureId, other.Id);
            }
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

    /// <summary>
    /// The adventure's cards (retired ones included), oldest first: now, or as of round <paramref name="asOf"/> (the cards that existed then,
    /// each as it was), which is what an Archivist pass of that round sees and is checked against, also in a rebuild.
    /// </summary>
    public static async Task<List<EntityCard>> CardsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int? asOf = null,
        CancellationToken ct = default) =>
        [.. (await RowsAsync(connection, transaction, adventureId, ct)).Select(c => c.Fold(asOf)).OfType<EntityCard>()];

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
                await InsertValueAsync(connection, transaction, cardId, turn.Round, value, EntityCards.FromArchivist, at, ct);
            }
            if (change.Note is { } note)
            {
                await using var insert = connection.Command(
                    """
                    INSERT INTO card_notes (card_id, round, text, visibility, source, created_at)
                    VALUES ($card, $round, $text, $visibility, 'archivist', $at)
                    """, transaction)
                    .With("$card", cardId).With("$round", turn.Round).With("$text", note).With("$visibility", change.NoteVisibility!).With("$at", at);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private static async Task InsertValueAsync(SqliteConnection connection, SqliteTransaction transaction, long cardId, int round, CardFieldValue value,
        string source, string at, CancellationToken ct, bool pinned = false)
    {
        await using var insert = connection.Command(
            """
            INSERT INTO card_values (card_id, round, field, value, pinned, source, created_at)
            VALUES ($card, $round, $field, $value, $pinned, $source, $at)
            """, transaction)
            .With("$card", cardId).With("$round", round).With("$field", value.Field).With("$value", value.Value).With("$pinned", pinned)
            .With("$source", source).With("$at", at);
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The host makes a card (#22, ADR-0030), in the caller's transaction (a command of the adventure): created in round <paramref name="round"/>,
    /// every field a pinned host value. Returns its id. The origin column says <c>archivist</c> and the card is read as the host's
    /// (<see cref="HostMade"/>); a rebuild keeps it whole, as it holds the host's values.
    /// </summary>
    public static async Task<long> CreateHostCardAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round,
        HostCardInput card, DateTimeOffset now, CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        long id;
        await using (var insert = connection.Command(
            "INSERT INTO entity_cards (adventure_id, round, origin, created_at) VALUES ($adventure, $round, 'archivist', $at) RETURNING id", transaction)
            .With("$adventure", adventureId).With("$round", round).With("$at", at))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        await WriteHostCardAsync(connection, transaction, id, round, card, now, ct);
        return id;
    }

    /// <summary>
    /// The host's edit of a card (#22, ADR-0030), in the caller's transaction: the whole card, every field, as pinned host values of round
    /// <paramref name="round"/> (the newest final round), so the Archivist treats all of it as canon and may only add notes, and a rebuild keeps it.
    /// </summary>
    public static async Task WriteHostCardAsync(SqliteConnection connection, SqliteTransaction transaction, long cardId, int round, HostCardInput card,
        DateTimeOffset now, CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        foreach (var value in FieldValues(card.Name, card.Kind, card.Aliases, card.Description, card.Visibility, card.Status))
        {
            await InsertValueAsync(connection, transaction, cardId, round, value, EntityCards.FromHost, at, ct, pinned: true);
        }
    }

    /// <summary>A card's six fields as the values they are stored as (aliases one per line), in the order of <see cref="EntityCards.Fields"/>.</summary>
    private static CardFieldValue[] FieldValues(string name, string kind, IEnumerable<string> aliases, string description, string visibility,
        string status) =>
    [
        new(EntityCards.Name, name), new(EntityCards.Kind, kind), new(EntityCards.Aliases, EntityCards.JoinAliases(aliases)),
        new(EntityCards.Description, description), new(EntityCards.Visibility, visibility), new(EntityCards.Status, status),
    ];

    /// <summary>The host appends a note to a card (#22), in the caller's transaction: a host note of round <paramref name="round"/>.</summary>
    public static async Task AddHostNoteAsync(SqliteConnection connection, SqliteTransaction transaction, long cardId, int round, string text,
        string visibility, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var insert = connection.Command(
            """
            INSERT INTO card_notes (card_id, round, text, visibility, source, created_at)
            VALUES ($card, $round, $text, $visibility, 'host', $at)
            """, transaction)
            .With("$card", cardId).With("$round", round).With("$text", text).With("$visibility", visibility).With("$at", AdventureStore.Timestamp(now));
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The host gives a card back to the Archivist (#22, ADR-0030), in the caller's transaction: every pinned field gets its value again, unpinned,
    /// as a host value of round <paramref name="round"/> (values are never updated, so the pin ends by a newer value). From then on the Archivist may
    /// change those fields again; a rebuild still keeps the card, as it holds the host's values. Returns whether anything was pinned.
    /// </summary>
    public static async Task<bool> UnpinAsync(SqliteConnection connection, SqliteTransaction transaction, EntityCard card, int round, DateTimeOffset now,
        CancellationToken ct = default)
    {
        var at = AdventureStore.Timestamp(now);
        var pinned = FieldValues(card.Name, card.Kind, card.Aliases, card.Description, card.Visibility, card.Status).Where(v => card.IsPinned(v.Field)).ToList();
        foreach (var value in pinned)
        {
            await InsertValueAsync(connection, transaction, card.Id, round, value, EntityCards.FromHost, at, ct);
        }
        return pinned.Count > 0;
    }

    /// <summary>
    /// The names and aliases the host gave the adventure's cards, as they are now (#22, ADR-0030): a card's name when its newest name value is the
    /// host's, its aliases when its newest alias list is. The Archivist may give none of them to another card in any round (<see cref="CardContext"/>),
    /// so a pass running behind the host's edit, or a rebuild of a round before it, does not make a second card of that name.
    /// </summary>
    public static async Task<List<HostTerm>> HostTermsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct = default)
    {
        var terms = new List<HostTerm>();
        foreach (var card in await RowsAsync(connection, transaction, adventureId, ct))
        {
            if (card.Values.LastOrDefault(v => v.Field == EntityCards.Name) is { Source: EntityCards.FromHost } name)
            {
                terms.Add(new HostTerm(card.Id, name.Value));
            }
            if (card.Values.LastOrDefault(v => v.Field == EntityCards.Aliases) is { Source: EntityCards.FromHost } aliases)
            {
                terms.AddRange(EntityCards.SplitAliases(aliases.Value).Select(a => new HostTerm(card.Id, a)));
            }
        }
        return terms;
    }

    /// <summary>
    /// Whether the card (alias <c>e</c>) was made by the host (#22, ADR-0030): its first value is the host's. It is stored with the origin
    /// <c>archivist</c> (the column's check allows no other, and changing it means rebuilding the table), and read as <c>host</c>.
    /// </summary>
    private const string HostMade = "(SELECT f.source FROM card_values f WHERE f.card_id = e.id ORDER BY f.id LIMIT 1) = 'host'";

    /// <summary>Which of the adventure's cards (alias <c>e</c>) a rebuild keeps whole: linked to a character, seeded, or holding a host's row.</summary>
    private const string Kept =
        """
        (e.character_id IS NOT NULL OR e.origin = 'character'
         OR EXISTS (SELECT 1 FROM card_values v WHERE v.card_id = e.id AND v.source = 'host')
         OR EXISTS (SELECT 1 FROM card_notes n WHERE n.card_id = e.id AND n.source = 'host'))
        """;

    /// <summary>
    /// Part of a rebuild from round <paramref name="fromRound"/> (ADR-0023): drops what the Archivist derived from that round on, card by card,
    /// so the passes derive it again. Every card loses the Archivist's notes and values from that round on, but the cards a rebuild keeps
    /// (<see cref="Kept"/>: an NPC's card, or one the host edited) keep their id, link and the rows no pass derives (the host's, a seeded card's),
    /// and an Archivist-made one keeps the values its create operation wrote (the first of each field in its round), so it keeps its name:
    /// an injected retirement is undone, even one made in the creating reply, and a later rename no longer outranks the rebuilt ones. The cards
    /// the Archivist created from that round on and does not keep go.
    /// </summary>
    public static async Task DropDerivedAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int fromRound,
        CancellationToken ct = default)
    {
        await using (var notes = connection.Command(
            """
            DELETE FROM card_notes WHERE source = 'archivist' AND round >= $from
            AND card_id IN (SELECT e.id FROM entity_cards e WHERE e.adventure_id = $id)
            """, transaction).With("$id", adventureId).With("$from", fromRound))
        {
            await notes.ExecuteNonQueryAsync(ct);
        }
        await using (var values = connection.Command(
            $"""
            DELETE FROM card_values WHERE source = 'archivist' AND round >= $from
            AND card_id IN (SELECT e.id FROM entity_cards e WHERE e.adventure_id = $id)
            AND NOT EXISTS (
                SELECT 1 FROM entity_cards e WHERE e.id = card_values.card_id AND e.origin = 'archivist' AND {Kept} AND NOT {HostMade}
                AND card_values.round = e.round
                AND card_values.id = (SELECT MIN(x.id) FROM card_values x
                                      WHERE x.card_id = e.id AND x.field = card_values.field AND x.source = 'archivist' AND x.round = e.round))
            """, transaction).With("$id", adventureId).With("$from", fromRound))
        {
            await values.ExecuteNonQueryAsync(ct);
        }
        await using var cards = connection.Command(
            $"DELETE FROM entity_cards WHERE id IN (SELECT e.id FROM entity_cards e WHERE e.adventure_id = $id AND e.round >= $from AND NOT {Kept})",
            transaction).With("$id", adventureId).With("$from", fromRound);
        await cards.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Whether <paramref name="other"/> is active and answers to <paramref name="card"/>'s name or an alias (the Archivist never makes such a
    /// pair; an NPC's seeded card can, ADR-0023).
    /// </summary>
    public static bool SharesName(EntityCard other, EntityCard card) =>
        other.Status == EntityCards.Active && other.Terms.Any(t => card.Terms.Any(u => StoryNames.Same(t, u)));

    /// <summary>
    /// The adventure's cards as admins see them (each card's state now, its pinned fields, whether it shares a name with another active card or
    /// a player character, its whole history and its notes), the cards themselves and today's player characters, which link the memories'
    /// entity names.
    /// </summary>
    public static async Task<(List<CardView> Views, List<EntityCard> Cards, List<string> Players)> ViewAsync(SqliteConnection connection,
        SqliteTransaction transaction, long adventureId, CancellationToken ct = default)
    {
        var rows = await RowsAsync(connection, transaction, adventureId, ct);
        var cards = rows.Select(r => r.Fold()!).ToList();
        var players = await MemoryStore.CurrentPlayersAsync(connection, transaction, adventureId, ct);
        var views = rows.Zip(cards, (r, card) => new CardView(card.Id, card.Name, card.Kind, [.. card.Aliases], card.Description, card.Visibility,
            card.Status, card.Round, card.Origin, card.CharacterId, [.. EntityCards.Fields.Where(card.IsPinned)], r.Values, r.Notes,
            card.Status == EntityCards.Active && (cards.Exists(o => o.Id != card.Id && SharesName(o, card)) || EntityCards.SharesPlayerName(card, players))))
            .ToList();
        return (views, cards, players);
    }

    /// <summary>Every card of the adventure with its values and notes, in the order they were made (by round, then id).</summary>
    private static async Task<List<CardRows>> RowsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        var cards = new List<CardRows>();
        await using (var find = connection.Command(
            $"""
            SELECT e.id, e.round, CASE WHEN e.origin = 'archivist' AND {HostMade} THEN 'host' ELSE e.origin END, e.character_id, e.linked_round
            FROM entity_cards e WHERE e.adventure_id = $id ORDER BY e.round, e.id
            """, transaction)
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                cards.Add(new CardRows(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt64(3),
                    reader.IsDBNull(4) ? null : reader.GetInt32(4), [], []));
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
