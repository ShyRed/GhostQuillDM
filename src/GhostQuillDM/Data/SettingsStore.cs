using System.Globalization;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>Server-wide settings as stored: registration open or closed, and the max players ceiling.</summary>
public sealed record StoredSettings(bool RegistrationOpen, int MaxPlayersCeiling);

/// <summary>
/// The one owner of the key/value <c>settings</c> table. (Registration is also read inside the user-creation transaction,
/// through <see cref="ReadRegistrationOpenAsync"/>, so that check and insert stay atomic.)
/// </summary>
public sealed class SettingsStore(Db db)
{
    private const string RegistrationOpenKey = "registration_open";
    private const string MaxPlayersCeilingKey = "max_players_ceiling";

    /// <summary>The ceiling when an admin has never set one (docs/spec.md §3).</summary>
    public const int DefaultMaxPlayersCeiling = 6;

    public async Task<StoredSettings> GetAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return new StoredSettings(
            await ReadRegistrationOpenAsync(connection, null, ct),
            await ReadIntAsync(connection, MaxPlayersCeilingKey, DefaultMaxPlayersCeiling, ct));
    }

    public async Task<bool> GetRegistrationOpenAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadRegistrationOpenAsync(connection, null, ct);
    }

    public async Task<int> GetMaxPlayersCeilingAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadIntAsync(connection, MaxPlayersCeilingKey, DefaultMaxPlayersCeiling, ct);
    }

    /// <summary>Changes the given settings (null keeps a value) in one transaction and returns the result.</summary>
    public async Task<StoredSettings> UpdateAsync(bool? registrationOpen, int? maxPlayersCeiling, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using (var transaction = connection.BeginTransaction(deferred: false))
        {
            if (registrationOpen is { } open)
            {
                await WriteAsync(connection, transaction, RegistrationOpenKey, open ? "true" : "false", ct);
            }
            if (maxPlayersCeiling is { } ceiling)
            {
                await WriteAsync(connection, transaction, MaxPlayersCeilingKey, ceiling.ToString(CultureInfo.InvariantCulture), ct);
            }
            await transaction.CommitAsync(ct);
        }
        return new StoredSettings(
            await ReadRegistrationOpenAsync(connection, null, ct),
            await ReadIntAsync(connection, MaxPlayersCeilingKey, DefaultMaxPlayersCeiling, ct));
    }

    /// <summary>Registration is open unless an admin closed it.</summary>
    internal static async Task<bool> ReadRegistrationOpenAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT value FROM settings WHERE key = $key", transaction).With("$key", RegistrationOpenKey);
        return await command.ExecuteScalarAsync(ct) is not string value || value == "true";
    }

    private static async Task<int> ReadIntAsync(SqliteConnection connection, string key, int fallback, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT value FROM settings WHERE key = $key").With("$key", key);
        return await command.ExecuteScalarAsync(ct) is string value
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : fallback;
    }

    private static async Task WriteAsync(SqliteConnection connection, SqliteTransaction transaction, string key, string value, CancellationToken ct)
    {
        await using var command = connection.Command(
            "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value", transaction)
            .With("$key", key)
            .With("$value", value);
        await command.ExecuteNonQueryAsync(ct);
    }
}
