using System.Globalization;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Memory;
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
        if (!isFirst && !await SettingsStore.ReadRegistrationOpenAsync(connection, transaction, ct))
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

    public enum ChangeResult { Done, NotFound, LastAdmin, HostsAdventures }

    /// <summary>
    /// Appended to changes that can take admin rights away: they only apply if another active admin remains.
    /// Evaluated inside the single UPDATE/DELETE statement, so two admins acting at once cannot both succeed.
    /// </summary>
    private const string KeepsAnAdmin =
        " AND (is_admin = 0 OR status <> 'active' OR (SELECT COUNT(*) FROM users WHERE is_admin = 1 AND status = 'active' AND id <> $id) > 0)";

    /// <summary>Unlocks a pending or locked user.</summary>
    public async Task<ChangeResult> ActivateAsync(long id, CancellationToken ct = default) =>
        await ExecuteAsync("UPDATE users SET status = 'active' WHERE id = $id", ct, ("$id", id)) ? ChangeResult.Done : ChangeResult.NotFound;

    /// <summary>Locks a user and ends their sessions.</summary>
    public Task<ChangeResult> LockAsync(long id, CancellationToken ct = default) =>
        GuardedAsync("UPDATE users SET status = 'locked', security_stamp = $stamp WHERE id = $id" + KeepsAnAdmin, id, ct, ("$stamp", NewStamp()));

    public async Task<ChangeResult> SetAdminAsync(long id, bool isAdmin, CancellationToken ct = default) => isAdmin
        ? await ExecuteAsync("UPDATE users SET is_admin = 1 WHERE id = $id", ct, ("$id", id)) ? ChangeResult.Done : ChangeResult.NotFound
        : await GuardedAsync("UPDATE users SET is_admin = 0 WHERE id = $id" + KeepsAnAdmin, id, ct);

    /// <summary>
    /// Appended to deleting a user: refused while they host an adventure that other users take part in (as players or
    /// with a join request), so one click cannot destroy other people's game (docs/spec.md §2). Adventures they host alone
    /// go with them (foreign key cascade).
    /// </summary>
    private const string HostsNoSharedAdventure =
        " AND NOT EXISTS (SELECT 1 FROM adventures a WHERE a.host_id = $id AND ("
        + "EXISTS (SELECT 1 FROM adventure_players p WHERE p.adventure_id = a.id AND p.user_id <> $id)"
        + " OR EXISTS (SELECT 1 FROM join_requests r WHERE r.adventure_id = a.id)))";

    /// <summary>
    /// A user taken out of an adventure by being deleted (#14, ADR-0022): the adventure, their username, and their character there if they had
    /// one (written out, with the unrevealed actions it took along). The rest of leaving happens in the adventure's queue
    /// (<c>AdventureService.DeleteUserAsync</c>).
    /// </summary>
    public sealed record Departure(long AdventureId, string Username, CharacterStore.Detached? Character);

    /// <summary>
    /// Deletes the user, unless that would leave no active admin or they host an adventure others take part in. In the same transaction they
    /// leave every adventure they play in that is not finished, as a player who leaves (#14, ADR-0022): their character there loses its player
    /// and is written out (the host may keep it as an NPC instead, and the DM's next turn is told), and their unrevealed action and rolls are
    /// deleted. In a finished adventure, whose story is over, their character is written out as deleted quietly (#30): no DM turn is told (no
    /// <c>left_round</c>) and no event is added, as migration 0015 did for older rows. Returns the departures of the adventures not finished,
    /// for the rest of leaving to run in each adventure's queue.
    /// </summary>
    public async Task<(ChangeResult Result, IReadOnlyList<Departure> Departures)> DeleteWithDeparturesAsync(long id, CancellationToken ct = default)
    {
        if (await DeleteLeavingAdventuresAsync(id, ct) is { } departures)
        {
            return (ChangeResult.Done, departures);
        }
        if (await FindByIdAsync(id, ct) is null)
        {
            return (ChangeResult.NotFound, []);
        }
        return (await ExecuteScalarExistsAsync("SELECT 1 WHERE 1" + HostsNoSharedAdventure, id, ct) ? ChangeResult.LastAdmin : ChangeResult.HostsAdventures,
            []);
    }

    /// <inheritdoc cref="DeleteWithDeparturesAsync"/>
    public async Task<ChangeResult> DeleteAsync(long id, CancellationToken ct = default) => (await DeleteWithDeparturesAsync(id, ct)).Result;

    private async Task<List<Departure>?> DeleteLeavingAdventuresAsync(long id, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var adventures = new List<(long Id, string Username)>();
        await using (var find = connection.Command(
            """
            SELECT p.adventure_id, u.username FROM adventure_players p JOIN adventures a ON a.id = p.adventure_id JOIN users u ON u.id = p.user_id
            WHERE p.user_id = $id AND a.host_id <> $id AND a.state <> 'finished'
            """, transaction).With("$id", id))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                adventures.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }
        var departures = new List<Departure>();
        foreach (var (adventure, username) in adventures)
        {
            departures.Add(new Departure(adventure, username, await CharacterStore.DetachAsync(connection, transaction, adventure, id,
                CharacterStatuses.WrittenOut, Departures.Deleted, clock.GetUtcNow(), ct)));
        }
        // A finished adventure's story is over: its character is written out as deleted, as migration 0015 did for older rows, without a round
        // whose DM turn is told (no left_round) and without telling anyone.
        await using (var finished = connection.Command(
            """
            UPDATE characters SET user_id = NULL, former_user_id = $id, status = 'written_out', departure = 'deleted', updated_at = $now
            WHERE user_id = $id AND status = 'playing' AND adventure_id IN (SELECT a.id FROM adventures a WHERE a.state = 'finished' AND a.host_id <> $id)
            """, transaction).With("$id", id).With("$now", AdventureStore.Timestamp(clock.GetUtcNow())))
        {
            await finished.ExecuteNonQueryAsync(ct);
        }
        await using var delete = connection.Command("DELETE FROM users WHERE id = $id" + KeepsAnAdmin + HostsNoSharedAdventure, transaction).With("$id", id);
        if (await delete.ExecuteNonQueryAsync(ct) == 0)
        {
            // Refused: the characters stay as they were.
            await transaction.RollbackAsync(ct);
            return null;
        }
        // The adventures the user hosted alone went with the account: their memory index too (#20).
        await MemoryIndex.DropOrphansAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
        return departures;
    }

    private async Task<bool> ExecuteScalarExistsAsync(string sql, long id, CancellationToken ct)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(sql).With("$id", id);
        return await command.ExecuteScalarAsync(ct) is not null;
    }

    private async Task<ChangeResult> GuardedAsync(string sql, long id, CancellationToken ct, params (string Name, object? Value)[] extra)
    {
        if (await ExecuteAsync(sql, ct, [("$id", id), .. extra]))
        {
            return ChangeResult.Done;
        }
        return await FindByIdAsync(id, ct) is null ? ChangeResult.NotFound : ChangeResult.LastAdmin;
    }

    public Task<bool> SetLanguageAsync(long id, string language, CancellationToken ct = default) =>
        ExecuteAsync("UPDATE users SET ui_language = $lang WHERE id = $id", ct, ("$id", id), ("$lang", language));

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
