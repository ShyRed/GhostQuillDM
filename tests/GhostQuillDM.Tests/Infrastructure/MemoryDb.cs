using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>
/// A database migrated to the newest schema, without a web host, with adventures whose final rounds are archived and memories written straight
/// into it: for the memory retrieval's store query (#20). Connections come from <see cref="Db"/>, as in the server; the triggers of migration 0019
/// bump the adventures' memory versions, and the index is built by the retrieval (<see cref="GhostQuillDM.Memory.MemoryIndex"/>).
/// </summary>
public sealed class MemoryDb : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    private readonly Dictionary<long, int> _rounds = [];

    public MemoryDb()
    {
        Directory.CreateDirectory(_directory);
        Db = new Db(Path.Join(_directory, "ghostquill.db"));
        Migrator.Migrate(Db);
        Execute("""
            INSERT INTO users (id, username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
            VALUES (1, 'host', 'host', 'x', 1, 'active', 0, 'en', 's', '2026-12-01T00:00:00Z');
            """);
    }

    public Db Db { get; }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }

    /// <summary>A new active adventure in <paramref name="language"/> with final, archived rounds 0 to <paramref name="rounds"/> - 1.</summary>
    public long Adventure(string language = "en", int rounds = 0)
    {
        var id = (long)Scalar($"""
            INSERT INTO adventures (host_id, title, language, max_players, invite_code, created_at, state)
            VALUES (1, 'Adventure', '{language}', 4, '{Guid.NewGuid():N}', '2026-12-01T00:00:00Z', 'active') RETURNING id
            """)!;
        _rounds[id] = 0;
        Rounds(id, rounds);
        return id;
    }

    /// <summary>Adds <paramref name="count"/> more final, archived rounds to the adventure.</summary>
    public void Rounds(long adventureId, int count)
    {
        using var connection = Db.Open();
        using var transaction = connection.BeginTransaction();
        for (var i = 0; i < count; i++)
        {
            var number = _rounds[adventureId]++;
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                INSERT INTO rounds (adventure_id, number, created_at) VALUES ({adventureId}, {number}, '2026-12-01T00:00:00Z');
                INSERT INTO dm_turns (round_id, attempt, status, text, created_at) VALUES (last_insert_rowid(), 1, 'done', 'Turn {number}.', '2026-12-01T00:00:00Z');
                UPDATE rounds SET final_dm_turn_id = (SELECT id FROM dm_turns WHERE round_id = rounds.id), final_at = '2026-12-01T00:00:00Z'
                WHERE adventure_id = {adventureId} AND number = {number};
                INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, archived_at)
                SELECT id, adventure_id, number, final_dm_turn_id, 0, '2026-12-01T00:00:00Z' FROM rounds WHERE adventure_id = {adventureId} AND number = {number};
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>A memory to write: its round, kind, text, importance, visibility and entity names.</summary>
    public sealed record Row(int Round, string Text, string Kind = "fact", int Importance = 5, string Visibility = "public", params string[] Entities);

    /// <summary>Writes the memories, in one transaction, and returns their ids in order.</summary>
    public List<long> Memories(long adventureId, IEnumerable<Row> rows)
    {
        var ids = new List<long>();
        using var connection = Db.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO memories (adventure_id, round_id, round, kind, text, importance, visibility, created_at)
            VALUES ($adventure, (SELECT id FROM rounds WHERE adventure_id = $adventure AND number = $round), $round, $kind, $text, $importance, $visibility,
                    '2026-12-01T00:00:00Z')
            RETURNING id
            """;
        var parameters = new[]
        {
            ("$adventure", SqliteType.Integer), ("$round", SqliteType.Integer), ("$kind", SqliteType.Text), ("$text", SqliteType.Text),
            ("$importance", SqliteType.Integer), ("$visibility", SqliteType.Text),
        }.Select(p => insert.Parameters.Add(p.Item1, p.Item2)).ToArray();
        using var entity = connection.CreateCommand();
        entity.Transaction = transaction;
        entity.CommandText = "INSERT INTO memory_entities (memory_id, position, name) VALUES ($memory, $position, $name)";
        var memory = entity.Parameters.Add("$memory", SqliteType.Integer);
        var position = entity.Parameters.Add("$position", SqliteType.Integer);
        var name = entity.Parameters.Add("$name", SqliteType.Text);
        foreach (var row in rows)
        {
            parameters[0].Value = adventureId;
            parameters[1].Value = row.Round;
            parameters[2].Value = row.Kind;
            parameters[3].Value = row.Text;
            parameters[4].Value = row.Importance;
            parameters[5].Value = row.Visibility;
            var id = (long)insert.ExecuteScalar()!;
            ids.Add(id);
            foreach (var (entityName, at) in row.Entities.Select((e, i) => (e, i)))
            {
                memory.Value = id;
                position.Value = at;
                name.Value = entityName;
                entity.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return ids;
    }

    public long Memory(long adventureId, Row row) => Memories(adventureId, [row])[0];

    public void Execute(string sql)
    {
        using var connection = Db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public object? Scalar(string sql)
    {
        using var connection = Db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public long Count(string sql) => (long)Scalar(sql)!;
}
