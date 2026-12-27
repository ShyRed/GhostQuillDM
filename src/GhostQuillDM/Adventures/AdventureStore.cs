using System.Globalization;
using System.Text.Json;
using GhostQuillDM.Accounts;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using GhostQuillDM.Memory;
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

    /// <summary>
    /// Stores a new adventure. Its provider is the one of the host's newest adventure that has one (deleting a provider unsets it), else the
    /// server's only provider; otherwise it stays unchosen.
    /// </summary>
    public async Task<long> CreateAsync(long hostId, string title, string language, int maxPlayers, IReadOnlyList<string> attributes,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        long id;
        // Codes come from 31^8 (~8.5e11) values; a collision fails the UNIQUE constraint rather than sharing a code.
        await using (var insert = connection.Command(
            """
            INSERT INTO adventures (host_id, title, language, max_players, invite_code, created_at, provider_id)
            VALUES ($host, $title, $language, $max, $code, $now, COALESCE(
                (SELECT provider_id FROM adventures WHERE host_id = $host AND provider_id IS NOT NULL ORDER BY id DESC LIMIT 1),
                (SELECT MIN(id) FROM providers HAVING COUNT(*) = 1)))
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
        return await RoleAsync(connection, null, adventureId, userId, ct);
    }

    /// <summary>The user's role as the caller's transaction sees it, for a read that must not answer with anything newer than the role.</summary>
    internal static async Task<AdventureRole> RoleAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId, long userId,
        CancellationToken ct)
    {
        await using var command = connection.Command($"SELECT {Role} FROM adventures a WHERE a.id = $id", transaction)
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

    /// <summary>
    /// Adventures the user hosts, plays in or has a join request for, newest first, each with what the list says about its newest round
    /// (<see cref="AdventureAttention"/>, #28). One query, however long the list: the newest round (<c>cur</c>), the newest DM turn the DM wrote
    /// (<c>td</c>, its round <c>tr</c>) and everything about them are found by index per adventure, never by walking the rounds.
    /// </summary>
    public async Task<List<AdventureSummary>> ListForUserAsync(long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            $"""
            SELECT a.id, a.title, a.state, a.language, {Role} AS role, u.username, {PlayerCount}, a.max_players,
                   (SELECT COUNT(*) FROM join_requests r WHERE r.adventure_id = a.id), a.created_at,
                   (SELECT d.status FROM dm_turns d WHERE d.round_id = cur.id ORDER BY d.attempt DESC LIMIT 1),
                   EXISTS (SELECT 1 FROM rounds p JOIN dm_turns pd ON pd.round_id = p.id
                           WHERE p.adventure_id = a.id AND p.number = cur.number - 1 AND pd.status = 'pending'),
                   EXISTS (SELECT 1 FROM characters c WHERE c.adventure_id = a.id AND c.user_id = $user AND c.dead = 0 AND c.hp > 0
                             AND NOT EXISTS (SELECT 1 FROM actions x WHERE x.round_id = cur.id AND x.character_id = c.id)),
                   cur.deadline_passed_at IS NOT NULL AND a.turn_deadline_seconds IS NOT NULL
                     AND NOT EXISTS (SELECT 1 FROM actions x WHERE x.round_id = cur.id AND x.kind = 'action'),
                   tr.number, td.attempt, td.id IS NOT NULL AND tr.final_dm_turn_id IS NULL, cur.id,
                   (SELECT MAX(r.requested_at) FROM join_requests r WHERE r.adventure_id = a.id),
                   EXISTS (SELECT 1 FROM characters c WHERE c.adventure_id = a.id AND c.user_id = $user),
                   CASE WHEN a.host_id = $user THEN
                     (SELECT GROUP_CONCAT(p.user_id || ':' || COALESCE(c.id, ''))
                      FROM adventure_players p LEFT JOIN characters c ON c.adventure_id = p.adventure_id AND c.user_id = p.user_id
                      WHERE p.adventure_id = a.id) END
            FROM adventures a JOIN users u ON u.id = a.host_id
            LEFT JOIN rounds cur ON cur.id = (SELECT n.id FROM rounds n WHERE n.adventure_id = a.id ORDER BY n.number DESC LIMIT 1)
            LEFT JOIN dm_turns td ON td.id = (SELECT d.id FROM rounds r JOIN dm_turns d ON d.round_id = r.id
                                              WHERE r.adventure_id = a.id AND d.status = 'done' AND d.kind <> 'edited'
                                              ORDER BY r.number DESC, d.attempt DESC LIMIT 1)
            LEFT JOIN rounds tr ON tr.id = td.round_id
            WHERE role IS NOT NULL
            ORDER BY a.created_at DESC, a.id DESC
            """).With("$user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var list = new List<AdventureSummary>();
        while (await reader.ReadAsync(ct))
        {
            var state = AdventureText.ParseState(reader.GetString(2));
            list.Add(new AdventureSummary(
                Id: reader.GetInt64(0),
                Title: reader.GetString(1),
                State: state,
                Language: reader.GetString(3),
                Role: AdventureText.ParseRole(reader.GetString(4)),
                HostName: reader.GetString(5),
                PlayerCount: reader.GetInt32(6),
                MaxPlayers: reader.GetInt32(7),
                JoinRequestCount: reader.GetInt32(8),
                NewestJoinRequestAt: reader.GetNullableString(18) is { } newest ? ParseTime(newest) : null,
                HasCharacter: reader.GetBoolean(19),
                CreatedAt: ParseTime(reader.GetString(9)),
                Attention: Attention(reader, state),
                Players: AdventureText.ParseRole(reader.GetString(4)) == AdventureRole.Host ? PlayerMarks(reader.GetNullableString(20)) : null));
        }
        return list;
    }

    /// <summary>Reads the players of <see cref="ListForUserAsync"/>, <c>player:character</c> each, the second empty for one without a character.</summary>
    private static List<PlayerMark> PlayerMarks(string? marks) =>
        [.. (marks ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(mark => mark.Split(':')).Select(ids =>
            new PlayerMark(long.Parse(ids[0], CultureInfo.InvariantCulture), ids[1] == "" ? null : long.Parse(ids[1], CultureInfo.InvariantCulture))).OrderBy(mark => mark.Id)];

    /// <summary>
    /// Reads <see cref="AdventureAttention"/> from the columns of <see cref="ListForUserAsync"/>, from 10 on. The player phase is open when the
    /// newest round has no attempt at its DM turn and the turn before it is not being regenerated (as <c>RoundStore.CurrentAsync</c> reads it);
    /// only an Active adventure takes actions or a Retry.
    /// </summary>
    private static AdventureAttention Attention(SqliteDataReader reader, AdventureState state)
    {
        var status = reader.GetNullableString(10);
        var regenerating = reader.GetBoolean(11);
        var active = state == AdventureState.Active;
        var open = active && !reader.IsDBNull(17) && status is null && !regenerating;
        return new AdventureAttention(
            YourTurn: open && reader.GetBoolean(12),
            RetryNeeded: active && status == "failed",
            DeadlineWaiting: open && reader.GetBoolean(13),
            EditWindow: state is AdventureState.Active or AdventureState.Paused && reader.GetBoolean(16) && !regenerating,
            Turn: reader.IsDBNull(14) ? null : new TurnMarker(reader.GetInt32(14), reader.GetInt32(15)));
    }

    /// <summary>
    /// The admins' list of every adventure (<see cref="ListAllAsync"/>). Each correlated subquery reads one adventure's rows through an index:
    /// the newest feed event through <c>feed_events_adventure</c>, the given-up jobs through the partial index <c>turn_final_jobs_open</c>,
    /// whose condition the count repeats so SQLite may use it (a given-up job is never done or skipped).
    /// </summary>
    internal const string AdminListSql =
        $"""
        SELECT id, title, state, username, players, created_at, COALESCE(last_event_at, created_at) AS last_activity_at, failed_jobs FROM (
            SELECT a.id, a.title, a.state, u.username, {PlayerCount} AS players, a.created_at,
                   (SELECT f.created_at FROM feed_events f WHERE f.adventure_id = a.id ORDER BY f.id DESC LIMIT 1) AS last_event_at,
                   (SELECT COUNT(*) FROM turn_final_jobs j
                    WHERE j.adventure_id = a.id AND j.state NOT IN ('done', 'skipped') AND j.state = 'failed') AS failed_jobs
            FROM adventures a JOIN users u ON u.id = a.host_id)
        ORDER BY last_activity_at DESC, id DESC
        """;

    /// <summary>
    /// Every adventure on the server, for admins, most recently active first. The last activity is when the adventure's newest stored feed event
    /// happened (the highest id, from the feed's index), or its creation while it has none.
    /// </summary>
    public async Task<List<AdminAdventureSummary>> ListAllAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(AdminListSql);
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

    public enum JoinResult { Requested, AlreadyRequested, AlreadyPlayer, Full, InvalidCode, Finished, Blocked }

    /// <summary>Creates a join request for adventure <paramref name="adventureId"/>, if this (normalized) invite code is still its code.</summary>
    public async Task<(JoinResult Result, long AdventureId, string Title)> RequestJoinAsync(long adventureId, string code, long userId,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        long id;
        string title;
        bool full, finished, blocked;
        AdventureRole role;
        await using (var find = connection.Command(
            $"""
            SELECT a.id, a.title, {PlayerCount} >= a.max_players, {Role}, a.state = 'finished',
                   EXISTS (SELECT 1 FROM adventure_blocks b WHERE b.adventure_id = a.id AND b.user_id = $user)
            FROM adventures a WHERE a.id = $id AND a.invite_code = $code
            """,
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
            blocked = reader.GetBoolean(5);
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
        if (blocked)
        {
            // Kicked and blocked by the host (#14), until the host clears it.
            return (JoinResult.Blocked, id, title);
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
    /// INSERT, and the request is removed in the same write transaction, so two approvals cannot both take the last place. After the start a
    /// <see cref="CastEventTypes.PlayerJoined"/> event tells everyone (publish it after the commit).
    /// </summary>
    public async Task<(DecideResult Result, FeedEvent? Event)> ApproveAsync(long adventureId, long userId, DateTimeOffset now, CancellationToken ct = default)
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
                return (removed == 0 ? DecideResult.NoRequest : DecideResult.Full, null);
            }
        }
        // Mid-adventure, everyone at the table learns who joined (#14); in Setup the adventure page lists the players, and the opening shows
        // every character.
        FeedEvent? appended = null;
        string? username;
        await using (var user = connection.Command(
            "SELECT u.username FROM users u JOIN adventures a ON a.id = $id WHERE u.id = $user AND a.state <> 'setup'", transaction)
            .With("$id", adventureId).With("$user", userId))
        {
            username = await user.ExecuteScalarAsync(ct) as string;
        }
        if (username is not null)
        {
            var data = JsonSerializer.Serialize(new PlayerJoinedEvent(userId, username, now), AppJsonContext.Default.PlayerJoinedEvent);
            appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CastEventTypes.PlayerJoined, data, now, null, ct);
        }
        await transaction.CommitAsync(ct);
        return (DecideResult.Done, appended);
    }

    /// <summary>Removes a join request; the user may ask again with a valid code.</summary>
    public async Task<bool> RejectAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM join_requests WHERE adventure_id = $id AND user_id = $user")
            .With("$id", adventureId).With("$user", userId);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    public enum RemoveResult { Done, NotFound, Host, Finished }

    /// <summary>What removing a player did: the feed event to publish after the commit, and the unrevealed actions whose condense jobs are to stop.</summary>
    public sealed record Removal(FeedEvent Event, IReadOnlyList<long> DroppedActions);

    /// <summary>
    /// Takes a player out of the adventure (#14, ADR-0022): they left (<paramref name="kicked"/> false) or the host kicked them. In one write
    /// transaction they stop being a player (so they lose access at once and no longer count toward max players), their character loses its
    /// player and is written out, or kept as an NPC if <paramref name="npc"/> (<see cref="CharacterStore.DetachAsync"/>, which also deletes
    /// their unrevealed action and rolls), a kicked user is blocked from asking again if <paramref name="block"/>, and a
    /// <see cref="CastEventTypes.PlayerLeft"/> event is appended. Refused for the host (<see cref="RemoveResult.Host"/>), for anyone who is not
    /// a player, and once the adventure is finished.
    /// </summary>
    public async Task<(RemoveResult Result, Removal? Removal)> RemovePlayerAsync(long adventureId, long userId, bool kicked, bool npc, bool block,
        DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        string username;
        await using (var find = connection.Command(
            """
            SELECT a.host_id = $user, a.state, (SELECT u.username FROM adventure_players p JOIN users u ON u.id = p.user_id
                                                WHERE p.adventure_id = a.id AND p.user_id = $user)
            FROM adventures a WHERE a.id = $adventure
            """, transaction).With("$adventure", adventureId).With("$user", userId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (RemoveResult.NotFound, null);
            }
            if (reader.GetBoolean(0))
            {
                return (RemoveResult.Host, null);
            }
            if (reader.GetNullableString(2) is not { } name)
            {
                return (RemoveResult.NotFound, null);
            }
            if (AdventureText.ParseState(reader.GetString(1)) == AdventureState.Finished)
            {
                return (RemoveResult.Finished, null);
            }
            username = name;
        }
        var detached = await CharacterStore.DetachAsync(connection, transaction, adventureId, userId,
            npc ? CharacterStatuses.Npc : CharacterStatuses.WrittenOut, kicked ? Departures.Kicked : Departures.Left, now, ct);
        await using (var remove = connection.Command("DELETE FROM adventure_players WHERE adventure_id = $adventure AND user_id = $user", transaction)
            .With("$adventure", adventureId).With("$user", userId))
        {
            await remove.ExecuteNonQueryAsync(ct);
        }
        // Who joins again starts from nothing (#146).
        await using (var forget = connection.Command("DELETE FROM reading_positions WHERE adventure_id = $adventure AND user_id = $user", transaction)
            .With("$adventure", adventureId).With("$user", userId))
        {
            await forget.ExecuteNonQueryAsync(ct);
        }
        if (kicked && block)
        {
            await using var insert = connection.Command(
                "INSERT OR IGNORE INTO adventure_blocks (adventure_id, user_id, blocked_at) VALUES ($adventure, $user, $now)", transaction)
                .With("$adventure", adventureId).With("$user", userId).With("$now", Timestamp(now));
            await insert.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new PlayerLeftEvent(userId, username, kicked, detached?.CharacterId, detached?.Name, detached?.Status, now),
            AppJsonContext.Default.PlayerLeftEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, CastEventTypes.PlayerLeft, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (RemoveResult.Done, new Removal(appended, detached?.DroppedActions ?? []));
    }

    /// <summary>
    /// Tells the adventure that one of its players was deleted (#14): their departure (<see cref="UserStore.Departure"/>) was recorded with the
    /// deletion, outside the adventure's queue; this appends its <see cref="CastEventTypes.PlayerLeft"/> event from inside the queue, so streams see
    /// the feed in id order. Null when the adventure is gone or finished meanwhile.
    /// </summary>
    public async Task<FeedEvent?> RecordDeletedPlayerAsync(UserStore.Departure departure, long userId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var find = connection.Command("SELECT state FROM adventures WHERE id = $adventure", transaction).With("$adventure", departure.AdventureId))
        {
            if (await find.ExecuteScalarAsync(ct) is not string state || AdventureText.ParseState(state) == AdventureState.Finished)
            {
                return null;
            }
        }
        var character = departure.Character;
        var data = JsonSerializer.Serialize(new PlayerLeftEvent(userId, departure.Username, false, character?.CharacterId, character?.Name, character?.Status,
            now, Deleted: true), AppJsonContext.Default.PlayerLeftEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, departure.AdventureId, CastEventTypes.PlayerLeft, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return appended;
    }

    /// <summary>The users the host kicked and blocked from asking to join again (#14), in the order they were blocked.</summary>
    public async Task<List<Player>> BlockedAsync(long adventureId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            """
            SELECT b.user_id, u.username, b.blocked_at FROM adventure_blocks b JOIN users u ON u.id = b.user_id
            WHERE b.adventure_id = $id ORDER BY b.blocked_at, b.user_id
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var blocked = new List<Player>();
        while (await reader.ReadAsync(ct))
        {
            blocked.Add(new Player(reader.GetInt64(0), reader.GetString(1), ParseTime(reader.GetString(2))));
        }
        return blocked;
    }

    /// <summary>Lets a blocked user ask to join again (#14); false if they were not blocked.</summary>
    public async Task<bool> UnblockAsync(long adventureId, long userId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("DELETE FROM adventure_blocks WHERE adventure_id = $id AND user_id = $user")
            .With("$id", adventureId).With("$user", userId);
        return await command.ExecuteNonQueryAsync(ct) > 0;
    }

    /// <summary>Deletes the adventure with everything in it, its memory index included (#20).</summary>
    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        bool deleted;
        await using (var command = connection.Command("DELETE FROM adventures WHERE id = $id", transaction).With("$id", id))
        {
            deleted = await command.ExecuteNonQueryAsync(ct) > 0;
        }
        await MemoryIndex.DropUnusedAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
        return deleted;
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
