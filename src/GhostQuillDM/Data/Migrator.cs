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
        CheckNumbering(scripts.Select(s => s.Number));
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

    /// <summary>
    /// Refuses scripts that are not numbered 1, 2, …, N without gaps or duplicates. A gap would be fatal later: a database migrated past
    /// it (its <c>user_version</c> above the missing number) would never run the script that fills the gap once it is added.
    /// </summary>
    internal static void CheckNumbering(IEnumerable<int> numbers)
    {
        var expected = 1;
        foreach (var number in numbers.Order())
        {
            if (number < expected)
            {
                throw new InvalidOperationException($"Two migration scripts share the number {number}.");
            }
            if (number > expected)
            {
                throw new InvalidOperationException($"Migration script {expected} is missing: the scripts must be numbered 1 to N without gaps.");
            }
            expected++;
        }
    }

    internal static IEnumerable<(int Number, string Resource)> Scripts() =>
        typeof(Migrator).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Select(n => (Number: int.Parse(n.AsSpan(Prefix.Length, 4), CultureInfo.InvariantCulture), Resource: n))
            .OrderBy(s => s.Number);

    /// <summary>The text of migration script <paramref name="number"/> (the self-check runs 0019's on a scratch database).</summary>
    internal static string Script(int number) => ReadScript(Scripts().Single(s => s.Number == number).Resource);

    private static string ReadScript(string resource)
    {
        using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing migration resource {resource}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
