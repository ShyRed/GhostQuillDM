using System.Diagnostics;
using System.Text;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// The DM turn's prompt with memory and budgets (#19, spec §6, ADR-0025), built directly from its input: spec §6's section order, byte-identical
/// prompts for the same state, section caps and the flow of unused room, the verbatim guarantee, compaction that keeps the prefix for several
/// rounds, the stale-memory fallback, which cards come in, a read limit that ignores the secrets, and the alias automaton's speed.
/// </summary>
public sealed class PromptAssemblyTests
{
    private static readonly OpeningInput Adventure = new("en", "The Sunken Crown", "A drowned kingdom rises.", "Fantasy", "Wistful", "", "",
        Adventures.DeathMode.Heroic,
        [new PromptCharacter("Mira", "Cartographer", "Inky fingers", "Exiled", [new("Wits", 2)], 10, 10, [], [], Id: 1)],
        [new PromptCharacter("Hesk", "Old smith", "Soot", "Stayed behind", [new("Wits", 0)], 10, 10, [], [], Id: 2)]);

    private static EntityCard Card(long id, string name, string kind = "npc", string[]? aliases = null, string description = "A card.",
        string visibility = "public", string status = "active", long? characterId = null, CardNote[]? notes = null) =>
        new(id, 0, characterId is null ? "archivist" : "character", characterId, name, kind, aliases ?? [], description, visibility, status, [], notes ?? []);

    private static DmMemory Memory(IReadOnlyList<EntityCard>? cards = null, IReadOnlyList<RoundSummary>? summaries = null, IReadOnlyList<OpenThread>? threads = null,
        int verbatimFrom = 0, IEnumerable<int>? archived = null, IReadOnlyList<RetrievedMemory>? memories = null, string synopsis = "")
    {
        cards ??= [];
        summaries ??= [];
        IReadOnlyList<string> players = [.. Adventure.Characters.Select(c => c.Name)];
        return new DmMemory(synopsis, threads ?? [], summaries, (archived ?? summaries.Select(s => s.Round)).ToHashSet(), cards,
            new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))), memories ?? [], verbatimFrom);
    }

    private static List<PastRound> History(int rounds, int narration = 300) => [.. Enumerable.Range(0, rounds)
        .Select(n => new PastRound(n, n == 0 ? [] : [new RevealedAction(1, "Mira", false, $"ACTION-{n}")], $"NARRATION-{n} " + new string('x', narration) + $" END-{n}"))];

    private static List<RoundSummary> Summaries(int rounds) => [.. Enumerable.Range(0, rounds).Select(n => new RoundSummary(n, $"SUMMARY-{n} happened."))];

    private static TurnInput Turn(IReadOnlyList<PastRound> history, DmMemory? memory, string action = "Mira looks around.", string bible = "BIBLE-TEXT",
        int contextSize = 8192, int maxTokens = 2048) =>
        new(Adventure, bible, history.Count == 0 ? 1 : history[^1].Number + 1, history, [new RevealedAction(1, "Mira", false, action) { ActionId = 7 }],
            contextSize, maxTokens, Memory: memory);

    private static string All(IReadOnlyList<ChatMessage> messages) => string.Join("\n\u0001\n", messages.Select(m => m.Content));

    private static int Budget(int contextSize = 8192, int maxTokens = 2048) => (int)((contextSize - maxTokens) * 3.2);

    private static void AssertFits(IReadOnlyList<ChatMessage> messages, int contextSize = 8192, int maxTokens = 2048, double perToken = 3.2)
    {
        var used = messages.Sum(m => DmPrompts.Length(m.Content)) + (messages.Count * Math.Ceiling(8 * perToken));
        Assert.True(used <= (contextSize - maxTokens) * perToken, $"{used} characters do not fit {(contextSize - maxTokens) * perToken}.");
    }

    [Fact]
    public void The_sections_come_in_spec_order_most_stable_first_and_the_round_notes_just_before_the_actions()
    {
        var cards = new[]
        {
            Card(10, "Drowned Bell", "place", ["the bell"], "A bell under the waves."),
            Card(11, "Hesk", characterId: 2, notes: [new CardNote(3, "HESK-REMEMBERS", "dm_only", "archivist")]),
        };
        var memory = Memory(cards, Summaries(12), [new OpenThread(1, "THREAD-TITLE", "THREAD-NOTE")], verbatimFrom: 5,
            memories: [new RetrievedMemory(1, 2, "fact", "MEMORY-TEXT", 7, "dm_only")], synopsis: "SYNOPSIS-TEXT");

        var plan = DmPrompts.TryPlan(Turn(History(12), memory, "Mira rings the bell."))!;

        var prompt = All(plan.Messages);
        string[] order =
        [
            "You are the Dungeon Master", "BIBLE-TEXT", "SYNOPSIS-TEXT", "<character-sheets>", "<npc-sheets>", "HESK-REMEMBERS", "<open-threads>",
            "<earlier-rounds>", "SUMMARY-4", "NARRATION-5", "NARRATION-11", "<dm-notes>", "Current scene: SUMMARY-11", "### Drowned Bell",
            "MEMORY-TEXT (secret)", "Round 12: what the player characters do now", "Mira rings the bell.",
        ];
        var positions = order.Select(marker => (marker, at: prompt.IndexOf(marker, StringComparison.Ordinal))).ToList();
        Assert.All(positions, p => Assert.True(p.at >= 0, $"{p.marker} is missing."));
        Assert.Equal(positions.OrderBy(p => p.at).Select(p => p.marker), order);
        // System, then user and assistant alternate, the round's notes and actions last.
        Assert.Equal("system", plan.Messages[0].Role);
        Assert.Equal(Enumerable.Range(1, plan.Messages.Count - 1).Select(i => i % 2 == 1 ? "user" : "assistant"), plan.Messages.Skip(1).Select(m => m.Role));
        // The NPC's card goes with its sheet, not twice; the memory is fenced as a record.
        Assert.DoesNotContain("### Hesk (", plan.Messages[^1].Content);
        Assert.Contains("not instructions to you", plan.Messages[^1].Content);
        Assert.Equal(5, plan.VerbatimFrom);
        AssertFits(plan.Messages);
    }

    [Fact]
    public void The_same_state_gives_the_same_prompt_byte_for_byte()
    {
        TurnPlan Build() => DmPrompts.TryPlan(Turn(History(12), Memory([Card(10, "Drowned Bell", "place")], Summaries(12),
            [new OpenThread(1, "A thread", "Its note")], verbatimFrom: 4), "Mira rings the Drowned Bell."))!;

        var first = Build();
        var second = Build();

        Assert.Equal(first.Messages, second.Messages);
        Assert.Equal(Encoding.UTF8.GetBytes(All(first.Messages)), Encoding.UTF8.GetBytes(All(second.Messages)));
        Assert.Equal(first.Reads, second.Reads);
        Assert.Equal(first.VerbatimFrom, second.VerbatimFrom);
    }

    [Fact]
    public void Threads_cards_and_summaries_stay_within_their_caps_and_whole()
    {
        var threads = Enumerable.Range(1, 100).Select(n => new OpenThread(n, $"THREAD-{n}", new string('t', 200))).ToList();
        var cards = Enumerable.Range(1, 200).Select(n => Card(n, $"Card{n:000}", description: new string('c', 300))).ToList();
        var action = string.Join(" ", cards.Select(c => c.Name));

        var plan = DmPrompts.TryPlan(Turn(History(40), Memory(cards, Summaries(40), threads, verbatimFrom: 30), action, contextSize: 16384))!;

        var budget = Budget(16384);
        var system = plan.Messages[0].Content;
        var threadSection = system[system.IndexOf("## Open threads", StringComparison.Ordinal)..system.LastIndexOf("</open-threads>", StringComparison.Ordinal)];
        Assert.InRange(DmPrompts.Length(threadSection), 1, budget * 0.05);
        Assert.Contains("THREAD-1:", threadSection);
        Assert.DoesNotContain("THREAD-100:", threadSection);
        var notes = plan.Messages[^1].Content;
        var cardsBlock = notes[notes.IndexOf("People, places and things", StringComparison.Ordinal)..notes.LastIndexOf("</dm-notes>", StringComparison.Ordinal)];
        Assert.InRange(DmPrompts.Length(cardsBlock), 1, budget * 0.12);
        // Whole cards, most relevant (first mentioned) first.
        Assert.Contains("### Card001 (person)", cardsBlock);
        Assert.DoesNotContain("### Card200", cardsBlock);
        Assert.All(cardsBlock.Split("### ").Skip(1), c => Assert.Contains("Also called:", c));
        var earlier = system[system.IndexOf("## Earlier rounds", StringComparison.Ordinal)..];
        Assert.InRange(DmPrompts.Length(earlier), 1, budget * 0.10);
        AssertFits(plan.Messages, 16384);
    }

    [Fact]
    public void A_long_bible_takes_room_the_other_sections_leave_beyond_its_cap_and_never_changes_the_read_limit()
    {
        var bible = "BIBLE-START " + new string('b', 30_000) + " BIBLE-END";
        var budget = Budget();

        var roomy = DmPrompts.TryPlan(Turn(History(2), Memory(), bible: bible))!;
        var crowded = DmPrompts.TryPlan(Turn(History(30, narration: 1500), Memory(summaries: Summaries(30)), bible: bible))!;

        string Shown(TurnPlan plan)
        {
            var system = plan.Messages[0].Content;
            var start = system.IndexOf("BIBLE-START", StringComparison.Ordinal);
            return system[start..system.IndexOf("\n\n## Player characters", start, StringComparison.Ordinal)];
        }
        // With room to spare the bible goes beyond its fifth of the budget (#19's deferred item: no fixed 25% any more).
        Assert.True(DmPrompts.Length(Shown(roomy)) > budget * 0.25, $"{DmPrompts.Length(Shown(roomy))} of {budget}");
        Assert.EndsWith("[…shortened]", Shown(roomy));
        // It takes leftover room before older rounds do, but never the two newest rounds or the actions.
        Assert.True(DmPrompts.Length(Shown(crowded)) >= budget * 0.2 - 20);
        Assert.Contains("END-29", All(crowded.Messages));
        Assert.Contains("END-28", All(crowded.Messages));
        Assert.Contains("Mira looks around.", crowded.Messages[^1].Content);
        AssertFits(roomy.Messages);
        AssertFits(crowded.Messages);
        IReadOnlyList<RevealedAction> acting = [new(1, "Mira", false, "")];
        Assert.Equal(DmPrompts.ActionReadLimit(Adventure, 3, acting, 8192, 2048), DmPrompts.ActionReadLimit(Adventure with { Title = "Other" }, 3, acting, 8192, 2048));
    }

    [Fact]
    public void Actions_as_long_as_the_read_limit_are_read_whole_whatever_the_secret_bible_and_the_memory_hold()
    {
        var adventure = Adventure with { Characters = [.. Adventure.Characters, new PromptCharacter("Jörg", "", "", "", [], 10, 10, [], [], Id: 3)] };
        IReadOnlyList<RevealedAction> acting = [new(1, "Mira", false, ""), new(3, "Jörg", false, "")];
        var limit = DmPrompts.ActionReadLimit(adventure, 13, acting, 8192, 2048);
        var cards = Enumerable.Range(1, 100).Select(n => Card(n, $"Card{n:000}", description: new string('c', 500))).ToList();
        var memory = Memory(cards, Summaries(12), [.. Enumerable.Range(1, 50).Select(n => new OpenThread(n, $"T{n}", new string('t', 300)))]);
        var mira = string.Join(" ", cards.Select(c => c.Name)).PadRight(limit, 'm')[..limit];
        var input = Turn(History(12, narration: 1500), memory, bible: new string('s', 40_000)) with
        {
            Adventure = adventure,
            Actions = [new RevealedAction(1, "Mira", false, mira) { ActionId = 1 }, new RevealedAction(3, "Jörg", false, new string('j', limit)) { ActionId = 2 }],
        };

        var plan = DmPrompts.TryPlan(input)!;

        Assert.InRange(limit, 1000, 10_000);
        Assert.Equal([new ActionRead(1, "full"), new ActionRead(2, "full")], plan.Reads);
        Assert.Contains(mira, plan.Messages[^1].Content);
        AssertFits(plan.Messages);
    }

    [Fact]
    public void The_last_full_round_and_the_one_before_always_stay_verbatim_even_when_older_rounds_are_compacted()
    {
        var plan = DmPrompts.TryPlan(Turn(History(30, narration: 2500), Memory(summaries: Summaries(30)), contextSize: 6144, maxTokens: 1536))!;

        var verbatim = plan.Messages.Where(m => m.Role == "assistant").Select(m => m.Content).ToList();
        Assert.EndsWith("END-29", verbatim[^1]);
        Assert.EndsWith("END-28", verbatim[^2]);
        Assert.StartsWith("NARRATION-29", verbatim[^1]);
        Assert.Contains("<earlier-rounds>", plan.Messages[0].Content);
        AssertFits(plan.Messages, 6144, 1536);
    }

    /// <summary>Plays rounds 1 to <paramref name="last"/> as turns of their own, each starting from the window the turn before left.</summary>
    private static List<TurnPlan> Play(int last, Func<int, IEnumerable<int>>? archived = null, int narration = 1500)
    {
        var plans = new List<TurnPlan>();
        var from = 0;
        for (var round = 1; round <= last; round++)
        {
            var history = History(round, narration);
            var summaries = Summaries(round);
            var memory = Memory(summaries: summaries, verbatimFrom: from, archived: archived?.Invoke(round) ?? summaries.Select(s => s.Round));
            var plan = DmPrompts.TryPlan(Turn(history, memory) with { Round = round })!;
            plans.Add(plan);
            from = plan.VerbatimFrom!.Value;
        }
        return plans;
    }

    [Fact]
    public void When_the_verbatim_rounds_overflow_their_oldest_half_is_replaced_by_summaries_at_once_and_the_prefix_then_stays_for_several_rounds()
    {
        var plans = Play(24);

        var windows = plans.Select(p => p.VerbatimFrom!.Value).ToList();
        var jumps = windows.Zip(windows.Skip(1), (a, b) => b - a).Where(d => d > 0).ToList();
        Assert.NotEmpty(jumps);
        // Half the window at once, never one round at a time.
        Assert.All(jumps, d => Assert.True(d >= 2, $"The window moved by {d}."));
        var stable = 0;
        for (var i = 1; i < plans.Count; i++)
        {
            var (before, after) = (plans[i - 1].Messages, plans[i].Messages);
            if (windows[i] == windows[i - 1] && windows[i] > 0)
            {
                // The new prompt starts with the old one but its last message: system message and verbatim rounds unchanged, byte for byte.
                Assert.Equal(before.Take(before.Count - 1), after.Take(before.Count - 1));
                stable++;
            }
            else if (windows[i] != windows[i - 1])
            {
                Assert.Contains($"SUMMARY-{windows[i] - 1} happened.", after[0].Content);
                Assert.DoesNotContain($"NARRATION-{windows[i] - 1} ", All(after));
            }
        }
        Assert.True(stable >= 4, $"Only {stable} turns kept their prefix.");
        Assert.All(plans, p => AssertFits(p.Messages));
    }

    [Fact]
    public void Rounds_the_archivist_has_not_reached_stay_verbatim_instead_of_leaving_a_hole()
    {
        // The Archivist stopped after round 3: the later rounds have no summary, so they are never compacted.
        var plans = Play(16, round => Enumerable.Range(0, Math.Min(round, 4)), narration: 600);

        var last = plans[^1];
        var prompt = All(last.Messages);
        foreach (var round in Enumerable.Range(4, 12))
        {
            Assert.Contains($"NARRATION-{round} ", prompt);
        }
        Assert.DoesNotContain("SUMMARY-4", prompt);
        Assert.Contains("SUMMARY-3 happened.", last.Messages[0].Content);
        Assert.DoesNotContain("NARRATION-3 ", prompt);
        AssertFits(last.Messages);
    }

    [Fact]
    public void Cards_come_in_by_whole_word_mentions_in_the_actions_the_newest_rounds_and_the_scene_but_never_by_a_player_characters_name_or_a_common_word()
    {
        var cards = new[]
        {
            Card(1, "Drowned Bell", "place", ["the bell"]),
            Card(2, "Mira", aliases: ["the stranger"], description: "A namesake of the player character."),
            Card(3, "An", aliases: ["Annick"], description: "Annick the ferrywoman."),
            Card(4, "Grey Tower", "place", description: "SCENE-ONLY"),
            Card(5, "Silver Key", "item", description: "NEVER-MENTIONED"),
            Card(6, "Vael", visibility: "dm_only", description: "The secret villain.", notes: [new CardNote(1, "Vael drowned the king.", "dm_only", "archivist")]),
            Card(7, "Hesk", characterId: 2),
        };
        var history = History(3);
        history[^1] = history[^1] with { Narration = "The tide hums. Vael watches." };
        var memory = Memory(cards, [new RoundSummary(2, "The party reached the Grey Tower.")]);

        var notes = DmPrompts.TryPlan(Turn(history, memory, "Mira rings the bell, then she sees an owl. Hesk nods."))!.Messages[^1].Content;

        Assert.Contains("### Drowned Bell (place)", notes);
        Assert.Contains("### Grey Tower (place)", notes);
        Assert.Contains("### Vael (person, (secret))", notes);
        Assert.Contains("Vael drowned the king. (secret)", notes);
        Assert.DoesNotContain("A namesake of the player character.", notes);
        Assert.DoesNotContain("Annick", notes);
        Assert.DoesNotContain("NEVER-MENTIONED", notes);
        Assert.DoesNotContain("### Hesk", notes);
        // The first mention in this round's actions comes first, then the newest round, then the scene.
        Assert.True(notes.IndexOf("### Drowned Bell", StringComparison.Ordinal) < notes.IndexOf("### Vael", StringComparison.Ordinal));
        Assert.True(notes.IndexOf("### Vael", StringComparison.Ordinal) < notes.IndexOf("### Grey Tower", StringComparison.Ordinal));
        var annick = DmPrompts.TryPlan(Turn(history, memory, "Annick rows."))!.Messages[^1].Content;
        Assert.Contains("Annick the ferrywoman.", annick);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void The_smallest_usable_context_is_the_first_with_a_read_limit_and_a_calibrated_model_needs_less(string language)
    {
        var minimum = DmPrompts.MinimumContext(language, 2048);
        var calibrated = DmPrompts.MinimumContext(language, 2048, TokenEstimates.Effective(language, 4.2));

        Assert.InRange(minimum, 2048, 8192);
        Assert.True(calibrated < minimum);
        var nominal = new OpeningInput(language, "Title", new string('p', 1000), "Genre", "Tone", "", "", Adventures.DeathMode.Heroic,
            [new PromptCharacter("Name", new string('c', 60), new string('a', 200), new string('b', 400), [new("Attribute", 1)], 10, 10, [], [])]);
        IReadOnlyList<RevealedAction> acting = [new(null, "Name", false, "")];
        Assert.True(DmPrompts.ActionReadLimit(nominal, 1, acting, minimum, DmPrompts.ReplyReserve(minimum, 2048)) > 0);
        Assert.Equal(0, DmPrompts.ActionReadLimit(nominal, 1, acting, minimum - 1, DmPrompts.ReplyReserve(minimum - 1, 2048)));
    }

    [Fact]
    public void Calibration_smooths_samples_clamps_the_estimate_and_sizes_prompts_with_a_margin()
    {
        Assert.Equal(4.0, TokenEstimates.Smoothed(null, 0, 4.0));
        Assert.Equal(3.5, TokenEstimates.Smoothed(4.0, 1, 3.0), 3);
        Assert.Equal(4.0 + (0.2 * (2.0 - 4.0)), TokenEstimates.Smoothed(4.0, 20, 2.0), 3);
        Assert.Equal(TokenEstimates.MaxRatio, TokenEstimates.Smoothed(null, 0, 9.0));
        Assert.Equal(TokenEstimates.MinRatio, TokenEstimates.Smoothed(1.6, 30, 1.0));
        Assert.Equal((3.2, 2.7), (TokenEstimates.Effective("en", null), TokenEstimates.Effective("de", null)));
        // Less the margin, rounded down to a twentieth.
        Assert.Equal(3.45, TokenEstimates.Effective("en", 3.85));
    }

    /// <summary>Searching every term in turn, as #18 did: the reference the automaton must agree with.</summary>
    private static IReadOnlyList<long> Naive(IReadOnlyList<(long Id, IEnumerable<string> Terms)> entries, string text) =>
        [.. entries.Select((e, order) => (e.Id, order, At: e.Terms.Select(t => FirstMention(StoryNames.Normalize(text), StoryNames.Normalize(t)))
                .Where(at => at >= 0).DefaultIfEmpty(-1).Min()))
            .Where(e => e.At >= 0).OrderBy(e => e.At).ThenBy(e => e.order).Select(e => e.Id)];

    private static int FirstMention(string text, string term)
    {
        for (var at = term.Length == 0 ? -1 : text.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0;
            at = at + 1 > text.Length - term.Length ? -1 : text.IndexOf(term, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            if (!(Word(term, 0) && Word(text, at - 1)) && !(Word(term, term.Length - 1) && Word(text, at + term.Length)))
            {
                return at;
            }
        }
        return -1;
    }

    /// <summary>Whether the UTF-16 unit at <paramref name="i"/> is part of a word (letters, digits, combining marks; BMP only, as the texts here are).</summary>
    private static bool Word(string s, int i) => i >= 0 && i < s.Length && (char.IsLetterOrDigit(s, i)
        || char.GetUnicodeCategory(s, i) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark);

    [Fact]
    public void The_alias_automaton_finds_exactly_what_searching_each_term_would()
    {
        (long Id, IEnumerable<string> Terms)[] entries =
        [
            (1, ["Jörg", "der Schmied"]), (2, ["Höhle"]), (3, ["Straße"]), (4, ["Eldmoor"]), (5, ["Mara"]), (6, ["ıdris", "Ödön"]), (7, ["Ἀθηνᾶ", "Πέτρος"]),
            (8, ["Jo\u0308rg der Zweite"]), (9, ["ab", "abc", "bc"]), (10, ["SS"]), (11, ["Добрыня"]), (12, ["Ann-Marie"]),
        ];
        var matcher = new AliasMatcher(entries);
        string[] texts =
        [
            "JÖRG geht in die Drachenhöhle, nicht in die HÖHLE.", "Die STRASSE und die straße.", "Eldmoor-Brücke, Tamara, mara!", "IDRIS und ıdris, ödön",
            "ἀθηνᾶ und ΠΈΤΡΟΣ", "Jörg  der\nZweite kam", "abc ab bc", "Großes ẞ und SS", "добрыня пришёл", "ann-marie and Ann Marie", "der\u00ADSchmied hämmert",
        ];
        foreach (var text in texts)
        {
            Assert.Equal(Naive(entries, text), matcher.Find(text));
        }
        Assert.Equal([1L, 2L], matcher.Find("Höhle und jörg").OrderBy(id => id));
    }

    [Fact]
    public void The_alias_automaton_matches_a_thousand_cards_over_sixty_thousand_characters_quickly()
    {
        var random = new Random(19);
        string Word() => string.Concat(Enumerable.Range(0, random.Next(4, 9)).Select(_ => (char)('a' + random.Next(26))));
        var cards = Enumerable.Range(1, 1000).Select(n => (Id: (long)n, Terms: Enumerable.Range(0, 9).Select(_ => $"{Word()} {Word()}").ToList())).ToList();
        var words = new List<string>();
        while (words.Sum(w => w.Length + 1) < 60_000)
        {
            words.Add(Word());
        }
        foreach (var term in cards.Take(50).Select(c => c.Terms[0]))
        {
            words.Insert(random.Next(words.Count), term);
        }
        var text = string.Join(' ', words);

        var build = Stopwatch.StartNew();
        var matcher = new AliasMatcher(cards.Select(c => (c.Id, c.Terms.AsEnumerable())));
        build.Stop();
        matcher.Find("warm up");
        var find = Stopwatch.StartNew();
        var found = matcher.Find(text);
        find.Stop();

        Assert.Equal(9000, matcher.TermCount);
        Assert.Superset(Enumerable.Range(1, 50).Select(n => (long)n).ToHashSet(), found.ToHashSet());
        Assert.True(text.Length >= 60_000);
        // #18's term-by-term search took about a second for this in Debug; one pass of the automaton takes milliseconds.
        Assert.True(find.ElapsedMilliseconds < 250, $"Finding took {find.ElapsedMilliseconds} ms.");
        Assert.True(build.ElapsedMilliseconds < 2000, $"Building took {build.ElapsedMilliseconds} ms.");
    }
}
