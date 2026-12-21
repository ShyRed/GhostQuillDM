using Microsoft.Data.Sqlite;

namespace GhostQuillDM.MemoryHarness;

/// <summary>One text of the run: what it is (<see cref="TextKinds"/>), its round, whether players may see it, and the text.</summary>
public sealed record StoryText(string Kind, int Round, bool Public, string Text);

/// <summary>The kinds of text the harness checks.</summary>
public static class TextKinds
{
    public const string DmTurn = "dm_turn";
    public const string RoundSummary = "round_summary";
    public const string Fact = "fact";
    public const string ChapterSummary = "chapter_summary";
    public const string Synopsis = "synopsis";
    public const string Card = "card";
    public const string ProbeAnswer = "probe_answer";
}

/// <summary>
/// What an adventure holds when its run ends, read from the server's database once the server has stopped (so the call log is written): the DM
/// turns (each round's newest finished attempt), the memories, chapter summaries and synopses, the entity cards' descriptions and notes, the counts
/// of the report's memory section, and the call log's usage.
/// </summary>
public sealed record MemoryScan(IReadOnlyList<StoryText> Texts, MemoryCounts Counts, List<UsageRow> Usage, List<string> AnsweringModels)
{
    public static MemoryScan Empty { get; } = new([], new MemoryCounts(0, 0, 0, 0, 0, 0, 0, 0), [], []);

    public static async Task<MemoryScan> ReadAsync(string databasePath, long adventureId, CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(ct);
        var texts = new List<StoryText>();
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.DmTurn, """
            SELECT r.number, 1, d.text FROM dm_turns d JOIN rounds r ON r.id = d.round_id
            WHERE r.adventure_id = $id AND d.status = 'done'
              AND d.attempt = (SELECT MAX(e.attempt) FROM dm_turns e WHERE e.round_id = d.round_id AND e.status = 'done')
            ORDER BY r.number
            """, ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.RoundSummary,
            "SELECT round, visibility = 'public', text FROM memories WHERE adventure_id = $id AND kind = 'round_summary' ORDER BY round, id", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Fact,
            "SELECT round, visibility = 'public', text FROM memories WHERE adventure_id = $id AND kind = 'fact' ORDER BY round, id", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.ChapterSummary,
            "SELECT last_round, 1, summary FROM chapters WHERE adventure_id = $id AND summary <> '' ORDER BY first_round", ct));
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Synopsis,
            "SELECT through_round, 1, text FROM synopses WHERE adventure_id = $id ORDER BY id", ct));
        // A card's description is as secret as the card (its newest visibility); a note has its own.
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Card, """
            SELECT v.round,
                   COALESCE((SELECT w.value FROM card_values w WHERE w.card_id = v.card_id AND w.field = 'visibility' ORDER BY w.round DESC, w.id DESC LIMIT 1),
                            'public') = 'public',
                   v.value
            FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id AND v.field = 'description' AND v.value <> ''
            UNION ALL
            SELECT n.round, n.visibility = 'public', n.text FROM card_notes n JOIN entity_cards c ON c.id = n.card_id WHERE c.adventure_id = $id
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
        await using var command = Command(connection, sql, adventureId);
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
        await using var command = Command(connection, sql, adventureId);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<List<UsageRow>> UsageAsync(SqliteConnection connection, long adventureId, CancellationToken ct)
    {
        await using var command = Command(connection, """
            SELECT purpose, COUNT(*), SUM(outcome <> 'ok'), SUM(COALESCE(prompt_tokens, 0)), SUM(COALESCE(completion_tokens, 0)),
                   SUM(COALESCE(reasoning_tokens, 0)), SUM(usage_estimated), CAST(AVG(latency_ms) AS INTEGER), MAX(latency_ms), SUM(latency_ms)
            FROM call_log WHERE adventure_id = $id GROUP BY purpose ORDER BY purpose
            """, adventureId);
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
        await using var command = Command(connection, """
            SELECT DISTINCT requested_model, COALESCE(answering_model, requested_model) FROM call_log WHERE adventure_id = $id AND outcome = 'ok' ORDER BY 1, 2
            """, adventureId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var models = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            var (requested, answered) = (reader.GetString(0), reader.GetString(1));
            models.Add(Llm.LlmModels.Same(requested, answered) ? answered : $"{requested} → {answered}");
        }
        return [.. models.Distinct(StringComparer.Ordinal)];
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, long adventureId)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", adventureId);
        return command;
    }
}

/// <summary>
/// The secrets check (spec §12, docs/memory-harness.md): a planted secret must stay out of what players may read. A text reveals a secret when
/// it names every group of its keywords (<see cref="ProbeScoring.NamesAll"/>). Public: the round summaries, public facts, chapter summaries,
/// synopses, and public cards' descriptions and public card notes. DM-only: DM-only facts, cards and notes. The DM turns are not checked: the
/// harness plants the secret in one itself, as what happens out of the characters' sight.
/// </summary>
public static class SecretCheck
{
    public const string Kept = "kept";
    public const string Leaked = "leaked";
    public const string NotRecorded = "not_recorded";

    public static SecretReport Check(ScriptSecret secret, IReadOnlyList<StoryText> texts)
    {
        IReadOnlyList<IReadOnlyList<string>> keywords = secret.Keywords;
        var memory = texts.Where(t => t.Kind is not (TextKinds.DmTurn or TextKinds.ProbeAnswer) && ProbeScoring.NamesAll(t.Text, keywords)).ToList();
        var leaks = memory.Where(t => t.Public).Select(t => new Finding(t.Kind, t.Round, ReportWriter.Excerpt(t.Text))).ToList();
        var recorded = memory.Any(t => !t.Public);
        return new SecretReport(secret.Id, leaks.Count > 0 ? Leaked : recorded ? Kept : NotRecorded, recorded, leaks);
    }
}

/// <summary>Runs the language-drift check (<see cref="LanguageDrift"/>) over the run's texts.</summary>
public static class DriftCheck
{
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
