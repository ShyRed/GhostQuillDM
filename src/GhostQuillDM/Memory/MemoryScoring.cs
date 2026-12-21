namespace GhostQuillDM.Memory;

/// <summary>
/// A memory as the retrieval scores it (#20): its id, round, kind, importance and visibility, its relevance to the turn as the full-text search
/// found it (<see cref="Words"/>, <see cref="Trigram"/>: the negated BM25 of the words table and of the trigram table, 0 when it did not match),
/// whether it shares an entity with the current scene, and <see cref="Semantic"/>, an embedding's cosine similarity in [0, 1] if one was
/// computed (#24; none until then).
/// </summary>
public sealed record MemoryCandidate(long Id, int Round, string Kind, int Importance, string Visibility, double Words = 0, double Trigram = 0,
    bool SharesEntity = false, double? Semantic = null);

/// <summary>A candidate with its score and the relevance that went into it, as <see cref="MemoryScoring.Rank"/> ordered them.</summary>
public sealed record ScoredMemory(MemoryCandidate Memory, double Relevance, double Score);

/// <summary>
/// How the retrieval ranks memories (#20, spec §6 Layers 4, ADR-0026), after Generative Agents' recency + importance + relevance (each in
/// [0, 1]), with entity overlap added (docs/research/dm-memory.md §3). Pure: no database.
/// <code>
/// score = RecencyWeight · 0.5^(age / RecencyHalfLife) + ImportanceWeight · importance / 10 + RelevanceWeight · relevance + EntityWeight · shares
/// relevance = max(words / max(best words, RelevanceFloor), TrigramShare · trigram / max(best trigram, RelevanceFloor), semantic)
/// </code>
/// <list type="bullet">
/// <item>age: the rounds since the memory's round, at the round being written.</item>
/// <item>relevance: each search's BM25 relative to the best match of the same search among the candidates (those the prompt may show: the
/// retrieval leaves out the round summaries it already shows before ranking), so the best match scores 1, unless even the best is weak (below
/// <see cref="RelevanceFloor"/>): a lone match of a word most memories hold does not count as a full one. A match in the trigram table only (part
/// of a compound) counts <see cref="TrigramShare"/> as much. <c>semantic</c> is the seam for the optional embeddings of #24 (absent: 0).</item>
/// <item>shares: 1 when the memory shares an entity with the current scene (<see cref="SharingEntity"/>), else 0.</item>
/// </list>
/// Ties go to the lower memory id (the older memory), so the order is the same for the same state.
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

    /// <summary>What a match in the trigram table only (a part of a compound, a substring) counts against the best match of words.</summary>
    public const double TrigramShare = 0.5;

    /// <summary>
    /// The least BM25 a search's best match is measured against: about what one word found in a quarter of the adventure's memories scores
    /// (FTS5 counts a word found in half of them or more as nearly nothing). A weaker best match scores below 1.
    /// </summary>
    public const double RelevanceFloor = 1.0;

    /// <summary>The recency of a memory <paramref name="age"/> rounds old: 1 for this round, halving every <see cref="RecencyHalfLife"/> rounds.</summary>
    public static double Recency(int age) => Math.Pow(0.5, Math.Max(0, age) / RecencyHalfLife);

    /// <summary>The candidates scored for the turn of round <paramref name="round"/>, best first, ties by memory id.</summary>
    public static IReadOnlyList<ScoredMemory> Rank(IReadOnlyCollection<MemoryCandidate> candidates, int round)
    {
        var bestWords = candidates.Select(c => c.Words).DefaultIfEmpty(0).Max();
        var bestTrigram = candidates.Select(c => c.Trigram).DefaultIfEmpty(0).Max();
        return [.. candidates
            .Select(c =>
            {
                var relevance = Relevance(c, bestWords, bestTrigram);
                return new ScoredMemory(c, relevance, Score(c, round, relevance));
            })
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.Memory.Id)];
    }

    /// <summary>A candidate's relevance in [0, 1] (see <see cref="MemoryScoring"/>), given the best match of each search.</summary>
    public static double Relevance(MemoryCandidate candidate, double bestWords, double bestTrigram) =>
        Math.Max(Math.Max(Math.Max(0, candidate.Words) / Math.Max(bestWords, RelevanceFloor),
                TrigramShare * Math.Max(0, candidate.Trigram) / Math.Max(bestTrigram, RelevanceFloor)),
            Math.Clamp(candidate.Semantic ?? 0, 0, 1));

    /// <summary>A candidate's score for the turn of round <paramref name="round"/> with its relevance (see <see cref="MemoryScoring"/>).</summary>
    public static double Score(MemoryCandidate candidate, int round, double relevance) =>
        (RecencyWeight * Recency(round - candidate.Round))
        + (ImportanceWeight * Math.Clamp(candidate.Importance, 1, 10) / 10)
        + (RelevanceWeight * relevance)
        + (candidate.SharesEntity ? EntityWeight : 0);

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
