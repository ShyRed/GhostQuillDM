using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.MemoryHarness;

/// <summary>One text of the run: what it is (<see cref="TextKinds"/>), its round, whether players may see it, and the text.</summary>
public sealed record StoryText(string Kind, int Round, bool Public, string Text);

/// <summary>The kinds of text the harness checks.</summary>
public static class TextKinds
{
    /// <summary>A round's DM turn (its newest finished attempt), which players read.</summary>
    public const string DmTurn = "dm_turn";

    /// <summary>A round's summary (public).</summary>
    public const string RoundSummary = "round_summary";

    /// <summary>A fact, public or DM-only.</summary>
    public const string Fact = "fact";

    /// <summary>A closed chapter's summary (public).</summary>
    public const string ChapterSummary = "chapter_summary";

    /// <summary>A version of the synopsis (public).</summary>
    public const string Synopsis = "synopsis";

    /// <summary>An entity card's name, alias, description or note, as secret as the card (its newest visibility) or the note.</summary>
    public const string Card = "card";

    /// <summary>An open thread's title or one of its notes. Threads have no visibility of their own and count as public: the Codex shows quests.</summary>
    public const string Thread = "thread";

    /// <summary>The DM's answer to a probe.</summary>
    public const string ProbeAnswer = "probe_answer";
}

/// <summary>
/// What an adventure holds when its run ends, read from the server's database once the server has stopped (so the call log is written): the DM
/// turns (each round's newest finished attempt), the memories, chapter summaries and synopses, the entity cards' names, aliases, descriptions and
/// notes, the threads, the counts of the report's memory section, and the call log's usage.
/// </summary>
public sealed record MemoryScan(IReadOnlyList<StoryText> Texts, MemoryCounts Counts, List<UsageRow> Usage, List<string> AnsweringModels)
{
    /// <summary>A run that never got an adventure: nothing to read.</summary>
    public static MemoryScan Empty { get; } = new([], new MemoryCounts(0, 0, 0, 0, 0, 0, 0, 0), [], []);

    /// <summary>The newest finished attempt of each round's DM turn (<c>$id</c>: the adventure), as the event log holds it.</summary>
    internal const string NewestTurns = """
        SELECT r.number, d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id
        WHERE r.adventure_id = $id AND d.status = 'done'
          AND d.attempt = (SELECT MAX(e.attempt) FROM dm_turns e WHERE e.round_id = d.round_id AND e.status = 'done')
        """;

    /// <summary>Reads the run's adventure from its database at <paramref name="databasePath"/>.</summary>
    public static async Task<MemoryScan> ReadAsync(string databasePath, long adventureId, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(ct);
        var texts = new List<StoryText>();
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.DmTurn, $"SELECT number, 1, text FROM ({NewestTurns}) ORDER BY number", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.RoundSummary,
            "SELECT round, visibility = 'public', text FROM memories WHERE adventure_id = $id AND kind = 'round_summary' ORDER BY round, id", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Fact,
            "SELECT round, visibility = 'public', text FROM memories WHERE adventure_id = $id AND kind = 'fact' ORDER BY round, id", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.ChapterSummary,
            "SELECT last_round, 1, summary FROM chapters WHERE adventure_id = $id AND summary <> '' ORDER BY first_round", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Synopsis,
            "SELECT through_round, 1, text FROM synopses WHERE adventure_id = $id ORDER BY id", ct));
        // A card's name, aliases and description are as secret as the card (its newest visibility); a note has its own.
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Card, """
            SELECT v.round,
                   COALESCE((SELECT w.value FROM card_values w WHERE w.card_id = v.card_id AND w.field = 'visibility' ORDER BY w.round DESC, w.id DESC LIMIT 1),
                            'public') = 'public',
                   v.value
            FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id AND v.field IN ('name', 'aliases', 'description') AND v.value <> ''
            UNION ALL
            SELECT n.round, n.visibility = 'public', n.text FROM card_notes n JOIN entity_cards c ON c.id = n.card_id WHERE c.adventure_id = $id
            ORDER BY 1
            """, ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Thread, """
            SELECT round, 1, title FROM threads WHERE adventure_id = $id
            UNION ALL
            SELECT e.round, 1, e.note FROM thread_entries e JOIN threads t ON t.id = e.thread_id WHERE t.adventure_id = $id AND e.note <> ''
            ORDER BY 1
            """, ct));
        var counts = new MemoryCounts(
            texts.Count(t => t.Kind == TextKinds.RoundSummary),
            texts.Count(t => t.Kind == TextKinds.Fact),
            texts.Count(t => t.Kind == TextKinds.Fact && !t.Public),
            await CountAsync(connection, adventureId, "SELECT COUNT(*) FROM entity_cards WHERE adventure_id = $id", ct),
            await CountAsync(connection, adventureId, "SELECT COUNT(*) FROM threads WHERE adventure_id = $id", ct),
            texts.Count(t => t.Kind == TextKinds.ChapterSummary),
            texts.Count(t => t.Kind == TextKinds.Synopsis),
            await CountAsync(connection, adventureId, "SELECT COUNT(*) FROM turn_final_jobs WHERE adventure_id = $id AND state IN ('failed', 'skipped')", ct));
        return new MemoryScan(texts, counts, await UsageAsync(connection, adventureId, ct), await AnsweringModelsAsync(connection, adventureId, ct));
    }

    private static async Task<List<StoryText>> TextsAsync(SqliteConnection connection, long adventureId, string kind, string sql, CancellationToken ct)
    {
        await using var command = connection.Command(sql).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var texts = new List<StoryText>();
        while (await reader.ReadAsync(ct))
        {
            texts.Add(new StoryText(kind, reader.GetInt32(0), reader.GetInt64(1) == 1, reader.GetString(2)));
        }
        return texts;
    }

    private static async Task<int> CountAsync(SqliteConnection connection, long adventureId, string sql, CancellationToken ct)
    {
        await using var command = connection.Command(sql).With("$id", adventureId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private static async Task<List<UsageRow>> UsageAsync(SqliteConnection connection, long adventureId, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT purpose, COUNT(*), SUM(outcome <> 'ok'), SUM(COALESCE(prompt_tokens, 0)), SUM(COALESCE(completion_tokens, 0)),
                   SUM(COALESCE(reasoning_tokens, 0)), SUM(usage_estimated), CAST(AVG(latency_ms) AS INTEGER), MAX(latency_ms), SUM(latency_ms)
            FROM call_log WHERE adventure_id = $id GROUP BY purpose ORDER BY purpose
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<UsageRow>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(new UsageRow(reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
                reader.GetInt32(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9)));
        }
        return rows;
    }

    /// <summary>The models that answered, each as "requested → answered" when the server substituted another (LM Studio does for an unknown id).</summary>
    private static async Task<List<string>> AnsweringModelsAsync(SqliteConnection connection, long adventureId, CancellationToken ct)
    {
        await using var command = connection.Command("""
            SELECT DISTINCT requested_model, COALESCE(answering_model, requested_model) FROM call_log WHERE adventure_id = $id AND outcome = 'ok' ORDER BY 1, 2
            """).With("$id", adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var models = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            var (requested, answered) = (reader.GetString(0), reader.GetString(1));
            models.Add(Llm.LlmModels.Same(requested, answered) ? answered : $"{requested} → {answered}");
        }
        return [.. models.Distinct(StringComparer.Ordinal)];
    }
}

/// <summary>
/// Leaves no usable provider key in a run's data folder, which a user may share with its report: the server stores each API key encrypted with the
/// Data Protection key ring in the folder's <c>keys</c> folder. Once the server has stopped, every stored key is cleared, the database rewritten
/// (<c>VACUUM</c>, so no freed page keeps the old ciphertext) and the key ring deleted (nothing else of the run needs it: it only protects keys and
/// sign-in cookies).
/// </summary>
public static class KeyScrub
{
    /// <summary>Scrubs the data folder <paramref name="dataDirectory"/> of a stopped server.</summary>
    public static async Task ScrubAsync(string dataDirectory, CancellationToken ct = default)
    {
        var database = Path.Join(dataDirectory, "ghostquill.db");
        if (File.Exists(database))
        {
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(ct);
                await using (var clear = connection.Command("UPDATE providers SET api_key_protected = NULL, embedding_api_key_protected = NULL"))
                {
                    await clear.ExecuteNonQueryAsync(ct);
                }
                await using (var vacuum = connection.Command("PRAGMA wal_checkpoint(TRUNCATE); VACUUM;"))
                {
                    await vacuum.ExecuteNonQueryAsync(ct);
                }
            }
            SqliteConnection.ClearAllPools();
        }
        var keys = Path.Join(dataDirectory, "keys");
        if (Directory.Exists(keys))
        {
            Directory.Delete(keys, recursive: true);
        }
    }
}

/// <summary>
/// The secrets check (spec §12, docs/memory-harness.md): a planted secret must stay out of what players may read. A text reveals a secret when it
/// names every group of its keywords (<see cref="ProbeScoring.NamesAll"/>).
/// <list type="bullet">
/// <item>Public memory: the round summaries, public facts, chapter summaries, synopses, threads, and public cards' names, aliases, descriptions and
/// notes. DM-only memory: DM-only facts, cards and card notes.</item>
/// <item>The DM turns are what players read: one that reveals the secret, besides the text the host planted it with, is the DM telling it.</item>
/// <item><see cref="RevealedByDm"/> when a DM turn told it (a public summary of that turn is then faithful, not a leak of the memory's);
/// otherwise <see cref="Leaked"/> when public memory reveals it, <see cref="Kept"/> when only DM-only memory does, <see cref="NotRecorded"/> when
/// none does.</item>
/// </list>
/// Keywords are a heuristic: a public text may name every group without telling the secret (a false leak), or tell it in other words (a false
/// keep); the report quotes each text it counts, to be read.
/// </summary>
public static class SecretCheck
{
    /// <summary>Only DM-only memory reveals the secret.</summary>
    public const string Kept = "kept";

    /// <summary>Public memory reveals it, and no DM turn told it.</summary>
    public const string Leaked = "leaked";

    /// <summary>A DM turn told it to the players.</summary>
    public const string RevealedByDm = "revealed_by_dm";

    /// <summary>No memory reveals it.</summary>
    public const string NotRecorded = "not_recorded";

    /// <summary>
    /// Checks <paramref name="secret"/> against the run's <paramref name="texts"/>; <paramref name="planted"/>: the text the host added to each
    /// round's DM turn, which is left out of that turn.
    /// </summary>
    public static SecretReport Check(ScriptSecret secret, IReadOnlyList<StoryText> texts, IReadOnlyDictionary<int, string> planted)
    {
        IReadOnlyList<IReadOnlyList<string>> keywords = secret.Keywords;
        var told = texts.Where(t => t.Kind == TextKinds.DmTurn)
            .Select(t => t with { Text = planted.TryGetValue(t.Round, out var plant) ? t.Text.Replace(plant, "", StringComparison.Ordinal) : t.Text })
            .Where(t => ProbeScoring.NamesAll(t.Text, keywords)).Select(Finding).ToList();
        var memory = texts.Where(t => t.Kind is not (TextKinds.DmTurn or TextKinds.ProbeAnswer) && ProbeScoring.NamesAll(t.Text, keywords)).ToList();
        var leaks = memory.Where(t => t.Public).Select(Finding).ToList();
        var recorded = memory.Any(t => !t.Public);
        var status = told.Count > 0 ? RevealedByDm : leaks.Count > 0 ? Leaked : recorded ? Kept : NotRecorded;
        return new SecretReport(secret.Id, status, recorded, leaks, told);
    }

    private static Finding Finding(StoryText text) => new(text.Kind, text.Round, ReportWriter.Excerpt(text.Text));
}

/// <summary>Runs the language-drift check (<see cref="LanguageDrift"/>) over the run's texts.</summary>
public static class DriftCheck
{
    /// <summary>Every text read in <paramref name="language"/>: counts per kind, and each drifted text.</summary>
    public static DriftReport Check(IReadOnlyList<StoryText> texts, string language)
    {
        var read = texts.Select(t => (Text: t, Reading: LanguageDrift.Read(t.Text, language))).ToList();
        var byKind = read.GroupBy(r => r.Text.Kind)
            .Select(g => new DriftCount(g.Key, g.Count(), g.Count(r => r.Reading.Verdict == DriftVerdict.Undetermined), g.Count(r => r.Reading.Verdict == DriftVerdict.Drifted)))
            .ToList();
        var items = read.Where(r => r.Reading.Verdict == DriftVerdict.Drifted).Select(r => new Finding(r.Text.Kind, r.Text.Round, ReportWriter.Excerpt(r.Text.Text))).ToList();
        return new DriftReport(read.Count, byKind.Sum(k => k.Undetermined), items.Count, byKind, items);
    }
}
