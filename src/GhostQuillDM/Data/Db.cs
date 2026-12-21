using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>Opens connections to the server's SQLite database.</summary>
public sealed class Db
{
    private readonly string _connectionString;

    public Db(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
            DefaultTimeout = 30,
        }.ToString();
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(ct);
        return connection;
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }
}

internal static class SqliteExtensions
{
    public static SqliteCommand Command(this SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        SqlTrace.Add(sql);
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    public static SqliteCommand With(this SqliteCommand command, string name, object? value)
    {
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public static string? GetNullableString(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}

/// <summary>
/// A test hook: records the SQL of every command made with <see cref="SqliteExtensions.Command"/> on the async flow of a recording, for tests
/// that count the queries one piece of work runs (e.g. that the adventure list with its badges is one query, #28). Inactive until a test first
/// records: until then <see cref="Add"/> is one null check. The recording is a concurrent queue, as background work started inside it would
/// inherit the async flow.
/// </summary>
internal static class SqlTrace
{
    private static AsyncLocal<ConcurrentQueue<string>?>? current;

    /// <summary>Starts recording into <paramref name="statements"/> until the returned scope is disposed.</summary>
    public static IDisposable Record(out ConcurrentQueue<string> statements)
    {
        var flow = LazyInitializer.EnsureInitialized(ref current);
        var scope = new Scope(flow, flow.Value);
        statements = new ConcurrentQueue<string>();
        flow.Value = statements;
        return scope;
    }

    public static void Add(string sql) => current?.Value?.Enqueue(sql);

    private sealed class Scope(AsyncLocal<ConcurrentQueue<string>?> flow, ConcurrentQueue<string>? previous) : IDisposable
    {
        public void Dispose() => flow.Value = previous;
    }
}
