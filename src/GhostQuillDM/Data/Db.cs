using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>
/// Opens connections to the server's SQLite database, each with foreign keys on and the server's SQL functions registered:
/// <c>story_normalize(text)</c> is <see cref="StoryNames.Normalize"/>, with which the memory index's triggers index a memory's text (#20,
/// migration 0019, ADR-0026).
/// </summary>
public sealed class Db
{
    /// <summary>The SQL function that normalizes a text as story names are (<see cref="StoryNames.Normalize"/>).</summary>
    public const string NormalizeFunction = "story_normalize";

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
        RegisterFunctions(connection);
        return connection;
    }

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();
        RegisterFunctions(connection);
        return connection;
    }

    /// <summary>Registers the server's SQL functions on an open connection (deterministic, so SQLite may use them in triggers and indexes).</summary>
    public static void RegisterFunctions(SqliteConnection connection) =>
        connection.CreateFunction<string?, string?>(NormalizeFunction, text => text is null ? null : StoryNames.Normalize(text), isDeterministic: true);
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
