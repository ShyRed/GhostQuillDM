using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// The real server, in-process (as the integration tests host it), on its own data directory: the harness plays through its HTTP API and its LLM
/// calls go to the configured provider for real. Its settings differ from a server's defaults only where a scripted run needs it:
/// <list type="bullet">
/// <item>No rate limits that a script would hit (sign-ins, joins, actions), and cheap password hashes for the run's own users.</item>
/// <item>A DM turn waits for the Archivist as long as <see cref="HarnessOptions.TurnTimeout"/>, not one minute, so every turn reads the memory of
/// the rounds before it, however slow the model: the run measures memory, not a race.</item>
/// <item>A failed turn-final job is tried <see cref="FinalAttempts"/> times, <see cref="FinalRetryDelay"/> apart at first (not 8 times over about an
/// hour), so a round whose Archivist reply never validates is given up within seconds and the run goes on (<see cref="AdventureRun"/> skips it).</item>
/// <item>The embedder sweeps for memories without a vector every <see cref="EmbeddingSweep"/>, not every minute: a round archived while a batch
/// was out is embedded seconds later, so probes do not wait a minute for it.</item>
/// <item>Only warnings and errors are logged, but for the fresh server's notice that it has no users yet. The Data Protection warning that the key
/// ring is stored unencrypted stays: it is true, and the run deletes the key ring at its end (<see cref="KeyScrub"/>).</item>
/// </list>
/// </summary>
internal sealed class HarnessHost(string dataDirectory, TimeSpan archivistWait, TextWriter log) : WebApplicationFactory<Program>
{
    /// <summary>How many times a turn-final job is tried before it is given up.</summary>
    public const int FinalAttempts = 3;

    /// <summary>How long a failed turn-final job waits before its first retry (each further one twice as long).</summary>
    public static readonly TimeSpan FinalRetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>How often the embedder looks for memories without a vector.</summary>
    public static readonly TimeSpan EmbeddingSweep = TimeSpan.FromSeconds(5);

    /// <summary>The server's database in its data folder.</summary>
    public string DatabasePath => Path.Join(dataDirectory, "ghostquill.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Harness");
        // The factory looks for the server's project folder from the working folder, which a tool may be started anywhere in; the server needs no
        // content of its own there (its UI and templates are embedded), so its content root is the harness's folder.
        builder.UseContentRoot(AppContext.BaseDirectory);
        builder.UseSetting("GhostQuill:DataDirectory", dataDirectory);
        builder.UseSetting("GhostQuill:PasswordIterations", "1000");
        builder.UseSetting("GhostQuill:AuthRequestsPerMinute", "100000");
        builder.UseSetting("GhostQuill:JoinRequestsPerMinute", "100000");
        builder.UseSetting("GhostQuill:ActionsPerMinute", "100000");
        builder.UseSetting("GhostQuill:ArchivistWaitTimeout", archivistWait.ToString("c", CultureInfo.InvariantCulture));
        builder.UseSetting("GhostQuill:TurnFinalMaxAttempts", FinalAttempts.ToString(CultureInfo.InvariantCulture));
        builder.UseSetting("GhostQuill:TurnFinalRetryDelay", FinalRetryDelay.ToString("c", CultureInfo.InvariantCulture));
        builder.UseSetting("GhostQuill:EmbeddingSweepInterval", EmbeddingSweep.ToString("c", CultureInfo.InvariantCulture));
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Warning");
        // A fresh server's notice that it has no users yet says nothing about a run: its users are the run's own.
        builder.UseSetting("Logging:LogLevel:GhostQuillDM", "Error");
        foreach (var area in new[] { "Turns", "Memory", "Llm" })
        {
            builder.UseSetting($"Logging:LogLevel:GhostQuillDM.{area}", "Warning");
        }
        // The server's warnings go to the run's log, in order with the run's own lines (the console, or a test's log).
        builder.ConfigureLogging(logging => logging.ClearProviders().AddProvider(new LogWriter(log)));
    }

    /// <summary>A browser-like client with its own cookie jar (one per user of the run).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });
}

/// <summary>Writes the server's log entries (codes and ids only: the server never logs story text) to the run's log, one line each.</summary>
internal sealed class LogWriter(TextWriter log) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Writer(log, categoryName);

    public void Dispose()
    {
        // The run's log belongs to the run.
    }

    private sealed class Writer(TextWriter log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // The run's log is synchronized (Harness.RunAsync): the server writes from its own threads.
            log.WriteLine($"  server {logLevel.ToString().ToLowerInvariant()}: {category}: {formatter(state, exception)}");
        }
    }
}
