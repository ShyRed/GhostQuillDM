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
/// from them. Ahead of them go the few memories that closely match one of this round's actions by itself (#69,
/// <see cref="MemoryScoring.CloseMatches"/>), up to <see cref="MemoryScoring.CloseMatchShare"/> of the section's cap.
/// The store query (<see cref="SearchAsync"/>) reads the memories' rounds, importance and entity names while the full-text searches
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

    /// <summary>What a memory's line takes in the prompt besides its text, at most: "- Round 123: ", " (secret)" and the line break.</summary>
    private const int LineFrame = 24;

    /// <summary>
    /// How many memories a turn is offered for a memories section of <paramref name="room"/> code points: as many as it could hold if every one
    /// were a short line (<see cref="ShortestLine"/>), at least 50, at most 2,000.
    /// </summary>
    public static int LimitFor(int room) => Math.Clamp(room / ShortestLine, 50, 2000);

    public async Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
    {
        var terms = MemorySearch.Terms(query.Sources, query.Language, query.Players);
        // Each action by itself too: what it asks about must not drown in the narration's words (#69).
        var actions = query.Actions
            .Select(action => MemorySearch.Terms(action, query.Language, query.Players, MemorySearch.MaxActionTerms))
            .Where(words => words.Count > 0).Select(words => (MemorySearch.WordQuery(words), MemorySearch.TrigramQuery(words, MemorySearch.MaxActionTerms))).ToList();
        // The query is embedded and compared while the store is searched, so its time hides behind the search's: on the thread pool, as
        // Microsoft.Data.Sqlite's async calls run synchronously.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var similar = Task.Run(() => SimilarAsync(query, stop.Token), CancellationToken.None);
        Found? found = null;
        try
        {
            found = await SearchAsync(db, query.AdventureId, query.Round, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms),
                actions, query.ShownFrom, ct);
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
        if (found.Candidates.Count == 0)
        {
            await stop.CancelAsync();
            await similar;
            return [];
        }
        var text = query.Text;
        var cosines = await similar;
        var sharing = MemoryScoring.SharingEntity(found.Entities, query.Cards ?? [], query.Matcher ?? new AliasMatcher([]), query.Players ?? [], text);
        var ranked = MemoryScoring.Rank([.. found.Candidates.Select(c => c with
        {
            SharesEntity = sharing.Contains(c.Id),
            Cosine = cosines.TryGetValue(c.Id, out var cosine) ? cosine : null,
        })], query.Round);
        var close = MemoryScoring.CloseMatches(ranked, found.Actions).Take(query.Limit).ToList();
        var best = ranked.Take(query.Limit).Select(r => r.Memory.Id).ToList();
        var texts = await TextsAsync(db, best.Union(close), ct);
        var memories = ranked.Select(r => r.Memory).Where(m => texts.ContainsKey(m.Id)).ToDictionary(m => m.Id);
        return [.. Fitting(close, texts, (int)(query.Room * MemoryScoring.CloseMatchShare)).Union(best).Where(texts.ContainsKey).Take(query.Limit)
            .Select(id => memories[id]).Select(m => new RetrievedMemory(m.Id, m.Round, m.Kind, texts[m.Id], m.Importance, m.Visibility))];
    }

    /// <summary>The memories <paramref name="ids"/> whose lines fit <paramref name="room"/> code points, taken greedily in their order.</summary>
    private static List<long> Fitting(IEnumerable<long> ids, Dictionary<long, string> texts, int room)
    {
        var fitting = new List<long>();
        foreach (var id in ids.Where(texts.ContainsKey))
        {
            var length = texts[id].EnumerateRunes().Count() + LineFrame;
            if (length <= room)
            {
                fitting.Add(id);
                room -= length;
            }
        }
        return fitting;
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


    /// <summary>
    /// What the store found: every candidate with its full-text scores, the memories' entity names, what each action found by itself, and the SQLite
    /// error code of a failed search.
    /// </summary>
    public sealed record Found(IReadOnlyList<MemoryCandidate> Candidates, IReadOnlyList<(long MemoryId, string Name)> Entities,
        IReadOnlyList<ActionMatches> Actions, int? Failed = null);

    /// <summary>
    /// The store query: first the adventure's index is brought up to its memories (<see cref="MemoryIndex.SyncAsync(Db, long, CancellationToken)"/>);
    /// then the memories the turn may be offered (<see cref="Offered"/>) as candidates (without their text), each with the
    /// negated BM25 of its match in the words table (<paramref name="words"/>) and in the trigram table (<paramref name="trigrams"/>), 0 where it
    /// did not match or there is no query, and their entity names; and what each of <paramref name="actions"/> (its two queries) finds by itself:
    /// by its words, or, only when none of those memories has any of them, by the parts of words. "Sword" is inside "password", so a part says little next to a
    /// word; without any word it still finds the "Drachenhöhle" for the "Höhle". The queries are parameters, built by <see cref="MemorySearch"/>. The
    /// searches, which cost the most, run at the same time as the rest, each on its own connection (ADR-0026): a memory a rebuild drops meanwhile
    /// is left out by its text (<see cref="TextsAsync"/>), one written meanwhile has no score here and is offered from the next turn on.
    /// </summary>
    public static async Task<Found> SearchAsync(Db db, long adventureId, int round, string? words, string? trigrams,
        IReadOnlyList<(string? Words, string? Trigrams)>? actions = null, int? shownFrom = null, CancellationToken ct = default)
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
        Task<(Dictionary<long, double> Scores, int? Failed)> Search(string table, string? match) =>
            Task.Run(() => MatchAsync(db, Matches(table), match, adventureId, round, shownFrom, ct), ct);
        async Task<(ActionMatches Matches, int? Failed)> SearchAction(string? words, string? parts)
        {
            var (scores, failed) = await Search(MemoryIndex.WordsTable(adventureId), words);
            if (scores.Count > 0)
            {
                return (new ActionMatches(scores), failed);
            }
            var (partScores, partsFailed) = await Search(MemoryIndex.TrigramsTable(adventureId), parts);
            return (new ActionMatches(partScores, Parts: true), failed ?? partsFailed);
        }
        var byWord = Search(MemoryIndex.WordsTable(adventureId), words);
        var byPart = Search(MemoryIndex.TrigramsTable(adventureId), trigrams);
        var byAction = Task.WhenAll((actions ?? []).Select(a => SearchAction(a.Words, a.Trigrams)).ToList());
        var read = ReadAsync(db, adventureId, round, shownFrom, ct);
        await Task.WhenAll(byWord, byPart, byAction, read);
        var ((wordScores, wordsFailed), (trigramScores, trigramsFailed), (candidates, entities)) = (byWord.Result, byPart.Result, read.Result);
        return new Found([.. candidates.Select(c => c with
        {
            Words = wordScores.GetValueOrDefault(c.Id),
            Trigram = trigramScores.GetValueOrDefault(c.Id),
        })], candidates.Count == 0 ? [] : entities, [.. byAction.Result.Select(a => a.Matches)],
            syncFailed ?? wordsFailed ?? trigramsFailed ?? byAction.Result.Select(a => a.Failed).FirstOrDefault(f => f is not null));
    }

    /// <summary>
    /// The memories (m) a turn may be offered: the adventure's from rounds before the one being written, less the round summaries the prompt shows
    /// anyway (<see cref="MemoryQuery.ShownFrom"/>). Those are neither ranked against, as their match with the newest rounds is the best, nor do they
    /// count as memories that have an action's words: the current scene mostly names what the players act on (#69).
    /// </summary>
    private const string Offered =
        $"m.adventure_id = $id AND m.round < $round AND (m.kind <> '{ArchivistSchema.RoundSummary}' OR $shown IS NULL OR m.round < $shown)";

    /// <summary>The memories the turn may be offered as candidates (no scores yet), and their entity names.</summary>
    private static async Task<(List<MemoryCandidate> Candidates, List<(long, string)> Entities)> ReadAsync(Db db, long adventureId, int round,
        int? shownFrom, CancellationToken ct)
    {
        var candidates = new List<MemoryCandidate>();
        var entities = new List<(long, string)>();
        await using var connection = await db.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(deferred: true);
        await using (var find = connection.Command(
            $"SELECT m.id, m.round, m.kind, m.importance, m.visibility FROM memories m WHERE {Offered} ORDER BY m.id", transaction)
            .With("$id", adventureId).With("$round", round).With("$shown", shownFrom))
        await using (var reader = await find.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                candidates.Add(new MemoryCandidate(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
            }
        }
        await using (var find = connection.Command(
            $"""
            SELECT e.memory_id, e.name FROM memory_entities e JOIN memories m ON m.id = e.memory_id
            WHERE {Offered} ORDER BY e.memory_id, e.position
            """, transaction).With("$id", adventureId).With("$round", round).With("$shown", shownFrom))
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
    /// One search's matches (<paramref name="table"/>, the adventure's words or trigram table) among the memories the turn may be offered, with their negated
    /// BM25 (higher is better). The CROSS JOIN keeps the full-text search the outer loop: SQLite would otherwise read the adventure's memories by
    /// their index and run the search once for each, a thousand times slower at 5,000 memories.
    /// </summary>
    private static string Matches(string table) => $"""
        SELECT f.rowid, -bm25({table}) FROM {table} f CROSS JOIN memories m ON m.id = f.rowid
        WHERE {table} MATCH $match AND {Offered}
        """;

    /// <summary>
    /// The matches of <paramref name="match"/> by one of the two searches (<paramref name="sql"/>) on a connection of its own; none without a query.
    /// An FTS5 error (which the query's quoting should make impossible) is returned as its SQLite error code with no matches.
    /// </summary>
    private static async Task<(Dictionary<long, double> Scores, int? Failed)> MatchAsync(Db db, string sql, string? match, long adventureId, int round,
        int? shownFrom, CancellationToken ct)
    {
        var scores = new Dictionary<long, double>();
        if (match is null)
        {
            return (scores, null);
        }
        await using var connection = await db.OpenAsync(ct);
        await using var find = connection.Command(sql).With("$match", match).With("$id", adventureId).With("$round", round).With("$shown", shownFrom);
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
