using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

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
/// <item>Only warnings and errors are logged, but for the fresh server's notice that it has no users yet. The Data Protection warning that the key
/// ring is stored unencrypted stays: it is true, and the run deletes the key ring at its end (<see cref="KeyScrub"/>).</item>
/// </list>
/// </summary>
internal sealed class HarnessHost(string dataDirectory, TimeSpan archivistWait) : WebApplicationFactory<Program>
{
    /// <summary>How many times a turn-final job is tried before it is given up.</summary>
    public const int FinalAttempts = 3;

    /// <summary>How long a failed turn-final job waits before its first retry (each further one twice as long).</summary>
    public static readonly TimeSpan FinalRetryDelay = TimeSpan.FromSeconds(2);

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
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Warning");
        // A fresh server's notice that it has no users yet says nothing about a run: its users are the run's own.
        builder.UseSetting("Logging:LogLevel:GhostQuillDM", "Error");
        foreach (var area in new[] { "Turns", "Memory", "Llm" })
        {
            builder.UseSetting($"Logging:LogLevel:GhostQuillDM.{area}", "Warning");
        }
    }

    /// <summary>A browser-like client with its own cookie jar (one per user of the run).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });
}
