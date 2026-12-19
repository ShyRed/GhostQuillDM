using System.Globalization;
using GhostQuillDM.Data;

namespace GhostQuillDM.Feed;

/// <summary>
/// One persisted event of an adventure feed (ADR-0013). <see cref="Id"/> is the SSE event id, <see cref="Type"/> the SSE event
/// name and <see cref="Data"/> the JSON payload, sent as stored.
/// </summary>
public sealed record FeedEvent(long Id, string Type, string Data)
{
    /// <summary>The keep-alive sent while nothing happens; it has no id, so it never moves a client's Last-Event-ID.</summary>
    public static readonly FeedEvent KeepAlive = new(0, "ping", "");
}

/// <summary>Reads and appends the events of adventure feeds (table <c>feed_events</c>).</summary>
public sealed class FeedStore(Db db)
{
    /// <summary>How many events one replay query reads, so a long replay never holds a read transaction open for long.</summary>
    internal const int PageSize = 200;

    public async Task<FeedEvent> AppendAsync(long adventureId, string type, string data, DateTimeOffset now, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var insert = connection.Command(
            """
            INSERT INTO feed_events (adventure_id, type, data, created_at) VALUES ($adventure, $type, $data, $now)
            RETURNING id
            """)
            .With("$adventure", adventureId)
            .With("$type", type)
            .With("$data", data)
            .With("$now", now.ToString("O", CultureInfo.InvariantCulture));
        var id = (long)(await insert.ExecuteScalarAsync(ct))!;
        return new FeedEvent(id, type, data);
    }

    /// <summary>The adventure's events after <paramref name="afterId"/>, oldest first, at most <see cref="PageSize"/>.</summary>
    public async Task<List<FeedEvent>> ReadAfterAsync(long adventureId, long afterId, CancellationToken ct = default)
    {
        await using var connection = await db.OpenAsync(ct);
        await using var command = connection.Command(
            "SELECT id, type, data FROM feed_events WHERE adventure_id = $adventure AND id > $after ORDER BY id LIMIT $limit")
            .With("$adventure", adventureId)
            .With("$after", afterId)
            .With("$limit", PageSize);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var events = new List<FeedEvent>();
        while (await reader.ReadAsync(ct))
        {
            events.Add(new FeedEvent(reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        return events;
    }
}
