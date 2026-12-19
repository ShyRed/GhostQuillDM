using System.Net;
using System.Net.ServerSentEvents;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>An open adventure stream (GET /api/adventures/{id}/events), read one event at a time like a browser would.</summary>
public sealed class FeedStream : IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _abort = new();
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

    /// <summary>The next event other than a keep-alive ping (unless <paramref name="pings"/>), or null once the server has ended the stream.</summary>
    public async Task<SseEvent?> NextAsync(TimeSpan? timeout = null, bool pings = false)
    {
        var deadline = DateTime.UtcNow + (timeout ?? DefaultTimeout);
        while (true)
        {
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException("No event arrived in time.");
            }
            if (!await NextRawAsync(remaining))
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

    private async Task<bool> NextRawAsync(TimeSpan timeout)
    {
        // A read that times out stays pending and is picked up by the next call, so no event is lost.
        _pending ??= _events!.MoveNextAsync().AsTask();
        var moved = await _pending.WaitAsync(timeout);
        _pending = null;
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
