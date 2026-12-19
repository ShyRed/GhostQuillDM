using System.Globalization;

namespace GhostQuillDM.Data;

/// <summary>Server-wide settings in the key/value <c>settings</c> table.</summary>
public sealed class SettingsStore(Db db)
{
    public const string MaxPlayersCeiling = "max_players_ceiling";

    public async Task<int> GetIntAsync(string key, int fallback, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT value FROM settings WHERE key = $key").With("$key", key);
        return await command.ExecuteScalarAsync(ct) is string value
            && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : fallback;
    }

    public async Task SetIntAsync(string key, int value, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO UPDATE SET value = excluded.value")
            .With("$key", key)
            .With("$value", value.ToString(CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(ct);
    }
}
