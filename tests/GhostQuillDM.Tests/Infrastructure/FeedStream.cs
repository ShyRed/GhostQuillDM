using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.ServerSentEvents;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>An open adventure stream (GET /api/adventures/{id}/events), read one event at a time like a browser would.</summary>
public sealed class FeedStream : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How much of an event's data an error message quotes: enough for a round, an attempt and an error code.</summary>
    private const int QuotedData = 120;

    /// <summary>How many entries an error message lists, the newest ones.</summary>
    internal const int ListedEntries = 30;

    private readonly CancellationTokenSource _abort = new();
    private readonly long _opened = Stopwatch.GetTimestamp();

    /// <summary>Every event read so far, pings included, and how long after the opening of the stream it was read.</summary>
    private readonly List<(TimeSpan At, string Type, string Data)> _read = [];
    private IAsyncEnumerator<SseItem<string>>? _events;
    private Task<bool>? _pending;

    private FeedStream(HttpResponseMessage response) => Response = response;

    public HttpResponseMessage Response { get; }

    public HttpStatusCode StatusCode => Response.StatusCode;

    /// <summary>Opens the stream; <paramref name="lastEventId"/> is sent as the Last-Event-ID header, as EventSource does on reconnect.</summary>
    public static async Task<FeedStream> OpenAsync(HttpClient client, long adventureId, string? lastEventId = null, string query = "")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/adventures/{adventureId}/events{query}");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (lastEventId is not null)
        {
            request.Headers.Add("Last-Event-ID", lastEventId);
        }
        var stream = new FeedStream(await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead));
        if (stream.StatusCode == HttpStatusCode.OK)
        {
            var body = await stream.Response.Content.ReadAsStreamAsync();
            stream._events = SseParser.Create(body).EnumerateAsync(stream._abort.Token).GetAsyncEnumerator();
        }
        return stream;
    }

    /// <summary>
    /// What the stream brought so far, for error messages: each event with its time since the stream was opened and the start of its data; a run of
    /// events of one type (a streaming turn's deltas) is one entry with their number. Only the newest <see cref="ListedEntries"/> entries are listed.
    /// </summary>
    public string History => $"The stream brought {Describe(_read)}; now it is {Seconds(Stopwatch.GetElapsedTime(_opened))}.";

    internal static string Describe(IReadOnlyList<(TimeSpan At, string Type, string Data)> read)
    {
        var entries = new List<string>();
        for (var i = 0; i < read.Count;)
        {
            var (first, type, data) = read[i];
            var count = read.Skip(i).TakeWhile(e => e.Type == type).Count();
            entries.Add(count == 1
                ? $"{Seconds(first)} {type} {(data.Length > QuotedData ? data[..QuotedData] + "…" : data)}".TrimEnd()
                : $"{Seconds(first)} to {Seconds(read[i + count - 1].At)} {count} x {type}");
            i += count;
        }
        var left = entries.Count - ListedEntries;
        return entries.Count == 0 ? "nothing" : (left > 0 ? $"({left} earlier entries left out) " : "") + string.Join("; ", entries.TakeLast(ListedEntries));
    }

    private static string Seconds(TimeSpan at) => string.Create(CultureInfo.InvariantCulture, $"+{at.TotalSeconds:0.00}s");

    /// <summary>
    /// The next event other than a keep-alive ping (unless <paramref name="pings"/>), or null once the server has ended the stream. A
    /// <see cref="TimeoutException"/> says what came before (<see cref="History"/>).
    /// </summary>
    public async Task<SseEvent?> NextAsync(TimeSpan? timeout = null, bool pings = false)
    {
        var wait = timeout ?? DefaultTimeout;
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero || await NextRawAsync(remaining) is not { } moved)
            {
                throw new TimeoutException(string.Create(CultureInfo.InvariantCulture, $"No event for {wait.TotalSeconds:0.##} s. {History}"));
            }
            if (!moved)
            {
                return null;
            }
            var item = _events!.Current;
            if (pings || item.EventType != "ping")
            {
                return new SseEvent(item.EventType, item.Data, item.EventId);
            }
        }
    }

    /// <summary>The next <paramref name="count"/> events.</summary>
    public async Task<List<SseEvent>> NextAsync(int count)
    {
        var events = new List<SseEvent>();
        for (var i = 0; i < count; i++)
        {
            events.Add(await NextAsync() ?? throw new InvalidOperationException($"The stream ended after {i} events."));
        }
        return events;
    }

    /// <summary>True if no event other than a ping arrives within <paramref name="wait"/> (the stream may stay open).</summary>
    public async Task<bool> QuietForAsync(TimeSpan wait)
    {
        try
        {
            return await NextAsync(wait) is null;
        }
        catch (TimeoutException)
        {
            return true;
        }
    }

    /// <summary>Waits for the server to end the stream, skipping pings; fails if a real event arrives first.</summary>
    public async Task<bool> EndsWithinAsync(TimeSpan wait)
    {
        try
        {
            var next = await NextAsync(wait);
            if (next is not null)
            {
                throw new InvalidOperationException($"Unexpected event {next.Type}: {next.Data}");
            }
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Reads (and discards) events until the server ends the stream; false if it is still open after <paramref name="wait"/>.</summary>
    public async Task<bool> DrainUntilEndAsync(TimeSpan wait)
    {
        var deadline = DateTime.UtcNow + wait;
        try
        {
            while (await NextAsync(deadline - DateTime.UtcNow) is not null)
            {
                if (DateTime.UtcNow >= deadline)
                {
                    return false;
                }
            }
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Whether another event was read (false: the stream has ended), or null if neither happened within <paramref name="timeout"/>.</summary>
    private async Task<bool?> NextRawAsync(TimeSpan timeout)
    {
        // A read that times out stays pending and is picked up by the next call, so no event is lost.
        _pending ??= _events!.MoveNextAsync().AsTask();
        bool moved;
        try
        {
            moved = await _pending.WaitAsync(timeout);
        }
        catch (TimeoutException) when (!_pending.IsFaulted)
        {
            return null;
        }
        _pending = null;
        if (moved)
        {
            _read.Add((Stopwatch.GetElapsedTime(_opened), _events!.Current.EventType, _events.Current.Data));
        }
        return moved;
    }

    public async ValueTask DisposeAsync()
    {
        await _abort.CancelAsync();
        if (_events is not null)
        {
            try
            {
                if (_pending is not null)
                {
                    await _pending;
                }
            }
            catch (OperationCanceledException)
            {
                // expected: the read was aborted
            }
            catch (IOException)
            {
                // expected: the connection was aborted
            }
            await _events.DisposeAsync();
        }
        Response.Dispose();
        _abort.Dispose();
    }
}
