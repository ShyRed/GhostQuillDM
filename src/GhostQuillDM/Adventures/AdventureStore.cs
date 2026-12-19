using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Adventures;

/// <summary>Reads and writes adventures, their attribute lists and their members (players and join requests).</summary>
public sealed class AdventureStore(Db db)
{
    private const string Columns =
        """
        a.id, a.host_id, u.username, a.state, a.language, a.title, a.premise, a.genre, a.tone, a.lines, a.veils,
        a.provider_id, a.death_mode, a.attribute_min, a.attribute_max, a.max_players, a.invite_code, a.created_at
        """;

    /// <summary>Counts an adventure's players (the host included); used inside guarded statements.</summary>
    private const string PlayerCount =
        "(SELECT COUNT(*) FROM adventure_members m WHERE m.adventure_id = a.id AND m.status = 'player')";

    public async Task<long> CreateAsync(long hostId, string title, string language, int maxPlayers, IReadOnlyList<string> attributes,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        long id;
        // Codes come from 31^8 (~8.5e11) values; a collision fails the UNIQUE constraint rather than sharing a code.
        await using (var insert = connection.Command(
            """
            INSERT INTO adventures (host_id, title, language, max_players, invite_code, created_at)
            VALUES ($host, $title, $language, $max, $code, $now)
            RETURNING id
            """, transaction)
            .With("$host", hostId)
            .With("$title", title)
            .With("$language", language)
            .With("$max", maxPlayers)
            .With("$code", InviteCodes.New())
            .With("$now", Timestamp(now)))
        {
            id = (long)(await insert.ExecuteScalarAsync(ct))!;
        }
        await InsertAttributesAsync(connection, transaction, id, attributes, ct);
        await using (var member = connection.Command(
            "INSERT INTO adventure_members (adventure_id, user_id, status, requested_at) VALUES ($id, $user, 'player', $now)", transaction)
            .With("$id", id)
            .With("$user", hostId)
            .With("$now", Timestamp(now)))
        {
            await member.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return id;
    }

    public async Task<Adventure?> GetAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        Adventure? adventure;
        await using (var command = connection.Command($"SELECT {Columns} FROM adventures a JOIN users u ON u.id = a.host_id WHERE a.id = $id")
            .With("$id", id))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            adventure = Read(reader);
        }
        var attributes = new List<string>();
        await using (var command = connection.Command("SELECT name FROM adventure_attributes WHERE adventure_id = $id ORDER BY position")
            .With("$id", id))
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                attributes.Add(reader.GetString(0));
            }
        }
        return adventure with { Settings = adventure.Settings with { Attributes = attributes } };
    }

    public async Task<AdventureRole> RoleAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT CASE WHEN a.host_id = $user THEN 'host' ELSE m.status END
            FROM adventures a LEFT JOIN adventure_members m ON m.adventure_id = a.id AND m.user_id = $user
            WHERE a.id = $id
            """).With("$id", adventureId).With("$user", userId);
        return await command.ExecuteScalarAsync(ct) switch
        {
            "host" => AdventureRole.Host,
            "player" => AdventureRole.Player,
            "pending" => AdventureRole.Pending,
            _ => AdventureRole.None,
        };
    }

    /// <summary>Players and join requests, oldest first.</summary>
    public async Task<List<Member>> MembersAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT m.user_id, u.username, m.status, m.requested_at
            FROM adventure_members m JOIN users u ON u.id = m.user_id
            WHERE m.adventure_id = $id
            ORDER BY m.requested_at, m.user_id
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var members = new List<Member>();
        while (await reader.ReadAsync(ct))
        {
            members.Add(new Member(reader.GetInt64(0), reader.GetString(1), reader.GetString(2) == "pending", ParseTime(reader.GetString(3))));
        }
        return members;
    }

    /// <summary>Adventures the user hosts, plays in, or has asked to join; newest first.</summary>
    public async Task<List<AdventureSummary>> ListForUserAsync(long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT a.id, a.title, a.state, a.language,
                   CASE WHEN a.host_id = $user THEN 'host' ELSE me.status END,
                   u.username, {PlayerCount}, a.max_players,
                   (SELECT COUNT(*) FROM adventure_members p WHERE p.adventure_id = a.id AND p.status = 'pending'),
                   a.created_at
            FROM adventures a
            JOIN adventure_members me ON me.adventure_id = a.id AND me.user_id = $user
            JOIN users u ON u.id = a.host_id
            ORDER BY a.created_at DESC, a.id DESC
            """).With("$user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<AdventureSummary>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new AdventureSummary(
                Id: reader.GetInt64(0),
                Title: reader.GetString(1),
                State: AdventureText.ParseState(reader.GetString(2)),
                Language: reader.GetString(3),
                Role: reader.GetString(4) switch { "host" => AdventureRole.Host, "player" => AdventureRole.Player, _ => AdventureRole.Pending },
                HostName: reader.GetString(5),
                PlayerCount: reader.GetInt32(6),
                MaxPlayers: reader.GetInt32(7),
                PendingRequests: reader.GetInt32(8),
                CreatedAt: ParseTime(reader.GetString(9))));
        }
        return list;
    }

    /// <summary>Every adventure on the server, for admins.</summary>
    public async Task<List<AdventureSummary>> ListAllAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT a.id, a.title, a.state, a.language, u.username, {PlayerCount}, a.max_players, a.created_at
            FROM adventures a JOIN users u ON u.id = a.host_id
            ORDER BY a.created_at DESC, a.id DESC
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<AdventureSummary>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new AdventureSummary(
                Id: reader.GetInt64(0),
                Title: reader.GetString(1),
                State: AdventureText.ParseState(reader.GetString(2)),
                Language: reader.GetString(3),
                Role: AdventureRole.None,
                HostName: reader.GetString(4),
                PlayerCount: reader.GetInt32(5),
                MaxPlayers: reader.GetInt32(6),
                PendingRequests: 0,
                CreatedAt: ParseTime(reader.GetString(7))));
        }
        return list;
    }

    public enum UpdateResult { Done, NotFound, UnknownProvider, BelowPlayers }

    /// <summary>
    /// Replaces the settings. Max players may not drop below the current number of players; the check runs inside the
    /// UPDATE, so a join approved at the same moment cannot slip past it.
    /// </summary>
    public async Task<UpdateResult> UpdateSettingsAsync(long id, AdventureSettings s, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (s.ProviderId is { } providerId)
        {
            await using var provider = connection.Command("SELECT 1 FROM providers WHERE id = $id", transaction).With("$id", providerId);
            if (await provider.ExecuteScalarAsync(ct) is null)
            {
                return UpdateResult.UnknownProvider;
            }
        }
        await using (var update = connection.Command(
            $"""
            UPDATE adventures AS a SET title = $title, premise = $premise, genre = $genre, tone = $tone, lines = $lines, veils = $veils,
                provider_id = $provider, death_mode = $death, attribute_min = $min, attribute_max = $max, max_players = $players
            WHERE a.id = $id AND {PlayerCount} <= $players
            """, transaction)
            .With("$id", id)
            .With("$title", s.Title)
            .With("$premise", s.Premise)
            .With("$genre", s.Genre)
            .With("$tone", s.Tone)
            .With("$lines", s.Lines)
            .With("$veils", s.Veils)
            .With("$provider", s.ProviderId)
            .With("$death", s.DeathMode.ToDb())
            .With("$min", s.AttributeMin)
            .With("$max", s.AttributeMax)
            .With("$players", s.MaxPlayers))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                await using var exists = connection.Command("SELECT 1 FROM adventures WHERE id = $id", transaction).With("$id", id);
                return await exists.ExecuteScalarAsync(ct) is null ? UpdateResult.NotFound : UpdateResult.BelowPlayers;
            }
        }
        await using (var clear = connection.Command("DELETE FROM adventure_attributes WHERE adventure_id = $id", transaction).With("$id", id))
        {
            await clear.ExecuteNonQueryAsync(ct);
        }
        await InsertAttributesAsync(connection, transaction, id, s.Attributes, ct);
        await transaction.CommitAsync(ct);
        return UpdateResult.Done;
    }

    /// <summary>Replaces the invite code; the old one stops working at once.</summary>
    public async Task<string?> RegenerateInviteCodeAsync(long id, CancellationToken ct = default)
    {
        var code = InviteCodes.New();
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("UPDATE adventures SET invite_code = $code WHERE id = $id")
            .With("$id", id).With("$code", code);
        return await command.ExecuteNonQueryAsync(ct) > 0 ? code : null;
    }

    public enum JoinResult { Requested, AlreadyPending, AlreadyJoined, Full, InvalidCode }

    /// <summary>Asks to join the adventure with this (normalized) invite code.</summary>
    public async Task<(JoinResult Result, long AdventureId, string Title)> RequestJoinAsync(string code, long userId, DateTimeOffset now,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        long id;
        string title;
        bool full;
        string? status;
        await using (var find = connection.Command(
            $"""
            SELECT a.id, a.title, {PlayerCount} >= a.max_players,
                   (SELECT m.status FROM adventure_members m WHERE m.adventure_id = a.id AND m.user_id = $user)
            FROM adventures a WHERE a.invite_code = $code
            """, transaction).With("$code", code).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (JoinResult.InvalidCode, 0, string.Empty);
            }
            id = reader.GetInt64(0);
            title = reader.GetString(1);
            full = reader.GetBoolean(2);
            status = reader.GetNullableString(3);
        }
        switch (status)
        {
            case "player":
                return (JoinResult.AlreadyJoined, id, title);
            case "pending":
                return (JoinResult.AlreadyPending, id, title);
        }
        if (full)
        {
            return (JoinResult.Full, id, title);
        }
        await using (var insert = connection.Command(
            "INSERT INTO adventure_members (adventure_id, user_id, status, requested_at) VALUES ($id, $user, 'pending', $now)", transaction)
            .With("$id", id).With("$user", userId).With("$now", Timestamp(now)))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (JoinResult.Requested, id, title);
    }

    public enum DecideResult { Done, NoRequest, Full }

    /// <summary>Turns a join request into a player, only while a seat is free (checked inside the UPDATE).</summary>
    public async Task<DecideResult> ApproveAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            UPDATE adventure_members SET status = 'player'
            WHERE adventure_id = $id AND user_id = $user AND status = 'pending'
              AND (SELECT {PlayerCount} < a.max_players FROM adventures a WHERE a.id = $id)
            """).With("$id", adventureId).With("$user", userId);
        if (await command.ExecuteNonQueryAsync(ct) > 0)
        {
            return DecideResult.Done;
        }
        await using var pending = connection.Command(
            "SELECT 1 FROM adventure_members WHERE adventure_id = $id AND user_id = $user AND status = 'pending'")
            .With("$id", adventureId).With("$user", userId);
        return await pending.ExecuteScalarAsync(ct) is null ? DecideResult.NoRequest : DecideResult.Full;
    }

    /// <summary>Removes a join request; the user may ask again with a valid code.</summary>
    public async Task<bool> RejectAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "DELETE FROM adventure_members WHERE adventure_id = $id AND user_id = $user AND status = 'pending'")
            .With("$id", adventureId).With("$user", userId);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Deletes the adventure with everything in it.</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM adventures WHERE id = $id").With("$id", id);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task InsertAttributesAsync(SqliteConnection connection, SqliteTransaction transaction, long id,
        IReadOnlyList<string> attributes, CancellationToken ct)
    {
        for (var i = 0; i < attributes.Count; i++)
        {
            await using var insert = connection.Command(
                "INSERT INTO adventure_attributes (adventure_id, position, name) VALUES ($id, $position, $name)", transaction)
                .With("$id", id).With("$position", i).With("$name", attributes[i]);
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    private static string Timestamp(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

    private static Adventure Read(SqliteDataReader r) => new(
        Id: r.GetInt64(0),
        HostId: r.GetInt64(1),
        HostName: r.GetString(2),
        State: AdventureText.ParseState(r.GetString(3)),
        Language: r.GetString(4),
        Settings: new AdventureSettings(
            Title: r.GetString(5),
            Premise: r.GetString(6),
            Genre: r.GetString(7),
            Tone: r.GetString(8),
            Lines: r.GetString(9),
            Veils: r.GetString(10),
            ProviderId: r.IsDBNull(11) ? null : r.GetInt64(11),
            DeathMode: r.GetString(12) == "deadly" ? DeathMode.Deadly : DeathMode.Heroic,
            Attributes: [],
            AttributeMin: r.GetInt32(13),
            AttributeMax: r.GetInt32(14),
            MaxPlayers: r.GetInt32(15)),
        InviteCode: r.GetString(16),
        CreatedAt: ParseTime(r.GetString(17)));
}
