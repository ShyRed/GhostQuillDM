using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Memory;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Characters;

/// <summary>Reads and writes characters and their sheets.</summary>
public sealed class CharacterStore(Db db)
{
    private const string AllInAdventure = "c.adventure_id = $adventure";
    private const string OneInAdventure = "c.adventure_id = $adventure AND c.id = $id";

    public enum CreateResult { Created, NotPlayer, Finished, CharacterExists, InvalidAttributes, Full, NameTaken, NameOfCard }

    /// <summary>
    /// Creates the user's one current character in the adventure, starting at the adventure's max HP. The attribute values are
    /// checked against the adventure's attribute list and range inside the same write transaction, so a settings change
    /// at the same moment cannot slip past the check. Creating the host's character makes the host one of the players,
    /// which fails while the adventure is full. A user whose character is dead builds a new one (#14): the dead one is written out in the
    /// same transaction. The character joins in the round whose DM turn has not started (<see cref="CastRounds.NextTurnRound"/>), which
    /// introduces it; after the start a <see cref="CastEventTypes.CharacterJoined"/> event tells everyone (publish it after the commit). Dropped: the
    /// dead character's unrevealed actions, deleted with it (it may have acted in the open round before the mechanics killed it), whose condense
    /// jobs are to stop.
    /// </summary>
    public async Task<(CreateResult Result, long Id, FeedEvent? Event, IReadOnlyList<long> Dropped)> CreateAsync(long adventureId, long userId, CharacterDetails details,
        IReadOnlyList<AttributeValueInput>? values, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        bool isHost, isPlayer;
        string state;
        long? currentId;
        bool currentDead;
        await using (var find = connection.Command(
            """
            SELECT a.host_id = $user, a.state,
                   EXISTS (SELECT 1 FROM adventure_players p WHERE p.adventure_id = a.id AND p.user_id = $user),
                   (SELECT c.id FROM characters c WHERE c.adventure_id = a.id AND c.user_id = $user),
                   COALESCE((SELECT c.dead FROM characters c WHERE c.adventure_id = a.id AND c.user_id = $user), 0)
            FROM adventures a WHERE a.id = $adventure
            """, transaction).With("$adventure", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (CreateResult.NotPlayer, 0, null, []);
            }
            isHost = reader.GetBoolean(0);
            state = reader.GetString(1);
            isPlayer = reader.GetBoolean(2);
            currentId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
            currentDead = reader.GetBoolean(4);
        }
        if (!isHost && !isPlayer)
        {
            return (CreateResult.NotPlayer, 0, null, []);
        }
        if (AdventureText.ParseState(state) == AdventureState.Finished)
        {
            return (CreateResult.Finished, 0, null, []);
        }
        // One current character per player; a dead one makes room for a new one (#14).
        if (currentId is not null && !currentDead)
        {
            return (CreateResult.CharacterExists, 0, null, []);
        }
        if (await NameTakenAsync(connection, transaction, adventureId, details.Name, null, ct))
        {
            return (CreateResult.NameTaken, 0, null, []);
        }
        if (await EntityCardStore.NameOfActiveCardAsync(connection, transaction, adventureId, details.Name, ct))
        {
            return (CreateResult.NameOfCard, 0, null, []);
        }
        var rules = await ReadAttributeRulesAsync(connection, transaction, adventureId, ct);
        if (CharacterRules.CheckAttributes(values, rules.Names, rules.Min, rules.Max) is not { } checkedValues)
        {
            return (CreateResult.InvalidAttributes, 0, null, []);
        }
        if (isHost && !isPlayer && !await AdventureStore.AddHostAsPlayerAsync(connection, transaction, adventureId, now, ct))
        {
            return (CreateResult.Full, 0, null, []);
        }
        var replaced = currentId is not null
            ? await DetachAsync(connection, transaction, adventureId, userId, CharacterStatuses.WrittenOut, Departures.Dead, now, ct)
            : null;
        long id;
        int joinedRound;
        await using (var insert = connection.Command(
            $"""
            INSERT INTO characters (adventure_id, user_id, name, concept, appearance, background, hp, max_hp, created_at, updated_at, joined_round)
            SELECT a.id, $user, $name, $concept, $appearance, $background, a.max_hp, a.max_hp, $now, $now, {CastRounds.NextTurnRound}
            FROM adventures a WHERE a.id = $adventure
            RETURNING id, joined_round
            """, transaction)
            .With("$adventure", adventureId)
            .With("$user", userId)
            .With("$name", details.Name)
            .With("$concept", details.Concept)
            .With("$appearance", details.Appearance)
            .With("$background", details.Background)
            .With("$now", AdventureStore.Timestamp(now)))
        await using (var reader = await insert.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            id = reader.GetInt64(0);
            joinedRound = reader.GetInt32(1);
        }
        await InsertAttributesAsync(connection, transaction, id, checkedValues, ct);
        // Mid-adventure, everyone learns who joins (in Setup the opening introduces every character).
        FeedEvent? appended = null;
        if (joinedRound > 0)
        {
            string username;
            await using (var user = connection.Command("SELECT username FROM users WHERE id = $user", transaction).With("$user", userId))
            {
                username = (string)(await user.ExecuteScalarAsync(ct))!;
            }
            var data = JsonSerializer.Serialize(new CharacterJoinedEvent(id, details.Name, username, joinedRound, now, replaced?.Name),
                AppJsonContext.Default.CharacterJoinedEvent);
            appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CastEventTypes.CharacterJoined, data, now, null, ct);
        }
        await transaction.CommitAsync(ct);
        return (CreateResult.Created, id, appended, replaced?.DroppedActions ?? []);
    }

    /// <summary>A character that lost its player (<see cref="DetachAsync"/>): which, and the unrevealed actions it took along.</summary>
    public sealed record Detached(long CharacterId, string Name, string Status, IReadOnlyList<long> DroppedActions);

    /// <summary>
    /// Takes user <paramref name="userId"/>'s current character in the adventure away from them, inside the caller's transaction (#14,
    /// ADR-0022): it keeps its sheet and its place in the event log but has no player any more, so it is no longer waited for, acts, rolls or
    /// counts as a player character. It becomes <paramref name="status"/> (written out or an NPC; a dead character is always written out),
    /// for <paramref name="departure"/> (<see cref="Departures"/>), and the DM's turn of <see cref="CastRounds.NextTurnRound"/> is told. Its
    /// action and rolls in a round whose DM turn has not started are deleted: only its player saw them, and nobody else ever will. Returns
    /// those actions, whose condense jobs are to be stopped; null when the user plays no character in the adventure.
    /// </summary>
    internal static async Task<Detached?> DetachAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long userId,
        string status, string departure, DateTimeOffset now, CancellationToken ct)
    {
        long characterId;
        string name;
        bool dead;
        await using (var find = connection.Command("SELECT id, name, dead FROM characters WHERE adventure_id = $adventure AND user_id = $user", transaction)
            .With("$adventure", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            characterId = reader.GetInt64(0);
            name = reader.GetString(1);
            dead = reader.GetBoolean(2);
        }
        var finalStatus = dead ? CharacterStatuses.WrittenOut : status;
        await using (var rolls = connection.Command(
            "DELETE FROM rolls WHERE character_id = $character AND NOT EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = rolls.round_id)", transaction)
            .With("$character", characterId))
        {
            await rolls.ExecuteNonQueryAsync(ct);
        }
        var dropped = new List<long>();
        await using (var actions = connection.Command(
            "DELETE FROM actions WHERE character_id = $character AND NOT EXISTS (SELECT 1 FROM dm_turns d WHERE d.round_id = actions.round_id) RETURNING id",
            transaction).With("$character", characterId))
        await using (var reader = await actions.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                dropped.Add(reader.GetInt64(0));
            }
        }
        await using (var update = connection.Command(
            $"""
            UPDATE characters SET user_id = NULL, former_user_id = $user, status = $status, departure = $departure,
                left_round = {CastRounds.NextTurnRound}, updated_at = $now
            WHERE id = $character
            """, transaction)
            .With("$adventure", adventureId).With("$user", userId).With("$character", characterId).With("$status", finalStatus)
            .With("$departure", departure).With("$now", AdventureStore.Timestamp(now)))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        return new Detached(characterId, name, finalStatus, dropped);
    }

    public enum StatusResult { Done, NotFound, NotDeparted, Settled }

    /// <summary>
    /// Switches a character whose player left or was kicked (or whose user was deleted) between written out and NPC (#14), while the DM turn
    /// that is told about its departure has not started (<see cref="CastState.DepartureOpen"/>). Not for a character still played, nor one
    /// written out after its death. A <see cref="CastEventTypes.CharacterStatus"/> event tells everyone (publish it after the commit); none when
    /// nothing changed.
    /// </summary>
    public async Task<(StatusResult Result, FeedEvent? Event)> SetDepartedStatusAsync(long adventureId, long characterId, string status, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var character = (await LoadAsync(connection, transaction, OneInAdventure, adventureId, characterId, ct)).FirstOrDefault();
        if (character is null)
        {
            return (StatusResult.NotFound, null);
        }
        var cast = character.CastOrPlaying;
        if (cast.Status == CharacterStatuses.Playing || cast.Departure == Departures.Dead || character.Dead)
        {
            return (StatusResult.NotDeparted, null);
        }
        if (!cast.DepartureOpen)
        {
            return (StatusResult.Settled, null);
        }
        if (cast.Status == status)
        {
            return (StatusResult.Done, null);
        }
        await using (var update = connection.Command("UPDATE characters SET status = $status, updated_at = $now WHERE id = $id", transaction)
            .With("$id", characterId).With("$status", status).With("$now", AdventureStore.Timestamp(now)))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new CharacterStatusEvent(characterId, character.Details.Name, status, now), AppJsonContext.Default.CharacterStatusEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CastEventTypes.CharacterStatus, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (StatusResult.Done, appended);
    }

    public enum DieResult { Done, NotFound, NotYours, NotDown, Finished }

    /// <summary>
    /// The character's player lets their Down character die (#14, spec §4: never dead without the player's consent): only while it is Down
    /// (0 HP in a heroic adventure, not dead), only its own player. It is dead from now on, as in a deadly adventure, and the DM's turn of
    /// <see cref="CastRounds.NextTurnRound"/> narrates its death; its player may build a new character. A
    /// <see cref="CastEventTypes.CharacterDied"/> event tells everyone (publish it after the commit).
    /// </summary>
    public async Task<(DieResult Result, FeedEvent? Event)> LetDieAsync(long adventureId, long characterId, long userId, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var character = (await LoadAsync(connection, transaction, OneInAdventure, adventureId, characterId, ct)).FirstOrDefault();
        if (character is null)
        {
            return (DieResult.NotFound, null);
        }
        if (character.UserId != userId)
        {
            return (DieResult.NotYours, null);
        }
        string state;
        await using (var find = connection.Command("SELECT state FROM adventures WHERE id = $adventure", transaction).With("$adventure", adventureId))
        {
            state = (string)(await find.ExecuteScalarAsync(ct))!;
        }
        if (AdventureText.ParseState(state) == AdventureState.Finished)
        {
            return (DieResult.Finished, null);
        }
        if (!character.Down)
        {
            return (DieResult.NotDown, null);
        }
        await using (var update = connection.Command(
            $"UPDATE characters SET dead = 1, died_round = {CastRounds.NextTurnRound}, updated_at = $now WHERE id = $id", transaction)
            .With("$adventure", adventureId).With("$id", characterId).With("$now", AdventureStore.Timestamp(now)))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new CharacterDiedEvent(characterId, character.Details.Name, now), AppJsonContext.Default.CharacterDiedEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CastEventTypes.CharacterDied, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (DieResult.Done, appended);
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
    /// Characters without a player are ignored: nobody can re-set their values, and they are written out or NPCs (#14).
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

    public enum UpdateResult { Done, NotFound, NotYours, Finished, NameTaken, NameOfCard, DmTurnRunning }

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
            if (await EntityCardStore.NameOfActiveCardAsync(connection, transaction, adventureId, details.Name, ct))
            {
                return UpdateResult.NameOfCard;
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
                   (SELECT a.death_mode FROM adventures a WHERE a.id = c.adventure_id) = 'heroic',
                   c.status, c.former_user_id, f.username, c.departure, c.joined_round, c.left_round, c.died_round,
                   COALESCE(c.status <> 'playing' AND c.dead = 0 AND c.departure IN ('left', 'kicked', 'deleted') AND c.left_round = {CastRounds.NextTurnRound}
                       AND (SELECT a.state FROM adventures a WHERE a.id = c.adventure_id) <> 'finished', 0)
            FROM characters c LEFT JOIN users u ON u.id = c.user_id LEFT JOIN users f ON f.id = c.former_user_id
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
                    Down: !reader.GetBoolean(13) && reader.GetBoolean(14) && reader.GetInt32(8) <= 0,
                    Cast: new CastState(reader.GetString(15), reader.IsDBNull(16) ? null : reader.GetInt64(16), reader.GetNullableString(17),
                        reader.GetNullableString(18), NullableInt(reader, 19), NullableInt(reader, 20), NullableInt(reader, 21), reader.GetBoolean(22))));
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

    private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);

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

/// <summary>The SQL that dates a change to an adventure's cast (#14, ADR-0022).</summary>
internal static class CastRounds
{
    /// <summary>
    /// The round whose DM turn is told about a change to adventure <c>$adventure</c>'s cast made now: 0 in Setup (the opening shows the cast
    /// as it is when it is written and is told nothing); afterwards the newest round if its DM turn has not started, else the next one, and at
    /// least round 1 (the opening's cast was fixed when the adventure started). A scalar subquery for use inside a statement.
    /// </summary>
    public const string NextTurnRound =
        """
        (SELECT CASE WHEN na.state = 'setup' THEN 0 ELSE MAX(1, COALESCE(
                    (SELECT nr.number + EXISTS (SELECT 1 FROM dm_turns nd WHERE nd.round_id = nr.id)
                     FROM rounds nr WHERE nr.adventure_id = na.id ORDER BY nr.number DESC LIMIT 1), 1)) END
         FROM adventures na WHERE na.id = $adventure)
        """;

    /// <summary>
    /// A start that failed returned the adventure to Setup (#14): the changes to the cast made while it ran were dated to round 1, which never
    /// opened. They date to the opening again (0), which shows the cast as it is when it is written and is told nothing, so round 1 is not told
    /// them a second time, and the host may still switch a departed character between written out and NPC. Inside the caller's transaction.
    /// </summary>
    public static async Task BackToSetupAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var update = connection.Command(
            """
            UPDATE characters SET joined_round = CASE WHEN joined_round > 0 THEN 0 ELSE joined_round END,
                left_round = CASE WHEN left_round > 0 THEN 0 ELSE left_round END,
                died_round = CASE WHEN died_round > 0 THEN 0 ELSE died_round END
            WHERE adventure_id = $adventure AND (joined_round > 0 OR left_round > 0 OR died_round > 0)
            """, transaction).With("$adventure", adventureId);
        await update.ExecuteNonQueryAsync(ct);
    }
}
