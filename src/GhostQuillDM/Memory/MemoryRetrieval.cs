using System.Globalization;
using GhostQuillDM.Data;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Memory;

/// <summary>What an <see cref="ISemanticRelevance"/> answers when it has nothing to compare: no memory gets a cosine.</summary>
public static class SemanticRelevance
{
    public static readonly IReadOnlyDictionary<long, double> None = new Dictionary<long, double>();
}

/// <summary>
/// The optional embeddings of #24 (ADR-0011, ADR-0029): the cosine similarity of each memory's vector with the turn's text, which the retrieval
/// adds to the score with its own weight (<see cref="MemoryScoring.SimilarityWeight"/>). <see cref="EmbeddingRelevance"/> answers it; it answers
/// nothing (an empty map) for an adventure whose provider has no embeddings endpoint or no vectors yet of its current model and scheme, and when
/// the query cannot be embedded in time, so the retrieval is then the full-text one exactly.
/// </summary>
public interface ISemanticRelevance
{
    // The name is #20's seam's (ADR-0026); what it gives is the embeddings' cosine, CONTEXT.md's "Embeddings".

    /// <summary>
    /// The cosine similarity with the query's text (<see cref="MemoryQuery.Text"/>) of each of the adventure's memories that has a vector of the
    /// current model and scheme, by id; the others are left out. Never throws but for cancellation of <paramref name="ct"/>.
    /// </summary>
    Task<IReadOnlyDictionary<long, double>> RelevanceAsync(MemoryQuery query, CancellationToken ct = default);
}

/// <summary>
/// The memory retrieval of the DM turn's prompt (#20, spec §6 Layers 4, ADR-0011, ADR-0026): the adventure's memories from rounds before the one
/// being written, DM-only ones included (they are for the DM's prompt only; nothing here reaches players), scored by recency, importance, FTS5
/// relevance and entity overlap (<see cref="MemoryScoring"/>), best first, at most <see cref="MemoryQuery.Limit"/>; the prompt fills its section
/// from them.
/// The store query (<see cref="SearchAsync"/>) reads the memories' rounds, importance and entity names while the two full-text searches
/// (<see cref="MemorySearch"/>) run, and the optional semantic relevance (<see cref="ISemanticRelevance"/>, #24) embeds the query meanwhile; then
/// the texts of the best are read. An FTS5 error never fails the turn: the search counts as having found nothing (its code is logged, never the
/// query). Nor do the embeddings: whatever they throw, the retrieval goes on without it.
/// </summary>
public sealed class FtsMemoryRetrieval(Db db, ILogger<FtsMemoryRetrieval> logger, ISemanticRelevance? semantic = null) : IMemoryRetrieval
{
    /// <summary>The most memories a turn is offered when its query does not say (<see cref="MemoryQuery.Limit"/>; tests).</summary>
    public const int DefaultLimit = 200;

    /// <summary>The fewest code points a memory takes in the prompt: its line's frame and a short fact.</summary>
    public const int ShortestLine = 40;

    /// <summary>
    /// How many memories a turn is offered for a memories section of <paramref name="room"/> code points: as many as it could hold if every one
    /// were a short line (<see cref="ShortestLine"/>), at least 50, at most 2,000.
    /// </summary>
    public static int LimitFor(int room) => Math.Clamp(room / ShortestLine, 50, 2000);

    public async Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
    {
        var terms = MemorySearch.Terms(query.Sources, query.Language, query.Players);
        // The query is embedded and compared while the store is searched, so its time hides behind the search's: on the thread pool, as
        // Microsoft.Data.Sqlite's async calls run synchronously.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var similar = Task.Run(() => SimilarAsync(query, stop.Token), CancellationToken.None);
        Found? found = null;
        try
        {
            found = await SearchAsync(db, query.AdventureId, query.Round, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms), ct);
        }
        finally
        {
            if (found is null)
            {
                // Cancelled: the query's embedding is needed no longer.
                await stop.CancelAsync();
            }
        }
        if (found.Failed is { } code)
        {
            logger.LogWarning("The index or the full-text search of the memory retrieval of adventure {Adventure} failed ({Code}); round {Round} is "
                + "scored by what it found", query.AdventureId, code, query.Round);
        }
        // The round summaries the prompt shows anyway are neither offered nor ranked against (their match with the newest rounds is the best).
        var eligible = found.Candidates.Where(c => c.Kind != ArchivistSchema.RoundSummary || query.ShownFrom is not { } from || c.Round < from).ToList();
        if (eligible.Count == 0)
        {
            await stop.CancelAsync();
            await similar;
            return [];
        }
        var text = query.Text;
        var cosines = await similar;
        var sharing = MemoryScoring.SharingEntity(found.Entities, query.Cards ?? [], query.Matcher ?? new AliasMatcher([]), query.Players ?? [], text);
        var ranked = MemoryScoring.Rank([.. eligible.Select(c => c with
        {
            SharesEntity = sharing.Contains(c.Id),
            Cosine = cosines.TryGetValue(c.Id, out var cosine) ? cosine : null,
        })], query.Round).Take(query.Limit).ToList();
        var texts = await TextsAsync(db, ranked.Select(r => r.Memory.Id), ct);
        return [.. ranked.Where(r => texts.ContainsKey(r.Memory.Id))
            .Select(r => new RetrievedMemory(r.Memory.Id, r.Memory.Round, r.Memory.Kind, texts[r.Memory.Id], r.Memory.Importance, r.Memory.Visibility))];
    }

    /// <summary>
    /// The embeddings' cosines of the memories, or none: without an <see cref="ISemanticRelevance"/>, when it is stopped (the retrieval needs it no
    /// longer), and when it fails, which is logged by the exception's type and never fails the turn.
    /// </summary>
    private async Task<IReadOnlyDictionary<long, double>> SimilarAsync(MemoryQuery query, CancellationToken ct)
    {
        if (semantic is null)
        {
            return SemanticRelevance.None;
        }
        try
        {
            return await semantic.RelevanceAsync(query, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return SemanticRelevance.None;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The embeddings' similarity of round {Round} of adventure {Adventure} failed ({Error}); it is scored without it.", query.Round,
                query.AdventureId, ex.GetType().Name);
            return SemanticRelevance.None;
        }
    }


    /// <summary>What the store found: every candidate with its full-text scores, the memories' entity names, and the SQLite error code of a failed search.</summary>
    public sealed record Found(IReadOnlyList<MemoryCandidate> Candidates, IReadOnlyList<(long MemoryId, string Name)> Entities, int? Failed = null);

    /// <summary>
    /// The store query: first the adventure's index is brought up to its memories (<see cref="MemoryIndex.SyncAsync(Db, long, CancellationToken)"/>);
    /// then the adventure's memories from rounds before <paramref name="round"/> as candidates (without their text), each with the
    /// negated BM25 of its match in the words table (<paramref name="words"/>) and in the trigram table (<paramref name="trigrams"/>), 0 where it
    /// did not match or there is no query, and their entity names. Both queries are parameters, built by <see cref="MemorySearch"/>. The two
    /// searches, which cost the most, run at the same time as the rest, each on its own connection (ADR-0026): a memory a rebuild drops meanwhile
    /// is left out by its text (<see cref="TextsAsync"/>), one written meanwhile has no score here and is offered from the next turn on.
    /// </summary>
    public static async Task<Found> SearchAsync(Db db, long adventureId, int round, string? words, string? trigrams, CancellationToken ct = default)
    {
        // A catch-up that fails (the database busy past its timeout, a full disk) leaves the index as it stands: searched as it is, or, if it was
        // never made, not at all. It never fails the turn; its code is reported like a search's.
        int? syncFailed = null;
        try
        {
            await MemoryIndex.SyncAsync(db, adventureId, ct);
        }
        catch (SqliteException ex)
        {
            syncFailed = ex.SqliteErrorCode;
        }
        var wordSearch = Task.Run(() => MatchAsync(db, Matches(MemoryIndex.WordsTable(adventureId)), words, adventureId, round, ct), ct);
        var trigramSearch = Task.Run(() => MatchAsync(db, Matches(MemoryIndex.TrigramsTable(adventureId)), trigrams, adventureId, round, ct), ct);
        var read = ReadAsync(db, adventureId, round, ct);
        await Task.WhenAll(wordSearch, trigramSearch, read);
        var ((wordScores, wordFailed), (trigramScores, trigramFailed), (candidates, entities)) = (wordSearch.Result, trigramSearch.Result, read.Result);
        return new Found([.. candidates.Select(c => c with
        {
            Words = wordScores.GetValueOrDefault(c.Id),
            Trigram = trigramScores.GetValueOrDefault(c.Id),
        })], candidates.Count == 0 ? [] : entities, syncFailed ?? wordFailed ?? trigramFailed);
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
    /// One search's matches (<paramref name="table"/>, the adventure's words or trigram table) among the memories before the round, with their negated
    /// BM25 (higher is better). The CROSS JOIN keeps the full-text search the outer loop: SQLite would otherwise read the adventure's memories by
    /// their index and run the search once for each, a thousand times slower at 5,000 memories.
    /// </summary>
    private static string Matches(string table) => $"""
        SELECT f.rowid, -bm25({table}) FROM {table} f CROSS JOIN memories m ON m.id = f.rowid
        WHERE {table} MATCH $match AND m.adventure_id = $id AND m.round < $round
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
