using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using GhostQuillDM.Export;
using GhostQuillDM.Memory;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Diagnostics;

public sealed record CheckResult(string Name, bool Passed, string? Detail = null);

public sealed record SystemReport(
    string Version,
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
/// alias trigger); the memory index of #20 as migration 0019 creates it, searched as the retrieval searches it; and the adventure export's JSON (#26,
/// ADR-0031) read back by its source-generated context as it was written.
/// </summary>
public static class SystemChecks
{
    private const string GermanSentence = "Die Drachenhöhle liegt nördlich von Eldmoor, sagt Jörg.";

    /// <summary>
    /// The release's version and the commit it was built from (<c>0.1.0+&lt;commit&gt;</c>: the SDK adds the commit when it builds from a git
    /// checkout), or <c>0.0.0-dev</c> for any other build (Directory.Build.props).
    /// </summary>
    public static string Version { get; } =
        typeof(SystemChecks).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    public static SystemReport Run()
    {
        // A private in-memory database: same native SQLite build, no effect on the real data.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        var checks = new List<CheckResult>
        {
            Fts5Unicode61(connection),
            Fts5Trigram(connection),
            MemorySearchIndex(connection),
            ExportRoundTrip(),
        };
        checks.AddRange(GermanCasing());

        return new SystemReport(
            Version: Version,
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

    /// <summary>
    /// The memory index (#20, ADR-0026) on this native SQLite: an adventure's two tables as the server creates them (<see cref="MemoryIndex.Create"/>:
    /// prefix indexes, the trigram tokenizer with remove_diacritics), a decomposed German sentence indexed as the server indexes it (composed), and
    /// the retrieval's own queries (<see cref="MemorySearch"/>) with <c>bm25()</c>: a word without its umlaut by prefix, a compound's part without
    /// its umlaut by trigram, and FTS5 syntax in the text kept as text.
    /// </summary>
    private static CheckResult MemorySearchIndex(SqliteConnection connection)
    {
        const string name = "fts5_memory_search";
        try
        {
            MemoryIndex.Create(connection, null, 1);
            var words = MemoryIndex.WordsTable(1);
            var trigrams = MemoryIndex.TrigramsTable(1);
            foreach (var table in new[] { words, trigrams })
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = $"INSERT INTO {table} (rowid, text) VALUES (1, $first), (2, 'Die Brücke brach.')";
                insert.Parameters.AddWithValue("$first", StoryNames.Normalize("Jo\u0308rg fand die Drachenho\u0308hle no\u0308rdlich von Eldmoor."));
                insert.ExecuteNonQuery();
            }
            long Found(string table, string? query)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {table} MATCH $query AND bm25({table}) < 0";
                command.Parameters.AddWithValue("$query", query ?? "");
                return query is null ? -1 : (long)command.ExecuteScalar()!;
            }
            var word = Found(words, MemorySearch.WordQuery(MemorySearch.Terms("NORDLICHE \"jorg\" NEAR(", "de")));
            var compound = Found(trigrams, MemorySearch.TrigramQuery(MemorySearch.Terms("hohle -text:x", "de")));
            var composed = Found(words, MemorySearch.Quoted("jörg"));
            var passed = word == 1 && compound == 1 && composed == 1;
            return new CheckResult(name, passed, passed ? null : $"Memory search: words {word}, compound part {compound}, composed {composed}.");
        }
        catch (SqliteException ex)
        {
            return new CheckResult(name, false, ex.Message);
        }
    }

    /// <summary>
    /// The export's contract under AOT (#26): an export with every part filled, nulls, a feed payload and German letters written and read back by
    /// <see cref="ExportJson"/> gives the same text again, with the letters unescaped.
    /// </summary>
    private static CheckResult ExportRoundTrip()
    {
        const string name = "export_json_round_trip";
        var at = new DateTimeOffset(2026, 12, 21, 9, 30, 0, TimeSpan.Zero);
        using var payload = JsonDocument.Parse("""{"author":"jörg","text":"Wer kommt mit? <b>","at":"2026-12-21T09:30:00+00:00"}""");
        var export = new AdventureExport(AdventureExport.FormatName, AdventureExport.CurrentVersion, at,
            new ExportAdventure(1, "Die versunkene Krone", "finished", "de", "jörg", "Ein Königreich steigt aus dem Meer.", "", "", "", "", "heroic",
                ["Stärke"], -2, 3, 10, 4, null, null, at, null),
            [new ExportPlayer("jörg", at)],
            [new ExportCharacter(2, "Mira", "", "", "", [new ExportAttributeValue("Stärke", -1)], 7, 10, false, false, ["vergiftet"], ["Seil"], "", "playing",
                "jörg", null, null, null, null, null, at, at)],
            new ExportBible("done", "Geheim.", null, at, null),
            [new ExportRound(1, at, 0, null, 1, at,
                [new ExportAction(3, 2, "Mira", "action", "Mira öffnet die Tür.", "none", null, null, at, at)],
                [new ExportRoll(2, "Mira", "Stärke", 13, -1, 12, 11, false, 1, 0, at)],
                [new ExportAttempt(1, "generated", false, "done", "Die Tür knarrt.", null, [new ExportTag("hp", "Mira", null, null, -3, null, 2)], null, 100, 20,
                    "stop", 0, 0, [new ExportReading(3, "full")], at, at)])],
            new ExportMemory([new ExportArchivedRound(1, false, 0, at)],
                [new ExportMemoryItem(4, 1, "fact", "Die Drachenhöhle liegt im Norden.", 5, "dm_only", ["Drachenhöhle"], [null])],
                [new ExportThread(5, "Die Höhle", 1, "open", [new ExportThreadEntry(1, "open", "open", "Wer wohnt dort?")])],
                [new ExportCard(6, "Drache", "npc", ["der Drache"], "", "public", "active", 1, "archivist", null, [],
                    [new ExportCardValue(1, "name", "Drache", false, "archivist")], [new ExportCardNote(1, "Er schläft.", "dm_only", "archivist")])],
                [new ExportChapter(1, 0, 1, "host", "Kapitel eins.", 2, false, at)], [new ExportChapterEnd(1, at)],
                [new ExportSynopsis(1, 1, "Bisher.", true, at)]),
            [new ExportFeedEvent(7, "ooc", payload.RootElement.Clone(), at)],
            new ExportUsage(2, 200, 40, 0, 0));
        try
        {
            var written = JsonSerializer.Serialize(export, ExportJson.Export);
            var read = JsonSerializer.Deserialize(written, ExportJson.Export);
            var again = read is null ? "" : JsonSerializer.Serialize(read, ExportJson.Export);
            var passed = again == written && written.Contains("Königreich", StringComparison.Ordinal) && read?.Feed[0].Data.GetProperty("author").GetString() == "jörg";
            return new CheckResult(name, passed, passed ? null : "The export's JSON did not read back as it was written.");
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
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
