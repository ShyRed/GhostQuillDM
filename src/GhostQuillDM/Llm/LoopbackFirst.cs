using System.Net;
using System.Net.Sockets;

namespace GhostQuillDM.Llm;

/// <summary>
/// How the LLM client opens connections: a loopback name (<c>localhost</c>, <c>localhost.</c>, <c>*.localhost</c>, which resolve to the
/// loopback addresses by RFC 6761) connects to 127.0.0.1 and ::1 at once and takes whichever answers first; every other host connects as
/// <see cref="SocketsHttpHandler"/> does by default.
/// <para>
/// On Windows, <c>localhost</c> resolves to ::1 first, and a refused connect there takes about 2 s before <see cref="SocketsHttpHandler"/>
/// tries IPv4, because it does not race the address families (dotnet/runtime#26177). LM Studio listens on 127.0.0.1 only, and
/// every LLM call opens a connection of its own (#78), so every call would pay those 2 s (docs/research/local-llm-servers.md §6). Trying IPv4 first would
/// only move the delay to servers that listen on ::1 alone, so both are tried in parallel ("Happy Eyeballs" in small), each for at most
/// <see cref="AttemptTimeout"/>, and the loser is cancelled. The UI hint and the README suggest 127.0.0.1 anyway.
/// </para>
/// </summary>
internal static class LoopbackFirst
{
    /// <summary>How long one loopback connect may take: a local server accepts in microseconds, so longer means it hangs.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var target = context.DnsEndPoint;
        if (!IsLoopbackName(target.Host))
        {
            return new NetworkStream(await OpenAsync(target, ct), ownsSocket: true);
        }
        return new NetworkStream(await RaceAsync(target.Port, ct), ownsSocket: true);
    }

    /// <summary>Whether <paramref name="host"/> is a name that always means this machine.</summary>
    internal static bool IsLoopbackName(string host)
    {
        var name = host.TrimEnd('.');
        return string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Connects to 127.0.0.1 and ::1 at once; the first to connect wins, the other is cancelled and closed.</summary>
    private static async Task<Socket> RaceAsync(int port, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = new List<Task<Socket>>
        {
            AttemptAsync(new IPEndPoint(IPAddress.Loopback, port), race.Token),
            AttemptAsync(new IPEndPoint(IPAddress.IPv6Loopback, port), race.Token),
        };
        SocketException? failure = null;
        try
        {
            while (attempts.Count > 0)
            {
                var done = await Task.WhenAny(attempts);
                attempts.Remove(done);
                try
                {
                    return await done;
                }
                catch (SocketException ex)
                {
                    failure ??= ex;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // This attempt timed out (it hangs); the other may still connect.
                    failure ??= new SocketException((int)SocketError.TimedOut);
                }
            }
            ct.ThrowIfCancellationRequested();
            throw failure!;
        }
        finally
        {
            // However the race ended (a winner, a failure, the caller's cancellation), stop what is left; an attempt that connects at the
            // same instant still closes its socket, and a failed one is observed.
            await race.CancelAsync();
            foreach (var loser in attempts)
            {
                _ = loser.ContinueWith(static t => Discard(t), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>Closes the socket of an attempt that lost the race, or observes its failure.</summary>
    private static void Discard(Task<Socket> attempt)
    {
        if (attempt.IsCompletedSuccessfully)
        {
            attempt.Result.Dispose();
        }
        else
        {
            _ = attempt.Exception;
        }
    }

    /// <summary>One loopback connect, given up after <see cref="AttemptTimeout"/>.</summary>
    private static async Task<Socket> AttemptAsync(IPEndPoint endPoint, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AttemptTimeout);
        return await OpenAsync(endPoint, timeout.Token);
    }

    /// <summary>Connects a fresh socket, with Nagle off as the default handler does; a socket that fails to connect is closed.</summary>
    private static async Task<Socket> OpenAsync(EndPoint endPoint, CancellationToken ct)
    {
        var socket = endPoint is DnsEndPoint
            ? new Socket(SocketType.Stream, ProtocolType.Tcp)
            : new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            await socket.ConnectAsync(endPoint, ct);
        }
        catch (SocketException)
        {
            socket.Dispose();
            throw;
        }
        catch (OperationCanceledException)
        {
            socket.Dispose();
            throw;
        }
        return socket;
    }
}
