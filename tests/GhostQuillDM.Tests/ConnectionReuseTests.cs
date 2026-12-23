using System.Net;
using System.Net.Sockets;
using System.Text;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Tests;

/// <summary>
/// Every LLM call has a connection of its own (#78). A server may close a connection once it has answered, without announcing it: over HTTP/1.0
/// that is the rule (RFC 9112 §9.3), over HTTP/1.1 it happens when its idle time runs out. .NET pools the connection in both cases, and a call sent
/// into it before the close arrives fails as <c>connection_failed (ResponseEnded)</c>, as a request with a body is not sent again.
/// </summary>
public sealed class ConnectionReuseTests
{
    [Theory]
    [InlineData("HTTP/1.0")]
    [InlineData("HTTP/1.1")]
    public async Task A_call_right_after_another_does_not_use_a_connection_the_server_is_about_to_close(string version)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = AnswerOncePerConnectionAsync(listener, version, calls: 3, stop.Token);
        using var http = LlmClient.CreateHttpClient();
        var client = new LlmClient(http, TimeSpan.FromSeconds(30));
        var endpoint = new LlmEndpoint($"http://{listener.LocalEndpoint}/v1", null, "model");

        for (var call = 1; call <= 3; call++)
        {
            Assert.Equal("Hi", (await client.ChatAsync(endpoint, [new("user", "Hello")], ct: stop.Token)).Content);
        }

        Assert.Equal(0, await server);
    }

    /// <summary>
    /// Answers one request on each of <paramref name="calls"/> connections, then closes the connection as soon as the client closes it or sends
    /// something more, which gets no answer: the server whose close is always still under way when the next request comes. Returns how many
    /// connections were used again.
    /// </summary>
    private static async Task<int> AnswerOncePerConnectionAsync(TcpListener listener, string version, int calls, CancellationToken ct)
    {
        const string body = """{"model":"model","choices":[{"index":0,"message":{"role":"assistant","content":"Hi"},"finish_reason":"stop"}]}""";
        var usedAgain = 0;
        for (var call = 0; call < calls; call++)
        {
            using var connection = await listener.AcceptTcpClientAsync(ct);
            var stream = connection.GetStream();
            await ReadRequestAsync(stream, ct);
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes($"{version} 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}"), ct);
            if (await stream.ReadAsync(new byte[64 * 1024], ct) > 0)
            {
                usedAgain++;
            }
        }
        return usedAgain;
    }

    /// <summary>Reads one request with a <c>Content-Length</c> to its end.</summary>
    private static async Task ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        const string lengthHeader = "Content-Length: ";
        var buffer = new byte[64 * 1024];
        var read = 0;
        while (true)
        {
            var received = await stream.ReadAsync(buffer.AsMemory(read), ct);
            Assert.NotEqual(0, received);
            read += received;
            var text = Encoding.ASCII.GetString(buffer, 0, read);
            var headersEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headersEnd < 0)
            {
                continue;
            }
            var at = text.IndexOf(lengthHeader, StringComparison.OrdinalIgnoreCase) + lengthHeader.Length;
            var length = int.Parse(text[at..text.IndexOf('\r', at)], System.Globalization.CultureInfo.InvariantCulture);
            if (read >= headersEnd + 4 + length)
            {
                return;
            }
        }
    }
}
