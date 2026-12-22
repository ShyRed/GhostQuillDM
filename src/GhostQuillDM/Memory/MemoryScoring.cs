namespace GhostQuillDM.Memory;

/// <summary>
/// A memory as the retrieval scores it (#20): its id, round, kind, importance and visibility, its relevance to the turn as the full-text search
/// found it (<see cref="Words"/>, <see cref="Trigram"/>: the negated BM25 of the words table and of the trigram table, 0 when it did not match),
/// whether it shares an entity with the current scene, and <see cref="Cosine"/>, the cosine similarity of its embedding with the turn's
/// (#24, ADR-0029), null when it has no vector of the adventure's current embedding model and scheme, or retrieval has none.
/// </summary>
public sealed record MemoryCandidate(long Id, int Round, string Kind, int Importance, string Visibility, double Words = 0, double Trigram = 0,
    bool SharesEntity = false, double? Cosine = null);

/// <summary>
/// A candidate with its score and the relevance and the embeddings' similarity (in [0, 1], <see cref="MemoryScoring.Similarity"/>) that went into it, as
/// <see cref="MemoryScoring.Rank"/> ordered them.
/// </summary>
public sealed record ScoredMemory(MemoryCandidate Memory, double Relevance, double Score, double Similarity = 0);

/// <summary>
/// What one action found by itself (#69): the negated BM25 of the memories it matched, by id, in the words table, or, when no memory has any of its
/// words, in the trigram table (<paramref name="Parts"/>: parts of words only).
/// </summary>
public sealed record ActionMatches(IReadOnlyDictionary<long, double> Scores, bool Parts = false);

/// <summary>
/// How the retrieval ranks memories (#20, spec §6 Layers 4, ADR-0026), after Generative Agents' recency + importance + relevance (each in
/// [0, 1]), with entity overlap added (docs/research/dm-memory.md §3). Pure: no database.
/// <code>
/// score = RecencyWeight · 0.5^(age / RecencyHalfLife) + ImportanceWeight · importance / 10 + RelevanceWeight · relevance + EntityWeight · shares
///         + SimilarityWeight · similarity
/// relevance = max(words / max(best words, RelevanceFloor), TrigramShare · trigram / max(best trigram, RelevanceFloor))
/// similarity = clamp((cosine − mean cosine) / max(best cosine − mean cosine, SimilaritySpreadFloor), 0, 1)
/// </code>
/// <list type="bullet">
/// <item>age: the rounds since the memory's round, at the round being written.</item>
/// <item>relevance: each search's BM25 relative to the best match of the same search among the candidates (those the prompt may show: the
/// retrieval leaves out the round summaries it already shows before ranking), so the best match scores 1, unless even the best is weak (below
/// <see cref="RelevanceFloor"/>): a lone match of a word most memories hold does not count as a full one. A match in the trigram table only (part
/// of a compound) counts <see cref="TrigramShare"/> as much.</item>
/// <item>similarity: the optional embeddings' part (#24, ADR-0029), its cosine against the candidates that have one: the best scores 1, the mean
/// and below 0, unless they are all much alike (<see cref="SimilaritySpreadFloor"/>). Without any vector, no candidate gets it, and the score is the
/// full-text one exactly.</item>
/// <item>shares: 1 when the memory shares an entity with the current scene (<see cref="SharingEntity"/>), else 0.</item>
/// </list>
/// Ties go to the lower memory id (the older memory), so the order is the same for the same state.
/// <para>The score is a sum, so a memory about exactly what a player asks can lose to a crowd that is newer, shares an entity and repeats the
/// narration's words. The few memories that closely match an action by itself therefore go ahead of that order, within a share of the section's cap
/// (<see cref="CloseMatches"/>, #69).</para>
/// </summary>
public static class MemoryScoring
{
    /// <summary>
    /// The weight of recency: a memory of this round scores this much, one <see cref="RecencyHalfLife"/> older half of it. Half of importance's:
    /// the newest rounds are in the prompt already (verbatim, compacted, the scene), so a recent trivial fact must not crowd out an old important
    /// one; at 1.0 a fact of importance 10 from 50 rounds back lost to every fact of importance 3 from the last ten rounds and never came in
    /// without a match (ADR-0026).
    /// </summary>
    public const double RecencyWeight = 0.5;

    /// <summary>After how many rounds a memory's recency has halved.</summary>
    public const double RecencyHalfLife = 20;

    /// <summary>The weight of importance: a memory of importance 10 scores this much, of importance 1 a tenth of it.</summary>
    public const double ImportanceWeight = 1.0;

    /// <summary>
    /// The weight of relevance: the best match of the turn's words scores this much. The most of the four, as what the round is about is the best
    /// signal of what the DM needs: a full match outranks any difference in importance or age alone.
    /// </summary>
    public const double RelevanceWeight = 1.5;

    /// <summary>The weight of sharing an entity with the current scene.</summary>
    public const double EntityWeight = 1.0;

    /// <summary>
    /// The weight of the embeddings' similarity (#24, ADR-0029): the memory most like the turn scores this much, as much as sharing an entity, and
    /// less than a full match of words. Full-text search stays the primary signal: embedding models are weak in German (nomic-embed-text placed
    /// 2 or 3 of 7 German questions first, docs/research/local-llm-servers.md §3), so they add to it rather than replace it.
    /// </summary>
    public const double SimilarityWeight = 1.0;

    /// <summary>
    /// The least spread between the best and the mean cosine that the similarity is measured against: embedding models give unrelated texts a
    /// cosine of some 0.4–0.5 and related ones 0.6–0.7 (nomic-embed-text, research §3), so a best match only 0.05 above the mean scores half.
    /// </summary>
    public const double SimilaritySpreadFloor = 0.1;

    /// <summary>What a match in the trigram table only (a part of a compound, a substring) counts against the best match of words.</summary>
    public const double TrigramShare = 0.5;

    /// <summary>
    /// The least BM25 a search's best match is measured against: about what one word found in a quarter of the adventure's memories scores
    /// (FTS5 counts a word found in half of them or more as nearly nothing). A weaker best match scores below 1.
    /// </summary>
    public const double RelevanceFloor = 1.0;

    /// <summary>
    /// How relevant to an action by itself a memory must be to closely match it (<see cref="CloseMatches"/>): half as good a match as the best there
    /// is. Of the matches of parts of words, which count <see cref="TrigramShare"/>, only the best are.
    /// </summary>
    public const double CloseMatch = 0.5;

    /// <summary>
    /// The most of the memories section's cap that the actions' close matches take ahead of the score's order: a third, so where the section gets its
    /// cap, most of it stays with what is recent, important and in the scene, however much the actions match. In a small context the section often
    /// gets less than its cap (the compacted rounds come first), and the close matches can fill it: with room for a line or two, what a player asks
    /// about is the better use of it (ADR-0026).
    /// </summary>
    public const double CloseMatchShare = 1.0 / 3;

    /// <summary>
    /// The most close matches of one action. What an action asks about is mostly the first or second, while a common word ("wait") matches a whole
    /// block of near-identical memories equally well (ADR-0026).
    /// </summary>
    public const int MostCloseMatches = 3;

    /// <summary>The recency of a memory <paramref name="age"/> rounds old: 1 for this round, halving every <see cref="RecencyHalfLife"/> rounds.</summary>
    public static double Recency(int age) => Math.Pow(0.5, Math.Max(0, age) / RecencyHalfLife);

    /// <summary>The candidates scored for the turn of round <paramref name="round"/>, best first, ties by memory id.</summary>
    public static IReadOnlyList<ScoredMemory> Rank(IReadOnlyCollection<MemoryCandidate> candidates, int round)
    {
        var bestWords = candidates.Select(c => c.Words).DefaultIfEmpty(0).Max();
        var bestTrigram = candidates.Select(c => c.Trigram).DefaultIfEmpty(0).Max();
        var cosines = candidates.Where(c => c.Cosine is not null).Select(c => c.Cosine!.Value).ToList();
        var (mean, best) = cosines.Count == 0 ? (0, 0) : (cosines.Average(), cosines.Max());
        return [.. candidates
            .Select(c =>
            {
                var relevance = Relevance(c, bestWords, bestTrigram);
                var similarity = Similarity(c, mean, best);
                return new ScoredMemory(c, relevance, Score(c, round, relevance, similarity), similarity);
            })
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Memory.Id)];
    }

    /// <summary>A candidate's relevance in [0, 1] (see <see cref="MemoryScoring"/>), given the best match of each search.</summary>
    public static double Relevance(MemoryCandidate candidate, double bestWords, double bestTrigram) =>
        Math.Max(Relevance(candidate.Words, bestWords), TrigramShare * Relevance(candidate.Trigram, bestTrigram));

    /// <summary>One search's match against its best one, or against <see cref="RelevanceFloor"/> if even that is weaker.</summary>
    private static double Relevance(double match, double best) => Math.Max(0, match) / Math.Max(best, RelevanceFloor);

    /// <summary>
    /// The memories that closely match one of this round's actions (#69), whatever they score: each action is matched by itself
    /// (<paramref name="actions"/>), so neither the DM's narration nor another player's action drowns its few words. A close match is at least
    /// <see cref="CloseMatch"/> as relevant to it as its best match, and an action has at most <see cref="MostCloseMatches"/>, its best ones. The best
    /// of each action first, then the second of each, and so on, each memory once; equal matches as <paramref name="ranked"/>, the candidates by their
    /// score, has them.
    /// </summary>
    public static IReadOnlyList<long> CloseMatches(IReadOnlyList<ScoredMemory> ranked, IReadOnlyList<ActionMatches> actions)
    {
        var perAction = actions.Select(action =>
        {
            var matches = ranked.Select(r => r.Memory.Id).Where(action.Scores.ContainsKey).Select(id => (Id: id, Score: action.Scores[id])).ToList();
            var best = matches.Select(m => m.Score).DefaultIfEmpty(0).Max();
            return matches.Select(m => (m.Id, Relevance: (action.Parts ? TrigramShare : 1) * Relevance(m.Score, best))).Where(m => m.Relevance >= CloseMatch)
                .OrderByDescending(m => m.Relevance).Take(MostCloseMatches).Select(m => m.Id).ToList();
        }).ToList();
        return [.. Enumerable.Range(0, MostCloseMatches)
            .SelectMany(place => perAction.Where(a => place < a.Count).Select(a => a[place])).Distinct()];
    }

    /// <summary>
    /// A candidate's similarity by the embeddings in [0, 1] (see <see cref="MemoryScoring"/>), given the mean and the best cosine of the candidates that
    /// have a vector; 0 without one.
    /// </summary>
    public static double Similarity(MemoryCandidate candidate, double mean, double best) => candidate.Cosine is { } cosine
        ? Math.Clamp((cosine - mean) / Math.Max(best - mean, SimilaritySpreadFloor), 0, 1)
        : 0;

    /// <summary>
    /// A candidate's score for the turn of round <paramref name="round"/> with its relevance and similarity (see <see cref="MemoryScoring"/>). A
    /// candidate without a vector adds nothing, so with no vectors at all the score is the full-text score, bit for bit.
    /// </summary>
    public static double Score(MemoryCandidate candidate, int round, double relevance, double similarity = 0)
    {
        var score = (RecencyWeight * Recency(round - candidate.Round))
            + (ImportanceWeight * Math.Clamp(candidate.Importance, 1, 10) / 10)
            + (RelevanceWeight * relevance)
            + (candidate.SharesEntity ? EntityWeight : 0);
        return candidate.Cosine is null ? score : score + (SimilarityWeight * similarity);
    }

    /// <summary>
    /// The memories that share an entity with the current scene: one of their entity names (as the Archivist wrote them, <paramref name="entities"/>)
    /// is the name or an alias of a card that <paramref name="text"/> (what the turn is about: this round's actions, the newest DM turn, the
    /// current scene) brings in by its alias trigger (<paramref name="matcher"/>, over <see cref="EntityCards.TriggerTerms"/>), or, for a name no
    /// card answers to (<see cref="EntityCards.ByName"/>), a name the text mentions as a whole word (<see cref="AliasMatcher"/>). A player
    /// character's name never counts, nor a single common word (<see cref="CardRules.CommonWord"/>): the player characters are in every scene.
    /// </summary>
    public static IReadOnlySet<long> SharingEntity(IEnumerable<(long MemoryId, string Name)> entities, IReadOnlyList<EntityCard> cards,
        AliasMatcher matcher, IReadOnlyList<string> players, string text)
    {
        var links = entities.Select(e => (e.MemoryId, Name: StoryNames.Normalize(e.Name))).Where(e => e.Name.Length > 0).ToList();
        if (links.Count == 0)
        {
            return new HashSet<long>();
        }
        var inScene = matcher.Find(text).ToHashSet();
        var byName = EntityCards.ByName(cards, players);
        var unlinked = links.Select(l => l.Name).Where(n => !byName.ContainsKey(n)).Distinct(StoryNames.Comparer)
            .Where(n => !CardRules.CommonWord(n) && !players.Any(p => AliasMatcher.Mentions(p, n))).ToList();
        var mentioned = new HashSet<string>(StoryNames.Comparer);
        if (unlinked.Count > 0)
        {
            var names = new AliasMatcher(unlinked.Select((n, i) => ((long)i, Enumerable.Repeat(n, 1))));
            mentioned.UnionWith(names.Find(text).Select(i => unlinked[(int)i]));
        }
        return links.Where(l => byName.TryGetValue(l.Name, out var card) ? inScene.Contains(card) : mentioned.Contains(l.Name)).Select(l => l.MemoryId).ToHashSet();
    }
}
