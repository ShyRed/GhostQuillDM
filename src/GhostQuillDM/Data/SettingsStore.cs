using System.Globalization;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>
/// Server-wide settings as stored: registration open or closed, the max players ceiling, the safety cap on an action's length, and how
/// many days the call log keeps its entries.
/// </summary>
public sealed record StoredSettings(bool RegistrationOpen, int MaxPlayersCeiling, int ActionMaxLength, int CallLogRetentionDays);

/// <summary>
/// The one owner of the key/value <c>settings</c> table. (Registration is also read inside the user-creation transaction,
/// through <see cref="ReadRegistrationOpenAsync"/>, so that check and insert stay atomic.)
/// </summary>
public sealed class SettingsStore(Db db)
{
    private const string RegistrationOpenKey = "registration_open";
    private const string MaxPlayersCeilingKey = "max_players_ceiling";
    private const string ActionMaxLengthKey = "action_max_length";
    private const string CallLogRetentionKey = "call_log_retention_days";

    /// <summary>The ceiling when an admin has never set one (docs/spec.md §3).</summary>
    public const int DefaultMaxPlayersCeiling = 6;

    /// <summary>The safety cap on an action's length when an admin has never set one (docs/spec.md §5).</summary>
    public const int DefaultActionMaxLength = 20_000;

    /// <summary>The range an admin may set the action cap within.</summary>
    public const int ActionMaxLengthMin = 1_000;
    public const int ActionMaxLengthLimit = 100_000;

    public static bool IsValidActionMaxLength(int length) => length is >= ActionMaxLengthMin and <= ActionMaxLengthLimit;

    /// <summary>How many days the call log keeps an entry when an admin has never said (docs/spec.md §7).</summary>
    public const int DefaultCallLogRetentionDays = 30;

    /// <summary>The range an admin may set the call log's retention within, in days.</summary>
    public const int CallLogRetentionMin = 1;
    public const int CallLogRetentionLimit = 365;

    public static bool IsValidCallLogRetention(int days) => days is >= CallLogRetentionMin and <= CallLogRetentionLimit;

    public async Task<StoredSettings> GetAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadAllAsync(connection, ct);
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

    /// <summary>The longest action a player may submit.</summary>
    public async Task<int> GetActionMaxLengthAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadIntAsync(connection, ActionMaxLengthKey, DefaultActionMaxLength, ct);
    }

    /// <summary>How many days the call log keeps an entry before it is pruned.</summary>
    public async Task<int> GetCallLogRetentionDaysAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadIntAsync(connection, CallLogRetentionKey, DefaultCallLogRetentionDays, ct);
    }

    /// <summary>Changes the given settings (null keeps a value) in one transaction and returns the result.</summary>
    public async Task<StoredSettings> UpdateAsync(bool? registrationOpen, int? maxPlayersCeiling, int? actionMaxLength = null,
        int? callLogRetentionDays = null, CancellationToken ct = default)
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
            if (actionMaxLength is { } length)
            {
                await WriteAsync(connection, transaction, ActionMaxLengthKey, length.ToString(CultureInfo.InvariantCulture), ct);
            }
            if (callLogRetentionDays is { } days)
            {
                await WriteAsync(connection, transaction, CallLogRetentionKey, days.ToString(CultureInfo.InvariantCulture), ct);
            }
            await transaction.CommitAsync(ct);
        }
        return await ReadAllAsync(connection, ct);
    }

    private static async Task<StoredSettings> ReadAllAsync(SqliteConnection connection, CancellationToken ct) => new(
        await ReadRegistrationOpenAsync(connection, null, ct),
        await ReadIntAsync(connection, MaxPlayersCeilingKey, DefaultMaxPlayersCeiling, ct),
        await ReadIntAsync(connection, ActionMaxLengthKey, DefaultActionMaxLength, ct),
        await ReadIntAsync(connection, CallLogRetentionKey, DefaultCallLogRetentionDays, ct));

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
