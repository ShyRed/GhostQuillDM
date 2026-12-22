using System.Net;
using System.Net.Sockets;
using GhostQuillDM.Llm;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GhostQuillDM.Tests.Infrastructure.FakeLlmServer;

namespace GhostQuillDM.Tests;

/// <summary>
/// Why an LLM call could not connect or timed out (#65, spec §7): one line of the server log from <see cref="LlmGateway"/>, whatever the call was
/// for, with names of enums only (never remote text, an exception's message, an address or story text), and the same names in the call log.
/// </summary>
public sealed class ConnectionFailureLogTests : IAsyncDisposable
{
    private const string StoryText = "SECRET-STORY";
    private static readonly ChatMessage[] Messages = [new("system", $"You are the DM. {StoryText}"), new("user", $"What happens? {StoryText}")];

    private readonly CapturedLogs _logs = new();
    private readonly TestApp _app;
    private FakeLlmServer? _llm;

    public ConnectionFailureLogTests() => _app = new TestApp(services: s => s.AddSingleton<ILoggerProvider>(_logs), settings: new Dictionary<string, string>
    {
        ["GhostQuill:LlmIdleTimeout"] = "00:00:01",
        ["GhostQuill:LlmRetryDelay"] = "00:00:00",
    });

    public async ValueTask DisposeAsync()
    {
        _app.Dispose();
        _logs.Dispose();
        if (_llm is not null)
        {
            await _llm.DisposeAsync();
        }
    }

    private LlmGateway Gateway => _app.Services.GetRequiredService<LlmGateway>();

    private async Task<LlmTarget> Server(Func<HttpContext, Task> script)
    {
        _llm = await StartAsync(script);
        return Target(_llm.BaseUrl);
    }

    private static LlmTarget Target(string baseUrl) => new(1, new LlmEndpoint(baseUrl, "SECRET-KEY", "SECRET-MODEL"), "SECRET-PROVIDER");

    /// <summary>A port of this machine nothing listens on: it was free a moment ago.</summary>
    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Makes the call the way the DM (<c>stream</c>), the Archivist (<c>json</c>) or the embedder (<c>embed</c>) does.</summary>
    private async Task Call(string how, LlmTarget target, TimeSpan? cap = null, CancellationToken ct = default)
    {
        var limit = cap ?? TimeSpan.FromSeconds(30);
        switch (how)
        {
            case "stream":
                await foreach (var _ in Gateway.StreamChatAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.DmTurn, 7, 3), Messages,
                    callTimeout: limit, ct: ct))
                {
                    // Read to the end: only how the call ends matters.
                }
                break;
            case "json":
                await Gateway.ChatJsonAsync(target, LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Archivist, 7, 3), "en", Messages,
                    JsonSchema.Object(("mood", JsonSchema.String())), AppJsonContext.Default.JsonTestReply, callTimeout: limit, ct: ct);
                break;
            case "embed":
                await Gateway.EmbedAsync(new EmbeddingTarget(target.ProviderId, target.ProviderName, target.Endpoint, 768, EmbeddingPrefixes.None),
                    LlmJobPriority.Background, new LlmCallInfo(LlmPurposes.Embedding, 7, 3), [StoryText], limit, ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(how));
        }
    }

    /// <summary>The one line about the failed call; no line of the log holds story text, a key, a name, an address or an exception's words.</summary>
    private string TheLine()
    {
        var all = _logs.Messages;
        string[] secrets = ["SECRET-", "127.0.0.1", "refused", "SendAsync", "sending the request"];
        var ours = all.Where(m => !m.Contains("Now listening", StringComparison.Ordinal)).ToList();
        Assert.All(secrets, secret => Assert.DoesNotContain(ours, m => m.Contains(secret, StringComparison.Ordinal)));
        return Assert.Single(all, m => m.StartsWith("The LLM call ", StringComparison.Ordinal));
    }

    private static string Purpose(string how) => how switch { "stream" => "dm_turn", "json" => "archivist", _ => "embedding" };

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    [InlineData("embed")]
    public async Task A_refused_connection_is_logged_with_its_error_and_its_socket_error(string how)
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => Call(how, Target($"http://127.0.0.1:{UnusedPort()}/v1")));

        Assert.Equal($"The LLM call {Purpose(how)} failed: connection_failed (ConnectionError, ConnectionRefused). Adventure 7, round 3, provider 1.", TheLine());
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    [InlineData("embed")]
    public async Task A_connection_dropped_before_the_answer_is_logged_with_what_broke_it(string how)
    {
        var target = await Server(Refuse());
        _llm!.Embeddings = Refuse();

        await Assert.ThrowsAsync<HttpRequestException>(() => Call(how, target));

        // The operating system tells the client of an end of the stream or of a reset, as it happens to see the drop.
        Assert.Matches($@"^The LLM call {Purpose(how)} failed: connection_failed \((ResponseEnded|Unknown, Connection(Reset|Aborted))\)\. "
            + @"Adventure 7, round 3, provider 1\.$", TheLine());
    }

    [Fact]
    public async Task A_dropped_dm_turn_leaves_one_line_and_its_kind_in_the_call_log_without_the_players_words()
    {
        await using var table = await Table.CreateAsync(_app, Sequence(Reply("The bible."), Reply("The opening."), Refuse(), Reply("The tide answers.")));
        await table.StartOk();
        await table.WaitForPhaseAsync(1, "players");
        await table.ActOk(table.Bob, 1, $"Mira whispers {StoryText}.");
        await table.WaitForPhaseAsync(2, "players");

        // The DM's work logs that it tries again, not the same failure a second time.
        string[] lines = [TheLine(), $"The DM's call for adventure {table.Id} is tried once more after connection_failed."];
        Assert.Equal(lines, _logs.Messages.Where(m => m.Contains("connection_failed", StringComparison.Ordinal)));
        Assert.DoesNotContain(_logs.Messages, m => m.Contains(Table.Premise, StringComparison.Ordinal));
        var failed = Assert.Single(await table.Admin.WaitForCallsAsync(table.Id, 4), c => c.Outcome == "connection_failed");
        Assert.Matches("^(ResponseEnded|Unknown, Connection(Reset|Aborted)): .", (await table.Admin.CallOk(failed.Id)).Error);
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    public async Task A_connection_dropped_in_the_middle_of_the_reply_is_logged_as_lost(string how)
    {
        var target = await Server(async context =>
        {
            context.Response.ContentType = how == "stream" ? "text/event-stream" : "application/json";
            await context.Response.WriteAsync(how == "stream" ? "data: {}\n\n" : "{\"choices\":");
            await context.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            context.Abort();
        });

        await Assert.ThrowsAsync<LlmException>(() => Call(how, target));

        Assert.Matches($@"^The LLM call {Purpose(how)} failed: connection_lost \((ResponseEnded|Connection(Reset|Aborted))\)\. ", TheLine());
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    public async Task A_provider_that_goes_silent_is_logged_as_an_idle_timeout(string how)
    {
        var target = await Server(async context =>
        {
            context.Response.ContentType = how == "stream" ? "text/event-stream" : "application/json";
            await context.Response.Body.FlushAsync();
            await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { });
        });

        await Assert.ThrowsAsync<LlmException>(() => Call(how, target));

        Assert.StartsWith($"The LLM call {Purpose(how)} failed: timeout (Idle). ", TheLine());
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    [InlineData("embed")]
    public async Task A_call_past_its_cap_is_logged_as_that(string how)
    {
        var target = await Server(Silence);
        _llm!.Embeddings = Silence;

        await Assert.ThrowsAsync<LlmException>(() => Call(how, target, cap: TimeSpan.FromMilliseconds(500)));

        Assert.StartsWith($"The LLM call {Purpose(how)} failed: timeout (CallCap). ", TheLine());
    }

    [Fact]
    public async Task An_embedding_whose_cap_passed_in_the_queue_is_logged_as_never_made()
    {
        var target = new EmbeddingTarget(1, "SECRET-PROVIDER", Target("http://127.0.0.1:1/v1").Endpoint, 768, EmbeddingPrefixes.None);

        await Assert.ThrowsAsync<LlmException>(() => Gateway.EmbedAsync(target, LlmJobPriority.Interactive, new LlmCallInfo(LlmPurposes.Embedding, 7),
            [StoryText], TimeSpan.Zero, capIncludesQueue: true));

        Assert.Equal("The LLM call embedding failed: timeout (QueueWait). Adventure 7, round none, provider 1.", TheLine());
    }

    [Theory]
    [InlineData("stream")]
    [InlineData("json")]
    [InlineData("embed")]
    public async Task A_call_the_app_cancels_is_no_failure_to_log(string how)
    {
        var arrived = new TaskCompletionSource();
        Func<HttpContext, Task> hold = context =>
        {
            arrived.TrySetResult();
            return Silence(context);
        };
        var target = await Server(hold);
        _llm!.Embeddings = hold;
        using var cancel = new CancellationTokenSource();

        var call = Call(how, target, ct: cancel.Token);
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        Assert.DoesNotContain(_logs.Messages, m => m.StartsWith("The LLM call ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failure_that_is_none_of_the_connection_stays_out_of_the_line()
    {
        var target = await Server(Failing("http_500"));

        await Assert.ThrowsAsync<LlmException>(() => Call("stream", target));

        Assert.DoesNotContain(_logs.Messages, m => m.StartsWith("The LLM call ", StringComparison.Ordinal));
    }

    /// <summary>The client's own two waits before an answer, told apart: for the connection, and for the response's headers.</summary>
    [Theory]
    [InlineData(true, "Connect")]
    [InlineData(false, "Headers")]
    public async Task A_connect_timeout_is_told_from_a_server_that_does_not_answer(bool hangsConnecting, string kind)
    {
        var target = await Server(Silence);
        using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromMilliseconds(hangsConnecting ? 300 : 20_000) };
        if (hangsConnecting)
        {
            handler.ConnectCallback = async (_, ct) =>
            {
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("Never connects.");
            };
        }
        using var http = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        var client = new LlmClient(http, TimeSpan.FromSeconds(30), headersTimeout: TimeSpan.FromMilliseconds(hangsConnecting ? 20_000 : 300));

        var failure = await Assert.ThrowsAsync<LlmException>(() => client.ChatAsync(target.Endpoint, Messages));

        Assert.Equal((LlmErrors.Timeout, false, kind), (failure.Code, failure.Stalled, LlmFailures.KindOf(failure)));
    }

    /// <summary>Takes the request and never answers, until the client gives up.</summary>
    private static Task Silence(HttpContext context) =>
        Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted).ContinueWith(_ => { });
}
