using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The full-text index of an adventure's memories (#20, migration 0019, ADR-0026, ADR-0028): two FTS5 tables of its own,
/// <c>memory_words_&lt;id&gt;</c> (<see cref="WordsTokenizer"/>: words, case and diacritics folded, prefix indexes) and
/// <c>memory_trigrams_&lt;id&gt;</c> (<see cref="TrigramsTokenizer"/>: substrings, for German compounds), keyed by the memory's id and holding its
/// text as story names are normalized (<see cref="StoryNames.Normalize"/>, which SQLite cannot do: <see cref="string.Normalize()"/> does nothing
/// under invariant globalization). Per adventure, so a search costs and ranks by the adventure's own memories only.
/// <list type="bullet">
/// <item>Triggers bump the adventure's <c>memory_versions</c> whenever a memory is added or dropped, by any path, and count the drops.
/// <see cref="SyncAsync(Db, long, CancellationToken)"/> brings the tables up to it and records in <c>memory_indexes</c> the version, the drops and
/// the newest memory id it indexed. While nothing was dropped since, it only adds the memories after that id; after a drop (a rebuild), or when a
/// table is missing (a migration, a restore without it, a finished adventure), it reconciles the tables with the memories in full. The retrieval
/// syncs before every search, a rebuild in its own transaction.</item>
/// <item>The tables go when they are no longer needed (<see cref="DropUnusedAsync(SqliteConnection, SqliteTransaction?, CancellationToken)"/>):
/// with their adventure (deleted by the host or an admin, or with their host's account), when it is finished (<see cref="DropAsync"/>; a later
/// retrieval would build them again), and at startup for anything left behind.</item>
/// </list>
/// Table names hold the adventure's id only, a number: no text ever goes into the SQL.
/// </summary>
public static class MemoryIndex
{
    /// <summary>The words table's tokenizer: Unicode words, case and diacritics folded, with prefix indexes for the prefix queries.</summary>
    public const string WordsTokenizer = "tokenize = 'unicode61 remove_diacritics 2', prefix = '3 4 5 6'";

    /// <summary>The trigram table's tokenizer: substrings of three characters and more, case and diacritics folded.</summary>
    public const string TrigramsTokenizer = "tokenize = 'trigram remove_diacritics 1'";

    private const string WordsPrefix = "memory_words_";

    private const string TrigramsPrefix = "memory_trigrams_";

    /// <summary>The adventure's words table.</summary>
    public static string WordsTable(long adventureId) => WordsPrefix + adventureId.ToString(CultureInfo.InvariantCulture);

    /// <summary>The adventure's trigram table.</summary>
    public static string TrigramsTable(long adventureId) => TrigramsPrefix + adventureId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Creates the adventure's two tables if they do not exist.</summary>
    public static void Create(SqliteConnection connection, SqliteTransaction? transaction, long adventureId)
    {
        using var create = connection.Command(
            $"CREATE VIRTUAL TABLE IF NOT EXISTS {WordsTable(adventureId)} USING fts5(text, {WordsTokenizer}); "
            + $"CREATE VIRTUAL TABLE IF NOT EXISTS {TrigramsTable(adventureId)} USING fts5(text, {TrigramsTokenizer});", transaction);
        create.ExecuteNonQuery();
    }

    /// <summary>Brings the adventure's index up to its memories, if it is behind (see <see cref="MemoryIndex"/>); does nothing for an adventure that is gone.</summary>
    public static async Task SyncAsync(Db db, long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using (var check = connection.BeginTransaction(deferred: true))
        {
            if ((await StateAsync(connection, check, adventureId, ct)).InStep)
            {
                return;
            }
        }
        await using var transaction = connection.BeginTransaction(deferred: false);
        await SyncAsync(connection, transaction, adventureId, ct: ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// <see cref="SyncAsync(Db, long, CancellationToken)"/> in the caller's write transaction. With <paramref name="create"/> false (a rebuild) it
    /// only brings tables that exist up to date, and makes none.
    /// </summary>
    public static async Task SyncAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, bool create = true,
        CancellationToken ct = default)
    {
        var state = await StateAsync(connection, transaction, adventureId, ct);
        if (state.InStep || !state.Adventure || (!state.Tables && !create))
        {
            return;
        }
        // While nothing was dropped since the last catch-up, only memories after the newest one it indexed are new (ids only grow).
        var addOnly = state.Tables && state.Recorded && state.RecordedDeletions == state.Deletions;
        Create(connection, transaction, adventureId);
        foreach (var table in new[] { WordsTable(adventureId), TrigramsTable(adventureId) })
        {
            if (!addOnly)
            {
                await using var drop = connection.Command(
                    $"DELETE FROM {table} WHERE rowid NOT IN (SELECT id FROM memories WHERE adventure_id = $id)", transaction).With("$id", adventureId);
                await drop.ExecuteNonQueryAsync(ct);
            }
            var missing = new List<(long Id, string Text)>();
            await using (var find = connection.Command(addOnly
                    ? "SELECT id, text FROM memories WHERE adventure_id = $id AND id > $after ORDER BY id"
                    : $"SELECT id, text FROM memories WHERE adventure_id = $id AND id NOT IN (SELECT rowid FROM {table}) ORDER BY id", transaction)
                .With("$id", adventureId).With("$after", state.MaxId))
            await using (var reader = await find.ExecuteReaderAsync(ct))
            {
                while (await reader.ReadAsync(ct))
                {
                    missing.Add((reader.GetInt64(0), reader.GetString(1)));
                }
            }
            await using var insert = connection.Command($"INSERT INTO {table} (rowid, text) VALUES ($id, $text)", transaction);
            var id = insert.Parameters.Add("$id", SqliteType.Integer);
            var text = insert.Parameters.Add("$text", SqliteType.Text);
            foreach (var memory in missing)
            {
                id.Value = memory.Id;
                text.Value = StoryNames.Normalize(memory.Text);
                await insert.ExecuteNonQueryAsync(ct);
            }
        }
        await using var record = connection.Command(
            """
            INSERT INTO memory_indexes (adventure_id, version, deletions, max_id)
            SELECT $id, COALESCE(v.version, 0), COALESCE(v.deletions, 0), (SELECT COALESCE(MAX(id), 0) FROM memories WHERE adventure_id = $id)
            FROM (SELECT 1) LEFT JOIN memory_versions v ON v.adventure_id = $id WHERE true
            ON CONFLICT (adventure_id) DO UPDATE SET version = excluded.version, deletions = excluded.deletions, max_id = excluded.max_id
            """, transaction).With("$id", adventureId);
        await record.ExecuteNonQueryAsync(ct);
    }

    /// <summary>What the catch-up needs to know of the adventure's index.</summary>
    private sealed record State(bool Adventure, bool Tables, bool Recorded, long Version, long Deletions, long RecordedVersion, long RecordedDeletions,
        long MaxId)
    {
        public bool InStep => Tables && Recorded && RecordedVersion == Version;
    }

    private static async Task<State> StateAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT EXISTS (SELECT 1 FROM adventures WHERE id = $id),
                   (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ($words, $trigrams)) = 2,
                   i.adventure_id IS NOT NULL, COALESCE(v.version, 0), COALESCE(v.deletions, 0), COALESCE(i.version, 0), COALESCE(i.deletions, 0),
                   COALESCE(i.max_id, 0)
            FROM (SELECT 1) LEFT JOIN memory_versions v ON v.adventure_id = $id LEFT JOIN memory_indexes i ON i.adventure_id = $id
            """, transaction)
            .With("$words", WordsTable(adventureId)).With("$trigrams", TrigramsTable(adventureId)).With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new State(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7));
    }

    /// <summary>Drops the adventure's index tables and what was recorded of them (it was finished: a later retrieval builds them again).</summary>
    public static async Task DropAsync(Db db, long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await DropAsync(connection, transaction, adventureId, ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task DropAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId, CancellationToken ct)
    {
        await using var drop = connection.Command(
            $"DROP TABLE IF EXISTS {WordsTable(adventureId)}; DROP TABLE IF EXISTS {TrigramsTable(adventureId)}; "
            + "DELETE FROM memory_indexes WHERE adventure_id = $id;", transaction).With("$id", adventureId);
        await drop.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Drops the index tables of adventures that are gone or finished, which no DM turn reads any more; returns how many tables it dropped. Only
    /// tables it made are touched: virtual tables whose name is one of the two prefixes and an adventure id written as the server writes it.
    /// </summary>
    public static async Task<int> DropUnusedAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct = default)
    {
        var tables = new List<(string Name, long AdventureId)>();
        await using (var find = connection.Command(
            """
            SELECT name FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'
            AND (name LIKE 'memory\_words\_%' ESCAPE '\' OR name LIKE 'memory\_trigrams\_%' ESCAPE '\')
            """, transaction))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var name = reader.GetString(0);
                var suffix = name.StartsWith(WordsPrefix, StringComparison.Ordinal) ? name[WordsPrefix.Length..] : name[TrigramsPrefix.Length..];
                // Only a name the server wrote: the prefix and the id as WordsTable and TrigramsTable write it.
                if (long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var adventureId)
                    && (name == WordsTable(adventureId) || name == TrigramsTable(adventureId)))
                {
                    tables.Add((name, adventureId));
                }
            }
        }
        var dropped = 0;
        foreach (var adventureId in tables.Select(t => t.AdventureId).Distinct())
        {
            await using (var unused = connection.Command(
                "SELECT NOT EXISTS (SELECT 1 FROM adventures WHERE id = $id AND state <> 'finished')", transaction).With("$id", adventureId))
            {
                if (await unused.ExecuteScalarAsync(ct) is not long gone || gone == 0)
                {
                    continue;
                }
            }
            await DropAsync(connection, transaction, adventureId, ct);
            dropped += tables.Count(t => t.AdventureId == adventureId);
        }
        return dropped;
    }

    /// <summary><see cref="DropUnusedAsync(SqliteConnection, SqliteTransaction?, CancellationToken)"/> on a connection of its own.</summary>
    public static async Task<int> DropUnusedAsync(Db db, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var dropped = await DropUnusedAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
        return dropped;
    }
}
