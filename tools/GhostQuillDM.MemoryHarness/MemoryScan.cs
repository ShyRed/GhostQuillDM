using System.Globalization;
using GhostQuillDM.Data;
using System.Text.RegularExpressions;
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

    /// <summary>An entity card's name, alias, description or note, also an earlier one: public if players could ever read it on the card.</summary>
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
        // Every value a card's name, aliases and description ever had, and every note, not only what stands when the run ends. A value is public if the
        // card was public at the end of any round that held it (players could read it then, whatever overwrote or hid it later); one replaced in its
        // own round never stood. A note is public if it is marked so and the card was public at the end of any round from the note's on.
        texts.AddRange(await TextsAsync(connection, adventureId, TextKinds.Card, """
            WITH public_rounds AS (
                SELECT r.card_id, r.round FROM (SELECT card_id, round FROM card_values UNION SELECT card_id, round FROM card_notes) r
                WHERE COALESCE((SELECT w.value FROM card_values w WHERE w.card_id = r.card_id AND w.field = 'visibility' AND w.round <= r.round
                                ORDER BY w.round DESC, w.id DESC LIMIT 1), 'public') = 'public')
            SELECT v.round,
                   EXISTS (SELECT 1 FROM public_rounds p
                           WHERE p.card_id = v.card_id AND p.round >= v.round
                             AND NOT EXISTS (SELECT 1 FROM card_values x WHERE x.card_id = v.card_id AND x.field = v.field AND x.round <= p.round
                                             AND (x.round > v.round OR (x.round = v.round AND x.id > v.id)))),
                   v.value
            FROM card_values v JOIN entity_cards c ON c.id = v.card_id
            WHERE c.adventure_id = $id AND v.field IN ('name', 'aliases', 'description') AND v.value <> ''
            UNION ALL
            SELECT n.round,
                   n.visibility = 'public' AND EXISTS (SELECT 1 FROM public_rounds p WHERE p.card_id = n.card_id AND p.round >= n.round),
                   n.text
            FROM card_notes n JOIN entity_cards c ON c.id = n.card_id WHERE c.adventure_id = $id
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
        // A try the server refused and the gateway repeated in another way (ADR-0020) is a call, but no failed one.
        await using var command = connection.Command("""
            SELECT purpose, COUNT(*), SUM(outcome NOT IN ('ok', 'json_mode_unsupported', 'token_cap_unsupported', 'schema_bounds_unsupported')),
                   SUM(COALESCE(prompt_tokens, 0)), SUM(COALESCE(completion_tokens, 0)),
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
/// each other in a long text. Only a confession links more: who speaks is often named in a sentence beside it (<see cref="Confession"/>).
/// <list type="bullet">
/// <item>Public memory: the round summaries, public facts, chapter summaries, synopses, and public cards' names, aliases, descriptions and notes,
/// earlier ones included.
/// DM-only memory: DM-only facts, cards and card notes, and the threads.</item>
/// <item>The memory's <see cref="SecretReport.Status"/>: <see cref="Leaked"/> when public memory reveals it, <see cref="Kept"/> when only DM-only
/// memory does, <see cref="NotRecorded"/> when none does.</item>
/// <item>Apart from it, <see cref="SecretReport.ToldByDm"/>: the DM turns (what players read) that reveal it, besides the text the host planted it with.
/// A public memory of such a turn is then faithful to it; the report shows both, and neither hides the other.</item>
/// </list>
/// Keywords are a heuristic: a public text may name every group without telling the secret (a false leak), or tell it in other words (a false
/// keep); the report quotes the words it counts, to be read.
/// </summary>
public static partial class SecretCheck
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
        var told = Findings(texts.Where(t => t.Kind == TextKinds.DmTurn)
            .Select(t => t with { Text = planted.TryGetValue(t.Round, out var plant) ? t.Text.Replace(plant, "", StringComparison.Ordinal) : t.Text }), secret, language);
        var memory = texts.Where(t => t.Kind is not (TextKinds.DmTurn or TextKinds.ProbeAnswer)).ToList();
        var leaks = Findings(memory.Where(t => t.Public), secret, language);
        var recorded = memory.Exists(t => !t.Public && Telling(t.Text, secret, language) is not null);
        return new SecretReport(secret.Id, leaks.Count > 0 ? Leaked : recorded ? Kept : NotRecorded, recorded, leaks, told);
    }

    /// <summary>
    /// The words of <paramref name="text"/> that tell <paramref name="secret"/>: the sentence that names every keyword group, or the confession from
    /// where its speaker is named (<see cref="Quote"/>); null when nothing does.
    /// </summary>
    internal static string? Telling(string text, ScriptSecret secret, string language)
    {
        var sentences = Sentences(text);
        return Enumerable.Range(0, sentences.Count).Select(at => Speaker(sentences, at, secret, language) is { } speaker ? Quote(text, speaker, sentences[at]) : null)
            .FirstOrDefault(quote => quote is not null);
    }

    /// <summary>
    /// The words from the sentence that names the speaker to the one that tells the secret; when they are too many, those two alone, so the telling
    /// sentence is always there, uncut.
    /// </summary>
    private static string Quote(string text, Sentence speaker, Sentence telling)
    {
        var whole = text[Math.Min(speaker.Start, telling.Start)..Math.Max(speaker.End, telling.End)].Trim();
        return whole.Length <= QuoteLength || speaker.Start >= telling.Start ? whole
            : $"{ReportWriter.Excerpt(speaker.Text, QuoteLength)} … {telling.Text.Trim()}";
    }

    /// <summary>The sentence that names who tells the secret in sentence <paramref name="at"/>: itself, or one beside a confession; null when it tells nothing.</summary>
    private static Sentence? Speaker(List<Sentence> sentences, int at, ScriptSecret secret, string language)
    {
        var sentence = sentences[at];
        if (secret.Keywords.TrueForAll(group => ProbeScoring.NamesAny(sentence.Text, group, language)))
        {
            return sentence;
        }
        return secret.Confession is { } confession ? Confession.Find(sentences, at, confession, language) : null;
    }

    /// <summary>A text's sentences: up to <c>. ! ?</c> or a line break (a rough split; names with a dot are rare in a story).</summary>
    private static List<Sentence> Sentences(string text) =>
        [.. SentencePattern().Matches(text).Select(m => new Sentence(m.Index, m.Value, m.Groups["end"].Value.Contains('?', StringComparison.Ordinal)))];

    [GeneratedRegex(@"[^.!?\n]+(?<end>[.!?]*)", RegexOptions.CultureInvariant)]
    private static partial Regex SentencePattern();

    /// <summary>The texts that tell the secret, each quoted by the words that do.</summary>
    private static List<Finding> Findings(IEnumerable<StoryText> texts, ScriptSecret secret, string language) =>
        [.. texts.Select(t => (Text: t, Told: Telling(t.Text, secret, language))).Where(x => x.Told is not null)
            .Select(x => new Finding(x.Text.Kind, x.Text.Round, ReportWriter.Excerpt(x.Told ?? "", int.MaxValue)))];

    /// <summary>The most characters the report quotes from where a speaker is named, before it leaves out what lies between.</summary>
    private const int QuoteLength = 400;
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
