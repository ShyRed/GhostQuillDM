using System.Globalization;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>
/// Server-wide settings as stored (docs/spec.md §2): registration open or closed, the max players ceiling, the safety cap on an action's
/// length, how many days the call log keeps its entries, and after how many rounds a chapter closes at the latest.
/// </summary>
public sealed record StoredSettings(bool RegistrationOpen, int MaxPlayersCeiling, int ActionMaxLength, int CallLogRetentionDays, int ChapterFallbackRounds);

/// <summary>A change to the server settings: a null field keeps its value.</summary>
public sealed record SettingsChange(
    bool? RegistrationOpen = null,
    int? MaxPlayersCeiling = null,
    int? ActionMaxLength = null,
    int? CallLogRetentionDays = null,
    int? ChapterFallbackRounds = null);

/// <summary>The error codes of a refused settings change, one per setting.</summary>
public static class SettingsErrors
{
    /// <summary>The max players ceiling lies outside 1–20.</summary>
    public const string InvalidMaxPlayersCeiling = "invalid_max_players_ceiling";

    /// <summary>The action cap lies outside 1,000–100,000 characters.</summary>
    public const string InvalidActionMaxLength = "invalid_action_max_length";

    /// <summary>The call log's retention lies outside 1–365 days.</summary>
    public const string InvalidCallLogRetention = "invalid_call_log_retention";

    /// <summary>The chapter fallback lies outside 2–100 rounds.</summary>
    public const string InvalidChapterFallbackRounds = "invalid_chapter_fallback_rounds";
}

/// <summary>
/// The one owner of the server settings and of the key/value <c>settings</c> table: their defaults, the ranges an admin may set them within,
/// and their storage. (Registration is also read inside the user-creation transaction, through <see cref="ReadRegistrationOpenAsync"/>, so
/// that check and insert stay atomic.)
/// </summary>
public sealed class SettingsStore(Db db)
{
    private const string RegistrationOpenKey = "registration_open";
    private const string MaxPlayersCeilingKey = "max_players_ceiling";
    private const string ActionMaxLengthKey = "action_max_length";
    private const string CallLogRetentionKey = "call_log_retention_days";
    private const string ChapterFallbackRoundsKey = "chapter_fallback_rounds";

    /// <summary>The ceiling when an admin has never set one, and the range an admin may set it within (docs/spec.md §3).</summary>
    public const int DefaultMaxPlayersCeiling = 6;
    public const int MaxPlayersCeilingMin = 1;
    public const int MaxPlayersCeilingLimit = 20;

    /// <summary>The safety cap on an action's length when an admin has never set one, and its range (docs/spec.md §5).</summary>
    public const int DefaultActionMaxLength = 20_000;
    public const int ActionMaxLengthMin = 1_000;
    public const int ActionMaxLengthLimit = 100_000;

    /// <summary>How many days the call log keeps an entry when an admin has never said, and the range in days (docs/spec.md §7).</summary>
    public const int DefaultCallLogRetentionDays = 30;
    public const int CallLogRetentionMin = 1;
    public const int CallLogRetentionLimit = 365;

    /// <summary>
    /// After how many rounds a chapter closes when nothing else closed it (docs/spec.md §6, chapters), when an admin has never said, and the
    /// range an admin may set it within.
    /// </summary>
    public const int DefaultChapterFallbackRounds = 10;
    public const int ChapterFallbackRoundsMin = 2;
    public const int ChapterFallbackRoundsLimit = 100;

    public static bool IsValidMaxPlayersCeiling(int ceiling) => ceiling is >= MaxPlayersCeilingMin and <= MaxPlayersCeilingLimit;

    public static bool IsValidActionMaxLength(int length) => length is >= ActionMaxLengthMin and <= ActionMaxLengthLimit;

    public static bool IsValidCallLogRetention(int days) => days is >= CallLogRetentionMin and <= CallLogRetentionLimit;

    public static bool IsValidChapterFallbackRounds(int rounds) => rounds is >= ChapterFallbackRoundsMin and <= ChapterFallbackRoundsLimit;

    /// <summary>The error code of the first setting of <paramref name="change"/> outside its range (<see cref="SettingsErrors"/>), or null.</summary>
    public static string? Validate(SettingsChange change) => change switch
    {
        { MaxPlayersCeiling: { } ceiling } when !IsValidMaxPlayersCeiling(ceiling) => SettingsErrors.InvalidMaxPlayersCeiling,
        { ActionMaxLength: { } length } when !IsValidActionMaxLength(length) => SettingsErrors.InvalidActionMaxLength,
        { CallLogRetentionDays: { } days } when !IsValidCallLogRetention(days) => SettingsErrors.InvalidCallLogRetention,
        { ChapterFallbackRounds: { } rounds } when !IsValidChapterFallbackRounds(rounds) => SettingsErrors.InvalidChapterFallbackRounds,
        _ => null,
    };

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

    /// <summary>After how many rounds a chapter closes at the latest (for #21's chapters).</summary>
    public async Task<int> GetChapterFallbackRoundsAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await ReadIntAsync(connection, ChapterFallbackRoundsKey, DefaultChapterFallbackRounds, ct);
    }

    /// <summary>
    /// Changes the given settings in one transaction and returns the result. The caller validates the change first
    /// (<see cref="Validate"/>).
    /// </summary>
    public async Task<StoredSettings> UpdateAsync(SettingsChange change, CancellationToken ct = default)
    {
        var writes = new (string Key, string? Value)[]
        {
            (RegistrationOpenKey, change.RegistrationOpen is { } open ? (open ? "true" : "false") : null),
            (MaxPlayersCeilingKey, Text(change.MaxPlayersCeiling)),
            (ActionMaxLengthKey, Text(change.ActionMaxLength)),
            (CallLogRetentionKey, Text(change.CallLogRetentionDays)),
            (ChapterFallbackRoundsKey, Text(change.ChapterFallbackRounds)),
        };
        await using var connection = await db.OpenAsync(ct);
        await using (var transaction = connection.BeginTransaction(deferred: false))
        {
            foreach (var (key, value) in writes.Where(w => w.Value is not null))
            {
                await WriteAsync(connection, transaction, key, value!, ct);
            }
            await transaction.CommitAsync(ct);
        }
        return await ReadAllAsync(connection, ct);
    }

    private static string? Text(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static async Task<StoredSettings> ReadAllAsync(SqliteConnection connection, CancellationToken ct) => new(
        await ReadRegistrationOpenAsync(connection, null, ct),
        await ReadIntAsync(connection, MaxPlayersCeilingKey, DefaultMaxPlayersCeiling, ct),
        await ReadIntAsync(connection, ActionMaxLengthKey, DefaultActionMaxLength, ct),
        await ReadIntAsync(connection, CallLogRetentionKey, DefaultCallLogRetentionDays, ct),
        await ReadIntAsync(connection, ChapterFallbackRoundsKey, DefaultChapterFallbackRounds, ct));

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
