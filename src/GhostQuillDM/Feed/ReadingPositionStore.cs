using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Feed;

/// <summary>
/// How far a user has read in an adventure (#146, ADR-0032): the last round whose DM turn they have seen to its end, and which version of that turn
/// (its attempt). It only moves forward: a later round, or a newer version of the same one.
/// </summary>
public sealed record ReadingPosition(int Round, int Attempt);

/// <summary>
/// A reader's position in a story slice, with the first round they have not read: the one after it, or the position's own when its DM turn was written
/// again or edited since. <see cref="FirstUnread"/> is null when there is none; a round without a DM turn (it is being written, or has failed) is not one.
/// </summary>
public sealed record StoryRead(int Round, int Attempt, int? FirstUnread);

/// <summary>
/// Keeps the reading positions, one per user and adventure. A position is its user's alone: it is only ever read for whoever asks. It is no change
/// to the adventure, so storing one is not a command of it, and no event tells of it.
/// </summary>
public sealed class ReadingPositionStore(Db db)
{
    /// <summary>
    /// The user has read as far as <paramref name="read"/>. Answers with the position they have now, which is a later one when another device was
    /// further. NotFound unless they are the host or a player; <c>invalid_round</c> for a DM turn, or a version of it, that is not written.
    /// </summary>
    public async Task<Outcome<ReadingPosition>> MoveAsync(long userId, long adventureId, ReadingPosition read, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        // It writes, so it waits for its turn at once: the role is still true when the position is stored, and one who leaves takes it along.
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (!await StoryStore.MayReadAsync(connection, transaction, userId, adventureId, ct))
        {
            return Outcome<ReadingPosition>.NotFound();
        }
        var known = await FindAsync(connection, transaction, userId, adventureId, ct);
        if (known is not null && (read.Round, read.Attempt).CompareTo((known.Round, known.Attempt)) <= 0)
        {
            return Outcome<ReadingPosition>.Ok(known);
        }
        if (read.Attempt > (await AttemptAsync(connection, transaction, adventureId, read.Round, ct) ?? 0))
        {
            return Outcome<ReadingPosition>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        await using var store = connection.Command(
            """
            INSERT INTO reading_positions (adventure_id, user_id, round, attempt) VALUES ($id, $user, $round, $attempt)
            ON CONFLICT (adventure_id, user_id) DO UPDATE SET round = excluded.round, attempt = excluded.attempt
            """, transaction).With("$id", adventureId).With("$user", userId).With("$round", read.Round).With("$attempt", read.Attempt);
        await store.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return Outcome<ReadingPosition>.Ok(read);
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
        var hasChanged = await AttemptAsync(connection, transaction, adventureId, known.Round, ct) > known.Attempt;
        return new StoryRead(known.Round, known.Attempt, hasChanged ? known.Round : known.Round < written ? known.Round + 1 : null);
    }

    private static async Task<ReadingPosition?> FindAsync(SqliteConnection connection, SqliteTransaction transaction, long userId, long adventureId,
        CancellationToken ct)
    {
        await using var find = connection.Command("SELECT round, attempt FROM reading_positions WHERE adventure_id = $id AND user_id = $user", transaction)
            .With("$id", adventureId).With("$user", userId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new ReadingPosition(reader.GetInt32(0), reader.GetInt32(1)) : null;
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
