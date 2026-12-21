using System.Diagnostics;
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
        IReadOnlyList<string>? players = null)
    {
        cards ??= [];
        players ??= [];
        return new MemoryQuery(adventureId, round, language, text, cards, new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))),
            players);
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
        Assert.Equal(1, _db.Count("SELECT COUNT(*) FROM memories_fts WHERE text = 'Jörg kennt die Drachenhöhle.'"));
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

        // "AND" is an English stop word; "NEAR" a word like any other.
        Assert.Equal(["NEAR", "dragon", "cave", "text", "gold"], terms);
        Assert.Equal("\"NEAR\"* OR \"drago\"* OR \"cave\"* OR \"text\"* OR \"gold\"*", MemorySearch.WordQuery(terms));
        Assert.Equal("\"NEAR\" OR \"drago\" OR \"cave\" OR \"text\" OR \"gold\"", MemorySearch.TrigramQuery(terms));
        Assert.Equal("\"a\"\"b\"", MemorySearch.Quoted("a\"b"));
        Assert.Null(MemorySearch.WordQuery([]));
        Assert.Null(MemorySearch.TrigramQuery(MemorySearch.Terms("\"*-() :^ a b", "en")));
    }

    [Fact]
    public void Stop_words_and_short_words_are_dropped_each_term_counts_once_and_the_query_is_capped()
    {
        Assert.Equal(["Mira", "asks", "keeper", "about", "lighthouse"],
            MemorySearch.Terms("Mira asks the keeper and the KEEPER about it, at the lighthouse. mira", "en"));
        Assert.Equal(["Jörg", "fragt", "Wirt", "Wache", "nach", "Brücke"], MemorySearch.Terms("Jörg fragt den Wirt und die Wache nach der Brücke.", "de"));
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
    public void The_query_reads_the_actions_as_the_dm_reads_them_the_newest_dm_turn_and_then_the_current_scene()
    {
        var turn = new Turns.TurnInput(new Turns.OpeningInput("en", "T", "", "", "", "", "", Adventures.DeathMode.Heroic, []), "", 5,
            [new Turns.PastRound(3, [], "OLDER-TURN"), new Turns.PastRound(4, [], "NEWEST-TURN")],
            [
                new Turns.RevealedAction(1, "Mira", false, "FULL-TEXT") { CondensedText = "CONDENSED-TEXT" },
                new Turns.RevealedAction(2, "Kael", false, "KAEL-TEXT"),
                new Turns.RevealedAction(3, "Vin", true, "HOLDING-BACK"),
            ], 8192, 2048);

        Assert.Equal("CONDENSED-TEXT\nKAEL-TEXT\nNEWEST-TURN", Turns.TurnRunner.Query(turn));
        // The current scene: the summaries since the newest round that ended a scene, before the round being written.
        RoundSummary[] summaries = [new(1, "S1"), new(2, "S2"), new(3, "S3"), new(4, "S4"), new(5, "S5")];
        Assert.Equal("S3\nS4", DmMemoryReader.SceneText(summaries, new HashSet<int> { 0, 2, 5 }, 5));
        Assert.Equal("S1\nS2\nS3\nS4", DmMemoryReader.SceneText(summaries, new HashSet<int>(), 5));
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
        double? semantic = null) => new(id, round, "fact", importance, "public", words, trigram, shares, semantic);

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
        // The weights as ADR-0026 gives them.
        Assert.Equal((1.0, 20.0, 1.0, 1.5, 1.0, 0.5), (MemoryScoring.RecencyWeight, MemoryScoring.RecencyHalfLife, MemoryScoring.ImportanceWeight,
            MemoryScoring.RelevanceWeight, MemoryScoring.EntityWeight, MemoryScoring.TrigramShare));
    }

    private static double ImportanceWeightOf(int importance) => MemoryScoring.ImportanceWeight * importance / 10;

    [Fact]
    public void Relevance_is_each_searchs_score_against_its_best_match_a_trigram_only_match_counting_half_and_an_embedding_where_there_is_one()
    {
        Assert.Equal(1, MemoryScoring.Relevance(Candidate(1, words: 4), 4, 9));
        Assert.Equal(0.5, MemoryScoring.Relevance(Candidate(1, words: 2), 4, 9));
        Assert.Equal(MemoryScoring.TrigramShare, MemoryScoring.Relevance(Candidate(1, trigram: 9), 4, 9));
        Assert.Equal(MemoryScoring.TrigramShare / 3, MemoryScoring.Relevance(Candidate(1, trigram: 3), 4, 9), 9);
        // A word match is also a trigram match: the larger counts, never both.
        Assert.Equal(1, MemoryScoring.Relevance(Candidate(1, words: 4, trigram: 9), 4, 9));
        Assert.Equal(0, MemoryScoring.Relevance(Candidate(1), 0, 0));
        // The seam for #24's embeddings: a cosine similarity counts where it beats the full-text relevance.
        Assert.Equal(0.8, MemoryScoring.Relevance(Candidate(1, words: 2, semantic: 0.8), 4, 9));
        Assert.Equal(0.5, MemoryScoring.Relevance(Candidate(1, words: 2, semantic: 0.1), 4, 9));
    }

    [Fact]
    public void The_weights_decide_the_order_relevance_first_then_entity_overlap_importance_and_recency()
    {
        const int Round = 50;
        var ranked = MemoryScoring.Rank(
        [
            Candidate(1, round: 49, importance: 10),                     // recent and important, nothing else: 0.97 + 1.0
            Candidate(2, round: 10, importance: 3, words: 8),            // the best match, old and minor: 0.25 + 0.3 + 1.5
            Candidate(3, round: 40, importance: 1, shares: true),        // shares an entity: 0.71 + 0.1 + 1.0
            Candidate(4, round: 49, importance: 1),                      // only recent: 0.97 + 0.1
            Candidate(5, round: 0, importance: 1),                       // nothing: 0.18 + 0.1
            Candidate(6, round: 10, importance: 3, trigram: 9),          // a compound part only: 0.25 + 0.3 + 0.75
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
        var rows = Enumerable.Range(0, FtsMemoryRetrieval.Limit + 50).Select(n => new Row(n % 40, $"Filler memory number {n} about nothing.", Importance: 1 + (n % 3)))
            .ToList();
        _db.Memories(adventure, rows);
        var match = _db.Memory(adventure, new Row(1, "The lighthouse keeper hides a map.", Importance: 2));
        var entity = _db.Memory(adventure, new Row(30, "Something happened to someone.", Importance: 2, Entities: ["Grey Tower"]));
        var important = _db.Memory(adventure, new Row(39, "A great omen.", Importance: 8));
        EntityCard[] cards = [Card(1, "Grey Tower")];

        Task<IReadOnlyList<RetrievedMemory>> Retrieve() => Retrieval().RetrieveAsync(Query(adventure, 40, "Mira asks the keeper. The Grey Tower looms.", cards: cards));
        var first = await Retrieve();

        Assert.Equal(FtsMemoryRetrieval.Limit, first.Count);
        Assert.Equal([match, entity, important], first.Take(3).Select(m => m.Id));
        Assert.Equal(first, await Retrieve());
    }

    [Fact]
    public async Task The_index_follows_every_memory_added_and_dropped_by_a_rebuild_or_with_its_adventure()
    {
        var adventure = _db.Adventure("en", rounds: 4);
        var other = _db.Adventure("en", rounds: 2);
        _db.Memories(adventure, Enumerable.Range(0, 4).Select(n => new Row(n, $"The dragon stirs in round {n}.")));
        var kept = _db.Memory(other, new Row(1, "The other dragon sleeps."));

        void AssertInStep()
        {
            foreach (var table in new[] { "memories_fts", "memories_trigram" })
            {
                Assert.Equal(_db.Count("SELECT COUNT(*) FROM memories"), _db.Count($"SELECT COUNT(*) FROM {table}"));
                Assert.Equal(0, _db.Count($"SELECT COUNT(*) FROM {table} f WHERE NOT EXISTS (SELECT 1 FROM memories m WHERE m.id = f.rowid)"));
                _db.Execute($"INSERT INTO {table} ({table}) VALUES ('integrity-check')");
            }
        }
        AssertInStep();

        // A rebuild from round 2 drops the archived rounds from there, and their memories go by cascade.
        _db.Execute($"PRAGMA foreign_keys = ON; DELETE FROM round_archives WHERE adventure_id = {adventure} AND round >= 2");
        AssertInStep();
        Assert.Equal(2, (await FoundAsync(adventure, "dragon")).Count);
        // The rounds archived again: new memories, indexed.
        _db.Execute($"""
            INSERT INTO round_archives (round_id, adventure_id, round, dm_turn_id, scene_ended, archived_at)
            SELECT id, adventure_id, number, final_dm_turn_id, 0, '2026-12-01T00:00:00Z' FROM rounds WHERE adventure_id = {adventure} AND number >= 2
            """);
        var rebuilt = _db.Memory(adventure, new Row(3, "The wyvern stirs anew."));
        AssertInStep();
        Assert.Equal([rebuilt], await FoundAsync(adventure, "wyvern"));
        // Deleting an adventure deletes its memories and their index rows, no one else's.
        _db.Execute($"PRAGMA foreign_keys = ON; DELETE FROM adventures WHERE id = {adventure}");
        AssertInStep();
        Assert.Equal([kept], await FoundAsync(other, "dragon"));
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

    [Theory]
    [InlineData(false, 50)]
    [InlineData(true, 75)]
    public async Task Retrieval_over_5000_memories_takes_milliseconds(bool worstCase, int bound)
    {
        const int Rounds = 500;
        var adventure = _db.Adventure("de", rounds: Rounds);
        // Another adventure as large, which the search must not be slowed down by much.
        var neighbour = _db.Adventure("de", rounds: Rounds);
        var random = new Random(20);
        var text = Vocabulary(random, worstCase);
        var names = Enumerable.Range(0, 120).Select(n => $"Name{n}").ToArray();
        // A round's summary and nine facts, 12 to 40 words, up to three entities.
        List<Row> Rows() => [.. Enumerable.Range(0, Rounds * 10).Select(n => new Row(n / 10, text(random.Next(12, 40)) + ".",
            n % 10 == 0 ? "round_summary" : "fact", random.Next(1, 11), random.Next(5) == 0 ? "dm_only" : "public",
            [.. Enumerable.Range(0, n % 10 == 0 ? 0 : random.Next(0, 4)).Select(_ => names[random.Next(names.Length)])]))];
        _db.Memories(adventure, Rows());
        _db.Memories(neighbour, Rows());
        EntityCard[] cards = [.. Enumerable.Range(0, 80).Select(n => Card(n + 1, names[n], $"Alias{n}"))];
        // Two actions and the newest DM turn: some 2,500 characters.
        var turn = text(80) + " Name3 trifft Name7 und Alias12.\n" + text(60) + "\n" + text(250);
        var query = new MemoryQuery(adventure, Rounds, "de", turn, cards, new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, ["Jörg"])))),
            ["Jörg"]);
        var retrieval = new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance);
        Assert.Equal(FtsMemoryRetrieval.Limit, (await retrieval.RetrieveAsync(query)).Count);

        var times = new List<double>();
        for (var i = 0; i < 15; i++)
        {
            var watch = Stopwatch.StartNew();
            await retrieval.RetrieveAsync(query);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var median = times[times.Count / 2];
        var terms = MemorySearch.Terms(turn, "de", ["Jörg"]);
        var found = await FtsMemoryRetrieval.SearchAsync(_db.Db, adventure, Rounds, MemorySearch.WordQuery(terms), MemorySearch.TrigramQuery(terms));
        output.WriteLine($"{(worstCase ? "Worst case" : "Zipf vocabulary")}: 5,000 memories (and 5,000 in another adventure), {terms.Count} terms matching "
            + $"{found.Candidates.Count(c => c.Words > 0)} memories by word and {found.Candidates.Count(c => c.Trigram > 0)} by trigram: median {median:F1} ms, "
            + $"fastest {times[0]:F1} ms, slowest {times[^1]:F1} ms.");
        // ADR-0026 records some 16 and 18 ms on a desktop; the bounds leave room for a slower CI machine.
        Assert.True(median < bound, $"The retrieval took {median:F1} ms (median).");
    }
}
