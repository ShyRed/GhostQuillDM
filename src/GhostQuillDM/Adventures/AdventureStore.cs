using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Adventures;

/// <summary>Reads and writes adventures, their attribute lists, their players and their join requests.</summary>
public sealed class AdventureStore(Db db)
{
    private const string Columns =
        """
        a.id, a.host_id, u.username, a.state, a.language, a.title, a.premise, a.genre, a.tone, a.lines, a.veils,
        a.provider_id, a.death_mode, a.attribute_min, a.attribute_max, a.max_players, a.invite_code, a.created_at,
        a.max_hp, a.turn_deadline_seconds
        """;

    /// <summary>
    /// Counts the players of adventure <c>a</c>: the users in <c>adventure_players</c>. The host is one only once they have a
    /// character (see AddHostAsPlayerAsync). Used inside guarded statements.
    /// </summary>
    private const string PlayerCount = "(SELECT COUNT(*) FROM adventure_players p WHERE p.adventure_id = a.id)";

    /// <summary>The role of user <c>$user</c> in adventure <c>a</c>, spelled as <see cref="AdventureText.ParseRole"/> reads it.</summary>
    private const string Role =
        """
        CASE WHEN a.host_id = $user THEN 'host'
             WHEN EXISTS (SELECT 1 FROM adventure_players p WHERE p.adventure_id = a.id AND p.user_id = $user) THEN 'player'
             WHEN EXISTS (SELECT 1 FROM join_requests r WHERE r.adventure_id = a.id AND r.user_id = $user) THEN 'requested'
        END
        """;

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
        await transaction.CommitAsync(ct);
        return id;
    }

    /// <summary>
    /// Makes the host one of the players, which counts toward max players. The character builder (#6) calls this when the
    /// host creates their character, inside its own transaction; false means the adventure is full (or the host already
    /// plays). The free-place check runs inside the INSERT.
    /// </summary>
    internal static async Task<bool> AddHostAsPlayerAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var insert = connection.Command(
            $"""
            INSERT OR IGNORE INTO adventure_players (adventure_id, user_id, joined_at)
            SELECT a.id, a.host_id, $now FROM adventures a WHERE a.id = $id AND {PlayerCount} < a.max_players
            """, transaction).With("$id", adventureId).With("$now", Timestamp(now));
        return await insert.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <inheritdoc cref="AddHostAsPlayerAsync(SqliteConnection, SqliteTransaction?, long, DateTimeOffset, CancellationToken)"/>
    public async Task<bool> AddHostAsPlayerAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await AddHostAsPlayerAsync(connection, null, adventureId, now, ct);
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
        await using var command = connection.Command($"SELECT {Role} FROM adventures a WHERE a.id = $id")
            .With("$id", adventureId).With("$user", userId);
        return AdventureText.ParseRole(await command.ExecuteScalarAsync(ct) as string);
    }

    /// <summary>The players, in the order they joined.</summary>
    public async Task<List<Player>> PlayersAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT p.user_id, u.username, p.joined_at
            FROM adventure_players p JOIN users u ON u.id = p.user_id
            WHERE p.adventure_id = $id
            ORDER BY p.joined_at, p.user_id
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var players = new List<Player>();
        while (await reader.ReadAsync(ct))
        {
            players.Add(new Player(reader.GetInt64(0), reader.GetString(1), ParseTime(reader.GetString(2))));
        }
        return players;
    }

    /// <summary>The waiting join requests, oldest first.</summary>
    public async Task<List<JoinRequest>> JoinRequestsAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT r.user_id, u.username, r.requested_at
            FROM join_requests r JOIN users u ON u.id = r.user_id
            WHERE r.adventure_id = $id
            ORDER BY r.requested_at, r.user_id
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var requests = new List<JoinRequest>();
        while (await reader.ReadAsync(ct))
        {
            requests.Add(new JoinRequest(reader.GetInt64(0), reader.GetString(1), ParseTime(reader.GetString(2))));
        }
        return requests;
    }

    /// <summary>Adventures the user hosts, plays in or has a join request for; newest first.</summary>
    public async Task<List<AdventureSummary>> ListForUserAsync(long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT a.id, a.title, a.state, a.language, {Role} AS role, u.username, {PlayerCount}, a.max_players,
                   (SELECT COUNT(*) FROM join_requests r WHERE r.adventure_id = a.id), a.created_at
            FROM adventures a JOIN users u ON u.id = a.host_id
            WHERE role IS NOT NULL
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
                Role: AdventureText.ParseRole(reader.GetString(4)),
                HostName: reader.GetString(5),
                PlayerCount: reader.GetInt32(6),
                MaxPlayers: reader.GetInt32(7),
                JoinRequestCount: reader.GetInt32(8),
                CreatedAt: ParseTime(reader.GetString(9))));
        }
        return list;
    }

    /// <summary>
    /// Every adventure on the server, for admins, most recently active first. The last activity is when the adventure's newest stored feed event
    /// happened (the highest id, from the feed's index), or its creation while it has none.
    /// </summary>
    public async Task<List<AdminAdventureSummary>> ListAllAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT id, title, state, username, players, created_at, COALESCE(last_event_at, created_at) AS last_activity_at, failed_jobs FROM (
                SELECT a.id, a.title, a.state, u.username, {PlayerCount} AS players, a.created_at,
                       (SELECT f.created_at FROM feed_events f WHERE f.adventure_id = a.id ORDER BY f.id DESC LIMIT 1) AS last_event_at,
                       (SELECT COUNT(*) FROM turn_final_jobs j WHERE j.adventure_id = a.id AND j.state = 'failed') AS failed_jobs
                FROM adventures a JOIN users u ON u.id = a.host_id)
            ORDER BY last_activity_at DESC, id DESC
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<AdminAdventureSummary>();
        while (await reader.ReadAsync(ct))
        {
            list.Add(new AdminAdventureSummary(
                Id: reader.GetInt64(0),
                Title: reader.GetString(1),
                State: AdventureText.ParseState(reader.GetString(2)),
                HostName: reader.GetString(3),
                PlayerCount: reader.GetInt32(4),
                CreatedAt: ParseTime(reader.GetString(5)),
                LastActivityAt: ParseTime(reader.GetString(6)),
                FailedJobs: reader.GetInt32(7)));
        }
        return list;
    }

    public enum UpdateResult { Done, NotFound, NotInSetup, UnknownProvider, BelowPlayers }

    /// <summary>
    /// Replaces the settings, only while the adventure is in Setup. Max players may not drop below the current number
    /// of players; both checks run inside the UPDATE, so an approval or a start at the same moment cannot slip past them.
    /// Characters' HP and max HP follow the new max HP.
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
                provider_id = $provider, death_mode = $death, attribute_min = $min, attribute_max = $max, max_players = $players,
                max_hp = $maxHp
            WHERE a.id = $id AND a.state = 'setup' AND {PlayerCount} <= $players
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
            .With("$players", s.MaxPlayers)
            .With("$maxHp", s.MaxHp))
        {
            if (await update.ExecuteNonQueryAsync(ct) == 0)
            {
                await using var state = connection.Command("SELECT state FROM adventures WHERE id = $id", transaction).With("$id", id);
                return await state.ExecuteScalarAsync(ct) switch
                {
                    null => UpdateResult.NotFound,
                    "setup" => UpdateResult.BelowPlayers,
                    _ => UpdateResult.NotInSetup,
                };
            }
        }
        await using (var clear = connection.Command("DELETE FROM adventure_attributes WHERE adventure_id = $id", transaction).With("$id", id))
        {
            await clear.ExecuteNonQueryAsync(ct);
        }
        await InsertAttributesAsync(connection, transaction, id, s.Attributes, ct);
        // Nothing has been played in Setup, so every character still has its starting HP: keep it at the new max HP.
        await using (var hp = connection.Command("UPDATE characters SET hp = $maxHp, max_hp = $maxHp WHERE adventure_id = $id", transaction)
            .With("$id", id).With("$maxHp", s.MaxHp))
        {
            await hp.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return UpdateResult.Done;
    }

    public enum ProviderResult { Done, NotFound, Finished, UnknownProvider }

    /// <summary>
    /// Sets the adventure's provider, in any state but Finished: the one setting the host may change after the start, so an
    /// adventure whose provider an admin deleted can go on (docs/spec.md §3).
    /// </summary>
    public async Task<ProviderResult> SetProviderAsync(long id, long providerId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var provider = connection.Command("SELECT 1 FROM providers WHERE id = $id", transaction).With("$id", providerId))
        {
            if (await provider.ExecuteScalarAsync(ct) is null)
            {
                return ProviderResult.UnknownProvider;
            }
        }
        await using (var update = connection.Command(
            "UPDATE adventures SET provider_id = CASE WHEN state = 'finished' THEN provider_id ELSE $provider END WHERE id = $id RETURNING state",
            transaction).With("$id", id).With("$provider", providerId))
        {
            switch (await update.ExecuteScalarAsync(ct))
            {
                case null:
                    return ProviderResult.NotFound;
                case "finished":
                    return ProviderResult.Finished;
            }
        }
        await transaction.CommitAsync(ct);
        return ProviderResult.Done;
    }

    /// <summary>Replaces the invite code; the old one stops working at once. Not once the adventure is finished (empty string).</summary>
    public async Task<string?> RegenerateInviteCodeAsync(long id, CancellationToken ct = default)
    {
        var code = InviteCodes.New();
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "UPDATE adventures SET invite_code = CASE WHEN state = 'finished' THEN invite_code ELSE $code END WHERE id = $id RETURNING state")
            .With("$id", id).With("$code", code);
        return await command.ExecuteScalarAsync(ct) switch
        {
            null => null,
            "finished" => string.Empty,
            _ => code,
        };
    }

    /// <summary>The id of the adventure with this (normalized) invite code, if any.</summary>
    public async Task<long?> FindIdByInviteCodeAsync(string code, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT id FROM adventures WHERE invite_code = $code").With("$code", code);
        return await command.ExecuteScalarAsync(ct) as long?;
    }

    public enum JoinResult { Requested, AlreadyRequested, AlreadyPlayer, Full, InvalidCode, Finished }

    /// <summary>Creates a join request for adventure <paramref name="adventureId"/>, if this (normalized) invite code is still its code.</summary>
    public async Task<(JoinResult Result, long AdventureId, string Title)> RequestJoinAsync(long adventureId, string code, long userId,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        long id;
        string title;
        bool full, finished;
        AdventureRole role;
        await using (var find = connection.Command(
            $"SELECT a.id, a.title, {PlayerCount} >= a.max_players, {Role}, a.state = 'finished' FROM adventures a WHERE a.id = $id AND a.invite_code = $code",
            transaction)
            .With("$id", adventureId).With("$code", code).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (JoinResult.InvalidCode, 0, string.Empty);
            }
            id = reader.GetInt64(0);
            title = reader.GetString(1);
            full = reader.GetBoolean(2);
            role = AdventureText.ParseRole(reader.GetNullableString(3));
            finished = reader.GetBoolean(4);
        }
        switch (role)
        {
            case AdventureRole.Host or AdventureRole.Player:
                return (JoinResult.AlreadyPlayer, id, title);
            case AdventureRole.Requested:
                return (JoinResult.AlreadyRequested, id, title);
        }
        if (finished)
        {
            // A finished adventure is read-only: nobody joins any more.
            return (JoinResult.Finished, id, title);
        }
        if (full)
        {
            return (JoinResult.Full, id, title);
        }
        await using (var insert = connection.Command(
            "INSERT INTO join_requests (adventure_id, user_id, requested_at) VALUES ($id, $user, $now)", transaction)
            .With("$id", id).With("$user", userId).With("$now", Timestamp(now)))
        {
            await insert.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (JoinResult.Requested, id, title);
    }

    public enum DecideResult { Done, NoRequest, Full }

    /// <summary>
    /// Turns a join request into a player, only while the adventure has room. The free-place check runs inside the
    /// INSERT, and the request is removed in the same write transaction, so two approvals cannot both take the last place.
    /// </summary>
    public async Task<DecideResult> ApproveAsync(long adventureId, long userId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        int added;
        await using (var insert = connection.Command(
            $"""
            INSERT INTO adventure_players (adventure_id, user_id, joined_at)
            SELECT r.adventure_id, r.user_id, $now FROM join_requests r JOIN adventures a ON a.id = r.adventure_id
            WHERE r.adventure_id = $id AND r.user_id = $user AND {PlayerCount} < a.max_players
            """, transaction).With("$id", adventureId).With("$user", userId).With("$now", Timestamp(now)))
        {
            added = await insert.ExecuteNonQueryAsync(ct);
        }
        await using (var delete = connection.Command(
            "DELETE FROM join_requests WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId))
        {
            var removed = await delete.ExecuteNonQueryAsync(ct);
            if (added == 0)
            {
                // Nothing approved: keep the request (if there was one) and report why.
                await transaction.RollbackAsync(ct);
                return removed == 0 ? DecideResult.NoRequest : DecideResult.Full;
            }
        }
        await transaction.CommitAsync(ct);
        return DecideResult.Done;
    }

    /// <summary>Removes a join request; the user may ask again with a valid code.</summary>
    public async Task<bool> RejectAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM join_requests WHERE adventure_id = $id AND user_id = $user")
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

    internal static string Timestamp(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    internal static DateTimeOffset ParseTime(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);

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
            DeathMode: AdventureText.ReadDeathMode(r.GetString(12)),
            Attributes: [],
            AttributeMin: r.GetInt32(13),
            AttributeMax: r.GetInt32(14),
            MaxPlayers: r.GetInt32(15),
            MaxHp: r.GetInt32(18)),
        InviteCode: r.GetString(16),
        CreatedAt: ParseTime(r.GetString(17)),
        TurnDeadline: r.IsDBNull(19) ? null : TimeSpan.FromSeconds(r.GetInt64(19)));
}
