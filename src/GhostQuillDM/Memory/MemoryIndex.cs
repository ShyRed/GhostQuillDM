using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The full-text index of an adventure's memories (#20, migration 0019, ADR-0026): two FTS5 tables of its own, <c>memory_words_&lt;id&gt;</c>
/// (<see cref="WordsTokenizer"/>: words, case and diacritics folded, prefix indexes) and <c>memory_trigrams_&lt;id&gt;</c>
/// (<see cref="TrigramsTokenizer"/>: substrings, for German compounds), keyed by the memory's id and holding its text as story names are
/// normalized (<see cref="StoryNames.Normalize"/>, which SQLite cannot do: <see cref="string.Normalize()"/> does nothing under invariant
/// globalization). Per adventure, so a search costs and ranks by the adventure's own memories only.
/// <list type="bullet">
/// <item>Triggers bump the adventure's <c>memory_versions</c> whenever a memory is added or dropped, by any path; <see cref="SyncAsync(Db, long,
/// CancellationToken)"/> brings the tables up to it (creating them if they are missing, as after a migration or a restore without them) and records
/// the version reached in <c>memory_indexes</c>. The retrieval syncs before every search, a rebuild in its own transaction.</item>
/// <item>An adventure deleted takes its tables with it: <see cref="DropOrphansAsync"/> runs where adventures are deleted (by the host or an admin, or
/// with their host's account) and at startup.</item>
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
            if (await InStepAsync(connection, check, adventureId, ct))
            {
                return;
            }
        }
        await using var transaction = connection.BeginTransaction(deferred: false);
        await SyncAsync(connection, transaction, adventureId, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// <see cref="SyncAsync(Db, long, CancellationToken)"/> in the caller's write transaction: drops the rows of memories that are gone, adds the
    /// memories that are missing (normalized), and records the version reached.
    /// </summary>
    public static async Task SyncAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct = default)
    {
        if (await InStepAsync(connection, transaction, adventureId, ct))
        {
            return;
        }
        await using (var exists = connection.Command("SELECT EXISTS (SELECT 1 FROM adventures WHERE id = $id)", transaction).With("$id", adventureId))
        {
            if (await exists.ExecuteScalarAsync(ct) is not long found || found == 0)
            {
                return;
            }
        }
        Create(connection, transaction, adventureId);
        foreach (var table in new[] { WordsTable(adventureId), TrigramsTable(adventureId) })
        {
            await using (var drop = connection.Command(
                $"DELETE FROM {table} WHERE rowid NOT IN (SELECT id FROM memories WHERE adventure_id = $id)", transaction).With("$id", adventureId))
            {
                await drop.ExecuteNonQueryAsync(ct);
            }
            var missing = new List<(long Id, string Text)>();
            await using (var find = connection.Command(
                $"SELECT id, text FROM memories WHERE adventure_id = $id AND id NOT IN (SELECT rowid FROM {table}) ORDER BY id", transaction)
                .With("$id", adventureId))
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
            INSERT INTO memory_indexes (adventure_id, version)
            VALUES ($id, COALESCE((SELECT version FROM memory_versions WHERE adventure_id = $id), 0))
            ON CONFLICT (adventure_id) DO UPDATE SET version = excluded.version
            """, transaction).With("$id", adventureId);
        await record.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Whether the adventure's tables exist and are at its memories' version.</summary>
    private static async Task<bool> InStepAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var check = connection.Command(
            """
            SELECT (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ($words, $trigrams)) = 2
               AND (SELECT version FROM memory_indexes WHERE adventure_id = $id) IS COALESCE((SELECT version FROM memory_versions WHERE adventure_id = $id), 0)
            """, transaction)
            .With("$words", WordsTable(adventureId)).With("$trigrams", TrigramsTable(adventureId)).With("$id", adventureId);
        return await check.ExecuteScalarAsync(ct) is long inStep && inStep != 0;
    }

    /// <summary>Drops the index tables of adventures that no longer exist; returns how many tables it dropped.</summary>
    public static async Task<int> DropOrphansAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct = default)
    {
        var orphans = new List<string>();
        await using (var find = connection.Command(
            """
            SELECT name FROM sqlite_master WHERE type = 'table' AND sql LIKE 'CREATE VIRTUAL TABLE%'
            AND (name LIKE 'memory\_words\_%' ESCAPE '\' OR name LIKE 'memory\_trigrams\_%' ESCAPE '\')
            """, transaction))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                orphans.Add(reader.GetString(0));
            }
        }
        var dropped = 0;
        foreach (var name in orphans)
        {
            var suffix = name.StartsWith(WordsPrefix, StringComparison.Ordinal) ? name[WordsPrefix.Length..] : name[TrigramsPrefix.Length..];
            if (!long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var adventureId))
            {
                continue;
            }
            await using (var exists = connection.Command("SELECT EXISTS (SELECT 1 FROM adventures WHERE id = $id)", transaction).With("$id", adventureId))
            {
                if (await exists.ExecuteScalarAsync(ct) is long found && found != 0)
                {
                    continue;
                }
            }
            var table = name.StartsWith(WordsPrefix, StringComparison.Ordinal) ? WordsTable(adventureId) : TrigramsTable(adventureId);
            await using var drop = connection.Command($"DROP TABLE IF EXISTS {table}", transaction);
            await drop.ExecuteNonQueryAsync(ct);
            dropped++;
        }
        return dropped;
    }

    /// <summary><see cref="DropOrphansAsync(SqliteConnection, SqliteTransaction?, CancellationToken)"/> on a connection of its own.</summary>
    public static async Task<int> DropOrphansAsync(Db db, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var dropped = await DropOrphansAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
        return dropped;
    }
}
