using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Feed;

/// <summary>The rounds a reader skipped because the page they read on did not have them, and has not caught up on: a run before their position.</summary>
public sealed record ReadingGap(int First, int Last)
{
    /// <summary>What is left of the gap once the rounds up to <paramref name="round"/> are read or given up; null when nothing is.</summary>
    public ReadingGap? After(int round) => round >= Last ? null : round < First ? this : new ReadingGap(round + 1, Last);

    /// <summary>
    /// What is left of the gap once a page is heard of that had the rounds from <paramref name="from"/> on and on which <paramref name="round"/> was read:
    /// those between are no gap. It loses them at its start or at its end; a page from its middle leaves it whole, as there is only one.
    /// </summary>
    public ReadingGap? Without(int from, int round) =>
        from <= First ? After(round) : from <= Last && round >= Last ? new ReadingGap(First, from - 1) : this;
}

/// <summary>
/// How far a user has read in an adventure (#146, ADR-0032): the newest round whose DM turn they have seen to its end, and which version of that turn
/// (its attempt), with the gap they left on the way, if any. The position only moves forward: a later round, or a newer version of the same one.
/// The gap's start does too.
/// </summary>
public sealed record ReadingPosition(int Round, int Attempt, ReadingGap? Gap = null)
{
    public bool IsBefore(int round, int attempt) => (Round, Attempt).CompareTo((round, attempt)) < 0;
}

/// <summary>
/// A reader's position in a story slice, with the first round they have not read: the one after it, or the position's own when its DM turn was written
/// again or edited since. <see cref="FirstUnread"/> is null when there is none; a round without a DM turn (it is being written, or has failed) is not one.
/// </summary>
public sealed record StoryRead(int Round, int Attempt, int? FirstUnread, ReadingGap? Gap);

/// <summary>
/// What a page tells of its reader, each part on its own or together. None of it says what the gap is: the server works that out.
/// <list type="bullet">
/// <item><see cref="Read"/>: they have read this round, on a page that had every round from <c>From</c> on, none of them in a gap it knew of;</item>
/// <item><see cref="CaughtUp"/>: they have read their gap from its start to this round;</item>
/// <item><see cref="Dismissed"/>: they give up every unread round up to this one.</item>
/// </list>
/// </summary>
public sealed record ReadingReport((int Round, int Attempt, int From)? Read, int? CaughtUp, int? Dismissed);

/// <summary>
/// Keeps the reading positions, one per user and adventure. A position is its user's alone: it is only ever read for whoever asks. It is no change
/// to the adventure, so storing one is not a command of it, and no event tells of it. Reports may be repeated, late or out of order: none takes
/// the position or the gap's start back, or brings back a gap that was closed or given up.
/// </summary>
public sealed class ReadingPositionStore(Db db)
{
    /// <summary>
    /// Takes a page's <paramref name="report"/> and answers with the position the user has then, which is a later one when another device was
    /// further. NotFound unless they are the host or a player; <c>invalid_round</c> for a DM turn, or a version of it, that is not written, and
    /// for a report about a gap by somebody without a position. after() in js/reading-position.js has the same rules.
    /// </summary>
    public async Task<Outcome<ReadingPosition>> MoveAsync(long userId, long adventureId, ReadingReport report, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        // It writes, so it waits for its turn at once: the role is still true when the position is stored, and one who leaves takes it along.
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (!await StoryStore.MayReadAsync(connection, transaction, userId, adventureId, ct))
        {
            return Outcome<ReadingPosition>.NotFound();
        }
        var known = await FindAsync(connection, transaction, userId, adventureId, ct);
        var now = known;
        if (now is not null && report.Dismissed is { } dismissed)
        {
            if (await AttemptAsync(connection, transaction, adventureId, dismissed, ct) is not { } newest)
            {
                return Outcome<ReadingPosition>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
            }
            now = now.IsBefore(dismissed, newest) ? new ReadingPosition(dismissed, newest) : now with { Gap = now.Gap?.After(dismissed) };
        }
        if (report.Read is var (round, attempt, from))
        {
            if ((now is null || now.IsBefore(round, attempt)) && attempt > (await AttemptAsync(connection, transaction, adventureId, round, ct) ?? 0))
            {
                return Outcome<ReadingPosition>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
            }
            if (now is null)
            {
                now = new ReadingPosition(round, attempt);
            }
            else if (now.IsBefore(round, attempt))
            {
                var first = await FirstAfterAsync(connection, transaction, adventureId, now, ct);
                now = new ReadingPosition(round, attempt, first < from ? new ReadingGap(now.Gap?.First ?? first, from - 1) : now.Gap);
            }
            // Also one that comes late: another device was at the newest rounds before the server heard of these.
            now = now with { Gap = now.Gap?.Without(from, round) };
        }
        if (now is null)
        {
            return Outcome<ReadingPosition>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        if (report.CaughtUp is { } caughtUp)
        {
            now = now with { Gap = now.Gap?.After(caughtUp) };
        }
        if (now != known)
        {
            await using var store = connection.Command(
                """
                INSERT INTO reading_positions (adventure_id, user_id, round, attempt, gap_first, gap_last) VALUES ($id, $user, $round, $attempt, $first, $last)
                ON CONFLICT (adventure_id, user_id) DO UPDATE
                SET round = excluded.round, attempt = excluded.attempt, gap_first = excluded.gap_first, gap_last = excluded.gap_last
                """, transaction).With("$id", adventureId).With("$user", userId).With("$round", now.Round).With("$attempt", now.Attempt)
                .With("$first", now.Gap?.First).With("$last", now.Gap?.Last);
            await store.ExecuteNonQueryAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return Outcome<ReadingPosition>.Ok(now);
    }

    /// <summary>The user's position and their first unread round, as the caller's transaction sees them; null when nothing is known.</summary>
    internal static async Task<StoryRead?> ReadAsync(SqliteConnection connection, SqliteTransaction transaction, long userId, long adventureId,
        CancellationToken ct)
    {
        if (await FindAsync(connection, transaction, userId, adventureId, ct) is not { } known)
        {
            return null;
        }
        // Every round up to the newest DM turn has one.
        await using var find = connection.Command(
            "SELECT json_extract(data, '$.round') FROM feed_events WHERE adventure_id = $id AND type = $type ORDER BY id DESC LIMIT 1", transaction)
            .With("$id", adventureId).With("$type", TurnEventTypes.DmTurn);
        var written = await find.ExecuteScalarAsync(ct) as long? ?? -1;
        var first = await FirstAfterAsync(connection, transaction, adventureId, known, ct);
        return new StoryRead(known.Round, known.Attempt, first <= written ? first : null, known.Gap);
    }

    /// <summary>The first round that is unread from the position on, if it is written: the position's own when that has a newer DM turn, else the one after it.</summary>
    private static async Task<int> FirstAfterAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, ReadingPosition position,
        CancellationToken ct) =>
        await AttemptAsync(connection, transaction, adventureId, position.Round, ct) > position.Attempt ? position.Round : position.Round + 1;

    private static async Task<ReadingPosition?> FindAsync(SqliteConnection connection, SqliteTransaction transaction, long userId, long adventureId,
        CancellationToken ct)
    {
        await using var find = connection.Command(
            "SELECT round, attempt, gap_first, gap_last FROM reading_positions WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }
        return new ReadingPosition(reader.GetInt32(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : new ReadingGap(reader.GetInt32(2), reader.GetInt32(3)));
    }

    /// <summary>The attempt that is the round's DM turn, its newest finished one; null while it has none. Found from the feed's end, like the slices.</summary>
    private static async Task<int?> AttemptAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT json_extract(data, '$.attempt') FROM feed_events
            WHERE adventure_id = $id AND type = $type AND json_extract(data, '$.round') = $round ORDER BY id DESC LIMIT 1
            """, transaction).With("$id", adventureId).With("$type", TurnEventTypes.DmTurn).With("$round", round);
        return (int?)(await find.ExecuteScalarAsync(ct) as long?);
    }
}
