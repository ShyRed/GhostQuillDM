using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Feed;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Turns;

/// <summary>Error codes of turn deadlines (#12); the browser translates them (ADR-0009).</summary>
public static class DeadlineErrors
{
    /// <summary>The turn deadline lies outside the allowed range (5 minutes to 14 days).</summary>
    public const string InvalidTurnDeadline = "invalid_turn_deadline";
}

/// <summary>The host sets the adventure's turn deadline in seconds (<c>PUT /api/adventures/{id}/turn-deadline</c>), or clears it with null.</summary>
public sealed record TurnDeadlineRequest(long? Seconds);

/// <summary>
/// The newest round's turn deadline as everyone in the adventure sees it (<see cref="RoundResponse.Deadline"/>): when it passes, and how
/// much time is left (milliseconds, so the browser counts down from its own clock). While the adventure is <see cref="Paused"/>, the clock
/// stands still: <see cref="RemainingMs"/> is what is left once it is resumed, and <see cref="At"/> when the deadline would pass if it were
/// resumed now.
/// </summary>
public sealed record TurnDeadlineView(DateTimeOffset At, long RemainingMs, bool Paused);

/// <summary>Payload of a <see cref="TurnEventTypes.TurnDeadline"/> event: the host set the turn deadline to <see cref="Seconds"/>, or cleared it (null).</summary>
public sealed record TurnDeadlineEvent(long? Seconds, DateTimeOffset At);

/// <summary>
/// The turn deadline of the newest round's player phase (#12): it passes at <see cref="At"/>; <see cref="Remaining"/> is the time left
/// (none once it passed). <see cref="Running"/> when its clock runs: the adventure is Active and the players may act, so the deadline can
/// start the DM turn. It does not run while the adventure is <see cref="Paused"/> or while the turn before is regenerated (the players cannot
/// act then; a deadline that passes meanwhile starts the turn once the regeneration has ended).
/// </summary>
public sealed record PhaseDeadline(long RoundId, int Round, DateTimeOffset At, TimeSpan Remaining, bool Paused, bool Running)
{
    public TurnDeadlineView View => new(At, (long)Remaining.TotalMilliseconds, Paused);
}

/// <summary>
/// Reads and writes turn deadlines (#12): the host's setting per adventure (<c>adventures.turn_deadline_seconds</c>) and the clock of each
/// player phase. A phase's deadline passes at the moment its round's row was opened (<c>rounds.created_at</c>, when the DM turn before was
/// stored) plus the setting, plus the time the phase stood still while the adventure was Paused (<c>rounds.paused_ms</c>). Pausing records
/// when (<c>adventures.paused_at</c>); resuming adds the time since then to the newest round, so the phase gets back the time it had left.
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
        await using var phase = connection.Command("SELECT created_at, paused_ms FROM rounds WHERE id = $round", transaction)
            .With("$round", current.RoundId);
        await using var row = await phase.ExecuteReaderAsync(ct);
        await row.ReadAsync(ct);
        var paused = state == AdventureState.Paused;
        return Compute(current, TimeSpan.FromSeconds(deadline), AdventureStore.ParseTime(row.GetString(0)), row.GetInt64(1), paused ? pausedAt ?? now : null,
            now);
    }

    /// <summary>
    /// The deadline of a phase that opened at <paramref name="opened"/> and stood still for <paramref name="pausedMs"/> milliseconds so far;
    /// <paramref name="pausedAt"/>: when the current pause began, if the adventure is Paused (a phase that opened during the pause has stood
    /// still only since it opened).
    /// </summary>
    private static PhaseDeadline Compute(RoundStore.Current current, TimeSpan deadline, DateTimeOffset opened, long pausedMs, DateTimeOffset? pausedAt,
        DateTimeOffset now)
    {
        var at = opened + deadline + TimeSpan.FromMilliseconds(pausedMs);
        if (pausedAt is { } since)
        {
            var left = at - (since > opened ? since : opened);
            left = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            return new PhaseDeadline(current.RoundId, current.Round, now + left, left, Paused: true, Running: false);
        }
        var remaining = at - now;
        return new PhaseDeadline(current.RoundId, current.Round, at, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, Paused: false,
            Running: current.Phase == Phases.Players);
    }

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
    /// back the time it had left when the pause began.
    /// </summary>
    internal static async Task ChangeClockAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, AdventureState from,
        AdventureState to, DateTimeOffset now, CancellationToken ct)
    {
        if (from == AdventureState.Paused && to != AdventureState.Paused)
        {
            string? pausedAt;
            await using (var find = connection.Command("SELECT paused_at FROM adventures WHERE id = $id", transaction).With("$id", adventureId))
            {
                pausedAt = await find.ExecuteScalarAsync(ct) as string;
            }
            await using (var round = connection.Command(
                "SELECT id, created_at FROM rounds WHERE adventure_id = $id ORDER BY number DESC LIMIT 1", transaction).With("$id", adventureId))
            await using (var reader = await round.ExecuteReaderAsync(ct))
            {
                if (pausedAt is not null && await reader.ReadAsync(ct))
                {
                    var roundId = reader.GetInt64(0);
                    var opened = AdventureStore.ParseTime(reader.GetString(1));
                    var since = AdventureStore.ParseTime(pausedAt);
                    var stood = now - (since > opened ? since : opened);
                    if (stood > TimeSpan.Zero)
                    {
                        await using var shift = connection.Command("UPDATE rounds SET paused_ms = paused_ms + $ms WHERE id = $round", transaction)
                            .With("$round", roundId).With("$ms", (long)stood.TotalMilliseconds);
                        await shift.ExecuteNonQueryAsync(ct);
                    }
                }
            }
        }
        await using var mark = connection.Command("UPDATE adventures SET paused_at = $at WHERE id = $id", transaction)
            .With("$id", adventureId).With("$at", to == AdventureState.Paused ? AdventureStore.Timestamp(now) : null);
        await mark.ExecuteNonQueryAsync(ct);
    }
}
