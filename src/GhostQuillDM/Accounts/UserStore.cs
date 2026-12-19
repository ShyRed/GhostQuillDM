using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Accounts;

/// <summary>Reads and writes users and server settings.</summary>
public sealed class UserStore(Db db, TimeProvider clock)
{
    private const string Columns =
        "id, username, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at";

    /// <summary>Upper-cased invariant form used for case-insensitive username uniqueness.</summary>
    public static string Key(string username) => username.Trim().ToUpperInvariant();

    public static string NewStamp() => Guid.NewGuid().ToString("N");

    public async Task<AppUser?> FindByIdAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {Columns} FROM users WHERE id = $id").With("$id", id);
        return await ReadSingleAsync(command, ct);
    }

    public async Task<AppUser?> FindByUsernameAsync(string username, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {Columns} FROM users WHERE username_key = $key")
            .With("$key", Key(username));
        return await ReadSingleAsync(command, ct);
    }

    public async Task<List<AppUser>> ListAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command($"SELECT {Columns} FROM users ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var users = new List<AppUser>();
        while (await reader.ReadAsync(ct))
        {
            users.Add(Read(reader));
        }
        return users;
    }

    public async Task<long> CountAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT COUNT(*) FROM users");
        return (long)(await command.ExecuteScalarAsync(ct))!;
    }

    public enum CreateResult { Created, UsernameTaken, RegistrationClosed }

    /// <summary>
    /// Creates a user atomically. The very first user becomes an active admin;
    /// everyone else starts pending, and only while registration is open.
    /// </summary>
    public async Task<(CreateResult Result, AppUser? User)> CreateAsync(string username, string passwordHash, string uiLanguage, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);

        long count;
        await using (var countCommand = connection.Command("SELECT COUNT(*) FROM users", transaction))
        {
            count = (long)(await countCommand.ExecuteScalarAsync(ct))!;
        }

        var isFirst = count == 0;
        if (!isFirst && !await GetRegistrationOpenAsync(connection, transaction, ct))
        {
            return (CreateResult.RegistrationClosed, null);
        }

        await using (var exists = connection.Command("SELECT 1 FROM users WHERE username_key = $key", transaction)
            .With("$key", Key(username)))
        {
            if (await exists.ExecuteScalarAsync(ct) is not null)
            {
                return (CreateResult.UsernameTaken, null);
            }
        }

        var user = new AppUser(
            Id: 0,
            Username: username.Trim(),
            PasswordHash: passwordHash,
            IsAdmin: isFirst,
            Status: isFirst ? UserStatus.Active : UserStatus.Pending,
            MustChangePassword: false,
            UiLanguage: uiLanguage,
            SecurityStamp: NewStamp(),
            CreatedAt: clock.GetUtcNow());

        await using (var insert = connection.Command(
            """
            INSERT INTO users (username, username_key, password_hash, is_admin, status, must_change_password, ui_language, security_stamp, created_at)
            VALUES ($username, $key, $hash, $admin, $status, 0, $lang, $stamp, $created)
            RETURNING id
            """, transaction)
            .With("$username", user.Username)
            .With("$key", Key(user.Username))
            .With("$hash", user.PasswordHash)
            .With("$admin", user.IsAdmin)
            .With("$status", user.Status.ToDb())
            .With("$lang", user.UiLanguage)
            .With("$stamp", user.SecurityStamp)
            .With("$created", user.CreatedAt.ToString("O", CultureInfo.InvariantCulture)))
        {
            var id = (long)(await insert.ExecuteScalarAsync(ct))!;
            user = user with { Id = id };
        }

        await transaction.CommitAsync(ct);
        return (CreateResult.Created, user);
    }

    public Task UpdatePasswordAsync(long id, string passwordHash, bool mustChange, bool newStamp, CancellationToken ct = default) =>
        ExecuteAsync(
            newStamp
                ? "UPDATE users SET password_hash = $hash, must_change_password = $must, security_stamp = $stamp WHERE id = $id"
                : "UPDATE users SET password_hash = $hash, must_change_password = $must WHERE id = $id",
            ct, ("$id", id), ("$hash", passwordHash), ("$must", mustChange), ("$stamp", NewStamp()));

    public Task<bool> SetStatusAsync(long id, UserStatus status, CancellationToken ct = default) =>
        ExecuteAsync(
            status == UserStatus.Locked
                ? "UPDATE users SET status = $status, security_stamp = $stamp WHERE id = $id"
                : "UPDATE users SET status = $status WHERE id = $id",
            ct, ("$id", id), ("$status", status.ToDb()), ("$stamp", NewStamp()));

    public Task<bool> SetAdminAsync(long id, bool isAdmin, CancellationToken ct = default) =>
        ExecuteAsync("UPDATE users SET is_admin = $admin WHERE id = $id", ct, ("$id", id), ("$admin", isAdmin));

    public Task<bool> SetLanguageAsync(long id, string language, CancellationToken ct = default) =>
        ExecuteAsync("UPDATE users SET ui_language = $lang WHERE id = $id", ct, ("$id", id), ("$lang", language));

    public Task<bool> DeleteAsync(long id, CancellationToken ct = default) =>
        ExecuteAsync("DELETE FROM users WHERE id = $id", ct, ("$id", id));

    public async Task<bool> GetRegistrationOpenAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await GetRegistrationOpenAsync(connection, null, ct);
    }

    public Task SetRegistrationOpenAsync(bool open, CancellationToken ct = default) =>
        ExecuteAsync(
            "INSERT INTO settings (key, value) VALUES ('registration_open', $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
            ct, ("$v", open ? "true" : "false"));

    private static async Task<bool> GetRegistrationOpenAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT value FROM settings WHERE key = 'registration_open'", transaction);
        return await command.ExecuteScalarAsync(ct) is not string value || value == "true";
    }

    private async Task<bool> ExecuteAsync(string sql, CancellationToken ct, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(sql);
        foreach (var (name, value) in parameters)
        {
            if (sql.Contains(name, StringComparison.Ordinal))
            {
                command.With(name, value);
            }
        }
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task<AppUser?> ReadSingleAsync(SqliteCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    private static AppUser Read(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        Username: r.GetString(1),
        PasswordHash: r.GetString(2),
        IsAdmin: r.GetBoolean(3),
        Status: UserStatusText.Parse(r.GetString(4)),
        MustChangePassword: r.GetBoolean(5),
        UiLanguage: r.GetString(6),
        SecurityStamp: r.GetString(7),
        CreatedAt: DateTimeOffset.Parse(r.GetString(8), CultureInfo.InvariantCulture));
}
