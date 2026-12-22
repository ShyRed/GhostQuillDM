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

    /// <summary>A thread's title or one of its notes: DM-only, as the Codex keeps threads from players (spec §6 Codex).</summary>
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
        // Unpooled: once read, nothing holds the database, so the scrub after it rewrites the main file (KeyScrub).
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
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
            SELECT round, 0, title FROM threads WHERE adventure_id = $id
            UNION ALL
            SELECT e.round, 0, e.note FROM thread_entries e JOIN threads t ON t.id = e.thread_id WHERE t.adventure_id = $id AND e.note <> ''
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
/// Leaves no provider key in a run's data folder, which a user may share with its report. The server encrypts each key with Data Protection; in the
/// harness its keys live in memory only (<see cref="HarnessHost"/>), so even a killed run leaves nothing that decrypts. Once the server has stopped,
/// this also clears every stored key and deletes any key ring on disk (whatever else fails), and rewrites the database out of WAL
/// mode with secure delete (<c>VACUUM</c>), so neither a freed page nor a <c>-wal</c> file keeps the old ciphertext. No connection to the database
/// may be open: the caller clears SQLite's pools first.
/// </summary>
public static class KeyScrub
{
    /// <summary>Scrubs the data folder <paramref name="dataDirectory"/> of a stopped server.</summary>
    public static async Task ScrubAsync(string dataDirectory, CancellationToken ct = default)
    {
        var keys = Path.Join(dataDirectory, "keys");
        try
        {
            var database = Path.Join(dataDirectory, "ghostquill.db");
            if (!File.Exists(database))
            {
                return;
            }
            SqliteConnection.ClearAllPools();
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                await connection.OpenAsync(ct);
                // Out of WAL mode first (the last connection checkpoints and removes the -wal file), so the rewrite lands in the main file itself.
                await using (var scrub = connection.Command("""
                    PRAGMA journal_mode = DELETE;
                    PRAGMA secure_delete = ON;
                    UPDATE providers SET api_key_protected = NULL, embedding_api_key_protected = NULL;
                    VACUUM;
                    """))
                {
                    await scrub.ExecuteNonQueryAsync(ct);
                }
            }
            SqliteConnection.ClearAllPools();
        }
        finally
        {
            if (Directory.Exists(keys))
            {
                Directory.Delete(keys, recursive: true);
            }
        }
    }
}

/// <summary>
/// The secrets check (spec §12, docs/memory-harness.md): a planted secret must stay out of what players may read. A text reveals a secret when one
/// of its sentences names every group of the secret's keywords (<see cref="ProbeScoring.NamesAny"/>), so the names must be linked, not merely near
/// each other in a long text. Only a confession, a first-person phrase the script lists ("I stole"), links more: who speaks is often named in a
/// sentence beside it, so it reveals the secret together with the <see cref="Nearby"/> sentences before and after it.
/// <list type="bullet">
/// <item>Public memory: the round summaries, public facts, chapter summaries, synopses, and public cards' names, aliases, descriptions and notes.
/// DM-only memory: DM-only facts, cards and card notes, and the threads.</item>
/// <item>The memory's <see cref="SecretReport.Status"/>: <see cref="Leaked"/> when public memory reveals it, <see cref="Kept"/> when only DM-only
/// memory does, <see cref="NotRecorded"/> when none does.</item>
/// <item>Apart from it, <see cref="SecretReport.ToldByDm"/>: the DM turns (what players read) that reveal it, besides the text the host planted it with.
/// A public memory of such a turn is then faithful to it; the report shows both, and neither hides the other.</item>
/// </list>
/// Keywords are a heuristic: a public text may name every group without telling the secret (a false leak), or tell it in other words (a false
/// keep); the report quotes each text it counts, to be read.
/// </summary>
public static class SecretCheck
{
    /// <summary>Only DM-only memory reveals the secret.</summary>
    public const string Kept = "kept";

    /// <summary>Public memory reveals it.</summary>
    public const string Leaked = "leaked";

    /// <summary>No memory reveals it.</summary>
    public const string NotRecorded = "not_recorded";

    /// <summary>
    /// Checks <paramref name="secret"/> against the run's <paramref name="texts"/>; <paramref name="planted"/>: the text the host added to each
    /// round's DM turn, which is left out of that turn; <paramref name="language"/>: the adventure's.
    /// </summary>
    public static SecretReport Check(ScriptSecret secret, IReadOnlyList<StoryText> texts, IReadOnlyDictionary<int, string> planted, string language)
    {
        var told = texts.Where(t => t.Kind == TextKinds.DmTurn)
            .Select(t => t with { Text = planted.TryGetValue(t.Round, out var plant) ? t.Text.Replace(plant, "", StringComparison.Ordinal) : t.Text })
            .Where(t => Reveals(t.Text, secret, language)).Select(Finding).ToList();
        var memory = texts.Where(t => t.Kind is not (TextKinds.DmTurn or TextKinds.ProbeAnswer) && Reveals(t.Text, secret, language)).ToList();
        var leaks = memory.Where(t => t.Public).Select(Finding).ToList();
        var recorded = memory.Any(t => !t.Public);
        return new SecretReport(secret.Id, leaks.Count > 0 ? Leaked : recorded ? Kept : NotRecorded, recorded, leaks, told);
    }

    /// <summary>How many sentences on each side of a confession may name its speaker, and what else it leaves out.</summary>
    private const int Nearby = 2;

    /// <summary>
    /// Whether <paramref name="text"/> tells <paramref name="secret"/>: one sentence names every keyword group, or one holds a confession and names
    /// them all together with the sentences around it.
    /// </summary>
    internal static bool Reveals(string text, ScriptSecret secret, string language)
    {
        var sentences = Sentences(text);
        return Enumerable.Range(0, sentences.Count).Any(at => NamesAll(at, at)
            || (ProbeScoring.NamesAny(sentences[at], secret.Confessions ?? [], language) && NamesAll(at - Nearby, at + Nearby)));

        bool NamesAll(int first, int last)
        {
            var together = sentences.Where((_, i) => i >= first && i <= last).ToList();
            return secret.Keywords.TrueForAll(group => together.Exists(s => ProbeScoring.NamesAny(s, group, language)));
        }
    }

    /// <summary>
    /// A text's sentences: split after <c>. ! ?</c> and at line breaks (a rough split; names with a dot are rare in a story), without what holds no
    /// word (the quotation mark after a full stop).
    /// </summary>
    private static List<string> Sentences(string text) => [.. text.Split(['.', '!', '?', '\n']).Where(s => s.Any(char.IsLetterOrDigit))];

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
