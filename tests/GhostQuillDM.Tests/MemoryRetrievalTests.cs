using System.Diagnostics;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;
using Row = GhostQuillDM.Tests.Infrastructure.MemoryDb.Row;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory retrieval (#20, spec §6 Layers 4, ADR-0011, ADR-0026) without the web host: the query built from the turn's text (terms, stop
/// words, caps, FTS5 syntax neutralised), the store's full-text search on a real database (German and English, case and umlauts folded,
/// compounds by trigram), the score's weights and order, entity overlap, determinism and the index kept in step with the memories; the speed on an
/// adventure with 5,000 memories in <see cref="MemoryRetrievalSpeedTests"/>.
/// </summary>
public sealed class MemoryRetrievalTests : IDisposable
{
    private readonly MemoryDb _db = new();

    public void Dispose() => _db.Dispose();

    private FtsMemoryRetrieval Retrieval() => new(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance);

    private static EntityCard Card(long id, string name, params string[] aliases) =>
        new(id, 0, "archivist", null, name, "npc", aliases, "", "public", "active", [], []);

    private static MemoryQuery Query(long adventureId, int round, string text, string language = "en", IReadOnlyList<EntityCard>? cards = null,
        IReadOnlyList<string>? players = null, int? shownFrom = null)
    {
        cards ??= [];
        players ??= [];
        return new MemoryQuery(adventureId, round, language, [], [text], cards,
            new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))), players, shownFrom);
    }

    /// <summary>A retrieval that finds nothing and keeps what it was asked.</summary>
    private sealed class AskedRetrieval : IMemoryRetrieval
    {
        public MemoryQuery? Query { get; private set; }

        public Task<IReadOnlyList<RetrievedMemory>> RetrieveAsync(MemoryQuery query, CancellationToken ct = default)
        {
            Query = query;
            return Task.FromResult<IReadOnlyList<RetrievedMemory>>([]);
        }
    }

    /// <summary>The ids of the memories the full-text search finds for <paramref name="text"/> (with any relevance).</summary>
    private async Task<HashSet<long>> FoundAsync(long adventureId, string text, string language = "en", int round = 1000)
    {
        var terms = MemorySearch.Terms(text, language);
        var found = await FtsMemoryRetrieval.SearchAsync(_db.Db, adventureId, round, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms));
        Assert.Null(found.Failed);
        return [.. found.Candidates.Where(c => c.Words > 0 || c.Trigram > 0).Select(c => c.Id)];
    }

    [Theory]
    [InlineData("nördlich")]
    [InlineData("nordlich")]
    [InlineData("NÖRDLICH")]
    [InlineData("Nordlich")]
    [InlineData("Drachenhöhle")]
    [InlineData("drachenhohle")]
    [InlineData("DRACHENHÖHLE")]
    [InlineData("Höhle")]
    [InlineData("hohle")]
    [InlineData("HÖHLEN")]
    [InlineData("Drachen")]
    [InlineData("jörg")]
    [InlineData("JORG")]
    public async Task A_german_memory_is_found_ignoring_case_and_umlauts_and_by_the_parts_of_its_compounds(string query)
    {
        var adventure = _db.Adventure("de", rounds: 2);
        var cave = _db.Memory(adventure, new Row(0, "Jörg betrat die Drachenhöhle nördlich von Eldmoor."));
        _db.Memory(adventure, new Row(1, "Die Brücke über den Fluss ist eingestürzt."));

        Assert.Equal([cave], await FoundAsync(adventure, $"Ich suche {query} heute", "de"));
    }

    [Theory]
    [InlineData("lighthouse")]
    [InlineData("LIGHTHOUSE")]
    [InlineData("lighthouses")]
    [InlineData("Lighthouse's")]
    [InlineData("light")]
    [InlineData("keeper")]
    [InlineData("KEEPERS")]
    [InlineData("Café")]
    [InlineData("cafe")]
    public async Task An_english_memory_is_found_ignoring_case_and_accents_and_by_inflected_forms_and_compound_parts(string query)
    {
        var adventure = _db.Adventure("en", rounds: 2);
        var keeper = _db.Memory(adventure, new Row(0, "The lighthouse keeper owns the café by the harbour."));
        _db.Memory(adventure, new Row(1, "A storm sank the merchant's ship."));

        Assert.Equal([keeper], await FoundAsync(adventure, $"Mira asks about {query} again", "en"));
    }

    [Fact]
    public async Task Memories_and_queries_are_normalized_as_story_names_are_composed_without_invisible_characters()
    {
        var adventure = _db.Adventure("de", rounds: 1);
        // Written decomposed and with a soft hyphen inside the word: indexed as "Jörg" and "Drachenhöhle".
        var decomposed = _db.Memory(adventure, new Row(0, "Jo\u0308rg kennt die Drachen\u00ADho\u0308hle."));

        Assert.Equal([decomposed], await FoundAsync(adventure, "Jörg", "de"));
        Assert.Equal([decomposed], await FoundAsync(adventure, "Drachenhöhle", "de"));
        Assert.Equal([decomposed], await FoundAsync(adventure, "Jo\u0308rg", "de"));
        Assert.Equal(1, _db.Count($"SELECT COUNT(*) FROM {MemoryIndex.WordsTable(adventure)} WHERE text = 'Jörg kennt die Drachenhöhle.'"));
    }

    [Theory]
    [InlineData("\"")]
    [InlineData("\"\"")]
    [InlineData("\"dragon")]
    [InlineData("dragon\"*")]
    [InlineData("*")]
    [InlineData("dragon*")]
    [InlineData("-dragon")]
    [InlineData("- dragon")]
    [InlineData("NOT dragon")]
    [InlineData("dragon NOT")]
    [InlineData("AND OR NOT")]
    [InlineData("dragon OR")]
    [InlineData("NEAR(dragon cave, 2)")]
    [InlineData("NEAR dragon")]
    [InlineData("(dragon")]
    [InlineData("dragon)")]
    [InlineData("text:dragon")]
    [InlineData("{text}: dragon")]
    [InlineData("-text:dragon")]
    [InlineData("^dragon")]
    [InlineData("dragon + cave")]
    [InlineData("memories_fts:dragon")]
    [InlineData("rowid:1 dragon")]
    [InlineData("'; DROP TABLE memories; --dragon")]
    [InlineData("dragon\u0000cave")]
    [InlineData("\u0308\u0308\u0308 dragon")]
    [InlineData("🐉🐉🐉 dragon")]
    [InlineData("d\"r\"a\"g\"o\"n")]
    public async Task Player_text_never_becomes_fts5_syntax_and_never_fails_the_search(string text)
    {
        var adventure = _db.Adventure("en", rounds: 1);
        var dragon = _db.Memory(adventure, new Row(0, "The dragon sleeps in the cave."));
        var other = _db.Memory(adventure, new Row(0, "The miller sold his flour."));

        var found = await FoundAsync(adventure, text);

        // Whatever operators the text spells, a search finds memories by its words only: a NOT or a minus never excludes the dragon.
        Assert.DoesNotContain(other, found);
        if (MemorySearch.Terms(text, "en").Any(t => t.StartsWith("drag", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Contains(dragon, found);
        }
    }

    [Fact]
    public async Task A_search_fts5_refuses_finds_nothing_and_the_memories_are_still_offered()
    {
        var adventure = _db.Adventure("en", rounds: 1);
        var dragon = _db.Memory(adventure, new Row(0, "The dragon sleeps.", Importance: 7));

        // Not a query MemorySearch would ever build: an unterminated string.
        var found = await FtsMemoryRetrieval.SearchAsync(_db.Db, adventure, 1, "\"dragon", "\"dragon");

        Assert.NotNull(found.Failed);
        Assert.Equal([(dragon, 0.0, 0.0)], found.Candidates.Select(c => (c.Id, c.Words, c.Trigram)));
    }

    [Fact]
    public void A_term_holds_word_characters_only_and_goes_into_the_query_quoted()
    {
        var terms = MemorySearch.Terms("NEAR(\"dragon\"* -cave) text:gold ^OR AND", "en");

        // "NEAR" and "AND" are English stop words, nothing more; the longest first.
        Assert.Equal(["dragon", "cave", "text", "gold"], terms);
        Assert.Equal("\"drago\"* OR \"cave\"* OR \"text\"* OR \"gold\"*", MemorySearch.WordQuery(terms));
        Assert.Equal("\"drago\" OR \"cave\" OR \"text\" OR \"gold\"", MemorySearch.TrigramQuery(terms));
        Assert.Equal("\"a\"\"b\"", MemorySearch.Quoted("a\"b"));
        Assert.Null(MemorySearch.WordQuery([]));
        Assert.Null(MemorySearch.TrigramQuery(MemorySearch.Terms("\"*-() :^ a b", "en")));
    }

    [Fact]
    public void Stop_words_and_short_words_are_dropped_each_term_counts_once_and_the_query_is_capped()
    {
        // The longest first, then in the order they appear.
        Assert.Equal(["lighthouse", "keeper", "Mira", "asks"],
            MemorySearch.Terms("Mira asks the keeper and the KEEPER about it, at the lighthouse. mira", "en"));
        Assert.Equal(["Brücke", "fragt", "Wache", "Jörg", "Wirt"], MemorySearch.Terms("Jörg fragt den Wirt und die Wache nach der Brücke.", "de"));
        // At most MaxTerms terms, the first ones; a "word" longer than MaxTermLength is none.
        var many = string.Join(" ", Enumerable.Range(0, 100).Select(n => $"word{n:000}"));
        Assert.Equal(Enumerable.Range(0, MemorySearch.MaxTerms).Select(n => $"word{n:000}"), MemorySearch.Terms(many, "en"));
        Assert.Empty(MemorySearch.Terms(new string('x', MemorySearch.MaxTermLength + 1), "en"));
        Assert.Equal([new string('x', MemorySearch.MaxTermLength)], MemorySearch.Terms(new string('x', MemorySearch.MaxTermLength), "en"));
        // Only the first MaxQueryLength code points are read.
        var late = string.Concat(Enumerable.Repeat(". ", MemorySearch.MaxQueryLength / 2)) + "dragon";
        Assert.Empty(MemorySearch.Terms(late, "en"));
        Assert.Equal(["dragon"], MemorySearch.Terms(late[6..], "en"));
        // Nor do the words of the player characters' names count: they are in every round.
        Assert.Equal(["asks", "Hesk"], MemorySearch.Terms("Mira asks Hesk. Stone!", "en", ["Mira Stone"]));
    }

    [Fact]
    public async Task The_query_reads_the_actions_as_the_dm_reads_them_the_newest_dm_turn_and_then_the_current_scene()
    {
        var turn = new Turns.TurnInput(new Turns.OpeningInput("en", "T", "", "", "", "", "", Adventures.DeathMode.Heroic, []), "", 5,
            [new Turns.PastRound(3, [], "OLDER-TURN"), new Turns.PastRound(4, [], "NEWEST-TURN")],
            [
                new Turns.RevealedAction(1, "Mira", false, "FULL-TEXT") { CondensedText = "CONDENSED-TEXT" },
                new Turns.RevealedAction(2, "Kael", false, "KAEL-TEXT"),
                new Turns.RevealedAction(3, "Vin", true, "HOLDING-BACK"),
            ], 8192, 2048);

        var adventure = _db.Adventure("en", rounds: 5);
        _db.Memory(adventure, new Row(4, "SCENE-TEXT", "round_summary"));
        var asked = new AskedRetrieval();
        await Turns.TurnRunner.WithMemoryAsync(new DmMemoryReader(_db.Db, new CardIndex(_db.Db), asked), adventure, turn, Turns.TurnRunner.Actions(turn), default);
        var query = asked.Query ?? throw new InvalidOperationException("Nothing was retrieved.");
        Assert.Equal(["CONDENSED-TEXT", "KAEL-TEXT"], query.Actions);
        Assert.Equal(["NEWEST-TURN", "SCENE-TEXT"], query.Background);
        Assert.Equal(["CONDENSED-TEXT", "KAEL-TEXT", "NEWEST-TURN", "SCENE-TEXT"], query.Sources);
        // The current scene: the open chapter's summaries (#21: the rounds after the newest closed chapter), before the round being written.
        RoundSummary[] summaries = [new(1, "S1"), new(2, "S2"), new(3, "S3"), new(4, "S4"), new(5, "S5")];
        Assert.Equal("S3\nS4", DmMemoryReader.SceneText(summaries, [new ChapterText(1, 0, 0, ""), new ChapterText(2, 1, 2, "C2")], 5));
        Assert.Equal("S1\nS2\nS3\nS4", DmMemoryReader.SceneText(summaries, [], 5));
    }

    [Fact]
    public void Terms_are_taken_round_robin_so_every_players_action_the_newest_dm_turn_and_the_scene_count()
    {
        string[] sources =
        [
            "Ich schleiche durch den langen dunklen Korridor auf meine Zehenspitzen, halte meine Fackel tief und lausche an jeder Tür, ob dahinter "
                + "Stimmen, Schritte, Gelächter oder das Klirren von Rüstungen zu hören sind, bevor ich vorsichtig weitergehe und die Wandteppiche, "
                + "Gemälde und Leuchter betrachte, um verborgene Hebel, Fallen oder Geheimgänge zu finden.",
            "Bertram fragt den Wirt nach der Drachenhöhle und dem verschwundenen Amulett.",
            "Der Wirt wischt den Tresen ab und murmelt etwas über Schmuggler am Hafen.",
            "In Runde 7 entkamen die Gefährten den Wachen der Zitadelle.",
        ];

        var terms = MemorySearch.Terms(sources, "de");

        Assert.Equal(MemorySearch.MaxTerms, terms.Count);
        // Each source's longest words first, a round of each before the next: the second player's cave and amulet, the DM turn's smugglers and the
        // scene's citadel are searched for, not only the first action's.
        Assert.Equal(["Zehenspitzen", "verschwundenen", "Schmuggler", "Gefährten"], terms.Take(4));
        Assert.Contains("Drachenhöhle", terms);
        Assert.Contains("Amulett", terms);
        Assert.Contains("Zitadelle", terms);
        // A word several sources hold counts once; the player characters' names never.
        Assert.Equal(["betritt", "TAVERNE", "Hafen"], MemorySearch.Terms(["Jörg betritt die Taverne", "die TAVERNE am Hafen"], "de", ["Jörg"]));
    }

    [Theory]
    [InlineData("en", "was were has have had are will would about over when where just very back")]
    [InlineData("de", "auf durch meine ist war hat sind wird nach bei wie als auch noch nur schon wenn dass für über vor kein")]
    [InlineData("de", "gehe gehen komme kommen gebe geben mache machen sehe sehen nehme nehmen lasse lassen")]
    public void Function_words_of_running_text_are_no_terms(string language, string text)
    {
        Assert.Empty(MemorySearch.Terms(text, language));
        Assert.All(text.Split(' '), w => Assert.True(MemorySearch.StopWord(w.ToUpperInvariant(), language), w));
        // Words that may name a thing stay searchable, unlike in #18's list for card names.
        Assert.Equal(["alte", "Mann"], MemorySearch.Terms("Der alte Mann", "de"));
    }

    [Fact]
    public void Stems_take_off_inflected_endings()
    {
        Assert.Equal("drago", MemorySearch.Stem("dragons"));
        Assert.Equal("drago", MemorySearch.Stem("dragon"));
        Assert.Equal("Schwert", MemorySearch.Stem("Schwertes"));
        Assert.Equal("Höhl", MemorySearch.Stem("Höhle"));
        Assert.Equal("Ork", MemorySearch.Stem("Ork"));
        Assert.Equal("Burg", MemorySearch.Stem("Burg"));
    }

    private static MemoryCandidate Candidate(long id, int round = 10, int importance = 5, double words = 0, double trigram = 0, bool shares = false,
        double? cosine = null) => new(id, round, "fact", importance, "public", words, trigram, shares, cosine);

    [Fact]
    public async Task A_memory_s_own_embedding_failure_waits_twice_as_long_each_time_at_most_1024_times_the_retry_delay_and_a_save_makes_it_moot()
    {
        var adventure = _db.Adventure("en", rounds: 1);
        _db.Memories(adventure, [new Row(0, "A text the server refuses.")]);
        _db.Execute("INSERT INTO providers (id, name, base_url, narration_model, embedding_model, embedding_dimension, embedding_prefix, created_at) "
            + "VALUES (1, 'fake', 'http://127.0.0.1:1/v1', 'fake-7b', 'nomic-embed-text-v1.5', 768, 'none', 'x')");
        _db.Execute($"UPDATE adventures SET provider_id = 1 WHERE id = {adventure}");
        var memory = (long)_db.Scalar("SELECT id FROM memories")!;
        var store = new MemoryVectorStore(_db.Db);
        var key = new VectorKey(1, "nomic-embed-text-v1.5", 768, "none");
        var now = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var waits = new List<double>();
        for (var i = 0; i < 13; i++)
        {
            await store.FailedAsync(memory, key, version: 0, "http_error", now, TimeSpan.FromMinutes(5));
            var next = DateTimeOffset.Parse((string)_db.Scalar("SELECT next_try_at FROM memory_vector_failures")!, System.Globalization.CultureInfo.InvariantCulture);
            waits.Add((next - now).TotalMinutes);
        }

        Assert.Equal([5.0, 10, 20, 40, 80, 160, 320, 640, 1280, 2560, 5120, 5120, 5120], waits);
        Assert.Equal(13L, _db.Scalar("SELECT attempts FROM memory_vector_failures"));
        // A save of the provider (its version moves on) records no failure of a call made before it, and the next failure starts afresh.
        _db.Execute("UPDATE providers SET embedding_version = 1");
        await store.FailedAsync(memory, key, version: 0, "http_error", now, TimeSpan.FromMinutes(5));
        Assert.Equal(13L, _db.Scalar("SELECT attempts FROM memory_vector_failures"));
        await store.FailedAsync(memory, key, version: 1, "http_error", now, TimeSpan.FromMinutes(5));
        Assert.Equal("1 1", (string)_db.Scalar("SELECT attempts || ' ' || version FROM memory_vector_failures")!);
        Assert.Null(await store.NextBatchAsync([], 16, now));
        Assert.NotNull(await store.NextBatchAsync([], 16, now + TimeSpan.FromMinutes(6)));
    }

    [Fact]
    public void Each_part_of_the_score_adds_its_weight()
    {
        const int Round = 30;
        var plain = Candidate(1, round: Round - 1, importance: 1);
        var baseline = MemoryScoring.Score(plain, Round, 0);

        Assert.Equal(MemoryScoring.RelevanceWeight, MemoryScoring.Score(plain, Round, 1) - baseline, 9);
        Assert.Equal(MemoryScoring.EntityWeight, MemoryScoring.Score(plain with { SharesEntity = true }, Round, 0) - baseline, 9);
        Assert.Equal(MemoryScoring.ImportanceWeight * 0.9, MemoryScoring.Score(plain with { Importance = 10 }, Round, 0) - baseline, 9);
        // Recency halves every RecencyHalfLife rounds.
        Assert.Equal(MemoryScoring.RecencyWeight, MemoryScoring.Score(plain with { Round = Round }, Round, 0) - ImportanceWeightOf(1), 9);
        Assert.Equal(MemoryScoring.RecencyWeight / 2, MemoryScoring.Score(plain with { Round = Round - (int)MemoryScoring.RecencyHalfLife }, Round, 0)
            - ImportanceWeightOf(1), 9);
        // The embeddings' similarity (#24) adds its own weight, for a memory with a vector.
        Assert.Equal(MemoryScoring.SimilarityWeight, MemoryScoring.Score(plain with { Cosine = 0.7 }, Round, 0, 1) - baseline, 9);
        Assert.Equal(baseline, MemoryScoring.Score(plain with { Cosine = 0.7 }, Round, 0, 0));
        // The weights as ADR-0026 and ADR-0029 give them.
        Assert.Equal((0.5, 20.0, 1.0, 1.5, 1.0, 0.5, 1.0), (MemoryScoring.RecencyWeight, MemoryScoring.RecencyHalfLife, MemoryScoring.ImportanceWeight,
            MemoryScoring.RelevanceWeight, MemoryScoring.EntityWeight, MemoryScoring.TrigramShare, MemoryScoring.RelevanceFloor));
        Assert.Equal((1.0, 0.1), (MemoryScoring.SimilarityWeight, MemoryScoring.SimilaritySpreadFloor));
    }

    private static double ImportanceWeightOf(int importance) => MemoryScoring.ImportanceWeight * importance / 10;

    [Fact]
    public void Relevance_is_each_searchs_score_against_its_best_match_and_a_trigram_only_match_counts_half()
    {
        Assert.Equal(1, MemoryScoring.Relevance(Candidate(1, words: 4), 4, 9));
        Assert.Equal(0.5, MemoryScoring.Relevance(Candidate(1, words: 2), 4, 9));
        Assert.Equal(MemoryScoring.TrigramShare, MemoryScoring.Relevance(Candidate(1, trigram: 9), 4, 9));
        Assert.Equal(MemoryScoring.TrigramShare / 3, MemoryScoring.Relevance(Candidate(1, trigram: 3), 4, 9), 9);
        // A word match is also a trigram match: the larger counts, never both.
        Assert.Equal(1, MemoryScoring.Relevance(Candidate(1, words: 4, trigram: 9), 4, 9));
        Assert.Equal(0, MemoryScoring.Relevance(Candidate(1), 0, 0));
        // An embedding's cosine (#24) is no part of the full-text relevance: it adds its own weight (ADR-0029).
        Assert.Equal(0.5, MemoryScoring.Relevance(Candidate(1, words: 2, cosine: 0.9), 4, 9));
        // A lone weak match (a word most memories hold) is measured against the floor, not counted as a full match.
        Assert.Equal(0.01, MemoryScoring.Relevance(Candidate(1, words: 0.01), 0.01, 0), 9);
        Assert.Equal(MemoryScoring.TrigramShare * 0.2, MemoryScoring.Relevance(Candidate(1, trigram: 0.2), 0, 0.2), 9);
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, importance: 2, words: 0.01), Candidate(2, importance: 3)], 11).Select(r => r.Memory.Id));
    }

    [Fact]
    public void The_weights_decide_the_order_relevance_first_then_entity_overlap_importance_and_recency()
    {
        const int Round = 50;
        var ranked = MemoryScoring.Rank(
        [
            Candidate(1, round: 49, importance: 10),                     // recent and important, nothing else: 0.48 + 1.0
            Candidate(2, round: 10, importance: 3, words: 8),            // the best match, old and minor: 0.13 + 0.3 + 1.5
            Candidate(3, round: 40, importance: 1, shares: true),        // shares an entity: 0.35 + 0.1 + 1.0
            Candidate(4, round: 49, importance: 1),                      // only recent: 0.48 + 0.1
            Candidate(5, round: 0, importance: 1),                       // nothing: 0.09 + 0.1
            Candidate(6, round: 10, importance: 3, trigram: 9),          // a compound part only: 0.13 + 0.3 + 0.75
        ], Round);

        Assert.Equal([2, 1, 3, 6, 4, 5], ranked.Select(r => r.Memory.Id));
        // A full match outranks the greatest difference in importance with the same age; sharing an entity outranks one of 9 importance points.
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, importance: 10), Candidate(2, importance: 1, words: 1)], Round).Select(r => r.Memory.Id));
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, importance: 10), Candidate(2, importance: 1, shares: true)], Round).Select(r => r.Memory.Id));
        // A strong match from long ago outranks an irrelevant memory of this round, equally important.
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, round: Round - 1), Candidate(2, round: 0, words: 1)], Round).Select(r => r.Memory.Id));
        // Otherwise the newer of two equal memories comes first, and ties go to the lower id.
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, round: 20), Candidate(2, round: 21)], Round).Select(r => r.Memory.Id));
        Assert.Equal([3, 7, 9], MemoryScoring.Rank([Candidate(9), Candidate(3), Candidate(7)], Round).Select(r => r.Memory.Id));
    }

    [Fact]
    public void The_embeddings_similarity_is_each_cosine_against_the_best_and_the_mean_of_the_memories_with_a_vector()
    {
        const int Round = 50;
        // Cosines as an embedding model gives them: unrelated memories about 0.45, the one the turn is about 0.70.
        List<MemoryCandidate> memories = [Candidate(1, cosine: 0.70), Candidate(2, cosine: 0.45), Candidate(3, cosine: 0.44), Candidate(4, cosine: 0.46),
            Candidate(5, cosine: 0.60), Candidate(6)];
        var ranked = MemoryScoring.Rank(memories, Round).ToDictionary(r => r.Memory.Id);
        var mean = (0.70 + 0.45 + 0.44 + 0.46 + 0.60) / 5;

        // The best scores 1, the mean and below 0, the rest in between; a memory without a vector gets nothing.
        Assert.Equal(1, ranked[1].Similarity, 9);
        Assert.Equal((0.60 - mean) / (0.70 - mean), ranked[5].Similarity, 9);
        Assert.Equal([0.0, 0.0, 0.0, 0.0], [ranked[2].Similarity, ranked[3].Similarity, ranked[4].Similarity, ranked[6].Similarity]);
        Assert.Equal(MemoryScoring.SimilarityWeight, ranked[1].Score - ranked[6].Score, 9);
        Assert.Equal(ranked[6].Score, ranked[2].Score, 9);
        // Memories all much alike are measured against the spread floor: the best only 0.02 above the mean scores a fifth.
        var alike = MemoryScoring.Rank([Candidate(1, cosine: 0.52), Candidate(2, cosine: 0.48)], Round).ToDictionary(r => r.Memory.Id);
        Assert.Equal(0.02 / MemoryScoring.SimilaritySpreadFloor, alike[1].Similarity, 9);
        // A lone vector has nothing to be told apart from.
        Assert.Equal(0, MemoryScoring.Rank([Candidate(1, cosine: 0.9)], Round)[0].Similarity);
    }

    [Fact]
    public void The_embeddings_similarity_lifts_the_memory_most_like_the_turn_past_importance_but_not_past_a_full_match_of_words()
    {
        const int Round = 50;
        // An old fact of importance 2 that only the vectors find, against one of importance 9: the similarity's 1.0 outweighs 0.7 points.
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, importance: 9, cosine: 0.45), Candidate(2, importance: 2, cosine: 0.75),
            Candidate(3, importance: 1, cosine: 0.44)], Round).Take(2).Select(r => r.Memory.Id));
        // A full match of words (1.5) still outranks the best similarity (1.0) at the same importance: full-text search stays primary.
        Assert.Equal([1, 2], MemoryScoring.Rank([Candidate(1, words: 5, cosine: 0.45), Candidate(2, cosine: 0.75), Candidate(3, cosine: 0.44)],
            Round).Take(2).Select(r => r.Memory.Id));
        // Without any vector the order and the scores are the full-text ones, bit for bit.
        List<MemoryCandidate> plain = [Candidate(1, importance: 9), Candidate(2, importance: 2, words: 0.3), Candidate(3, round: 49, shares: true)];
        Assert.Equal(plain.Select(c => MemoryScoring.Score(c, Round, MemoryScoring.Relevance(c, 0.3, 0))).OrderDescending(),
            MemoryScoring.Rank(plain, Round).Select(r => r.Score));
    }

    [Fact]
    public void An_old_fact_of_importance_10_outranks_recent_trivial_ones_but_not_recent_ones_of_some_weight()
    {
        // Round 120: a secret of importance 10 from round 10, no match, no shared entity, against the last ten rounds' facts of importance 3.
        const int Round = 120;
        List<MemoryCandidate> recent = [.. Enumerable.Range(0, 18).Select(n => Candidate(100 + n, round: Round - 1 - (n % 10), importance: 3))];
        var ranked = MemoryScoring.Rank([Candidate(1, round: 10, importance: 10), .. recent], Round);
        Assert.Equal(1, ranked[0].Memory.Id);
        // Recency counts half of importance: a fact of importance 6 from the round before still comes first, one of importance 5 does not.
        Assert.Equal([2, 1], MemoryScoring.Rank([Candidate(1, round: 10, importance: 10), Candidate(2, round: Round - 1, importance: 6)], Round)
            .Select(r => r.Memory.Id));
        Assert.Equal([1, 2], MemoryScoring.Rank([Candidate(1, round: 10, importance: 10), Candidate(2, round: Round - 1, importance: 5)], Round)
            .Select(r => r.Memory.Id));
    }

    [Fact]
    public void A_memory_shares_an_entity_with_the_scene_through_a_triggered_card_or_a_mentioned_name_but_never_a_player_characters()
    {
        EntityCard[] cards = [Card(10, "Vael", "the drowned king"), Card(11, "Grey Tower"), Card(12, "Silver Key")];
        IReadOnlyList<string> players = ["Mira Stone"];
        (long, string)[] entities =
        [
            (1, "Vael"), (2, "THE DROWNED KING"), (3, "Grey Tower"), (4, "Old Hesk"), (5, "Mira"), (6, "Mira Stone"), (7, "Silver Key"), (8, "Will"),
            (9, "old hesk"),
        ];
        var matcher = new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players))));

        var sharing = MemoryScoring.SharingEntity(entities, cards, matcher, players,
            "Mira Stone asks Old Hesk about Vael. Will she go? The grey tower is far.");

        // Vael is mentioned by name: its card's alias links memory 2 too; the tower by its name (any case); Hesk has no card but is named. Mira is a
        // player character; the key is not mentioned; "Will" is a common word.
        Assert.Equal([1, 2, 3, 4, 9], sharing.Order());
    }

    [Fact]
    public async Task The_store_offers_this_adventures_memories_from_earlier_rounds_dm_only_ones_included()
    {
        var adventure = _db.Adventure("en", rounds: 6);
        var other = _db.Adventure("en", rounds: 6);
        var secret = _db.Memory(adventure, new Row(2, "Vael is the drowned king's killer.", Visibility: "dm_only", Importance: 9));
        var summary = _db.Memory(adventure, new Row(3, "The party reached the tower.", Kind: "round_summary"));
        _db.Memory(adventure, new Row(5, "Vael appears in round five."));
        _db.Memory(other, new Row(1, "Vael of another adventure."));

        var memories = await Retrieval().RetrieveAsync(Query(adventure, 5, "Mira asks about Vael."));

        Assert.Equal([secret, summary], memories.Select(m => m.Id));
        Assert.Equal(new RetrievedMemory(secret, 2, "fact", "Vael is the drowned king's killer.", 9, "dm_only"), memories[0]);
        Assert.Empty(await Retrieval().RetrieveAsync(Query(_db.Adventure("en", rounds: 1), 1, "Vael")));
    }

    [Fact]
    public async Task Retrieval_ranks_by_the_whole_score_and_offers_at_most_its_limit_the_same_for_the_same_state()
    {
        var adventure = _db.Adventure("en", rounds: 40);
        var rows = Enumerable.Range(0, FtsMemoryRetrieval.DefaultLimit + 50).Select(n => new Row(n % 40, $"Filler memory number {n} about nothing.", Importance: 1 + (n % 3)))
            .ToList();
        _db.Memories(adventure, rows);
        var match = _db.Memory(adventure, new Row(1, "The lighthouse keeper hides a map.", Importance: 2));
        var entity = _db.Memory(adventure, new Row(30, "Something happened to someone.", Importance: 2, Entities: ["Grey Tower"]));
        var important = _db.Memory(adventure, new Row(39, "A great omen.", Importance: 8));
        EntityCard[] cards = [Card(1, "Grey Tower")];

        Task<IReadOnlyList<RetrievedMemory>> Retrieve() => Retrieval().RetrieveAsync(Query(adventure, 40, "Mira asks the keeper. The Grey Tower looms.", cards: cards));
        var first = await Retrieve();

        Assert.Equal(FtsMemoryRetrieval.DefaultLimit, first.Count);
        Assert.Equal([match, entity, important], first.Take(3).Select(m => m.Id));
        Assert.Equal(first, await Retrieve());
        Assert.Equal(7, (await Retrieval().RetrieveAsync(Query(adventure, 40, "keeper") with { Limit = 7 })).Count);
        // The limit a turn asks for follows its memories section: as many as it could hold of short lines.
        Assert.Equal((50, 150, 825, 2000), (FtsMemoryRetrieval.LimitFor(1572), FtsMemoryRetrieval.LimitFor(6000), FtsMemoryRetrieval.LimitFor(33_000),
            FtsMemoryRetrieval.LimitFor(1_000_000)));
    }

    [Fact]
    public async Task Round_summaries_the_prompt_shows_anyway_are_neither_offered_nor_ranked_against()
    {
        var adventure = _db.Adventure("en", rounds: 10);
        _db.Memories(adventure, Enumerable.Range(0, 30).Select(n => new Row(n % 10, $"Filler {n} of the voyage.", Importance: 1)));
        // The newest round's summary matches the turn word for word; an old fact matches it too, less well.
        var newest = _db.Memory(adventure, new Row(9, "The lighthouse keeper rang the lighthouse bell at the lighthouse.", Kind: "round_summary", Importance: 3));
        var old = _db.Memory(adventure, new Row(1, "Long ago a sailor drowned near the old rocks where a lighthouse now stands and gulls gather in winter.",
            Importance: 1));
        var other = _db.Memory(adventure, new Row(8, "The crew mended the sails.", Importance: 6));
        const string Turn = "The lighthouse keeper rang the lighthouse bell.";

        var all = await Retrieval().RetrieveAsync(Query(adventure, 10, Turn));
        var shown = await Retrieval().RetrieveAsync(Query(adventure, 10, Turn, shownFrom: 5));

        // Ranked against the summary, the old fact's match is weak; without it, it is the best match there is.
        Assert.Equal([newest, other, old], all.Take(3).Select(m => m.Id));
        Assert.DoesNotContain(shown, m => m.Kind == "round_summary" && m.Round >= 5);
        Assert.Equal([old, other], shown.Take(2).Select(m => m.Id));
    }

    [Fact]
    public async Task An_adventures_ranking_depends_on_its_own_memories_only()
    {
        var adventure = _db.Adventure("en", rounds: 3);
        var other = _db.Adventure("en", rounds: 3);
        _db.Memories(adventure, Enumerable.Range(0, 10).Select(n => new Row(2, $"Filler {n} of the road.", Importance: 1)));
        var wolf = _db.Memory(adventure, new Row(1, "A wolf watches from the hill.", Importance: 3));
        var lantern = _db.Memory(adventure, new Row(1, "The lantern hangs at the gate.", Importance: 3));
        var before = await Retrieval().RetrieveAsync(Query(adventure, 3, "the wolf and the lantern"));

        // The other adventure writes about wolves at length: in a table of all adventures, "wolf" would become common and lose its weight.
        _db.Memories(other, Enumerable.Range(0, 200).Select(n => new Row(1, $"Wolf {n} howls.")));
        await Retrieval().RetrieveAsync(Query(other, 3, "wolf"));
        var after = await Retrieval().RetrieveAsync(Query(adventure, 3, "the wolf and the lantern"));

        Assert.Equal([wolf, lantern], before.Take(2).Select(m => m.Id).Order());
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task The_index_follows_every_memory_added_and_dropped_by_a_rebuild_or_with_its_adventure()
    {
        var adventure = _db.Adventure("en", rounds: 4);
        var other = _db.Adventure("en", rounds: 2);
        _db.Memories(adventure, Enumerable.Range(0, 4).Select(n => new Row(n, $"The dragon stirs in round {n}.")));
        var kept = _db.Memory(other, new Row(1, "The other dragon sleeps."));
        Assert.Equal(0, _db.Count("SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'memory_words_%'"));

        void AssertInStep(long id)
        {
            foreach (var table in new[] { MemoryIndex.WordsTable(id), MemoryIndex.TrigramsTable(id) })
            {
                Assert.Equal(_db.Count($"SELECT COUNT(*) FROM memories WHERE adventure_id = {id}"), _db.Count($"SELECT COUNT(*) FROM {table}"));
                Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM {table} f WHERE NOT EXISTS (SELECT 1 FROM memories m WHERE m.id = f.rowid AND m.adventure_id = {id})"));
                Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM {table} f JOIN memories m ON m.id = f.rowid WHERE f.text IS NOT m.text"));
                _db.Execute($"INSERT INTO {table} ({table}) VALUES ('integrity-check')");
            }
            Assert.Equal(_db.Count($"SELECT version FROM memory_versions WHERE adventure_id = {id}"),
                _db.Count($"SELECT version FROM memory_indexes WHERE adventure_id = {id}"));
        }
        // The first retrieval indexes the adventure (only it).
        Assert.Equal(4, (await FoundAsync(adventure, "dragon")).Count);
        AssertInStep(adventure);
        Assert.Equal(1, _db.Count("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name LIKE 'memory_words_%' AND sql LIKE 'CREATE VIRTUAL%'"));

        // A rebuild from round 2 drops the archived rounds from there, and their memories go by cascade: the next search drops them from the index.
        _db.Execute($"PRAGMA foreign_keys = ON; DELETE FROM round_archives WHERE adventure_id = {adventure} AND round >= 2");
        Assert.Equal(2, (await FoundAsync(adventure, "dragon")).Count);
        AssertInStep(adventure);
        // The rounds archived again: new memories, indexed.
        _db.Execute($"""
            INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, archived_at)
            SELECT id, adventure_id, number, final_dm_turn_id, 0, '2026-12-01T00:00:00Z' FROM rounds WHERE adventure_id = {adventure} AND number >= 2
            """);
        var rebuilt = _db.Memory(adventure, new Row(3, "The wyvern stirs anew."));
        Assert.Equal([rebuilt], await FoundAsync(adventure, "wyvern"));
        AssertInStep(adventure);
        // A table lost (a restore without it) is made again in full.
        _db.Execute($"DROP TABLE {MemoryIndex.TrigramsTable(adventure)}");
        Assert.Equal(3, (await FoundAsync(adventure, "stirs")).Count);
        AssertInStep(adventure);
        // Deleting an adventure deletes its memories, and its index tables go with it: no one else's.
        Assert.Equal([kept], await FoundAsync(other, "dragon"));
        _db.Execute($"PRAGMA foreign_keys = ON; DELETE FROM adventures WHERE id = {adventure}");
        Assert.Equal(2, await MemoryIndex.DropUnusedAsync(_db.Db));
        Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM sqlite_master WHERE name LIKE 'memory\\_%\\_{adventure}%' ESCAPE '\\'"));
        AssertInStep(other);
        Assert.Equal([kept], await FoundAsync(other, "dragon"));
        Assert.Equal(0, await MemoryIndex.DropUnusedAsync(_db.Db));
    }

    [Fact]
    public async Task Catching_up_only_adds_new_memories_until_one_is_dropped_then_reconciles_in_full()
    {
        var adventure = _db.Adventure("en", rounds: 3);
        var first = _db.Memory(adventure, new Row(0, "The dragon sleeps."));
        await MemoryIndex.SyncAsync(_db.Db, adventure);
        var words = MemoryIndex.WordsTable(adventure);
        // A row lost from the index by hand, which only a full reconcile would notice.
        _db.Execute($"DELETE FROM {words} WHERE rowid = {first}");

        var second = _db.Memory(adventure, new Row(1, "The dragon wakes."));
        await MemoryIndex.SyncAsync(_db.Db, adventure);
        // New memories only: the one after the newest indexed is added, the lost row stays lost.
        Assert.Equal([second], Ids($"SELECT rowid FROM {words}"));
        Assert.Equal(second, _db.Count($"SELECT max_id FROM memory_indexes WHERE adventure_id = {adventure}"));

        // A memory dropped (a rebuild) makes the next catch-up reconcile the tables with the memories in full.
        var third = _db.Memory(adventure, new Row(2, "The dragon flies."));
        _db.Execute($"PRAGMA foreign_keys = ON; DELETE FROM memories WHERE id = {second}");
        await MemoryIndex.SyncAsync(_db.Db, adventure);
        Assert.Equal([first, third], Ids($"SELECT rowid FROM {words}"));
        Assert.Equal([first, third], Ids($"SELECT rowid FROM {MemoryIndex.TrigramsTable(adventure)}"));
        Assert.Equal((1L, third), (_db.Count($"SELECT deletions FROM memory_indexes WHERE adventure_id = {adventure}"),
            _db.Count($"SELECT max_id FROM memory_indexes WHERE adventure_id = {adventure}")));
    }

    private List<long> Ids(string sql)
    {
        using var connection = _db.Db.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql + " ORDER BY 1";
        using var reader = command.ExecuteReader();
        var ids = new List<long>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt64(0));
        }
        return ids;
    }

    [Fact]
    public async Task A_failed_catch_up_searches_the_index_as_it_stands_and_never_fails_the_retrieval()
    {
        var adventure = _db.Adventure("en", rounds: 3);
        var indexed = _db.Memory(adventure, new Row(0, "The lighthouse keeper hides a map.", Importance: 2));
        Assert.Equal([indexed], await FoundAsync(adventure, "lighthouse"));
        // From now on every catch-up fails as a full disk or a busy database would.
        _db.Execute("CREATE TRIGGER memory_indexes_fail BEFORE UPDATE ON memory_indexes BEGIN SELECT RAISE(ABORT, 'no room'); END; "
            + "CREATE TRIGGER memory_indexes_fail_insert BEFORE INSERT ON memory_indexes BEGIN SELECT RAISE(ABORT, 'no room'); END;");
        var later = _db.Memory(adventure, new Row(1, "Another lighthouse burns.", Importance: 9));

        var terms = MemorySearch.Terms("lighthouse", "en");
        var found = await FtsMemoryRetrieval.SearchAsync(_db.Db, adventure, 3, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms));
        var offered = await Retrieval().RetrieveAsync(Query(adventure, 3, "lighthouse"));

        // The index as it stood: the old memory is found, the new one not yet, and both are offered.
        Assert.NotNull(found.Failed);
        Assert.Equal([indexed], found.Candidates.Where(c => c.Words > 0).Select(c => c.Id));
        Assert.Equal([indexed, later], offered.Select(m => m.Id).Order());
        // An adventure whose index was never made is searched not at all, and its memories are still offered.
        var fresh = _db.Adventure("en", rounds: 1);
        var unindexed = _db.Memory(fresh, new Row(0, "The lighthouse stands."));
        Assert.Equal([unindexed], (await Retrieval().RetrieveAsync(Query(fresh, 1, "lighthouse"))).Select(m => m.Id));
    }

    [Fact]
    public async Task A_finished_adventures_index_goes_until_something_retrieves_again_and_only_the_servers_own_tables_are_touched()
    {
        var adventure = _db.Adventure("en", rounds: 2);
        var memory = _db.Memory(adventure, new Row(0, "The dragon sleeps."));
        Assert.Equal([memory], await FoundAsync(adventure, "dragon"));
        // A virtual table of the same prefix that the server never named so (a leading zero) is not the server's.
        _db.Execute("CREATE VIRTUAL TABLE memory_words_0099 USING fts5(text)");

        _db.Execute($"UPDATE adventures SET state = 'finished' WHERE id = {adventure}");
        Assert.Equal(2, await MemoryIndex.DropUnusedAsync(_db.Db));

        Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM sqlite_master WHERE name IN ('{MemoryIndex.WordsTable(adventure)}', '{MemoryIndex.TrigramsTable(adventure)}')"));
        Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM memory_indexes WHERE adventure_id = {adventure}"));
        Assert.Equal(1, _db.Count("SELECT COUNT(*) FROM sqlite_master WHERE name = 'memory_words_0099'"));
        // A retrieval builds it again.
        Assert.Equal([memory], await FoundAsync(adventure, "dragon"));
        Assert.Equal(2, await MemoryIndex.DropUnusedAsync(_db.Db));
        Assert.Equal(0, await MemoryIndex.DropUnusedAsync(_db.Db));
    }
}

/// <summary>Runs alone, after the parallel tests, so the timings measure the retrieval rather than the rest of the suite.</summary>
[CollectionDefinition(nameof(MemoryRetrievalSpeedTests), DisableParallelization = true)]
public sealed class MemoryRetrievalSpeedCollection;

/// <summary>
/// The memory retrieval's speed (#20, ADR-0026): the store query and the scoring on an adventure with 5,000 memories, next to another as large,
/// stay well under the DM turn's tens of milliseconds for its prompt.
/// </summary>
[Collection(nameof(MemoryRetrievalSpeedTests))]
public sealed class MemoryRetrievalSpeedTests(ITestOutputHelper output) : IDisposable
{
    private readonly MemoryDb _db = new();

    public void Dispose() => _db.Dispose();

    private static EntityCard Card(long id, string name, params string[] aliases) =>
        new(id, 0, "archivist", null, name, "npc", aliases, "", "public", "active", [], []);

    /// <summary>
    /// Memories and a turn's text drawn from a vocabulary as stories use one: German stop words, 50 story words and 2,000 more words, by Zipf's law
    /// (the n-th word as often as 1/n), so a turn's terms match as many memories as in a long adventure. <paramref name="narrow"/>: the 50 story
    /// words only, so every memory matches almost every term, the worst case.
    /// </summary>
    private static Func<int, string> Vocabulary(Random random, bool narrow)
    {
        string[] stop = ["der", "die", "das", "und", "ein", "eine", "mit", "von", "nicht", "sich", "den", "dem", "aber", "oder", "sie", "ihr", "ihm"];
        string[] story =
        [
            "Drache", "Höhle", "Brücke", "Wirt", "Taverne", "Schwert", "Burg", "König", "Wald", "Fluss", "Schatz", "Karte", "Turm", "Hafen", "Schiff",
            "Sturm", "Nebel", "Wache", "Händler", "Priester", "Tempel", "Ruine", "Grab", "Fluch", "Ring", "Krone", "Dolch", "Pferd", "Wolf", "Bär",
            "kämpft", "flieht", "findet", "verliert", "sucht", "erzählt", "versteckt", "öffnet", "schließt", "verrät", "rettet", "bedroht", "heilt",
            "nördlich", "südlich", "dunkel", "golden", "verflucht", "Drachenhöhle", "Eldmoorbrücke",
        ];
        string[] syllables = ["ka", "re", "mo", "tal", "ber", "sch", "ein", "wol", "gar", "ün", "ost", "lin", "dra", "fen", "hau", "ri", "ma", "tor"];
        var words = narrow
            ? story
            : [.. stop, .. story, .. Enumerable.Range(0, 2000).Select(n => string.Concat(Enumerable.Range(0, 2 + (n % 3)).Select(i => syllables[(n * 7 + i * 13 + n / 5) % syllables.Length])) + n)];
        var weights = words.Select((_, i) => narrow ? 1.0 : 1.0 / (i + 1)).ToArray();
        var total = weights.Sum();
        var cumulative = weights.Select((w, i) => weights.Take(i + 1).Sum() / total).ToArray();
        return count => string.Join(" ", Enumerable.Range(0, count).Select(_ =>
        {
            var at = Array.BinarySearch(cumulative, random.NextDouble());
            return words[Math.Min(words.Length - 1, at < 0 ? ~at : at)];
        }));
    }

    /// <summary>The median of 15 retrievals after one to warm up, in milliseconds.</summary>
    /// <summary>
    /// The median and the fastest of 15 retrievals after one to warm up, in milliseconds. The relative assertions compare the fastest: a runner
    /// busy with something else for a while slows the median of one side only, the fastest of either rarely.
    /// </summary>
    private static async Task<(double Median, double Fastest)> TimesAsync(FtsMemoryRetrieval retrieval, MemoryQuery query)
    {
        await retrieval.RetrieveAsync(query);
        var times = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            await retrieval.RetrieveAsync(query);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return (times[times.Count / 2], times[0]);
    }

    /// <summary>An adventure of 500 rounds with a round summary and nine facts each, 12 to 40 words, up to three entities; indexed.</summary>
    private async Task<long> AdventureAsync(Random random, Func<int, string> text, string[] names)
    {
        const int Rounds = 500;
        var adventure = _db.Adventure("de", rounds: Rounds);
        _db.Memories(adventure, [.. Enumerable.Range(0, Rounds * 10).Select(n => new Row(n / 10, text(random.Next(12, 40)) + ".",
            n % 10 == 0 ? "round_summary" : "fact", random.Next(1, 11), random.Next(5) == 0 ? "dm_only" : "public",
            [.. Enumerable.Range(0, n % 10 == 0 ? 0 : random.Next(0, 4)).Select(_ => names[random.Next(names.Length)])]))]);
        await MemoryIndex.SyncAsync(_db.Db, adventure);
        return adventure;
    }

    /// <summary>
    /// The absolute bound of the speed tests, in milliseconds: generous headroom over what a desktop measures (15–35 ms), because shared CI
    /// runners are several times slower and noisy (one took 51 ms against an earlier bound of 40). It only catches an order-of-magnitude
    /// regression, such as SQLite running the search once per memory (13 s); the relative assertions next to it, which a slow runner slows on
    /// both sides alike, pin the scaling. They run everywhere, CI included.
    /// </summary>
    private const double SlowRunnerBound = 150;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retrieval_over_5000_memories_takes_milliseconds_whatever_else_the_server_holds(bool worstCase)
    {
        var random = new Random(20);
        var text = Vocabulary(random, worstCase);
        var names = Enumerable.Range(0, 120).Select(n => $"Name{n}").ToArray();
        var adventure = await AdventureAsync(random, text, names);
        EntityCard[] cards = [.. Enumerable.Range(0, 80).Select(n => Card(n + 1, names[n], $"Alias{n}"))];
        // Two actions and the newest DM turn: some 2,500 characters.
        IReadOnlyList<string> turn = [text(80) + " Name3 trifft Name7 und Alias12.", text(60), text(250)];
        var query = new MemoryQuery(adventure, 500, "de", [.. turn.Take(2)], [turn[2]], cards, new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, ["Jörg"])))),
            ["Jörg"]);
        var retrieval = new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance);
        Assert.Equal(FtsMemoryRetrieval.DefaultLimit, (await retrieval.RetrieveAsync(query)).Count);
        // The same words with no action searched for by itself (#69): first, so what is left of warming up slows the side the other is measured against.
        var (unasked, unaskedFastest) = await TimesAsync(retrieval, query with { Actions = [], Background = query.Sources });
        var (alone, aloneFastest) = await TimesAsync(retrieval, query);

        // Nine more adventures as large, indexed: ten times the server's memories.
        for (var i = 0; i < 9; i++)
        {
            await AdventureAsync(random, text, names);
        }
        var (crowded, crowdedFastest) = await TimesAsync(retrieval, query);

        var terms = MemorySearch.Terms(turn, "de", ["Jörg"]);
        var found = await FtsMemoryRetrieval.SearchAsync(_db.Db, adventure, 500, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms));
        output.WriteLine($"{(worstCase ? "Worst case" : "Zipf vocabulary")}: 5,000 memories, {terms.Count} terms matching {found.Candidates.Count(c => c.Words > 0)} "
            + $"by word and {found.Candidates.Count(c => c.Trigram > 0)} by trigram: median {alone:F1} ms alone, {crowded:F1} ms among 50,000 memories; "
            + $"{unasked:F1} ms without the actions' own searches (fastest {aloneFastest:F1}, {crowdedFastest:F1} and {unaskedFastest:F1}).");
        // ADR-0026 records some 30 ms on a desktop; the bound leaves room for a slow CI runner. The two actions' own searches cost about half as much
        // again (they run beside the turn's), and ten times the server's memories cost the adventure no more than about the same.
        Assert.True(alone < SlowRunnerBound, $"The retrieval took {alone:F1} ms (median).");
        Assert.True(aloneFastest < (3 * unaskedFastest) + 10,
            $"The retrieval took {unaskedFastest:F1} ms, {aloneFastest:F1} ms with two actions searched for by themselves (fastest; medians {unasked:F1} and {alone:F1} ms).");
        Assert.True(crowdedFastest < (2 * aloneFastest) + 5,
            $"The retrieval took {aloneFastest:F1} ms alone, {crowdedFastest:F1} ms among ten adventures (fastest; medians {alone:F1} and {crowded:F1} ms).");
    }

    /// <summary>The query's similarities by <see cref="MemoryVectorStore"/>, as the embeddings give them once the query is embedded.</summary>
    private sealed class StoredVectors(MemoryVectorStore store, VectorKey key, float[] query) : ISemanticRelevance
    {
        public Task<IReadOnlyDictionary<long, double>> RelevanceAsync(MemoryQuery memoryQuery, CancellationToken ct = default) =>
            store.SimilaritiesAsync(memoryQuery.AdventureId, key, query, ct);
    }

    [Fact]
    public async Task Brute_force_cosine_over_5000_vectors_of_768_dimensions_takes_milliseconds()
    {
        const int Count = 5000;
        const int Dimension = 768;
        var random = new Random(24);
        float[] Unit() => Vectors.Normalized([.. Enumerable.Range(0, Dimension).Select(_ => (float)(random.NextDouble() - 0.5))])!;
        var text = Vocabulary(random, narrow: false);
        var adventure = await AdventureAsync(random, text, ["Name0"]);
        _db.Execute("INSERT INTO providers (id, name, base_url, narration_model, embedding_model, embedding_dimension, embedding_prefix, created_at) "
            + "VALUES (1, 'fake', 'http://127.0.0.1:1/v1', 'fake-7b', 'nomic-embed-text-v1.5', 768, 'nomic', 'x')");
        var key = new VectorKey(1, "nomic-embed-text-v1.5", Dimension, EmbeddingPrefixes.Nomic);
        var store = new MemoryVectorStore(_db.Db);
        var ids = new List<long>();
        using (var connection = _db.Db.Open())
        using (var find = connection.CreateCommand())
        {
            find.CommandText = $"SELECT id FROM memories WHERE adventure_id = {adventure} ORDER BY id";
            using var reader = find.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetInt64(0));
            }
        }
        Assert.Equal(Count, ids.Count);
        await store.SaveAsync(adventure, key, ids.Select(id => (id, Unit())));
        var query = Unit();

        // The cosines alone: in memory, then read from the BLOBs.
        var vectors = Enumerable.Range(0, Count).Select(_ => Unit()).ToList();
        var watch = Stopwatch.StartNew();
        var sum = 0.0;
        for (var round = 0; round < 10; round++)
        {
            sum += vectors.Sum(v => Vectors.Dot(query, v));
        }
        var inMemory = watch.Elapsed.TotalMilliseconds / 10;
        var read = new List<double>();
        IReadOnlyDictionary<long, double> similarities = new Dictionary<long, double>();
        for (var i = 0; i < 16; i++)
        {
            watch.Restart();
            similarities = await store.SimilaritiesAsync(adventure, key, query);
            read.Add(watch.Elapsed.TotalMilliseconds);
        }
        read.Sort();
        var fromBlobs = read[read.Count / 2];
        Assert.Equal(Count, similarities.Count);
        Assert.All(similarities.Values.Take(50), c => Assert.InRange(c, -1.0001, 1.0001));

        // The whole retrieval with the cosine against without it: the cosine runs while the full-text search does.
        var memoryQuery = new MemoryQuery(adventure, 500, "de", [text(80), text(60)], [text(250)]);
        var (plain, plainFastest) = await TimesAsync(new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance), memoryQuery);
        var (withCosine, withCosineFastest) = await TimesAsync(new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance, new StoredVectors(store, key, query)),
            memoryQuery);
        output.WriteLine($"5,000 x 768: {inMemory:F2} ms in memory, {fromBlobs:F1} ms read from the BLOBs (median); retrieval {plain:F1} ms without, "
            + $"{withCosine:F1} ms with the cosine (check {sum:F1}).");
        // As above: an absolute bound with room for a slow CI runner, and the cosine's cost relative to the retrieval without it (about 1.5 to 2
        // times on a desktop, the cosine overlapping the search), which a slow runner slows alike.
        Assert.True(fromBlobs < SlowRunnerBound, $"The cosine over the stored vectors took {fromBlobs:F1} ms (median).");
        Assert.True(withCosineFastest < (3 * plainFastest) + 10,
            $"The retrieval took {plainFastest:F1} ms without the cosine, {withCosineFastest:F1} ms with it (fastest; medians {plain:F1} and {withCosine:F1} ms).");
    }
}
