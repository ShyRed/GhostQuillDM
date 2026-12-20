using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Characters;

/// <summary>Reads and writes characters and their sheets.</summary>
public sealed class CharacterStore(Db db)
{
    private const string AllInAdventure = "c.adventure_id = $adventure";
    private const string OneInAdventure = "c.adventure_id = $adventure AND c.id = $id";

    public enum CreateResult { Created, NotPlayer, Finished, CharacterExists, InvalidAttributes, Full, NameTaken }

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
        await using (var find = connection.Command(
            """
            SELECT a.host_id = $user, a.state,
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
            isPlayer = reader.GetBoolean(2);
            hasCharacter = reader.GetBoolean(3);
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
        if (await NameTakenAsync(connection, transaction, adventureId, details.Name, null, ct))
        {
            return (CreateResult.NameTaken, 0);
        }
        var rules = await ReadAttributeRulesAsync(connection, transaction, adventureId, ct);
        if (CharacterRules.CheckAttributes(values, rules.Names, rules.Min, rules.Max) is not { } checkedValues)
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
        await InsertAttributesAsync(connection, transaction, id, checkedValues, ct);
        await transaction.CommitAsync(ct);
        return (CreateResult.Created, id);
    }

    public enum ReplaceResult { Done, NotFound, NotYours, NotInSetup, InvalidAttributes }

    /// <summary>
    /// Replaces the character's attribute values, checked against the adventure's current list and range. Only the
    /// character's player may, and only while the adventure is in Setup (afterwards the values are fixed).
    /// </summary>
    public async Task<ReplaceResult> ReplaceAttributesAsync(long adventureId, long characterId, long userId,
        IReadOnlyList<AttributeValueInput>? values, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var find = connection.Command(
            """
            SELECT c.user_id, a.state FROM characters c JOIN adventures a ON a.id = c.adventure_id
            WHERE c.id = $id AND c.adventure_id = $adventure
            """, transaction).With("$id", characterId).With("$adventure", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return ReplaceResult.NotFound;
            }
            if (reader.IsDBNull(0) || reader.GetInt64(0) != userId)
            {
                return ReplaceResult.NotYours;
            }
            if (AdventureText.ParseState(reader.GetString(1)) != AdventureState.Setup)
            {
                return ReplaceResult.NotInSetup;
            }
        }
        var rules = await ReadAttributeRulesAsync(connection, transaction, adventureId, ct);
        if (CharacterRules.CheckAttributes(values, rules.Names, rules.Min, rules.Max) is not { } checkedValues)
        {
            return ReplaceResult.InvalidAttributes;
        }
        await using (var clear = connection.Command("DELETE FROM character_attributes WHERE character_id = $id", transaction)
            .With("$id", characterId))
        {
            await clear.ExecuteNonQueryAsync(ct);
        }
        await InsertAttributesAsync(connection, transaction, characterId, checkedValues, ct);
        await using (var touch = connection.Command("UPDATE characters SET updated_at = $now WHERE id = $id", transaction)
            .With("$id", characterId).With("$now", AdventureStore.Timestamp(now)))
        {
            await touch.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return ReplaceResult.Done;
    }

    /// <summary>Every character of the adventure, in the order they were created.</summary>
    public async Task<List<Character>> ListAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        // One read transaction, so the characters, their lists and the attribute rules come from the same snapshot.
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await LoadAsync(connection, transaction, AllInAdventure, adventureId, 0, ct);
    }

    /// <summary>Every character of the adventure, read inside the caller's transaction (e.g. starting the adventure, #8).</summary>
    public static Task<List<Character>> ListAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        CancellationToken ct = default) =>
        LoadAsync(connection, transaction, AllInAdventure, adventureId, 0, ct);

    /// <summary>
    /// Whether every character with a player has attribute values that fit the adventure's current attribute list and range.
    /// Characters without a player are ignored: nobody can re-set their values, and they are written out (#14).
    /// Takes the caller's connection and transaction, so starting the adventure (#8) can check inside its own write
    /// transaction and a settings change at the same moment cannot slip past.
    /// </summary>
    public static async Task<bool> AllCharactersValidAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        CancellationToken ct = default) =>
        (await LoadAsync(connection, transaction, AllInAdventure, adventureId, 0, ct))
            .TrueForAll(c => c.UserId is null || !c.AttributesNeedUpdating);

    /// <inheritdoc cref="AllCharactersValidAsync(SqliteConnection, SqliteTransaction?, long, CancellationToken)"/>
    public async Task<bool> AllCharactersValidAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await AllCharactersValidAsync(connection, transaction, adventureId, ct);
    }

    /// <summary>One character, only if it belongs to this adventure.</summary>
    public async Task<Character?> GetAsync(long adventureId, long characterId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return (await LoadAsync(connection, transaction, OneInAdventure, adventureId, characterId, ct)).FirstOrDefault();
    }

    public enum UpdateResult { Done, NotFound, NotYours, Finished, NameTaken, DmTurnRunning }

    /// <summary>Replaces the player's fields; only the character's player may, and not once the adventure is finished.</summary>
    public async Task<UpdateResult> UpdateDetailsAsync(long adventureId, long characterId, long userId, CharacterDetails details,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        string? current;
        await using (var find = connection.Command("SELECT name FROM characters WHERE id = $id AND adventure_id = $adventure", transaction)
            .With("$id", characterId).With("$adventure", adventureId))
        {
            current = await find.ExecuteScalarAsync(ct) as string;
        }
        // Only a rename is checked (#13): keeping the name, in any case, never clashes and never dodges a tag.
        if (current is not null && !CharacterRules.SameName(current, details.Name))
        {
            if (await NameTakenAsync(connection, transaction, adventureId, details.Name, characterId, ct))
            {
                return UpdateResult.NameTaken;
            }
            // The DM is writing a turn from the names its prompt showed; its tags are tied to characters by name when it is stored.
            if (await DmTurnRunningAsync(connection, transaction, adventureId, ct))
            {
                return UpdateResult.DmTurnRunning;
            }
        }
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
        return reader.IsDBNull(0) || reader.GetInt64(0) != userId ? UpdateResult.NotYours : UpdateResult.Finished;
    }

    /// <summary>
    /// Whether another character of the adventure (any but <paramref name="except"/>, with a player or not) already has this name, ignoring
    /// case (#13): mechanical tags find characters by name, so names are unique in an adventure.
    /// </summary>
    private static async Task<bool> NameTakenAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, string name,
        long? except, CancellationToken ct)
    {
        await using var find = connection.Command("SELECT id, name FROM characters WHERE adventure_id = $adventure", transaction)
            .With("$adventure", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.GetInt64(0) != except && CharacterRules.SameName(reader.GetString(1), name))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether a DM turn or regeneration of the adventure is being written (an attempt is pending, its tag extraction included).</summary>
    private static async Task<bool> DmTurnRunningAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command(
            "SELECT EXISTS (SELECT 1 FROM dm_turns d JOIN rounds r ON r.id = d.round_id WHERE r.adventure_id = $adventure AND d.status = 'pending')",
            transaction).With("$adventure", adventureId);
        return (long)(await find.ExecuteScalarAsync(ct))! != 0;
    }

    /// <summary>
    /// At startup, after the migrations: gives every character whose name the same adventure already has (ignoring case in any script, by
    /// <see cref="CharacterRules.SameName"/>) a free name, by appending " (2)", " (3)", … to the later ones in the order they were created.
    /// Names are how mechanical tags find characters (#13); migration 0011 could not compare them as the server does (SQLite's lower() folds
    /// ASCII only). Changes nothing once names are unique. Returns how many characters were renamed.
    /// </summary>
    public async Task<int> RepairDuplicateNamesAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var characters = new List<(long Id, long Adventure, string Name)>();
        await using (var find = connection.Command("SELECT id, adventure_id, name FROM characters ORDER BY adventure_id, id", transaction))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                characters.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
            }
        }
        var renamed = 0;
        foreach (var adventure in characters.GroupBy(c => c.Adventure))
        {
            var all = adventure.Select(c => c.Name).ToList();
            var kept = new List<string>();
            foreach (var (id, _, name) in adventure)
            {
                var free = name;
                for (var n = 2; kept.Exists(k => CharacterRules.SameName(k, free)); n++)
                {
                    var candidate = FormattableString.Invariant($"{name} ({n})");
                    // Never take a name another character of the adventure already has, earlier or later.
                    free = all.Exists(a => CharacterRules.SameName(a, candidate)) ? free : candidate;
                }
                kept.Add(free);
                if (free == name)
                {
                    continue;
                }
                await using var update = connection.Command("UPDATE characters SET name = $name WHERE id = $id", transaction)
                    .With("$id", id).With("$name", free);
                await update.ExecuteNonQueryAsync(ct);
                renamed++;
            }
        }
        await transaction.CommitAsync(ct);
        return renamed;
    }

    /// <summary>Loads the characters matching <paramref name="filter"/> (one of the constants above) with their lists.</summary>
    private static async Task<List<Character>> LoadAsync(SqliteConnection connection, SqliteTransaction? transaction, string filter,
        long adventureId, long characterId, CancellationToken ct)
    {
        var characters = new List<Character>();
        await using (var command = connection.Command(
            $"""
            SELECT c.id, c.adventure_id, c.user_id, u.username, c.name, c.concept, c.appearance, c.background,
                   c.hp, c.max_hp, c.notes, c.created_at, c.updated_at, c.dead,
                   (SELECT a.death_mode FROM adventures a WHERE a.id = c.adventure_id) = 'heroic'
            FROM characters c LEFT JOIN users u ON u.id = c.user_id
            WHERE {filter}
            ORDER BY c.created_at, c.id
            """, transaction).With("$adventure", adventureId).With("$id", characterId))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                characters.Add(new Character(
                    Id: reader.GetInt64(0),
                    AdventureId: reader.GetInt64(1),
                    UserId: reader.IsDBNull(2) ? null : reader.GetInt64(2),
                    Username: reader.GetNullableString(3),
                    Details: new CharacterDetails(reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)),
                    Attributes: [],
                    AttributesNeedUpdating: false,
                    Hp: reader.GetInt32(8),
                    MaxHp: reader.GetInt32(9),
                    Conditions: [],
                    Inventory: [],
                    Notes: reader.GetString(10),
                    CreatedAt: AdventureStore.ParseTime(reader.GetString(11)),
                    UpdatedAt: AdventureStore.ParseTime(reader.GetString(12)),
                    Dead: reader.GetBoolean(13),
                    // Heroic: at 0 HP a character is Down (out of action), never dead without the player's consent.
                    Down: !reader.GetBoolean(13) && reader.GetBoolean(14) && reader.GetInt32(8) <= 0));
            }
        }
        if (characters.Count == 0)
        {
            return characters;
        }
        var attributes = await LoadListAsync(connection, transaction, "character_attributes", "x.name, x.value", filter, adventureId, characterId,
            r => new AttributeValue(r.GetString(1), r.GetInt32(2)), ct);
        var conditions = await LoadListAsync(connection, transaction, "character_conditions", "x.name", filter, adventureId, characterId,
            r => r.GetString(1), ct);
        var items = await LoadListAsync(connection, transaction, "character_items", "x.name", filter, adventureId, characterId,
            r => r.GetString(1), ct);
        var rules = await ReadAttributeRulesAsync(connection, transaction, adventureId, ct);
        return characters.Select(c =>
        {
            var stored = attributes[c.Id].ToList();
            var fitted = CharacterRules.Fit(stored, rules.Names, rules.Min, rules.Max);
            return c with
            {
                Attributes = fitted ?? stored,
                AttributesNeedUpdating = fitted is null,
                Conditions = conditions[c.Id].ToList(),
                Inventory = items[c.Id].ToList(),
            };
        }).ToList();
    }

    /// <summary>The adventure's current attribute list (in the host's order) and value range.</summary>
    private sealed record AttributeRules(List<string> Names, int Min, int Max);

    private static async Task<AttributeRules> ReadAttributeRulesAsync(SqliteConnection connection, SqliteTransaction? transaction,
        long adventureId, CancellationToken ct)
    {
        int min, max;
        await using (var range = connection.Command("SELECT attribute_min, attribute_max FROM adventures WHERE id = $adventure", transaction)
            .With("$adventure", adventureId))
        await using (var reader = await range.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return new AttributeRules([], 0, 0);
            }
            min = reader.GetInt32(0);
            max = reader.GetInt32(1);
        }
        var names = new List<string>();
        await using (var list = connection.Command("SELECT name FROM adventure_attributes WHERE adventure_id = $adventure ORDER BY position",
            transaction).With("$adventure", adventureId))
        await using (var reader = await list.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                names.Add(reader.GetString(0));
            }
        }
        return new AttributeRules(names, min, max);
    }

    private static async Task InsertAttributesAsync(SqliteConnection connection, SqliteTransaction transaction, long characterId,
        IReadOnlyList<AttributeValue> values, CancellationToken ct)
    {
        for (var i = 0; i < values.Count; i++)
        {
            await using var insert = connection.Command(
                "INSERT INTO character_attributes (character_id, position, name, value) VALUES ($id, $position, $name, $value)", transaction)
                .With("$id", characterId).With("$position", i).With("$name", values[i].Name).With("$value", values[i].Value);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Reads one of the per-character lists (table and columns are constants of this class), grouped by character.</summary>
    private static async Task<ILookup<long, T>> LoadListAsync<T>(SqliteConnection connection, SqliteTransaction? transaction, string table, string columns, string filter,
        long adventureId, long characterId, Func<SqliteDataReader, T> read, CancellationToken ct)
    {
        var rows = new List<(long CharacterId, T Value)>();
        await using var command = connection.Command(
            $"""
            SELECT x.character_id, {columns}
            FROM {table} x JOIN characters c ON c.id = x.character_id
            WHERE {filter}
            ORDER BY x.character_id, x.position
            """, transaction).With("$adventure", adventureId).With("$id", characterId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rows.Add((reader.GetInt64(0), read(reader)));
        }
        return rows.ToLookup(r => r.CharacterId, r => r.Value);
    }
}
