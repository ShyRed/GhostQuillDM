using System.Runtime;
using System.Runtime.InteropServices;
using GhostQuillDM.Memory;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Diagnostics;

public sealed record CheckResult(string Name, bool Passed, string? Detail = null);

public sealed record SystemReport(
    string Runtime,
    bool NativeAot,
    bool InvariantGlobalization,
    string SqliteVersion,
    IReadOnlyList<CheckResult> Checks)
{
    public bool AllPassed => Checks.All(c => c.Passed);
}

/// <summary>
/// Checks the platform assumptions the design depends on (docs/spec.md §15):
/// FTS5 with diacritics folding and trigram, and German case-insensitive matching in invariant globalization mode (also by the entity cards'
/// alias trigger).
/// </summary>
public static class SystemChecks
{
    private const string GermanSentence = "Die Drachenhöhle liegt nördlich von Eldmoor, sagt Jörg.";

    public static SystemReport Run()
    {
        // A private in-memory database: same native SQLite build, no effect on the real data.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        var checks = new List<CheckResult>
        {
            Fts5Unicode61(connection),
            Fts5Trigram(connection),
        };
        checks.AddRange(GermanCasing());

        return new SystemReport(
            Runtime: RuntimeInformation.FrameworkDescription,
            // PublishAot also turns IsDynamicCodeSupported off for JIT runs, so ask the JIT instead:
            // a native AOT binary has never compiled a method at runtime.
            NativeAot: JitInfo.GetCompiledMethodCount() == 0,
            InvariantGlobalization: AppContext.TryGetSwitch("System.Globalization.Invariant", out var invariant) && invariant,
            SqliteVersion: Scalar(connection, "SELECT sqlite_version()"),
            Checks: checks);
    }

    private static CheckResult Fts5Unicode61(SqliteConnection connection)
    {
        const string name = "fts5_unicode61_diacritics";
        try
        {
            Execute(connection, "CREATE VIRTUAL TABLE fts_words USING fts5(body, tokenize = 'unicode61 remove_diacritics 2')");
            Execute(connection, $"INSERT INTO fts_words (body) VALUES ('{GermanSentence}')");
            // Without the umlaut, and with an upper-case umlaut: both must find the sentence.
            var withoutUmlaut = Count(connection, "SELECT COUNT(*) FROM fts_words WHERE fts_words MATCH 'nordlich'");
            var upperUmlaut = Count(connection, "SELECT COUNT(*) FROM fts_words WHERE fts_words MATCH 'DRACHENHÖHLE'");
            var passed = withoutUmlaut == 1 && upperUmlaut == 1;
            return new CheckResult(name, passed, passed ? null : $"Folded search: 'nordlich' {withoutUmlaut}, 'DRACHENHÖHLE' {upperUmlaut}.");
        }
        catch (SqliteException ex)
        {
            return new CheckResult(name, false, ex.Message);
        }
    }

    private static CheckResult Fts5Trigram(SqliteConnection connection)
    {
        const string name = "fts5_trigram_compound_words";
        try
        {
            Execute(connection, "CREATE VIRTUAL TABLE fts_trigram USING fts5(body, tokenize = 'trigram')");
            Execute(connection, $"INSERT INTO fts_trigram (body) VALUES ('{GermanSentence}')");
            // "höhle" is only part of the compound word "Drachenhöhle"; it must match in any case.
            var lower = Count(connection, "SELECT COUNT(*) FROM fts_trigram WHERE fts_trigram MATCH 'höhle'");
            var upper = Count(connection, "SELECT COUNT(*) FROM fts_trigram WHERE fts_trigram MATCH 'HÖHLE'");
            var passed = lower == 1 && upper == 1;
            return new CheckResult(name, passed, passed ? null : $"Substring search: 'höhle' {lower}, 'HÖHLE' {upper}.");
        }
        catch (SqliteException ex)
        {
            return new CheckResult(name, false, ex.Message);
        }
    }

    private static IEnumerable<CheckResult> GermanCasing()
    {
        yield return Pair("ordinal_ignore_case_umlauts", string.Equals("ÄÖÜ ÄRGER JÖRG", "äöü ärger jörg", StringComparison.OrdinalIgnoreCase));
        yield return Pair("to_upper_invariant_umlauts", "jörg ärger übel".ToUpperInvariant() == "JÖRG ÄRGER ÜBEL");
        yield return Pair("ordinal_ignore_case_search", GermanSentence.Contains("DRACHENHÖHLE", StringComparison.OrdinalIgnoreCase));
        // The entity cards' alias trigger (#18, ADR-0023): whole words, umlauts folded, ß and SS kept apart.
        yield return Pair("alias_trigger_whole_word_umlauts", AliasMatcher.Mentions(GermanSentence, "JÖRG") && !AliasMatcher.Mentions(GermanSentence, "Höhle")
            && !AliasMatcher.Mentions("die Straße", "STRASSE"));
        // Story names are composed and lose invisible characters in this mode too (#18): "Jo\u0308rg" and "Jö\u00ADrg" are "Jörg".
        yield return Pair("story_names_composed", StoryNames.Same("Jo\u0308rg", "JÖRG") && StoryNames.Normalize("Jö\u00ADrg") == "Jörg");
    }

    private static CheckResult Pair(string name, bool passed) =>
        new(name, passed, passed ? null : "Case-insensitive comparison of German letters failed.");

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Count(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private static string Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }
}
