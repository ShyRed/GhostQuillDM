using System.Net;
using System.Net.Sockets;

namespace GhostQuillDM.Llm;

/// <summary>
/// How the LLM client opens connections: <c>localhost</c> tries IPv4 (127.0.0.1) before IPv6 (::1), every other host connects as
/// <see cref="SocketsHttpHandler"/> does by default.
/// <para>
/// On Windows, <c>localhost</c> resolves to ::1 first, and a refused IPv6 connect takes about 2 s before the IPv4 fallback, because
/// <see cref="SocketsHttpHandler"/> does not race the address families (dotnet/runtime#26177). LM Studio listens on 127.0.0.1 only and
/// closes idle connections after 5 s, so every DM turn would pay those 2 s again (docs/research/local-llm-servers.md §6). The UI hint and
/// the README suggest 127.0.0.1 for the same reason; this keeps an existing <c>localhost</c> provider fast as well.
/// </para>
/// </summary>
internal static class LoopbackFirst
{
    public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var target = context.DnsEndPoint;
        if (!string.Equals(target.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return await OpenAsync(target, ct);
        }
        try
        {
            return await OpenAsync(new IPEndPoint(IPAddress.Loopback, target.Port), ct);
        }
        catch (SocketException)
        {
            // Nothing listens on IPv4 loopback: the server may listen on ::1 only.
            return await OpenAsync(new IPEndPoint(IPAddress.IPv6Loopback, target.Port), ct);
        }
    }

    /// <summary>Connects a fresh socket (a failed one cannot be reused on every platform), with Nagle off as the default handler does.</summary>
    private static async ValueTask<Stream> OpenAsync(EndPoint endPoint, CancellationToken ct)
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
        // The stream owns the connected socket from here on.
        return new NetworkStream(socket, ownsSocket: true);
    }
}
