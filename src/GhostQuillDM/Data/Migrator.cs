using System.Globalization;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Data;

/// <summary>
/// Applies the numbered SQL scripts embedded under Data/Migrations (ADR-0006).
/// The applied version is tracked in SQLite's <c>user_version</c>.
/// </summary>
public static class Migrator
{
    private const string Prefix = "migrations/";

    public static int Migrate(Db db)
    {
        using var connection = db.Open();
        using (var wal = connection.Command("PRAGMA journal_mode = WAL;"))
        {
            wal.ExecuteNonQuery();
        }

        long current;
        using (var version = connection.Command("PRAGMA user_version;"))
        {
            current = (long)version.ExecuteScalar()!;
        }

        var scripts = Scripts().ToList();
        var duplicate = scripts.GroupBy(s => s.Number).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Two migration scripts share the number {duplicate.Key}.");
        }
        var newest = scripts.Count == 0 ? 0 : scripts[^1].Number;
        if (current > newest)
        {
            // An older GhostQuillDM on a database written by a newer one would corrupt data silently.
            throw new InvalidOperationException(
                $"The database is at schema version {current}, but this GhostQuillDM only knows up to {newest}. Use a newer version.");
        }

        var applied = 0;
        foreach (var (number, resource) in scripts.Where(s => s.Number > current))
        {
            using var transaction = connection.BeginTransaction();
            using (var script = connection.Command(ReadScript(resource), transaction))
            {
                script.ExecuteNonQuery();
            }
            using (var bump = connection.Command(
                string.Create(CultureInfo.InvariantCulture, $"PRAGMA user_version = {number};"), transaction))
            {
                bump.ExecuteNonQuery();
            }
            transaction.Commit();
            applied++;
        }
        return applied;
    }

    internal static IEnumerable<(int Number, string Resource)> Scripts() =>
        typeof(Migrator).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(n => (Number: int.Parse(n.AsSpan(Prefix.Length, 4), CultureInfo.InvariantCulture), Resource: n))
            .OrderBy(s => s.Number);

    private static string ReadScript(string resource)
    {
        using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing migration resource {resource}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
