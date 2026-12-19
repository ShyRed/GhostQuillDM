using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Feed;

/// <summary>
/// One event of an adventure feed (ADR-0013). <see cref="Type"/> is the SSE event name and <see cref="Data"/> the JSON payload,
/// sent as stored.
/// <list type="bullet">
/// <item>A <b>persisted</b> event has an <see cref="Id"/> above 0: the SSE event id. Its <see cref="LiveKey"/>, if set, names the live
/// text it finishes (e.g. the streamed DM turn whose final text it carries).</item>
/// <item>A <b>live-only</b> event has <see cref="Id"/> 0 and no SSE id, so it never moves a client's Last-Event-ID: keep-alives, the
/// reset notice, and the snapshot and deltas of a live text, which name it in <see cref="LiveKey"/>.</item>
/// </list>
/// </summary>
public sealed record FeedEvent(long Id, string Type, string Data, string? LiveKey = null)
{
    /// <summary>The keep-alive sent while nothing happens.</summary>
    public static readonly FeedEvent KeepAlive = new(0, "ping", "");

    /// <summary>
    /// Sent before the replay when the client's cursor lies beyond every id this database handed out (it was restored or
    /// replaced): the client drops what it shows, and the whole feed follows.
    /// </summary>
    public static readonly FeedEvent Reset = new(0, "reset", "{}");

    public bool IsLive => Id == 0;
}

/// <summary>Reads and appends the events of adventure feeds (table <c>feed_events</c>).</summary>
public sealed class FeedStore(Db db)
{
    /// <summary>How many events one replay query reads, so a long replay never holds a read transaction open for long.</summary>
    internal const int PageSize = 200;

    /// <summary>Appends an event in its own transaction.</summary>
    public async Task<FeedEvent> AppendAsync(long adventureId, string type, string data, DateTimeOffset now, string? liveKey = null,
        CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        return await AppendAsync(connection, null, adventureId, type, data, now, liveKey, ct);
    }

    /// <summary>
    /// Appends an event inside the caller's transaction, so a command can store its change (e.g. an event log row) and the feed
    /// event atomically. Publish the returned event to the <see cref="FeedHub"/> only after the commit.
    /// </summary>
    public static async Task<FeedEvent> AppendAsync(SqliteConnection connection, SqliteTransaction? transaction, long adventureId,
        string type, string data, DateTimeOffset now, string? liveKey = null, CancellationToken ct = default)
    {
        await using var insert = connection.Command(
            """
            INSERT INTO feed_events (adventure_id, type, data, live_key, created_at) VALUES ($adventure, $type, $data, $live, $now)
            RETURNING id
            """, transaction)
            .With("$adventure", adventureId)
            .With("$type", type)
            .With("$data", data)
            .With("$live", liveKey)
            .With("$now", now.ToString("O", CultureInfo.InvariantCulture));
        var id = (long)(await insert.ExecuteScalarAsync(ct))!;
        return new FeedEvent(id, type, data, liveKey);
    }

    /// <summary>The adventure's events after <paramref name="afterId"/>, oldest first, at most <see cref="PageSize"/>.</summary>
    public async Task<List<FeedEvent>> ReadAfterAsync(long adventureId, long afterId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "SELECT id, type, data, live_key FROM feed_events WHERE adventure_id = $adventure AND id > $after ORDER BY id LIMIT $limit")
            .With("$adventure", adventureId)
            .With("$after", afterId)
            .With("$limit", PageSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var events = new List<FeedEvent>();
        while (await reader.ReadAsync(ct))
        {
            events.Add(new FeedEvent(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetNullableString(3)));
        }
        return events;
    }

    /// <summary>The highest id this database ever handed out to a feed event (0 if none); ids are never reused.</summary>
    public async Task<long> NewestIdAsync(CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command("SELECT seq FROM sqlite_sequence WHERE name = 'feed_events'");
        return await command.ExecuteScalarAsync(ct) as long? ?? 0;
    }
}
