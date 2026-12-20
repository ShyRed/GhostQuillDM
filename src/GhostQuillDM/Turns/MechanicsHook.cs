using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>
/// One change a final DM turn's mechanics made to a character sheet (#13), as everyone sees it in the story: the tag's kind and argument,
/// and the character's HP, Down and dead state after it. A check request (<see cref="MechanicalTagKinds.Check"/>) changes nothing on the
/// sheet; it says whose Roll the next round holds.
/// </summary>
public sealed record MechanicsChange(long? CharacterId, string CharacterName, string Kind, int? Amount, string? Text, string? Attribute, int? Difficulty,
    int Hp, int MaxHp, bool Down, bool Dead);

/// <summary>Payload of a <see cref="TurnEventTypes.MechanicsApplied"/> event: what the mechanics of round <see cref="Round"/>'s final DM turn changed.</summary>
public sealed record MechanicsAppliedEvent(long RoundId, int Round, List<MechanicsChange> Changes, DateTimeOffset At);

/// <summary>A character with a player as the mechanics see it: the sheet's game state and attributes.</summary>
internal sealed record MechanicsCharacter(long Id, string Name, int Hp, int MaxHp, bool Dead, IReadOnlyList<(string Name, int Value)> Attributes)
{
    /// <summary>
    /// The character a tag names: its name as on the sheet, ignoring case (any script) and surrounding spaces. Null when nobody playing is
    /// called that, or, defensively, when more than one is (names are unique in an adventure since #13): such a tag applies to nobody, and the
    /// host sees it.
    /// </summary>
    public static MechanicsCharacter? Named(IEnumerable<MechanicsCharacter> characters, string name) =>
        characters.Where(c => Characters.CharacterRules.SameName(c.Name, name)).Take(2).ToList() is [var only] ? only : null;

    /// <summary>The sheet's attribute a check names (its spelling and value), ignoring case; null when the sheet has none of that name.</summary>
    public (string Name, int Value)? Attribute(string name)
    {
        var index = Attributes.ToList().FindIndex(a => string.Equals(a.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        return index < 0 ? null : Attributes[index];
    }

    /// <summary>The adventure's characters with a player, with their attributes, read in the caller's transaction.</summary>
    public static async Task<List<MechanicsCharacter>> ListAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        var rows = new List<(long Id, string Name, int Hp, int MaxHp, bool Dead)>();
        await using (var find = connection.Command(
            "SELECT id, name, hp, max_hp, dead FROM characters WHERE adventure_id = $id AND user_id IS NOT NULL ORDER BY created_at, id", transaction)
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetBoolean(4)));
            }
        }
        var attributes = new List<(long Character, string Name, int Value)>();
        await using (var find = connection.Command(
            """
            SELECT x.character_id, x.name, x.value FROM character_attributes x JOIN characters c ON c.id = x.character_id
            WHERE c.adventure_id = $id ORDER BY x.character_id, x.position
            """, transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                attributes.Add((reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }
        var byCharacter = attributes.ToLookup(a => a.Character, a => (a.Name, a.Value));
        return [.. rows.Select(r => new MechanicsCharacter(r.Id, r.Name, r.Hp, r.MaxHp, r.Dead, [.. byCharacter[r.Id]]))];
    }
}

/// <summary>
/// The "mechanics" turn-final hook (#13, ADR-0017, ADR-0019): when a round's DM turn becomes final, its mechanical tags apply to the
/// character sheets, in the dispatcher's job transaction, so they apply exactly once and in round order (a database-style hook). It reads
/// the tags of the attempt that became final, so a regeneration or edit before that leaves only the current attempt's tags.
/// <list type="bullet">
/// <item>Each tag applies to the character it named when the attempt was stored (<see cref="MechanicalTag.CharacterId"/>), so a rename
/// meanwhile changes nothing. Only characters with a player are changed; a tag naming anyone else (an NPC, a typo, a character whose player
/// was deleted) is ignored, and only counted in the log (no names: they are player or provider text).</item>
/// <item>HP stays within 0 and max HP. At 0 HP a character in a heroic adventure is Down (derived from its HP); in a deadly one it dies for
/// good. A dead character's HP no longer changes.</item>
/// <item>A condition is added once; an item may be gained more than once. Removing one that is not there changes nothing.</item>
/// <item>Check requests change no sheet: the next round reads them from the turn (<see cref="RoundStore"/>).</item>
/// <item>The changes are announced to everyone with one <see cref="TurnEventTypes.MechanicsApplied"/> event, committed with the job.</item>
/// <item>A character that goes Down or dies is no longer waited for, so once the job has committed the round may start its DM turn
/// (<see cref="IRoundStarter"/>).</item>
/// </list>
/// </summary>
public sealed class MechanicsHook(TimeProvider clock, IServiceProvider services, ILogger<MechanicsHook> logger) : ITurnFinalHook
{
    public const string HookName = "mechanics";

    public string Name => HookName;

    public async Task<TurnFinalResult> RunAsync(TurnFinal turn, TurnFinalJob job, CancellationToken ct)
    {
        var (connection, transaction) = (job.Connection, job.Transaction);
        string json;
        bool deadly;
        await using (var find = connection.Command(
            """
            SELECT d.mechanics, a.death_mode = 'deadly' FROM dm_turns d JOIN rounds r ON r.id = d.round_id JOIN adventures a ON a.id = r.adventure_id
            WHERE d.id = $turn
            """, transaction).With("$turn", turn.DmTurnId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return TurnFinalResult.Done;
            }
            json = reader.GetString(0);
            deadly = reader.GetBoolean(1);
        }
        var tags = TurnStore.ReadMechanics(json);
        if (tags.Count == 0)
        {
            return TurnFinalResult.Done;
        }
        var characters = await MechanicsCharacter.ListAsync(connection, transaction, turn.AdventureId, ct);
        var now = clock.GetUtcNow();
        var changes = new List<MechanicsChange>();
        var ignored = 0;
        foreach (var tag in tags)
        {
            if (characters.Find(c => c.Id == tag.CharacterId) is not { } character)
            {
                ignored++;
                continue;
            }
            var index = characters.IndexOf(character);
            if (await ApplyAsync(connection, transaction, character, tag, deadly, ct) is not { } applied)
            {
                continue;
            }
            characters[index] = applied;
            await using (var touch = connection.Command("UPDATE characters SET updated_at = $now WHERE id = $id", transaction)
                .With("$id", character.Id).With("$now", AdventureStore.Timestamp(now)))
            {
                await touch.ExecuteNonQueryAsync(ct);
            }
            changes.Add(new MechanicsChange(character.Id, character.Name, tag.Kind, tag.Amount, tag.Text,
                tag.Kind == MechanicalTagKinds.Check ? character.Attribute(tag.Attribute!)?.Name : null, tag.Difficulty,
                applied.Hp, applied.MaxHp, !deadly && !applied.Dead && applied.Hp <= 0, applied.Dead));
        }
        if (ignored > 0)
        {
            logger.LogInformation("{Count} mechanical tag(s) of round {Round} of adventure {Adventure} name no character with a player and are ignored.",
                ignored, turn.Round, turn.AdventureId);
        }
        if (changes.Count > 0)
        {
            var data = JsonSerializer.Serialize(new MechanicsAppliedEvent(turn.RoundId, turn.Round, changes, now), AppJsonContext.Default.MechanicsAppliedEvent);
            job.Publish(await FeedStore.AppendAsync(connection, transaction, turn.AdventureId, TurnEventTypes.MechanicsApplied, data, now, null, ct));
        }
        if (changes.Exists(c => c.Kind == MechanicalTagKinds.Hp && c.Hp <= 0))
        {
            // A character went Down or died: the round no longer waits for it, so it may be complete now. Whenever this job commits (on a
            // retry or after a restart too), the round is looked at again. Resolved lazily: the starter depends on the dispatcher.
            var starter = services.GetRequiredService<IRoundStarter>();
            job.AfterCommit(() => starter.StartIfEveryoneActedAsync(turn.AdventureId));
        }
        return TurnFinalResult.Done;
    }

    /// <summary>Applies one tag to its character; the character as it is afterwards, or null when the tag changes nothing.</summary>
    private static async Task<MechanicsCharacter?> ApplyAsync(SqliteConnection connection, SqliteTransaction transaction, MechanicsCharacter character,
        MechanicalTag tag, bool deadly, CancellationToken ct)
    {
        switch (tag.Kind)
        {
            case MechanicalTagKinds.Hp when !character.Dead:
            {
                var hp = Math.Clamp(character.Hp + (tag.Amount ?? 0), 0, character.MaxHp);
                var dead = deadly && hp == 0;
                await using var update = connection.Command("UPDATE characters SET hp = $hp, dead = $dead WHERE id = $id", transaction)
                    .With("$id", character.Id).With("$hp", hp).With("$dead", dead);
                await update.ExecuteNonQueryAsync(ct);
                return character with { Hp = hp, Dead = dead };
            }
            case MechanicalTagKinds.ConditionAdded:
                return await AddAsync(connection, transaction, "character_conditions", character.Id, tag.Text!, once: true, ct) ? character : null;
            case MechanicalTagKinds.ItemGained:
                return await AddAsync(connection, transaction, "character_items", character.Id, tag.Text!, once: false, ct) ? character : null;
            case MechanicalTagKinds.ConditionRemoved:
                return await RemoveAsync(connection, transaction, "character_conditions", character.Id, tag.Text!, ct) ? character : null;
            case MechanicalTagKinds.ItemLost:
                return await RemoveAsync(connection, transaction, "character_items", character.Id, tag.Text!, ct) ? character : null;
            case MechanicalTagKinds.Check when !character.Dead && character.Attribute(tag.Attribute!) is not null:
                return character;
            default:
                return null;
        }
    }

    /// <summary>Adds a condition or item (table: a constant) at the end of the list; with <paramref name="once"/>, not if it is there already.</summary>
    private static async Task<bool> AddAsync(SqliteConnection connection, SqliteTransaction transaction, string table, long characterId, string name,
        bool once, CancellationToken ct)
    {
        var list = await ListAsync(connection, transaction, table, characterId, ct);
        if (once && list.Exists(e => Same(e.Name, name)))
        {
            return false;
        }
        await using var insert = connection.Command($"INSERT INTO {table} (character_id, position, name) VALUES ($id, $position, $name)", transaction)
            .With("$id", characterId).With("$position", list.Count == 0 ? 0 : list.Max(e => e.Position) + 1).With("$name", name);
        await insert.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>Removes the first condition or item (table: a constant) of that name, ignoring case; false when there is none.</summary>
    private static async Task<bool> RemoveAsync(SqliteConnection connection, SqliteTransaction transaction, string table, long characterId, string name,
        CancellationToken ct)
    {
        if ((await ListAsync(connection, transaction, table, characterId, ct)).Find(e => Same(e.Name, name)) is not { Name: not null } found)
        {
            return false;
        }
        await using var delete = connection.Command($"DELETE FROM {table} WHERE character_id = $id AND position = $position", transaction)
            .With("$id", characterId).With("$position", found.Position);
        await delete.ExecuteNonQueryAsync(ct);
        return true;
    }

    /// <summary>A character's conditions or items (table: a constant), in order.</summary>
    private static async Task<List<(int Position, string Name)>> ListAsync(SqliteConnection connection, SqliteTransaction transaction, string table,
        long characterId, CancellationToken ct)
    {
        var list = new List<(int Position, string Name)>();
        await using var find = connection.Command($"SELECT position, name FROM {table} WHERE character_id = $id ORDER BY position", transaction)
            .With("$id", characterId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add((reader.GetInt32(0), reader.GetString(1)));
        }
        return list;
    }

    /// <summary>The same condition or item: equal ignoring case (any script) and surrounding spaces.</summary>
    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
