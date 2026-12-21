using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// The real server, in-process (as the integration tests host it), on its own data directory: the harness plays through its HTTP API and its LLM
/// calls go to the configured provider for real. Its settings differ from a server's defaults only where a scripted run needs it:
/// <list type="bullet">
/// <item>No rate limits that a script would hit (sign-ins, joins, actions), and cheap password hashes for the run's own users.</item>
/// <item>A DM turn waits for the Archivist as long as a turn may take (<see cref="HarnessOptions.TurnTimeout"/>), not one minute, so every turn
/// reads the memory of the rounds before it, however slow the model: the run measures memory, not a race.</item>
/// <item>Only warnings and errors are logged.</item>
/// </list>
/// </summary>
internal sealed class HarnessHost(string dataDirectory, TimeSpan archivistWait) : WebApplicationFactory<Program>
{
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
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore", "Warning");
        // A fresh server's own startup warnings (no users yet, keys stored unencrypted) say nothing about a run: its data is the run's alone.
        builder.UseSetting("Logging:LogLevel:GhostQuillDM", "Error");
        builder.UseSetting("Logging:LogLevel:Microsoft.AspNetCore.DataProtection", "Error");
        foreach (var area in new[] { "Turns", "Memory", "Llm" })
        {
            builder.UseSetting($"Logging:LogLevel:GhostQuillDM.{area}", "Warning");
        }
    }

    /// <summary>A browser-like client with its own cookie jar (one per user of the run).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });
}
