using System.Globalization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using GhostQuillDM.Turns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GhostQuillDM.Tests.Infrastructure;

/// <summary>The real server in memory, with its own empty data directory per instance.</summary>
public sealed class TestApp(
    int authRequestsPerMinute = 10_000,
    string? dataDirectory = null,
    IReadOnlyDictionary<string, string>? settings = null,
    Action<IServiceCollection>? services = null) : WebApplicationFactory<Program>
{
    private readonly bool _ownsDirectory = dataDirectory is null;

    public string DataDirectory { get; } = dataDirectory ?? Path.Join(Path.GetTempPath(), "ghostquill-tests", Guid.NewGuid().ToString("N"));

    public string DatabasePath => Path.Join(DataDirectory, "ghostquill.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("GhostQuill:DataDirectory", DataDirectory);
        // Cheap hashes keep the suite fast; production uses 210,000 iterations.
        builder.UseSetting("GhostQuill:PasswordIterations", "1000");
        builder.UseSetting("GhostQuill:AuthRequestsPerMinute", authRequestsPerMinute.ToString(CultureInfo.InvariantCulture));
        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }
        if (services is not null)
        {
            builder.ConfigureTestServices(services);
        }
    }

    /// <summary>
    /// Leaves out the Archivist's turn-final hook (#17), keeping #13's mechanics, for tests that count an adventure's LLM jobs or commands
    /// exactly: every final turn would start an Archivist pass among them.
    /// </summary>
    public static void WithoutArchivist(IServiceCollection services)
    {
        services.RemoveAll<ITurnFinalHook>();
        services.AddSingleton<ITurnFinalHook, MechanicsHook>();
    }

    /// <summary>A browser-like client with its own cookie jar (one per simulated user).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true, AllowAutoRedirect = false });

    /// <summary>Moves an adventure to another state directly, for states no API reaches yet.</summary>
    public void SetState(long adventureId, string state)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE adventures SET state = $state WHERE id = $id";
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$id", adventureId);
        command.ExecuteNonQuery();
    }

    /// <summary>Changes the database directly (<c>$id</c> is <paramref name="id"/>), for states that take long to reach through the API.</summary>
    public void Execute(string sql, long id)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>Counts the rows of a table (a constant name), for effects no API can observe.</summary>
    public long Count(string table)
    {
        if (!table.All(c => char.IsAsciiLetterLower(c) || c == '_'))
        {
            throw new ArgumentException("Not a table name.", nameof(table));
        }
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return (long)command.ExecuteScalar()!;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        SqliteConnection.ClearAllPools();
        if (!_ownsDirectory)
        {
            return;
        }
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS temp folder is cleaned eventually.
        }
    }
}
