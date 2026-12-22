using System.Globalization;
using System.Text.RegularExpressions;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;
using Microsoft.Extensions.Logging.Abstractions;
using Row = GhostQuillDM.Tests.Infrastructure.MemoryDb.Row;

namespace GhostQuillDM.Tests;

/// <summary>
/// The memory retrieval in a long adventure (#69, ADR-0026): sixty rounds and hundreds of facts about the same few entities, all important, most of
/// them sharing an entity with the scene and full of the words the DM's narration repeats. What an action asks about or refers to must still be in
/// the prompt's memories, through the reader a DM turn uses (<see cref="DmMemoryReader"/>) and the prompt's own fill
/// (<see cref="DmPrompts.TryPlan(TurnInput)"/>), and what is recent, important and in the scene stays next to it.
/// </summary>
public sealed class LongAdventureRetrievalTests : IDisposable
{
    private const int Rounds = 60;

    private readonly MemoryDb _db = new();

    public void Dispose() => _db.Dispose();

    /// <summary>A story in one language: its crowd of facts about the same entities, the old facts, and the newest DM turn.</summary>
    private sealed record Story(string Language, string[] Players, (string Name, string Alias)[] Cards, string[] Subjects, string[] Events, string[] Ends,
        (int Round, string Text, string[] Entities)[] Old, string Narration, string Quiet);

    private static readonly Story English = new("en", ["Mira Ashdown", "Tobin Reed"],
        [("Lantern of Vell", ""), ("Drowned Chapel", ""), ("Fog Cult", ""), ("Saltmere", "")],
        ["The Lantern of Vell", "The Fog Cult", "The spectral guardian of the Drowned Chapel", "The fog over Saltmere", "The bell of the Drowned Chapel"],
        ["pulses faintly", "stirs again", "answers the shard", "grows restless", "waits in the dark", "watches the harbour", "seems to be listening"],
        ["acknowledging the players' renewed determination", "hinting at an approaching confrontation", "as the surrounding fog thickens",
            "while the townsfolk keep their distance", "heightening the urgency of the search", "before the new moon rises"],
        [
            (2, "Mira Ashdown is looking for her missing sister Elspeth.", ["Mira Ashdown", "Elspeth"]),
            (5, "The smugglers' password is \"grey gulls weep\".", ["Tobin Reed"]),
            (6, "Mira Ashdown gave Sefa her father's silver compass in exchange for directions.", ["Mira Ashdown", "Sefa"]),
            (7, "Tobin Reed's left hand is burned and bandaged with a strip of his cloak.", ["Tobin Reed"]),
        ],
        "The spectral guardians flicker, acknowledging the players' determination. The Lantern of Vell pulses faintly in the Drowned Chapel, and the "
            + "surrounding fog over Saltmere thickens, heightening the sense of an approaching confrontation with the Fog Cult. Successfully concealed, "
            + "the townsfolk watch the preparations in acknowledgment of the treacherous undertaking.",
        "The innkeeper of Saltmere pours another cup of tea.");

    private static readonly Story German = new("de", ["Mira Aschental", "Tobin Ried"],
        [("Laterne von Vell", ""), ("Versunkene Kapelle", "versunkenen Kapelle"), ("Nebelkult", ""), ("Salzmoor", "")],
        ["Die Laterne von Vell", "Der Nebelkult", "Der Geisterwächter der versunkenen Kapelle", "Der Nebel über Salzmoor", "Die Glocke der versunkenen Kapelle"],
        ["pulsiert schwach", "regt sich erneut", "antwortet der Glasscherbe", "wird unruhig", "wartet im Dunkeln", "beobachtet den Hafen", "scheint zu lauschen"],
        ["was die Entschlossenheit der Helden bestätigt", "was auf eine bevorstehende Auseinandersetzung hindeutet", "während der umgebende Nebel dichter wird",
            "während die Stadtbewohner Abstand halten", "was die Dringlichkeit der Vorbereitungen erhöht", "bevor der Neumond aufgeht"],
        [
            (2, "Mira Aschental sucht ihre verschwundene Schwester Elspeth.", ["Mira Aschental", "Elspeth"]),
            (5, "Das Losungswort der Schmuggler lautet \"Graue Möwen weinen\".", ["Tobin Ried"]),
            (6, "Mira Aschental gab Sefa den silbernen Kompass ihres Vaters als Dank für die Wegbeschreibung.", ["Mira Aschental", "Sefa"]),
            (7, "Tobin Rieds linke Hand ist verbrannt und mit einem Streifen seines Umhangs verbunden.", ["Tobin Ried"]),
        ],
        "Die Geisterwächter flackern und bestätigen die Entschlossenheit der Helden. Die Laterne von Vell pulsiert schwach in der versunkenen Kapelle, und der "
            + "umgebende Nebel über Salzmoor wird dichter, was die Dringlichkeit einer bevorstehenden Auseinandersetzung mit dem Nebelkult erhöht. "
            + "Die Stadtbewohner beobachten die Vorbereitungen und die geheimnisvollen Schutzvorrichtungen.",
        "Die Wirtin von Salzmoor schenkt noch eine Tasse Tee ein.");

    private static Story Of(string language) => language == "de" ? German : English;

    /// <summary>
    /// The story's adventure: <paramref name="perRound"/> facts a round about the same entities (importance 7 to 9, as an Archivist model rates nearly
    /// everything), a summary a round, and the old facts (importance 7).
    /// </summary>
    private long Adventure(Story story, int perRound)
    {
        var adventure = _db.Adventure(story.Language, Rounds);
        var n = 0;
        var rows = Enumerable.Range(0, Rounds).SelectMany(round => Enumerable.Range(0, perRound).Select(_ =>
        {
            var (subject, happening, end) = (n % story.Subjects.Length, n / story.Subjects.Length % story.Events.Length, (n++ * 5 / 3) % story.Ends.Length);
            return new Row(round, $"{story.Subjects[subject]} {story.Events[happening]}, {story.Ends[end]}.", Importance: 7 + (n % 3),
                Entities: [story.Cards[subject % story.Cards.Length].Name]);
        }).Append(new Row(round, $"{story.Subjects[round % story.Subjects.Length]} {story.Events[round % story.Events.Length]}.", "round_summary", 8))).ToList();
        rows.AddRange(story.Old.Select(o => new Row(o.Round, o.Text, Importance: 7, Entities: o.Entities)));
        _db.Memories(adventure, rows.OrderBy(r => r.Round));
        // A chapter closed two rounds ago: the current scene is the newest round.
        _db.Execute($"""
            INSERT INTO chapters (adventure_id, first_round, last_round, closed_by, summary, rounds_summarized, closed_at)
            VALUES ({adventure}, 0, {Rounds - 2}, 'scene', '', 0, '2026-12-01T00:00:00Z')
            """);
        foreach (var (name, alias) in story.Cards)
        {
            _db.Execute($"""
                INSERT INTO entity_cards (adventure_id, round, origin, created_at) VALUES ({adventure}, 0, 'archivist', '2026-12-01T00:00:00Z');
                INSERT INTO card_values (card_id, round, field, value, source, created_at)
                SELECT (SELECT MAX(id) FROM entity_cards), 0, v.field, v.value, 'archivist', '2026-12-01T00:00:00Z'
                FROM (SELECT 'name' AS field, '{name}' AS value UNION ALL SELECT 'kind', 'place' UNION ALL SELECT 'aliases', '{alias}'
                      UNION ALL SELECT 'description', '' UNION ALL SELECT 'visibility', 'public' UNION ALL SELECT 'status', 'active') v
                """);
        }
        return adventure;
    }

    /// <summary>The memories section of the DM turn's prompt for the next round with these actions, read and filled as the server does.</summary>
    private Task<string> RememberedAsync(Story story, long adventure, int contextSize, params string[] actions) =>
        RememberedAsync(story, adventure, contextSize, actions, older: ".");

    /// <summary>The same with the narration of the round before the newest (<paramref name="older"/>), which the prompt keeps verbatim.</summary>
    private async Task<string> RememberedAsync(Story story, long adventure, int contextSize, string[] actions, string older)
    {
        var characters = story.Players.Select((p, i) => new PromptCharacter(p, "", "", "", [], 10, 10, [], [], Id: i + 1)).ToList();
        var turn = new TurnInput(new OpeningInput(story.Language, "T", "P", "", "", "", "", Adventures.DeathMode.Heroic, characters), "", Rounds,
            [new PastRound(Rounds - 2, [], older), new PastRound(Rounds - 1, [], story.Narration)],
            [.. actions.Select((a, i) => new RevealedAction(i + 1, story.Players[i % story.Players.Length], false, a))], contextSize, contextSize / 4);
        var reader = new DmMemoryReader(_db.Db, new CardIndex(_db.Db), new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance));
        var plan = DmPrompts.TryPlan(await TurnRunner.WithMemoryAsync(reader, adventure, turn, TurnRunner.Actions(turn), default))
            ?? throw new InvalidOperationException("No prompt.");
        var notes = plan.Messages[^1].Content;
        var at = notes.IndexOf(story.Language == "de" ? "Erinnert:" : "Remembered:", StringComparison.Ordinal);
        return at < 0 ? "" : notes[at..notes.LastIndexOf("</dm-notes>", StringComparison.Ordinal)];
    }

    [Theory]
    // The question nearly repeats the fact, as a player asks the DM.
    [InlineData("en", 1, "What is the smugglers' password?")]
    [InlineData("en", 0, "Does anyone in the archive know the name of my missing sister?")]
    [InlineData("en", 3, "I show the healer the hand that was burned.")]
    [InlineData("de", 1, "Wie lautet das Losungswort der Schmuggler?")]
    [InlineData("de", 0, "Kennt im Archiv jemand den Namen meiner verschwundenen Schwester?")]
    [InlineData("de", 3, "Ich zeige dem Heiler die verbrannte Hand.")]
    // The action only refers to it, among words about where everybody is and what the scene is about anyway.
    [InlineData("en", 1, "I go back to the cellar below the Drowned Chapel alone, knock at the heavy door and whisper the password again.")]
    [InlineData("en", 2, "Near the Drowned Chapel I ask the townsfolk who carries my father's old compass now, and whether the fog has touched it.")]
    [InlineData("de", 1, "Ich gehe allein zurück zum Keller unter der Kapelle, klopfe an die schwere Tür und flüstere noch einmal das Losungswort.")]
    [InlineData("de", 2, "Vor der Kapelle frage ich die Stadtbewohner, wer jetzt den alten Kompass meines Vaters trägt und ob der Nebel ihn berührt hat.")]
    public async Task What_an_action_asks_about_or_refers_to_is_in_the_prompt_among_hundreds_of_facts_about_the_same_entities(string language, int fact, string action)
    {
        var story = Of(language);
        // Ten facts a round: some 600, and the scene's own words match nearly all of them.
        var adventure = Adventure(story, perRound: 10);

        foreach (var context in new[] { 8192, 16384 })
        {
            Assert.Contains(story.Old[fact].Text, await RememberedAsync(story, adventure, context, action));
            // The other players' actions, before or after, do not crowd it out.
            Assert.Contains(story.Old[fact].Text, await RememberedAsync(story, adventure, context, story.Subjects[0] + ". " + story.Narration, action));
            Assert.Contains(story.Old[fact].Text, await RememberedAsync(story, adventure, context, action, story.Narration));
        }
    }

    [Theory]
    [InlineData("en", 1, "The night is cold and the lamps along the quay have burned low. I pull my hood deep into my face, count my steps past the shuttered "
        + "stalls and the empty baskets, and remember how the old fisherman laughed when he taught me the smugglers' password over a mug of thin ale. "
        + "Then I straighten my back, breathe out slowly, knock three times at the narrow side entrance and wait until somebody moves behind the planks. "
        + "If anyone opens, I smile, keep both palms visible and step over the threshold without hurrying, while my companion stays hidden among the "
        + "barrels on the opposite corner and watches the alley for unexpected visitors.")]
    [InlineData("de", 1, "Die Nacht ist kalt, und die Lampen am Kai sind fast heruntergebrannt. Ich ziehe die Kapuze tief ins Gesicht, zähle meine Schritte an den "
        + "verschlossenen Marktständen vorbei und erinnere mich, wie der alte Fischer lachte, als er mir bei einem Krug Dünnbier das Losungswort beibrachte. "
        + "Dann richte ich mich auf, atme langsam aus, klopfe dreimal an den schmalen Seiteneingang der Schmuggler und warte, bis sich hinter den Brettern "
        + "jemand rührt. Öffnet jemand, lächle ich, halte beide Handflächen sichtbar und trete ohne Eile über die Schwelle, während meine Begleiterin "
        + "zwischen den Fässern an der gegenüberliegenden Ecke verborgen bleibt und die Gasse nach unerwarteten Besuchern absucht.")]
    public async Task A_long_action_does_not_lose_the_few_words_that_refer_to_an_old_fact(string language, int fact, string action)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);

        // More words than one query of the whole turn takes, the longest first: the password is not among those.
        Assert.True(MemorySearch.Terms(action, language, story.Players, MemorySearch.MaxActionTerms).Count > 2 * MemorySearch.MaxTerms);
        Assert.Contains(story.Old[fact].Text, await RememberedAsync(story, adventure, 16384, action));
    }

    [Theory]
    [InlineData("en", "What is the smugglers' password?")]
    [InlineData("de", "Wie lautet das Losungswort der Schmuggler?")]
    public async Task What_is_recent_important_and_in_the_scene_stays_next_to_the_close_matches(string language, string action)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);
        // News of the round before, important and about an entity of the scene; no action refers to it, and the DM turn repeats no old phrases.
        var news = language == "de" ? "Boten aus Eisenfurt bieten Gold für die Laterne von Vell in der Kapelle." : "Riders from Ironford offer gold for the Lantern in the Drowned Chapel.";
        _db.Memory(adventure, new Row(Rounds - 1, news, Importance: 10, Entities: [story.Cards[^1].Name]));

        foreach (var context in new[] { 8192, 16384 })
        {
            var remembered = await RememberedAsync(story with { Narration = story.Quiet }, adventure, context, action);
            Assert.Contains(news, remembered);
            Assert.Contains(story.Old[1].Text, remembered);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public async Task However_much_the_actions_match_their_close_matches_take_at_most_their_share_and_the_rest_is_the_scores_order(string language)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);
        string[] actions = [story.Narration, string.Join(" ", story.Subjects.Zip(story.Events, (s, e) => $"{s} {e}."))];

        const int Room = 4000;
        var query = new MemoryQuery(adventure, Rounds, language, actions, [story.Narration], Players: story.Players, Limit: 100, Room: Room);
        var retrieval = new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance);
        // Without actions, the same words score alike.
        var scored = await retrieval.RetrieveAsync(query with { Actions = [], Background = query.Sources, Limit = 2000 });
        var offered = await retrieval.RetrieveAsync(query);
        var close = Enumerable.Range(0, offered.Count + 1).First(n => offered.Skip(n).SequenceEqual(scored.Except(offered.Take(n)).Take(offered.Count - n)));
        Assert.Equal(100, offered.Count);
        Assert.InRange(offered.Take(close).Sum(m => m.Text.Length), 1, Room * MemoryScoring.CloseMatchShare);
        // A round whose actions hold no word of any memory is the score's order alone.
        var idle = query with { Actions = ["Hm!"] };
        Assert.Equal(await retrieval.RetrieveAsync(idle with { Actions = [], Background = idle.Sources }), await retrieval.RetrieveAsync(idle));
    }

    [Theory]
    [InlineData("en", "I wait.", "Many wait at gate {0}.")]
    [InlineData("de", "Ich warte.", "Viele warten am Tor {0}.")]
    public async Task A_common_word_of_an_action_brings_in_three_of_a_block_of_near_identical_memories_at_most(string language, string action, string text)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);
        _db.Memories(adventure, Enumerable.Range(1, 20).Select(n => new Row(n, string.Format(CultureInfo.InvariantCulture, text, n), Importance: 1)));

        foreach (var context in new[] { 8192, 16384 })
        {
            var remembered = await RememberedAsync(story, adventure, context, action);
            Assert.InRange(Regex.Count(remembered, Regex.Escape(text).Replace("\\{0}", "\\d+", StringComparison.Ordinal)), 1, MemoryScoring.MostCloseMatches);
        }
    }

    [Fact]
    public async Task A_part_of_a_word_counts_only_for_an_action_whose_words_no_memory_has()
    {
        // "sword" is inside "password": not what an action is about that has words the memories hold.
        var english = Adventure(English, perRound: 10);
        Assert.DoesNotContain("password", await RememberedAsync(English, english, 16384, "I walk back through the fog with my sword drawn."));

        // The parts of a compound still find it, whatever longer words the action has.
        const string Cave = "In der Drachenhöhle liegt ein goldener Kelch.";
        var german = Adventure(German, perRound: 10);
        _db.Memory(german, new Row(3, Cave, Importance: 1));
        // "Gehe" is no word an action is about, though "geheimen" starts with it.
        _db.Memory(german, new Row(4, "Die Gilde kennt einen geheimen Tunnel.", Importance: 1));
        Assert.Contains(Cave, await RememberedAsync(German, german, 16384, "Ich gehe zur Höhle."));
        Assert.Contains(Cave, await RememberedAsync(German, german, 16384, "Vorsichtig überprüfe ich sämtliche Ausrüstungsgegenstände, Kletterseile, "
            + "Lederhandschuhe, Feuersteine, Wasserschläuche, Trockenfleisch und Fackelvorräte. Danach gehe ich zur Höhle."));
        // One word that a memory has, and the parts count no more (ADR-0026).
        Assert.DoesNotContain(Cave, await RememberedAsync(German, german, 16384, "Ich gehe im Nebel zur Höhle."));
    }

    [Theory]
    [InlineData("en", "I enter the house.", "The lighthouse has a second door.", "The heroes stand before the house.")]
    [InlineData("de", "Ich betrete die Höhle.", "Die Drachenhöhle hat einen zweiten Eingang.", "Die Helden stehen vor der Höhle.")]
    public async Task A_round_summary_the_prompt_shows_anyway_does_not_count_as_a_memory_that_has_the_actions_words(string language, string action, string fact,
        string summary)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);
        _db.Memory(adventure, new Row(3, fact, Importance: 1));
        Assert.Contains(fact, await RememberedAsync(story, adventure, 16384, action));

        // The newest round's summary names what the players act on, as the current scene mostly does; it is no memory the retrieval may offer.
        _db.Execute($"DELETE FROM memories WHERE adventure_id = {adventure} AND round = {Rounds - 1} AND kind = 'round_summary'");
        _db.Memory(adventure, new Row(Rounds - 1, summary, "round_summary"));
        var remembered = await RememberedAsync(story, adventure, 16384, action);
        Assert.DoesNotContain(summary, remembered);
        Assert.Contains(fact, remembered);

        // A fact that has the word can be offered, so it is the match and the part of a word none.
        _db.Memory(adventure, new Row(4, summary, Importance: 1));
        remembered = await RememberedAsync(story, adventure, 16384, action);
        Assert.Contains(summary, remembered);
        Assert.DoesNotContain(fact, remembered);
    }

    [Theory]
    [InlineData("en", "What is the smugglers' password?", "I show the healer the hand that was burned.")]
    [InlineData("de", "Wie lautet das Losungswort der Schmuggler?", "Ich zeige dem Heiler die verbrannte Hand.")]
    public async Task In_a_small_context_whose_section_gets_less_than_its_cap_the_close_matches_come_first_and_can_fill_it(string language, params string[] actions)
    {
        var story = Of(language);
        var adventure = Adventure(story, perRound: 10);
        static List<string> Lines(string remembered) => [.. remembered.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1)];
        // At 8k, with room to spare, the section gets its cap: most of it is the score's.
        var whole = Lines(await RememberedAsync(story, adventure, 8192, actions));
        Assert.True(whole.Count > 3 * actions.Length, $"{whole.Count} lines.");

        // The longer the rounds shown verbatim, the less is left for the section, down to a line for each action.
        var lines = whole;
        for (var length = 100; lines.Count > actions.Length; length++)
        {
            lines = Lines(await RememberedAsync(story, adventure, 8192, actions, older: string.Concat(Enumerable.Repeat(story.Quiet + " ", length))));
        }

        Assert.Equal(actions.Length, lines.Count);
        Assert.Contains(story.Old[1].Text, lines[0]);
        Assert.Contains(story.Old[3].Text, lines[1]);
    }

    /// <summary>Embeddings with a given cosine for each memory.</summary>
    private sealed class Similar(IReadOnlyDictionary<long, double> cosines) : ISemanticRelevance
    {
        public Task<IReadOnlyDictionary<long, double>> RelevanceAsync(MemoryQuery query, CancellationToken ct = default) => Task.FromResult(cosines);
    }

    [Fact]
    public async Task With_embeddings_the_close_matches_still_come_first_and_the_rest_keeps_the_order_the_similarity_gave_it()
    {
        var adventure = Adventure(English, perRound: 10);
        var query = new MemoryQuery(adventure, Rounds, "en", ["What is the smugglers' password?"], [English.Narration], Players: English.Players, Limit: 2000);
        var unasked = query with { Actions = [], Background = query.Sources };
        var plain = new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance);
        var byWords = await plain.RetrieveAsync(unasked);
        // The memories of the first rounds are the most like the turn; the password is the least like it.
        var similar = new FtsMemoryRetrieval(_db.Db, NullLogger<FtsMemoryRetrieval>.Instance,
            new Similar(byWords.ToDictionary(m => m.Id, m => m.Text == English.Old[1].Text ? 0.1 : m.Round < 5 ? 0.7 : 0.4)));

        var scored = await similar.RetrieveAsync(unasked);
        var offered = await similar.RetrieveAsync(query);

        Assert.NotEqual(byWords, scored);
        Assert.Equal(English.Old[1].Text, offered[0].Text);
        Assert.Equal(scored.Except([offered[0]]), offered.Skip(1));
    }

    [Fact]
    public void Close_matches_are_each_actions_three_best_in_turn_at_least_half_as_good_as_its_best_match_ties_by_the_score()
    {
        static ScoredMemory Scored(long id) => new(new MemoryCandidate(id, 1, "fact", 5, "public"), 0, 0);
        static ActionMatches Words(params (long Id, double Bm25)[] matches) => new(matches.ToDictionary(m => m.Id, m => m.Bm25));
        static ActionMatches Parts(params (long Id, double Bm25)[] matches) => new(matches.ToDictionary(m => m.Id, m => m.Bm25), Parts: true);
        // In the score's order.
        List<ScoredMemory> ranked = [Scored(5), Scored(4), Scored(3), Scored(2), Scored(1)];

        // The first action's best is 1, then 4 before 2 (equal, by the score), 3 is too weak; the second's best is 2, then 5. A memory comes once,
        // and one that is no candidate (9: shown elsewhere) neither comes nor is measured against.
        Assert.Equal([1, 2, 4, 5], MemoryScoring.CloseMatches(ranked, [Words((1, 8), (2, 4), (4, 4), (3, 3.9)), Words((2, 3), (5, 2), (9, 50))]));
        // Three at most of a block that matches equally well.
        Assert.Equal([5, 4, 3], MemoryScoring.CloseMatches(ranked, [Words((1, 2), (2, 2), (3, 2), (4, 2), (5, 2))]));
        // Of parts of words only the best is close; a lone weak match, below half the floor, is none.
        Assert.Equal([3], MemoryScoring.CloseMatches(ranked, [Parts((3, 6), (4, 5))]));
        Assert.Empty(MemoryScoring.CloseMatches(ranked, [Words((1, 0.4))]));
        Assert.Empty(MemoryScoring.CloseMatches(ranked, []));
        Assert.Empty(MemoryScoring.CloseMatches([], [Words((1, 8))]));
    }
}
