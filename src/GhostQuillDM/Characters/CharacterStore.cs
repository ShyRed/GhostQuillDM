using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Characters;

/// <summary>Reads and writes characters and their sheets.</summary>
public sealed class CharacterStore(Db db)
{
    private const string AllInAdventure = "c.adventure_id = $adventure";
    private const string OneInAdventure = "c.adventure_id = $adventure AND c.id = $id";

    public enum CreateResult { Created, NotPlayer, Finished, CharacterExists, InvalidAttributes, Full }

    /// <summary>
    /// Creates the user's one character in the adventure, starting at the adventure's max HP. The attribute values are
    /// checked against the adventure's attribute list and range inside the same write transaction, so a settings change
    /// at the same moment cannot slip past the check. Creating the host's character makes the host one of the players,
    /// which fails while the adventure is full.
    /// </summary>
    public async Task<(CreateResult Result, long Id)> CreateAsync(long adventureId, long userId, CharacterDetails details,
        IReadOnlyList<AttributeValueInput>? values, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        bool isHost, isPlayer, hasCharacter;
        string state;
        int min, max;
        await using (var find = connection.Command(
            """
            SELECT a.host_id = $user, a.state, a.attribute_min, a.attribute_max,
                   EXISTS (SELECT 1 FROM adventure_players p WHERE p.adventure_id = a.id AND p.user_id = $user),
                   EXISTS (SELECT 1 FROM characters c WHERE c.adventure_id = a.id AND c.user_id = $user)
            FROM adventures a WHERE a.id = $adventure
            """, transaction).With("$adventure", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (CreateResult.NotPlayer, 0);
            }
            isHost = reader.GetBoolean(0);
            state = reader.GetString(1);
            min = reader.GetInt32(2);
            max = reader.GetInt32(3);
            isPlayer = reader.GetBoolean(4);
            hasCharacter = reader.GetBoolean(5);
        }
        if (!isHost && !isPlayer)
        {
            return (CreateResult.NotPlayer, 0);
        }
        if (AdventureText.ParseState(state) == AdventureState.Finished)
        {
            return (CreateResult.Finished, 0);
        }
        if (hasCharacter)
        {
            return (CreateResult.CharacterExists, 0);
        }
        var attributes = new List<string>();
        await using (var list = connection.Command("SELECT name FROM adventure_attributes WHERE adventure_id = $adventure ORDER BY position",
            transaction).With("$adventure", adventureId))
        await using (var reader = await list.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                attributes.Add(reader.GetString(0));
            }
        }
        if (CharacterRules.CheckAttributes(values, attributes, min, max) is not { } checkedValues)
        {
            return (CreateResult.InvalidAttributes, 0);
        }
        if (isHost && !isPlayer && !await AdventureStore.AddHostAsPlayerAsync(connection, transaction, adventureId, now, ct))
        {
            return (CreateResult.Full, 0);
        }
        long id;
        await using (var insert = connection.Command(
            """
            INSERT INTO characters (adventure_id, user_id, name, concept, appearance, background, hp, max_hp, created_at, updated_at)
            SELECT a.id, $user, $name, $concept, $appearance, $background, a.max_hp, a.max_hp, $now, $now
            FROM adventures a WHERE a.id = $adventure
            RETURNING id
            """, transaction)
            .With("$adventure", adventureId)
            .With("$user", userId)
            .With("$name", details.Name)
            .With("$concept", details.Concept)
            .With("$appearance", details.Appearance)
            .With("$background", details.Background)
            .With("$now", AdventureStore.Timestamp(now)))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        for (var i = 0; i < checkedValues.Count; i++)
        {
            await using var value = connection.Command(
                "INSERT INTO character_attributes (character_id, position, name, value) VALUES ($id, $position, $name, $value)", transaction)
                .With("$id", id).With("$position", i).With("$name", checkedValues[i].Name).With("$value", checkedValues[i].Value);
            await value.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (CreateResult.Created, id);
    }

    /// <summary>Every character of the adventure, in the order they were created.</summary>
    public async Task<List<Character>> ListAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await LoadAsync(connection, AllInAdventure, adventureId, 0, ct);
    }

    /// <summary>One character, only if it belongs to this adventure.</summary>
    public async Task<Character?> GetAsync(long adventureId, long characterId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return (await LoadAsync(connection, OneInAdventure, adventureId, characterId, ct)).FirstOrDefault();
    }

    public enum UpdateResult { Done, NotFound, NotOwner, Finished }

    /// <summary>Replaces the player-owned fields; only the character's owner may, and not once the adventure is finished.</summary>
    public async Task<UpdateResult> UpdateDetailsAsync(long adventureId, long characterId, long userId, CharacterDetails details,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var update = connection.Command(
            """
            UPDATE characters AS c SET name = $name, concept = $concept, appearance = $appearance, background = $background, updated_at = $now
            WHERE c.id = $id AND c.adventure_id = $adventure AND c.user_id = $user
              AND (SELECT a.state FROM adventures a WHERE a.id = c.adventure_id) <> 'finished'
            """, transaction)
            .With("$id", characterId)
            .With("$adventure", adventureId)
            .With("$user", userId)
            .With("$name", details.Name)
            .With("$concept", details.Concept)
            .With("$appearance", details.Appearance)
            .With("$background", details.Background)
            .With("$now", AdventureStore.Timestamp(now)))
        {
            if (await update.ExecuteNonQueryAsync(ct) > 0)
            {
                await transaction.CommitAsync(ct);
                return UpdateResult.Done;
            }
        }
        await using var why = connection.Command(
            """
            SELECT c.user_id, a.state FROM characters c JOIN adventures a ON a.id = c.adventure_id
            WHERE c.id = $id AND c.adventure_id = $adventure
            """, transaction).With("$id", characterId).With("$adventure", adventureId);
        await using var reader = await why.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return UpdateResult.NotFound;
        }
        return reader.GetInt64(0) != userId ? UpdateResult.NotOwner : UpdateResult.Finished;
    }

    /// <summary>Loads the characters matching <paramref name="filter"/> (one of the constants above) with their lists.</summary>
    private static async Task<List<Character>> LoadAsync(SqliteConnection connection, string filter, long adventureId, long characterId,
        CancellationToken ct)
    {
        var characters = new List<Character>();
        await using (var command = connection.Command(
            $"""
            SELECT c.id, c.adventure_id, c.user_id, u.username, c.name, c.concept, c.appearance, c.background,
                   c.hp, c.max_hp, c.notes, c.created_at, c.updated_at
            FROM characters c JOIN users u ON u.id = c.user_id
            WHERE {filter}
            ORDER BY c.created_at, c.id
            """).With("$adventure", adventureId).With("$id", characterId))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                characters.Add(new Character(
                    Id: reader.GetInt64(0),
                    AdventureId: reader.GetInt64(1),
                    UserId: reader.GetInt64(2),
                    Username: reader.GetString(3),
                    Details: new CharacterDetails(reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)),
                    Attributes: [],
                    Hp: reader.GetInt32(8),
                    MaxHp: reader.GetInt32(9),
                    Conditions: [],
                    Inventory: [],
                    Notes: reader.GetString(10),
                    CreatedAt: AdventureStore.ParseTime(reader.GetString(11)),
                    UpdatedAt: AdventureStore.ParseTime(reader.GetString(12))));
            }
        }
        if (characters.Count == 0)
        {
            return characters;
        }
        var attributes = await LoadListAsync(connection, "character_attributes", "x.name, x.value", filter, adventureId, characterId,
            r => new AttributeValue(r.GetString(1), r.GetInt32(2)), ct);
        var conditions = await LoadListAsync(connection, "character_conditions", "x.name", filter, adventureId, characterId,
            r => r.GetString(1), ct);
        var items = await LoadListAsync(connection, "character_items", "x.name", filter, adventureId, characterId,
            r => r.GetString(1), ct);
        return characters.Select(c => c with
        {
            Attributes = attributes[c.Id].ToList(),
            Conditions = conditions[c.Id].ToList(),
            Inventory = items[c.Id].ToList(),
        }).ToList();
    }

    /// <summary>Reads one of the per-character lists (table and columns are constants of this class), grouped by character.</summary>
    private static async Task<ILookup<long, T>> LoadListAsync<T>(SqliteConnection connection, string table, string columns, string filter,
        long adventureId, long characterId, Func<SqliteDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<(long CharacterId, T Value)>();
        await using var command = connection.Command(
            $"""
            SELECT x.character_id, {columns}
            FROM {table} x JOIN characters c ON c.id = x.character_id
            WHERE {filter}
            ORDER BY x.character_id, x.position
            """).With("$adventure", adventureId).With("$id", characterId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetInt64(0), read(reader)));
        }
        return rows.ToLookup(r => r.CharacterId, r => r.Value);
    }
}
