using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>
/// The seam for the optional embeddings of #24 (ADR-0011): a semantic relevance per memory, the cosine similarity of its vector with the turn's
/// text, in [0, 1]. The retrieval takes the larger of it and the full-text relevance (<see cref="MemoryScoring.Relevance"/>). None is registered
/// until #24, so relevance is full-text only.
/// </summary>
public interface ISemanticRelevance
{
    /// <summary>The similarity of each of the adventure's memories (by id) with <paramref name="text"/>; those left out score 0.</summary>
    Task<IReadOnlyDictionary<long, double>> RelevanceAsync(long adventureId, string text, CancellationToken ct = default);
}

/// <summary>
/// The memory retrieval of the DM turn's prompt (#20, spec §6 Layers 4, ADR-0011, ADR-0026): the adventure's memories from rounds before the one
/// being written, DM-only ones included (they are for the DM's prompt only; nothing here reaches players), scored by recency, importance, FTS5
/// relevance and entity overlap (<see cref="MemoryScoring"/>), best first, at most <see cref="Limit"/>; the prompt fills its section from them.
/// The store query (<see cref="SearchAsync"/>) reads the memories' rounds, importance and entity names while the two full-text searches
/// (<see cref="MemorySearch"/>) run; then the texts of the best are read. An FTS5 error never fails the turn: the search counts as having found
/// nothing (its code is logged, never the query).
/// </summary>
public sealed class FtsMemoryRetrieval(Db db, ILogger<FtsMemoryRetrieval> logger, ISemanticRelevance? semantic = null) : IMemoryRetrieval
{
    /// <summary>
    /// The most memories a turn is offered: more than the memories section holds at any context size the server is meant for (8% of the budget, a
    /// memory being up to 400 code points), with room for the round summaries the prompt shows elsewhere and leaves out.
    /// </summary>
    public const int Limit = 200;

    public async Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
    {
        var terms = MemorySearch.Terms(query.Text, query.Language, query.Players);
        var found = await SearchAsync(db, query.AdventureId, query.Round, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms), ct);
        if (found.Failed is { } code)
        {
            logger.LogWarning("The memory search of adventure {Adventure} failed ({Code}); round {Round} is scored without relevance", query.AdventureId,
                code, query.Round);
        }
        if (found.Candidates.Count == 0)
        {
            return [];
        }
        var similar = semantic is null ? null : await semantic.RelevanceAsync(query.AdventureId, query.Text, ct);
        var sharing = MemoryScoring.SharingEntity(found.Entities, query.Cards ?? [], query.Matcher ?? new AliasMatcher([]), query.Players ?? [], query.Text);
        var ranked = MemoryScoring.Rank([.. found.Candidates.Select(c => c with
        {
            SharesEntity = sharing.Contains(c.Id),
            Semantic = similar is not null && similar.TryGetValue(c.Id, out var cosine) ? cosine : null,
        })], query.Round).Take(Limit).ToList();
        var texts = await TextsAsync(db, ranked.Select(r => r.Memory.Id), ct);
        return [.. ranked.Where(r => texts.ContainsKey(r.Memory.Id))
            .Select(r => new RetrievedMemory(r.Memory.Id, r.Memory.Round, r.Memory.Kind, texts[r.Memory.Id], r.Memory.Importance, r.Memory.Visibility))];
    }

    /// <summary>What the store found: every candidate with its full-text scores, the memories' entity names, and the SQLite error code of a failed search.</summary>
    public sealed record Found(IReadOnlyList<MemoryCandidate> Candidates, IReadOnlyList<(long MemoryId, string Name)> Entities, int? Failed = null);

    /// <summary>
    /// The store query: the adventure's memories from rounds before <paramref name="round"/> as candidates (without their text), each with the
    /// negated BM25 of its match in the words table (<paramref name="words"/>) and in the trigram table (<paramref name="trigrams"/>), 0 where it
    /// did not match or there is no query, and their entity names. Both queries are parameters, built by <see cref="MemorySearch"/>. The two
    /// searches, which cost the most, run at the same time as the rest, each on its own connection (ADR-0026): a memory a rebuild drops meanwhile
    /// is left out by its text (<see cref="TextsAsync"/>), one written meanwhile has no score here and is offered from the next turn on.
    /// </summary>
    public static async Task<Found> SearchAsync(Db db, long adventureId, int round, string? words, string? trigrams, CancellationToken ct = default)
    {
        var wordSearch = Task.Run(() => MatchAsync(db, WordMatches, words, adventureId, round, ct), ct);
        var trigramSearch = Task.Run(() => MatchAsync(db, TrigramMatches, trigrams, adventureId, round, ct), ct);
        var read = ReadAsync(db, adventureId, round, ct);
        await Task.WhenAll(wordSearch, trigramSearch, read);
        var ((wordScores, wordFailed), (trigramScores, trigramFailed), (candidates, entities)) = (wordSearch.Result, trigramSearch.Result, read.Result);
        return new Found([.. candidates.Select(c => c with
        {
            Words = wordScores.GetValueOrDefault(c.Id),
            Trigram = trigramScores.GetValueOrDefault(c.Id),
        })], candidates.Count == 0 ? [] : entities, wordFailed ?? trigramFailed);
    }

    /// <summary>The adventure's memories before the round as candidates (no scores yet), and their entity names.</summary>
    private static async Task<(List<MemoryCandidate> Candidates, List<(long, string)> Entities)> ReadAsync(Db db, long adventureId, int round,
        CancellationToken ct)
    {
        var candidates = new List<MemoryCandidate>();
        var entities = new List<(long, string)>();
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using (var find = connection.Command(
            "SELECT id, round, kind, importance, visibility FROM memories WHERE adventure_id = $id AND round < $round ORDER BY id", transaction)
            .With("$id", adventureId).With("$round", round))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                candidates.Add(new MemoryCandidate(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
            }
        }
        await using (var find = connection.Command(
            """
            SELECT e.memory_id, e.name FROM memory_entities e JOIN memories m ON m.id = e.memory_id
            WHERE m.adventure_id = $id AND m.round < $round ORDER BY e.memory_id, e.position
            """, transaction).With("$id", adventureId).With("$round", round))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                entities.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }
        return (candidates, entities);
    }

    /// <summary>
    /// The words table's matches among the adventure's memories before the round, with their negated BM25 (higher is better). The CROSS JOIN keeps
    /// the full-text search the outer loop: SQLite would otherwise read the adventure's memories by their index and run the search once for each,
    /// a thousand times slower at 5,000 memories.
    /// </summary>
    private const string WordMatches = """
        SELECT f.rowid, -bm25(memories_fts) FROM memories_fts f CROSS JOIN memories m ON m.id = f.rowid
        WHERE memories_fts MATCH $match AND m.adventure_id = $id AND m.round < $round
        """;

    /// <summary>The trigram table's matches, as <see cref="WordMatches"/>.</summary>
    private const string TrigramMatches = """
        SELECT f.rowid, -bm25(memories_trigram) FROM memories_trigram f CROSS JOIN memories m ON m.id = f.rowid
        WHERE memories_trigram MATCH $match AND m.adventure_id = $id AND m.round < $round
        """;

    /// <summary>
    /// The matches of <paramref name="match"/> by one of the two searches (<paramref name="sql"/>) on a connection of its own; none without a query.
    /// An FTS5 error (which the query's quoting should make impossible) is returned as its SQLite error code with no matches.
    /// </summary>
    private static async Task<(Dictionary<long, double> Scores, int? Failed)> MatchAsync(Db db, string sql, string? match, long adventureId, int round,
        CancellationToken ct)
    {
        var scores = new Dictionary<long, double>();
        if (match is null)
        {
            return (scores, null);
        }
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(sql).With("$match", match).With("$id", adventureId).With("$round", round);
        try
        {
            await using var reader = await find.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                scores[reader.GetInt64(0)] = reader.GetDouble(1);
            }
        }
        catch (SqliteException ex)
        {
            return ([], ex.SqliteErrorCode);
        }
        return (scores, null);
    }

    /// <summary>The texts of the memories <paramref name="ids"/>.</summary>
    public static async Task<Dictionary<long, string>> TextsAsync(Db db, IEnumerable<long> ids, CancellationToken ct = default)
    {
        var texts = new Dictionary<long, string>();
        var list = "[" + string.Join(",", ids.Select(id => id.ToString(CultureInfo.InvariantCulture))) + "]";
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command("SELECT id, text FROM memories WHERE id IN (SELECT value FROM json_each($ids))").With("$ids", list);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            texts[reader.GetInt64(0)] = reader.GetString(1);
        }
        return texts;
    }
}
