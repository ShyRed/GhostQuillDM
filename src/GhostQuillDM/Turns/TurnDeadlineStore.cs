using System.Text.Json;
using System.Text.Json.Serialization;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>Error codes of turn deadlines (#12); the browser translates them (ADR-0009).</summary>
public static class DeadlineErrors
{
    /// <summary>The turn deadline lies outside the allowed range (the server's minimum, 5 minutes by default, to 14 days).</summary>
    public const string InvalidTurnDeadline = "invalid_turn_deadline";
}

/// <summary>
/// The host sets the adventure's turn deadline in seconds (<c>PUT /api/adventures/{id}/turn-deadline</c>), or clears it with an explicit
/// <c>"seconds": null</c>. A body without <c>seconds</c> is malformed (400), so a client that drops the field never clears it by accident.
/// </summary>
public sealed record TurnDeadlineRequest([property: JsonRequired] long? Seconds);

/// <summary>Where the newest round's turn deadline is (<see cref="TurnDeadlineView.State"/>).</summary>
public static class DeadlineStates
{
    /// <summary>Its clock runs; when it reaches zero the DM turn starts (if anyone has acted).</summary>
    public const string Running = "running";

    /// <summary>The adventure is Paused: the clock stands still until it is resumed.</summary>
    public const string Paused = "paused";

    /// <summary>The DM turn before is being regenerated: the players cannot act, so the clock stands still until the new version is there.</summary>
    public const string Regenerating = "regenerating";

    /// <summary>It passed while nobody had acted: no DM turn started, and the round's first action starts it.</summary>
    public const string Waiting = "waiting";
}

/// <summary>
/// The newest round's turn deadline as everyone in the adventure sees it (<see cref="RoundResponse.Deadline"/>): when it passes, how much
/// time is left (milliseconds, so the browser counts down from its own clock) and its <see cref="State"/> (<see cref="DeadlineStates"/>).
/// While the clock stands still (Paused, regenerating), <see cref="RemainingMs"/> is what is left once it runs again, and <see cref="At"/>
/// when the deadline would pass if it ran again now.
/// </summary>
public sealed record TurnDeadlineView(DateTimeOffset At, long RemainingMs, string State);

/// <summary>Payload of a <see cref="TurnEventTypes.TurnDeadline"/> event: the host set the turn deadline to <see cref="Seconds"/>, or cleared it (null).</summary>
public sealed record TurnDeadlineEvent(long? Seconds, DateTimeOffset At);

/// <summary>
/// Payload of a <see cref="TurnEventTypes.TurnDeadlinePassed"/> event: round <see cref="Round"/>'s turn deadline passed while nobody had acted, so no
/// DM turn started; the round's first action starts it, or the host does.
/// </summary>
public sealed record TurnDeadlinePassedEvent(long RoundId, int Round, DateTimeOffset At);

/// <summary>
/// The turn deadline of the newest round's player phase (#12): it passes at <see cref="At"/>; <see cref="Remaining"/> is the time left (none
/// once it passed); <see cref="State"/> as in <see cref="DeadlineStates"/>. <see cref="Running"/> when a timer must watch it: the adventure is
/// Active and the players may act, and the server has not already found it passed with nobody having acted.
/// </summary>
public sealed record PhaseDeadline(long RoundId, int Round, DateTimeOffset At, TimeSpan Remaining, string State, bool Running)
{
    public TurnDeadlineView View => new(At, (long)Remaining.TotalMilliseconds, State);

    /// <summary>Whether it has passed while its clock runs: the DM turn starts now if anyone has acted.</summary>
    public bool Passed(DateTimeOffset now) => State is DeadlineStates.Running or DeadlineStates.Waiting && At <= now;
}

/// <summary>
/// Reads and writes turn deadlines (#12): the host's setting per adventure (<c>adventures.turn_deadline_seconds</c>) and the clock of each
/// player phase. A phase's deadline passes at the moment its round's row was opened (<c>rounds.created_at</c>, when the DM turn before was
/// stored) plus the setting, plus the time the phase stood still (<c>rounds.paused_ms</c>): while the adventure was Paused (pausing records
/// when, <c>adventures.paused_at</c>, and resuming adds the time since then) and while the DM turn before was regenerated (each regeneration
/// attempt adds its time when it settles). So the phase always gets back the time it had left when its clock stopped.
/// </summary>
public sealed class TurnDeadlineStore(Db db)
{
    /// <summary>The longest turn deadline a host may set.</summary>
    public static readonly TimeSpan Maximum = TimeSpan.FromDays(14);

    public enum SetResult { Done, NotFound, Finished }

    /// <summary>The newest round's turn deadline, if the adventure has one and the round's player phase is open (Active or Paused); null otherwise.</summary>
    public async Task<PhaseDeadline?> CurrentAsync(long adventureId, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        AdventureState state;
        long? seconds;
        DateTimeOffset? pausedAt;
        await using (var find = connection.Command("SELECT state, turn_deadline_seconds, paused_at FROM adventures WHERE id = $id", transaction)
            .With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return null;
            }
            state = AdventureText.ParseState(reader.GetString(0));
            seconds = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            pausedAt = reader.GetNullableString(2) is { } since ? AdventureStore.ParseTime(since) : null;
        }
        if (seconds is not { } deadline || state is not (AdventureState.Active or AdventureState.Paused)
            || await RoundStore.CurrentAsync(connection, transaction, adventureId, ct) is not { Phase: Phases.Players or Phases.Regenerating } current)
        {
            return null;
        }
        // The regeneration under way (its pending attempt on the round before) stops the clock from when that attempt began.
        await using var phase = connection.Command(
            """
            SELECT r.created_at, r.paused_ms, r.deadline_passed_at IS NOT NULL,
                   EXISTS (SELECT 1 FROM actions a WHERE a.round_id = r.id AND a.kind = 'action'),
                   (SELECT d.created_at FROM rounds p JOIN dm_turns d ON d.round_id = p.id
                    WHERE p.adventure_id = r.adventure_id AND p.number = r.number - 1 AND d.status = 'pending')
            FROM rounds r WHERE r.id = $round
            """, transaction).With("$round", current.RoundId);
        await using var row = await phase.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct))
        {
            return null;
        }
        var clock = new PhaseClock(AdventureStore.ParseTime(row.GetString(0)), TimeSpan.FromSeconds(deadline), row.GetInt64(1),
            state == AdventureState.Paused ? pausedAt ?? now : null,
            current.Phase == Phases.Regenerating && row.GetNullableString(4) is { } regenerating ? AdventureStore.ParseTime(regenerating) : null);
        return clock.Deadline(current.RoundId, current.Round, Acted: row.GetBoolean(3), Noticed: row.GetBoolean(2), now);
    }

    /// <summary>
    /// A phase's clock: it opened at <see cref="Opened"/> and has stood still for <see cref="PausedMs"/> so far; it stands still now since
    /// <see cref="PausedAt"/> (the adventure is Paused) and/or <see cref="RegeneratingSince"/> (the turn before is being regenerated).
    /// </summary>
    private sealed record PhaseClock(DateTimeOffset Opened, TimeSpan Length, long PausedMs, DateTimeOffset? PausedAt, DateTimeOffset? RegeneratingSince)
    {
        public PhaseDeadline Deadline(long roundId, int round, bool Acted, bool Noticed, DateTimeOffset now)
        {
            var at = Opened + Length + TimeSpan.FromMilliseconds(PausedMs);
            // Standing still since the earliest of the two, but never before the phase opened (it may have opened during the pause).
            if (Earliest(PausedAt, RegeneratingSince) is { } since)
            {
                var left = Positive(at - (since > Opened ? since : Opened));
                return new PhaseDeadline(roundId, round, now + left, left, PausedAt is not null ? DeadlineStates.Paused : DeadlineStates.Regenerating,
                    Running: false);
            }
            var remaining = Positive(at - now);
            var waiting = remaining == TimeSpan.Zero && !Acted;
            return new PhaseDeadline(roundId, round, at, remaining, waiting ? DeadlineStates.Waiting : DeadlineStates.Running,
                Running: !(waiting && Noticed));
        }

        private static DateTimeOffset? Earliest(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a < b ? a : b;
    }

    private static TimeSpan Positive(TimeSpan span) => span > TimeSpan.Zero ? span : TimeSpan.Zero;

    /// <summary>
    /// Sets the adventure's turn deadline (null clears it) and announces a change with a <see cref="TurnEventTypes.TurnDeadline"/> event (returned
    /// for the caller to publish; none when the value stays the same). Refused once the adventure is Finished.
    /// </summary>
    public async Task<(SetResult Result, FeedEvent? Event)> SetAsync(long adventureId, long? seconds, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await using (var find = connection.Command("SELECT state, turn_deadline_seconds FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct))
            {
                return (SetResult.NotFound, null);
            }
            if (AdventureText.ParseState(reader.GetString(0)) == AdventureState.Finished)
            {
                return (SetResult.Finished, null);
            }
            if ((reader.IsDBNull(1) ? (long?)null : reader.GetInt64(1)) == seconds)
            {
                return (SetResult.Done, null);
            }
        }
        await using (var update = connection.Command("UPDATE adventures SET turn_deadline_seconds = $seconds WHERE id = $id", transaction)
            .With("$id", adventureId).With("$seconds", seconds))
        {
            await update.ExecuteNonQueryAsync(ct);
        }
        // A new deadline is a new one to pass: if it passes with nobody acting, everyone is told again.
        await using (var reset = connection.Command(
            "UPDATE rounds SET deadline_passed_at = NULL WHERE adventure_id = $id AND deadline_passed_at IS NOT NULL", transaction).With("$id", adventureId))
        {
            await reset.ExecuteNonQueryAsync(ct);
        }
        var data = JsonSerializer.Serialize(new TurnDeadlineEvent(seconds, now), AppJsonContext.Default.TurnDeadlineEvent);
        var appended = await FeedStore.AppendAsync(connection, transaction, adventureId, TurnEventTypes.TurnDeadline, data, now, null, ct);
        await transaction.CommitAsync(ct);
        return (SetResult.Done, appended);
    }

    /// <summary>The Active adventures with a turn deadline: at startup, their pending deadlines are scheduled again.</summary>
    public async Task<List<long>> ScheduledAdventuresAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT id FROM adventures WHERE state = 'active' AND turn_deadline_seconds IS NOT NULL ORDER BY id");
        await using var reader = await find.ExecuteReaderAsync(ct);
        var ids = new List<long>();
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    /// <summary>
    /// Part of the transaction that changes the adventure's state from <paramref name="from"/> to <paramref name="to"/>: pausing stops the
    /// deadline's clock (it remembers when), and leaving Paused adds the time it stood still to the newest round's phase, so the phase gets
    /// back the time it had left when the pause began. While the turn before is still being regenerated, the attempt under way adds the time
    /// from its own start when it settles (<see cref="RegenerationSettledAsync"/>), so the resume adds only the part of the pause before that
    /// attempt began (an earlier attempt that failed during the pause counted only up to the pause, and its automatic retry began later): each
    /// moment is counted exactly once.
    /// </summary>
    internal static async Task ChangeClockAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, AdventureState from,
        AdventureState to, DateTimeOffset now, CancellationToken ct)
    {
        if (from == AdventureState.Paused && to != AdventureState.Paused)
        {
            await using var round = connection.Command(
                """
                SELECT r.id, r.created_at, a.paused_at,
                       (SELECT d.created_at FROM rounds p JOIN dm_turns d ON d.round_id = p.id
                        WHERE p.adventure_id = r.adventure_id AND p.number = r.number - 1 AND d.status = 'pending')
                FROM rounds r JOIN adventures a ON a.id = r.adventure_id
                WHERE r.adventure_id = $id ORDER BY r.number DESC LIMIT 1
                """, transaction).With("$id", adventureId);
            await using var reader = await round.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct) && reader.GetNullableString(2) is { } pausedAt)
            {
                // With a regeneration under way, up to when its attempt began: that attempt counts the rest when it settles.
                var until = reader.GetNullableString(3) is { } attemptBegan ? AdventureStore.ParseTime(attemptBegan) : now;
                await ShiftAsync(connection, transaction, reader.GetInt64(0), AdventureStore.ParseTime(reader.GetString(1)),
                    AdventureStore.ParseTime(pausedAt), until, ct);
            }
        }
        await using var mark = connection.Command("UPDATE adventures SET paused_at = $at WHERE id = $id", transaction)
            .With("$id", adventureId).With("$at", to == AdventureState.Paused ? AdventureStore.Timestamp(now) : null);
        await mark.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Part of the transaction that settles attempt <paramref name="dmTurnId"/> (stored or failed): if it was a regeneration, the next round's
    /// phase stood still while it ran (the players could not act), so that time is added to the phase's clock, up to when a pause began if
    /// the adventure is Paused now (resuming adds the rest).
    /// </summary>
    internal static async Task RegenerationSettledAsync(SqliteConnection connection, SqliteTransaction transaction, long dmTurnId, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT n.id, n.created_at, d.created_at, CASE WHEN a.state = 'paused' THEN a.paused_at END
            FROM dm_turns d JOIN rounds p ON p.id = d.round_id JOIN adventures a ON a.id = p.adventure_id
            JOIN rounds n ON n.adventure_id = p.adventure_id AND n.number = p.number + 1
            WHERE d.id = $turn AND d.kind = 'regenerated'
            """, transaction).With("$turn", dmTurnId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return;
        }
        var until = reader.GetNullableString(3) is { } pausedAt && AdventureStore.ParseTime(pausedAt) is var paused && paused < now ? paused : now;
        await ShiftAsync(connection, transaction, reader.GetInt64(0), AdventureStore.ParseTime(reader.GetString(1)),
            AdventureStore.ParseTime(reader.GetString(2)), until, ct);
    }

    /// <summary>Adds the time from <paramref name="since"/> (but not before the phase <paramref name="opened"/>) to <paramref name="until"/> to the round's stood-still time.</summary>
    private static async Task ShiftAsync(SqliteConnection connection, SqliteTransaction transaction, long roundId, DateTimeOffset opened,
        DateTimeOffset since, DateTimeOffset until, CancellationToken ct)
    {
        var stood = until - (since > opened ? since : opened);
        if (stood <= TimeSpan.Zero)
        {
            return;
        }
        await using var shift = connection.Command("UPDATE rounds SET paused_ms = paused_ms + $ms WHERE id = $round", transaction)
            .With("$round", roundId).With("$ms", (long)stood.TotalMilliseconds);
        await shift.ExecuteNonQueryAsync(ct);
    }
}
