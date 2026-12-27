using System.Text.Json;
using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Turns;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Feed;

/// <summary>
/// Reads slices of an adventure's feed (ADR-0032): the story by rounds, and the OOC chat by pages. Everything comes from <c>feed_events</c>, never from
/// the event log, so an action nobody else has seen yet cannot be in an answer (ADR-0015): the feed does not hold it. Only the chapters'
/// bounds, public in the Codex, come from <c>chapters</c>. Each answer is one read transaction, the reader's role included, so it is a
/// single moment of the feed and holds nothing committed after the reader lost their access.
/// </summary>
public sealed class StoryStore(Db db)
{
    /// <summary>The slice of <paramref name="range"/>; NotFound unless the user is the host or a player, <c>invalid_round</c> for a round not told.</summary>
    public async Task<Outcome<StorySlice>> SliceAsync(long userId, long adventureId, StoryRange range, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        if (!await MayReadAsync(connection, transaction, userId, adventureId, ct))
        {
            return Outcome<StorySlice>.NotFound();
        }
        var newest = await NewestRoundAsync(connection, transaction, adventureId, ct);
        // Before the opening is written there is no round to list, only what happened in Setup, which reads as round 0's.
        var chapters = newest is { } told ? StorySlices.Contents(await ChaptersAsync(connection, transaction, adventureId, ct), told) : [];
        // Not with the rounds before one: the page that asks for them has it already.
        var read = range is StoryRange.Before ? null : await ReadingPositionStore.ReadAsync(connection, transaction, userId, adventureId, ct);
        if (Rounds(range, newest ?? 0, chapters, read?.FirstUnread) is not { } rounds)
        {
            return Outcome<StorySlice>.Fail(Failure.Invalid, PlayErrors.InvalidRound);
        }
        var events = await EventsAsync(connection, transaction, adventureId, rounds.First, rounds.Last, ct);
        var ooc = range is StoryRange.Last ? await OocAsync(connection, transaction, adventureId, long.MaxValue, ct) : null;
        return Outcome<StorySlice>.Ok(new StorySlice(rounds.First, rounds.Last, newest ?? 0, chapters, StorySlices.Current(events),
            await ThroughAsync(connection, transaction, adventureId, ct), ooc, read));
    }

    /// <summary>The newest OOC messages before event <paramref name="before"/>; NotFound unless the user is the host or a player.</summary>
    public async Task<Outcome<OocPage>> OocAsync(long userId, long adventureId, long before, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        return await MayReadAsync(connection, transaction, userId, adventureId, ct)
            ? Outcome<OocPage>.Ok(await OocAsync(connection, transaction, adventureId, before, ct))
            : Outcome<OocPage>.NotFound();
    }

    /// <summary>The rounds <paramref name="range"/> asks for; null when it names a round not told yet, or none before it.</summary>
    private static (int First, int Last)? Rounds(StoryRange range, int newest, List<StoryChapter> chapters, int? firstUnread) => range switch
    {
        StoryRange.Last(var rounds, var unread) => (Math.Max(0, newest - Math.Max(rounds, Math.Min(unread, newest - (firstUnread ?? newest) + 1)) + 1), newest),
        StoryRange.Before(var round, var count) when round >= 1 && round <= newest + 1 => (Math.Max(0, round - count), round - 1),
        StoryRange.ChapterOf(var round) when chapters.Find(c => c.FirstRound <= round && round <= c.LastRound) is { } chapter =>
            StorySlices.PartOf(chapter, round),
        _ => null,
    };

    internal static async Task<bool> MayReadAsync(SqliteConnection connection, SqliteTransaction transaction, long userId, long adventureId,
        CancellationToken ct) =>
        await AdventureStore.RoleAsync(connection, transaction, adventureId, userId, ct) is AdventureRole.Host or AdventureRole.Player;

    /// <summary>The newest round told: the newest whose DM turn started, else round 0 once the opening is written; null before that.</summary>
    private static async Task<int?> NewestRoundAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        // The opening has no dm_turn_started: its dm_turn is the first there is.
        await using var find = connection.Command(
            """
            SELECT json_extract(data, '$.round') FROM feed_events
            WHERE adventure_id = $id AND type IN ('dm_turn_started', 'dm_turn') ORDER BY id DESC LIMIT 1
            """, transaction).With("$id", adventureId);
        return (int?)(await find.ExecuteScalarAsync(ct) as long?);
    }

    private static async Task<List<(int First, int Last)>> ChaptersAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId,
        CancellationToken ct)
    {
        await using var find = connection.Command("SELECT first_round, last_round FROM chapters WHERE adventure_id = $id ORDER BY first_round", transaction)
            .With("$id", adventureId);
        await using var reader = await find.ExecuteReaderAsync(ct);
        var chapters = new List<(int, int)>();
        while (await reader.ReadAsync(ct))
        {
            chapters.Add((reader.GetInt32(0), reader.GetInt32(1)));
        }
        return chapters;
    }

    /// <summary>
    /// The events of rounds <paramref name="first"/> to <paramref name="last"/>, OOC chat aside: from the first one's start to the start of the round
    /// after the last one. What a turn's mechanics changed is taken by its round instead: it is applied once the turn is final, usually after
    /// the next round's DM turn started, and much later when its job was retried.
    /// </summary>
    private static async Task<List<StoryEvent>> EventsAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int first, int last,
        CancellationToken ct)
    {
        var start = first == 0 ? 0 : await StartAsync(connection, transaction, adventureId, first, ct) ?? long.MaxValue;
        var end = await StartAsync(connection, transaction, adventureId, last + 1, ct) ?? long.MaxValue;
        await using var find = connection.Command(
            """
            SELECT id, type, data FROM feed_events
            WHERE adventure_id = $id AND id >= $start
              AND CASE type WHEN 'ooc' THEN 0
                            WHEN 'mechanics_applied' THEN json_extract(data, '$.round') BETWEEN $first AND $last
                            ELSE id < $end END
            ORDER BY id
            """, transaction).With("$id", adventureId).With("$start", start).With("$end", end).With("$first", first).With("$last", last);
        return await ReadAsync(find, ct);
    }

    /// <summary>
    /// Where round <paramref name="round"/> (1 or later) starts in the feed: its first <c>dm_turn_started</c>; null when it is not told yet. Read from
    /// the feed's end, so the newest rounds are found at once however long the story is.
    /// </summary>
    private static async Task<long?> StartAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, int round, CancellationToken ct)
    {
        await using var find = connection.Command(
            """
            SELECT id FROM feed_events
            WHERE adventure_id = $id AND type = 'dm_turn_started' AND id > COALESCE(
                (SELECT id FROM feed_events WHERE adventure_id = $id AND type = 'dm_turn_started' AND json_extract(data, '$.round') < $round
                 ORDER BY id DESC LIMIT 1), 0)
            ORDER BY id LIMIT 1
            """, transaction).With("$id", adventureId).With("$round", round);
        return await find.ExecuteScalarAsync(ct) as long?;
    }

    private static async Task<OocPage> OocAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, long before, CancellationToken ct)
    {
        // One more than a page, to know whether there are older ones.
        await using var find = connection.Command(
            "SELECT id, type, data FROM feed_events WHERE adventure_id = $id AND type = $type AND id < $before ORDER BY id DESC LIMIT $limit", transaction)
            .With("$id", adventureId).With("$type", FeedEventTypes.Ooc).With("$before", before).With("$limit", StorySlices.OocMessages + 1);
        var messages = await ReadAsync(find, ct);
        var more = messages.Count > StorySlices.OocMessages;
        if (more)
        {
            messages.RemoveAt(messages.Count - 1);
        }
        messages.Reverse();
        return new OocPage(messages, more);
    }

    private static async Task<long> ThroughAsync(SqliteConnection connection, SqliteTransaction transaction, long adventureId, CancellationToken ct)
    {
        await using var find = connection.Command("SELECT MAX(id) FROM feed_events WHERE adventure_id = $id", transaction).With("$id", adventureId);
        return await find.ExecuteScalarAsync(ct) as long? ?? 0;
    }

    private static async Task<List<StoryEvent>> ReadAsync(SqliteCommand find, CancellationToken ct)
    {
        await using var reader = await find.ExecuteReaderAsync(ct);
        var events = new List<StoryEvent>();
        while (await reader.ReadAsync(ct))
        {
            events.Add(new StoryEvent(reader.GetInt64(0), reader.GetString(1), JsonElement.Parse(reader.GetString(2))));
        }
        return events;
    }
}
