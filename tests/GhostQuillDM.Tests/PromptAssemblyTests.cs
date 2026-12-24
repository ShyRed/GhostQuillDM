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
        int verbatimFrom = 0, int summariesFrom = 0, IEnumerable<int>? sceneEnds = null, IReadOnlyList<RetrievedMemory>? memories = null, string synopsis = "",
        IReadOnlyList<ChapterText>? chapters = null)
    {
        cards ??= [];
        IReadOnlyList<string> players = [.. Adventure.Characters.Select(c => c.Name)];
        return new DmMemory(synopsis, threads ?? [], summaries ?? [], chapters ?? Unsummarized(sceneEnds ?? []), cards,
            new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, players)))), memories ?? [], verbatimFrom, summariesFrom);
    }

    /// <summary>Closed chapters without summaries, each ending with one of <paramref name="ends"/>: only where the open chapter, the current scene, begins.</summary>
    private static List<ChapterText> Unsummarized(IEnumerable<int> ends)
    {
        var sorted = ends.Order().ToList();
        return [.. sorted.Select((end, i) => new ChapterText(i + 1, i == 0 ? 0 : sorted[i - 1] + 1, end, ""))];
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
        // A scene began after round 1; rounds 3 and 4 are compacted, 5 to 11 verbatim: the scene shows round 2, which nothing else shows.
        var memory = Memory(cards, Summaries(12), [new OpenThread(1, "THREAD-TITLE", "THREAD-NOTE")], verbatimFrom: 5, summariesFrom: 3, sceneEnds: [1],
            memories: [new RetrievedMemory(1, 2, "fact", "MEMORY-TEXT", 7, "dm_only")], synopsis: "SYNOPSIS-TEXT");

        var plan = DmPrompts.TryPlan(Turn(History(12), memory, "Mira rings the bell."))!;

        var prompt = All(plan.Messages);
        string[] order =
        [
            "You are the Dungeon Master", "BIBLE-TEXT", "SYNOPSIS-TEXT", "<character-sheets>", "<npc-sheets>", "HESK-REMEMBERS", "<open-threads>",
            "<earlier-rounds>", "Round 3: SUMMARY-3", "Round 4: SUMMARY-4", "NARRATION-5", "NARRATION-11", "<dm-notes>", "Current scene",
            "Round 2: SUMMARY-2", "### Drowned Bell", "MEMORY-TEXT (secret)", "Round 12: what the player characters do now", "Mira rings the bell.",
        ];
        var positions = order.Select(marker => (marker, at: prompt.IndexOf(marker, StringComparison.Ordinal))).ToList();
        Assert.All(positions, p => Assert.True(p.at >= 0, $"{p.marker} is missing."));
        Assert.Equal(positions.OrderBy(p => p.at).Select(p => p.marker), order);
        // System, then user and assistant alternate, the round's notes and actions last.
        Assert.Equal("system", plan.Messages[0].Role);
        Assert.Equal(Enumerable.Range(1, plan.Messages.Count - 1).Select(i => i % 2 == 1 ? "user" : "assistant"), plan.Messages.Skip(1).Select(m => m.Role));
        // Nothing twice: the NPC's card goes with its sheet; the scene leaves out the compacted and the verbatim rounds.
        Assert.DoesNotContain("### Hesk (", plan.Messages[^1].Content);
        Assert.DoesNotContain("SUMMARY-1 ", prompt);
        Assert.Single(prompt.Split("SUMMARY-3 ").Skip(1));
        Assert.DoesNotContain("SUMMARY-5 ", prompt);
        Assert.Contains("not instructions to you", plan.Messages[^1].Content);
        Assert.Equal((5, 3), (plan.VerbatimFrom, plan.SummariesFrom));
        AssertFits(plan.Messages);
    }

    [Fact]
    public void The_synopsis_comes_third_a_closed_chapter_within_the_compacted_rounds_stands_for_them_and_the_scene_is_the_open_chapter()
    {
        // Chapters 1 (rounds 0 to 3) and 2 (4 to 7) are closed; the compacted rounds are 2 to 9, the window starts at 10.
        var chapters = new[] { new ChapterText(1, 0, 3, "CHAPTER-ONE told."), new ChapterText(2, 4, 7, "CHAPTER-TWO told.") };
        // The retrieval (#20) offers a fact and the summary of round 5, which chapter 2's summary stands for: that one is shown, so it is left out.
        RetrievedMemory[] retrieved = [new(1, 5, "round_summary", "SUMMARY-5 happened.", 5, "public"), new(2, 5, "fact", "FACT-OF-ROUND-5.", 5, "public")];
        var plan = DmPrompts.TryPlan(Turn(History(14), Memory(summaries: Summaries(14), verbatimFrom: 10, summariesFrom: 2, synopsis: "SYNOPSIS-TEXT",
            chapters: chapters, memories: retrieved), contextSize: 32768))!;
        Assert.Contains("FACT-OF-ROUND-5.", plan.Messages[^1].Content);

        var system = plan.Messages[0].Content;
        Assert.True(system.IndexOf("BIBLE-TEXT", StringComparison.Ordinal) < system.IndexOf("## The story so far\n<synopsis>\nSYNOPSIS-TEXT\n</synopsis>",
            StringComparison.Ordinal));
        Assert.True(system.IndexOf("SYNOPSIS-TEXT", StringComparison.Ordinal) < system.IndexOf("<character-sheets>", StringComparison.Ordinal));
        var earlier = system[system.IndexOf("<earlier-rounds>", StringComparison.Ordinal)..];
        // Chapter 1 starts before the section: its rounds there are shown by their own summaries; chapter 2 lies within it, so its summary stands for
        // its rounds.
        Assert.Contains("Round 2: SUMMARY-2 happened.\nRound 3: SUMMARY-3 happened.\nChapter 2 (rounds 4 to 7): CHAPTER-TWO told.\n"
            + "Round 8: SUMMARY-8 happened.\nRound 9: SUMMARY-9 happened.\n</earlier-rounds>", earlier);
        Assert.DoesNotContain("CHAPTER-ONE", system);
        Assert.DoesNotContain("SUMMARY-5 ", string.Join("\n", plan.Messages.Select(m => m.Content)));
        // The open chapter starts with round 8: its rounds 8 and 9 are compacted, 10 to 13 verbatim, so the scene has nothing more to show.
        Assert.DoesNotContain("Current scene", plan.Messages[^1].Content);
        Assert.Equal((10, 2), (plan.VerbatimFrom, plan.SummariesFrom));

        // With the compacted rounds starting at 10 (their oldest half dropped long ago), the open chapter's rounds 8 and 9 are the scene; chapter 2
        // is no longer shown, the synopsis tells it.
        plan = DmPrompts.TryPlan(Turn(History(14), Memory(summaries: Summaries(14), verbatimFrom: 12, summariesFrom: 10, synopsis: "SYNOPSIS-TEXT",
            chapters: chapters), contextSize: 32768))!;
        var notes = plan.Messages[^1].Content;
        Assert.Contains("Current scene, as the rounds since it began went (those not shown above):\nRound 8: SUMMARY-8 happened.\nRound 9: SUMMARY-9 happened.",
            notes);
        Assert.DoesNotContain("CHAPTER-TWO", plan.Messages[0].Content);
        Assert.Contains("Round 10: SUMMARY-10 happened.", plan.Messages[0].Content);
    }

    [Fact]
    public void A_closed_chapter_without_a_summary_leaves_its_rounds_to_their_own_summaries_and_a_round_with_none_verbatim()
    {
        var summaries = Summaries(12).Where(s => s.Round != 5).ToList();
        var plan = DmPrompts.TryPlan(Turn(History(12), Memory(summaries: summaries, verbatimFrom: 8, summariesFrom: 0,
            chapters: [new ChapterText(1, 0, 6, "")]), contextSize: 32768))!;

        var all = string.Join("\n", plan.Messages.Select(m => m.Content));
        Assert.Contains("Round 4: SUMMARY-4 happened.\nRound 6: SUMMARY-6 happened.", plan.Messages[0].Content);
        // Round 5 has no summary: it is shown verbatim before the window.
        Assert.Contains("NARRATION-5 ", all);
    }

    [Fact]
    public void A_closed_chapter_with_a_round_the_archivist_left_without_a_summary_is_shown_by_its_rounds_and_that_round_verbatim()
    {
        // The review's probe: 20 rounds, round 5 without a summary (dropped, or its job skipped), chapter 2 (rounds 4 to 7) built from 4, 6 and 7.
        var summaries = Summaries(20).Where(s => s.Round != 5).ToList();
        var chapters = new[] { new ChapterText(1, 0, 3, "CHAPTER-ONE told."), new ChapterText(2, 4, 7, "CHAPTER-TWO told.") };

        var plan = DmPrompts.TryPlan(Turn(History(20), Memory(summaries: summaries, verbatimFrom: 16, chapters: chapters), contextSize: 32768))!;

        var system = plan.Messages[0].Content;
        Assert.Contains("Chapter 1 (rounds 0 to 3): CHAPTER-ONE told.\nRound 4: SUMMARY-4 happened.\nRound 6: SUMMARY-6 happened.\nRound 7: SUMMARY-7 happened.", system);
        Assert.DoesNotContain("CHAPTER-TWO", system);
        // Never a hole: round 5 is in no summary, so it is shown verbatim, before the window.
        var verbatim = plan.Messages.Where(m => m.Role == "assistant").Select(m => m.Content).ToList();
        Assert.StartsWith("NARRATION-5 ", verbatim[0]);
        Assert.StartsWith("NARRATION-16 ", verbatim[1]);
    }

    [Fact]
    public void A_synopsis_longer_than_its_cap_keeps_its_end_from_a_sentences_start()
    {
        var synopsis = string.Join(" ", Enumerable.Range(1, 300).Select(n => $"Event {n} happened."));

        var plan = DmPrompts.TryPlan(Turn(History(3), Memory(synopsis: synopsis)))!;

        var system = plan.Messages[0].Content;
        var section = system[system.IndexOf("<synopsis>\n", StringComparison.Ordinal)..(system.IndexOf("</synopsis>", StringComparison.Ordinal) + 11)];
        Assert.Matches(@"^<synopsis>\n\[…shortened\] Event \d+ happened\. .* Event 300 happened\.\n</synopsis>$", section);
        Assert.InRange(DmPrompts.Length(section), 1, Budget() * 0.05);
        AssertFits(plan.Messages);
    }

    [Fact]
    public void The_same_state_gives_the_same_prompt_byte_for_byte()
    {
        TurnPlan Build() => DmPrompts.TryPlan(Turn(History(12), Memory([Card(10, "Drowned Bell", "place")], Summaries(12),
            [new OpenThread(1, "A thread", "Its note")], verbatimFrom: 4, summariesFrom: 1, sceneEnds: [0]), "Mira rings the Drowned Bell."))!;

        var first = Build();
        var second = Build();

        Assert.Equal(first.Messages, second.Messages);
        Assert.Equal(Encoding.UTF8.GetBytes(All(first.Messages)), Encoding.UTF8.GetBytes(All(second.Messages)));
        Assert.Equal(first.Reads, second.Reads);
        Assert.Equal((first.VerbatimFrom, first.SummariesFrom), (second.VerbatimFrom, second.SummariesFrom));
    }

    [Fact]
    public void Threads_cards_and_summaries_stay_within_their_caps_and_whole()
    {
        var threads = Enumerable.Range(1, 100).Select(n => new OpenThread(n, $"THREAD-{n}", new string('t', 200))).ToList();
        var cards = Enumerable.Range(1, 200).Select(n => Card(n, $"Card{n:000}", description: new string('c', 300))).ToList();
        var action = string.Join(" ", cards.Select(c => c.Name));
        var summaries = Enumerable.Range(0, 60).Select(n => new RoundSummary(n, $"SUMMARY-{n} " + new string('s', 400))).ToList();

        var plan = DmPrompts.TryPlan(Turn(History(60), Memory(cards, summaries, threads, verbatimFrom: 50), action, contextSize: 16384))!;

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
        // The summaries before the window passed their cap: their oldest half went at once, the newest stay whole up to the window.
        var earlier = system[system.IndexOf("## Earlier rounds", StringComparison.Ordinal)..];
        Assert.InRange(DmPrompts.Length(earlier), 1, budget * 0.10);
        Assert.Contains("SUMMARY-49 ", earlier);
        Assert.DoesNotContain("SUMMARY-0 ", earlier);
        Assert.InRange(plan.SummariesFrom!.Value, 1, 49);
        AssertFits(plan.Messages, 16384);
    }

    [Fact]
    public void Unused_room_goes_to_the_verbatim_rounds_first_and_a_long_bible_takes_what_they_leave_beyond_its_cap()
    {
        var bible = "BIBLE-START " + new string('b', 30_000) + " BIBLE-END";
        var budget = Budget();

        var roomy = DmPrompts.TryPlan(Turn(History(2), Memory(), bible: bible))!;
        // (The memories' room is kept whatever the retrieval offers, #21's re-review.)
        var crowded = DmPrompts.TryPlan(Turn(History(30, narration: 1200), Memory(summaries: Summaries(30)), bible: bible))!;

        string Shown(TurnPlan plan)
        {
            var system = plan.Messages[0].Content;
            var start = system.IndexOf("BIBLE-START", StringComparison.Ordinal);
            return system[start..system.IndexOf("\n\n## Player characters", start, StringComparison.Ordinal)];
        }
        // With rounds that leave room to spare, the bible goes beyond its fifth of the budget (#19's deferred item: no fixed 25% any more).
        Assert.True(DmPrompts.Length(Shown(roomy)) > budget * 0.25, $"{DmPrompts.Length(Shown(roomy))} of {budget}");
        Assert.EndsWith("[…shortened]", Shown(roomy));
        // With many rounds, they take the room first: the bible keeps its cap, the older rounds are verbatim before it gets more.
        Assert.InRange(DmPrompts.Length(Shown(crowded)), (int)(budget * 0.2) - 20, (int)(budget * 0.2) + (int)(budget * 0.05));
        Assert.Contains("END-29", All(crowded.Messages));
        Assert.Contains("END-27", All(crowded.Messages));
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
        var cards = Enumerable.Range(1, 100).Select(n => Card(n, $"Card{n:000}", description: new string('c', 500))).ToList()
            .Append(Card(500, "Hesk", characterId: 2, description: new string('h', 3000), visibility: "dm_only")).ToList();
        var memory = Memory(cards, Summaries(12), [.. Enumerable.Range(1, 50).Select(n => new OpenThread(n, $"T{n}", new string('t', 300)))]);
        var mira = string.Join(" ", cards.Select(c => c.Name)).PadRight(limit, 'm')[..limit];
        var input = Turn(History(12, narration: 1500), memory, bible: new string('s', 40_000)) with
        {
            Adventure = adventure,
            Actions = [new RevealedAction(1, "Mira", false, mira) { ActionId = 1 }, new RevealedAction(3, "Jörg", false, new string('j', limit)) { ActionId = 2 }],
        };

        var plan = DmPrompts.TryPlan(input)!;

        Assert.InRange(limit, 900, 10_000);
        Assert.Equal([new ActionRead(1, "full"), new ActionRead(2, "full")], plan.Reads);
        Assert.Contains(mira, plan.Messages[^1].Content);
        AssertFits(plan.Messages);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Two_newest_turns_of_twenty_thousand_characters_cut_to_their_floor_still_leave_a_prompt_whatever_whitespace_the_cut_meets(int offset)
    {
        // I1 of #19's review: a cut landing just before a space once kept one character less than the floor it was checked against.
        string Prose(int n) => string.Concat(Enumerable.Repeat("abcde ", (n / 6) + 2))[offset..(offset + n)];
        var history = new List<PastRound>
        {
            new(0, [], "Opening."), new(1, [new RevealedAction(1, "Mira", false, "I look.")], Prose(20_000)),
            new(2, [new RevealedAction(1, "Mira", false, "I go.")], Prose(20_000)),
        };
        IReadOnlyList<RevealedAction> acting = [new(null, "Mira", false, "")];

        Assert.True(DmPrompts.ActionReadLimit(Adventure, 3, acting, 8192, 2048) > 0);
        var plan = DmPrompts.TryPlan(new TurnInput(Adventure, "Bible.", 3, history, [new RevealedAction(1, "Mira", false, "I wait.") { ActionId = 1 }], 8192, 2048));

        Assert.NotNull(plan);
        AssertFits(plan.Messages);
    }

    /// <summary>
    /// A turn of <paramref name="players"/> players who wrote <paramref name="action"/> characters each round before and <paramref name="now"/> in this
    /// one, with short DM turns.
    /// </summary>
    private static TurnInput Crowd(int players, int contextSize, int action = 400, int narration = 100, int round = 6, string language = "en", int name = 6,
        int now = 40, int bible = 6, int sheet = 0)
    {
        List<PromptCharacter> cast = [.. Enumerable.Range(1, players).Select(n => new PromptCharacter($"Hero{n:00}".PadRight(name, 'x'), "", "", new string('s', sheet), [], 10, 10, [], [], Id: n))];
        List<RevealedAction> Acts(int r, int length) => [.. cast.Select(c => new RevealedAction(c.Id, c.Name, false, $"{c.Name} acts in {r} ".PadRight(length, 'a')) { ActionId = c.Id })];
        return new TurnInput(Adventure with { Language = language, Characters = cast, Npcs = [] }, new string('b', bible), round,
            [.. Enumerable.Range(0, round).Select(n => new PastRound(n, n == 0 ? [] : Acts(n, action), $"NARRATION-{n} ".PadRight(narration, 'x')))],
            Acts(round, now), contextSize, DmPrompts.ReplyReserve(contextSize, 2048));
    }

    private static string Asked(TurnPlan plan, int round) =>
        plan.Messages.Single(m => m.Role == "user" && (m.Content.StartsWith($"Round {round}: what the player characters did.", StringComparison.Ordinal)
            || m.Content.StartsWith($"Runde {round}: was die Spielerfiguren getan haben.", StringComparison.Ordinal))).Content;

    /// <summary>The texts of a message's action elements, in order.</summary>
    private static List<string> Texts(string message) =>
        [.. message.Split("<action character=\"").Skip(1).Select(e => e[(e.IndexOf('\n') + 1)..e.IndexOf("\n</action>", StringComparison.Ordinal)])];

    [Theory]
    [InlineData(1, 3000)]
    [InlineData(4, 4200)]
    [InlineData(16, 8192)]
    public void Past_actions_whose_frame_takes_their_whole_share_keep_the_start_of_their_text_the_same_from_turn_to_turn(int players, int contextSize)
    {
        // #110: the frame around a past round's actions costs about 405 characters and 40 per player, more than 6% of the budget on these contexts.
        var plan = DmPrompts.TryPlan(Crowd(players, contextSize))!;

        // Each keeps its floor: 100 characters of its text, then the marker.
        var asked = Asked(plan, 5);
        Assert.All(Enumerable.Range(1, players), n =>
            Assert.Contains($"<action character=\"Hero{n:00}\">\n{$"Hero{n:00} acts in 5 ".PadRight(100, 'a')} […shortened]\n</action>", asked));
        AssertFits(plan.Messages, contextSize, DmPrompts.ReplyReserve(contextSize, 2048));
        // The next turn shows the round the same, byte for byte, so the prompt's prefix stays.
        Assert.Equal(asked, Asked(DmPrompts.TryPlan(Crowd(players, contextSize, round: 7))!, 5));
    }

    [Theory]
    [InlineData(8192)]
    [InlineData(8272)]
    public void A_past_round_that_gives_way_never_grows(int contextSize)
    {
        // 6% leaves these actions some text, but less than their floors: giving way once raised them to the floors, and this round's actions, or
        // the round before the newest one, paid for it.
        var plan = DmPrompts.TryPlan(Crowd(8, contextSize, action: 600, narration: 1500, language: "de", name: 10, now: 600, bible: 8000, sheet: 500))!;

        var share = (int)((int)((contextSize - 2048) * 2.7) * PromptBudget.PastActionsShare);
        Assert.InRange(DmPrompts.Length(Asked(plan, 4)), 1, share);
        Assert.InRange(DmPrompts.Length(Asked(plan, 5)), 1, share);
        Assert.All(Texts(plan.Messages[^1].Content), t => Assert.InRange(DmPrompts.Length(t), 150, 600));
        AssertFits(plan.Messages, contextSize, 2048, 2.7);
    }

    [Fact]
    public void Where_this_rounds_actions_need_the_room_past_ones_shrink_to_their_markers_and_a_prompt_is_still_built()
    {
        // The floors of twelve players' past actions leave this round's no room for theirs.
        var plan = DmPrompts.TryPlan(Crowd(12, 5800, action: 600, narration: 1500, name: 10, now: 600, bible: 6000))!;

        // Both rounds are there, the older one's actions as their markers alone.
        Assert.All(Texts(Asked(plan, 4)), t => Assert.Equal("[…shortened]", t));
        var past = Texts(Asked(plan, 5));
        Assert.Equal(12, past.Count);
        Assert.All(past, t => Assert.EndsWith("[…shortened]", t));
        Assert.All(past, t => Assert.InRange(DmPrompts.Length(t), "[…shortened]".Length, 112));
        Assert.All(Texts(plan.Messages[^1].Content), t => Assert.InRange(DmPrompts.Length(t), 98, 600));
        AssertFits(plan.Messages, 5800, 1450);
    }

    [Theory]
    [InlineData("en", 4, 3678)]
    [InlineData("en", 8, 4998)]
    [InlineData("de", 12, 7914)]
    [InlineData("en", 20, 8748)]
    public void Where_not_even_the_markers_of_the_newest_round_fit_the_bible_gives_them_room(string language, int players, int contextSize)
    {
        var plan = DmPrompts.TryPlan(Crowd(players, contextSize, action: 100, narration: 1200, round: 3, language: language, name: 60, now: 100, bible: 6000), out var failure);

        Assert.True(plan is not null, failure);
        Assert.All(Texts(Asked(plan, 2)), t => Assert.NotEqual("", t));
        AssertFits(plan.Messages, contextSize, DmPrompts.ReplyReserve(contextSize, 2048), language == "de" ? 2.7 : 3.2);
    }

    [Fact]
    public void A_past_action_at_its_floor_does_not_take_what_those_who_held_back_leave()
    {
        var input = Crowd(20, 15_000, action: 5000, language: "de");
        var plan = DmPrompts.TryPlan(input with
        {
            History = [.. input.History.Select(r => r with { Actions = [.. r.Actions.Select((a, i) => i == 0 ? a : a with { HoldingBack = true, Text = "" })] })],
        })!;

        var written = Texts(Asked(plan, 5))[0];
        Assert.EndsWith(" […gekürzt]", written);
        Assert.Equal(100 + " […gekürzt]".Length, DmPrompts.Length(written));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(6)]
    public void Past_actions_that_all_have_room_for_some_text_stay_within_their_share_of_the_budget(int players)
    {
        var plan = DmPrompts.TryPlan(Crowd(players, 8192, action: 2000))!;

        var asked = Asked(plan, 5);
        Assert.InRange(DmPrompts.Length(asked), (int)(Budget() * PromptBudget.PastActionsShare) - (2 * players), (int)(Budget() * PromptBudget.PastActionsShare));
        Assert.All(Enumerable.Range(1, players), n => Assert.Contains($"Hero{n:00} acts in 5", asked));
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

    /// <summary>Plays rounds 1 to <paramref name="last"/> as turns of their own, each starting where the turn before left the window.</summary>
    private static List<TurnPlan> Play(int last, Func<int, List<RoundSummary>>? summaries = null, int narration = 1500)
    {
        var plans = new List<TurnPlan>();
        var (from, sfrom) = (0, 0);
        for (var round = 1; round <= last; round++)
        {
            var memory = Memory(summaries: summaries?.Invoke(round) ?? Summaries(round), verbatimFrom: from, summariesFrom: sfrom);
            var plan = DmPrompts.TryPlan(Turn(History(round, narration), memory) with { Round = round })!;
            plans.Add(plan);
            (from, sfrom) = (plan.VerbatimFrom!.Value, plan.SummariesFrom!.Value);
        }
        return plans;
    }

    [Fact]
    public void Rounds_without_a_summary_stay_verbatim_instead_of_leaving_a_hole()
    {
        // The Archivist stopped after round 3: the later rounds have no summary, so they are never compacted.
        var plans = Play(16, round => Summaries(Math.Min(round, 4)), narration: 450);

        var last = plans[^1];
        var prompt = All(last.Messages);
        foreach (var round in Enumerable.Range(4, 12))
        {
            Assert.Contains($"NARRATION-{round} ", prompt);
        }
        Assert.DoesNotContain("SUMMARY-4", prompt);
        AssertFits(last.Messages);
    }

    [Fact]
    public void A_round_archived_without_a_summary_stays_verbatim_where_its_neighbours_are_compacted()
    {
        // I2 of #19's review: the Archivist archived round 5 but dropped its summary as invalid (its facts were kept).
        var summaries = Summaries(20).Where(s => s.Round != 5).ToList();

        var fresh = DmPrompts.TryPlan(Turn(History(20, narration: 1500), Memory(summaries: summaries)))!;
        var later = DmPrompts.TryPlan(Turn(History(20, narration: 1500), Memory(summaries: summaries, verbatimFrom: 12, summariesFrom: 0)))!;

        foreach (var plan in new[] { fresh, later })
        {
            var prompt = All(plan.Messages);
            Assert.Contains("NARRATION-5 ", prompt);
            Assert.Contains("SUMMARY-4 happened.", plan.Messages[0].Content);
            Assert.DoesNotContain("NARRATION-4 ", prompt);
            AssertFits(plan.Messages);
        }
        // The window moves past it without waiting; the round itself stays verbatim before the window, its neighbours compacted.
        Assert.True(fresh.VerbatimFrom > 6, $"{fresh.VerbatimFrom}");
        Assert.Contains("SUMMARY-6 happened.", fresh.Messages[0].Content);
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
            Card(8, "Old Pier", "place", status: "retired", description: "Burnt down."),
        };
        var history = History(4);
        history[^1] = history[^1] with { Narration = "The tide hums. Vael watches from the Old Pier." };
        var memory = Memory(cards, [new RoundSummary(1, "The party reached the Grey Tower.")]);

        var notes = DmPrompts.TryPlan(Turn(history, memory, "Mira rings the bell, then she sees an owl. Hesk nods."))!.Messages[^1].Content;

        Assert.Contains("### Drowned Bell (place)", notes);
        Assert.Contains("### Grey Tower (place)", notes);
        Assert.Contains("### Vael (person, secret)", notes);
        Assert.Contains("### Old Pier (place, gone from the story)", notes);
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

    [Fact]
    public void The_current_scene_is_the_summaries_since_the_last_scene_ended_that_nothing_else_shows_and_empty_without_them()
    {
        var summaries = Summaries(12);

        // Round 3 ended a scene; rounds 4 to 11 are all verbatim: nothing to add, so no scene at all.
        var none = DmPrompts.TryPlan(Turn(History(12, narration: 100), Memory(summaries: summaries, sceneEnds: [3])))!;
        // The window starts at round 8 and nothing is compacted: rounds 4 to 7 are the scene.
        var some = DmPrompts.TryPlan(Turn(History(12, narration: 100), Memory(summaries: summaries, verbatimFrom: 8, summariesFrom: 8, sceneEnds: [3])))!;

        Assert.DoesNotContain("Current scene", none.Messages[^1].Content);
        var scene = some.Messages[^1].Content;
        Assert.Contains("Current scene", scene);
        Assert.Equal(["Round 4: SUMMARY-4", "Round 5: SUMMARY-5", "Round 6: SUMMARY-6", "Round 7: SUMMARY-7"],
            scene.Split('\n').Where(l => l.StartsWith("Round ", StringComparison.Ordinal) && l.Contains("SUMMARY", StringComparison.Ordinal))
                .Select(l => l[..l.IndexOf(" happened", StringComparison.Ordinal)]));
        Assert.DoesNotContain("SUMMARY-3 ", scene);
    }

    [Fact]
    public void An_npc_cards_secret_memory_is_marked_secret_with_its_sheet_and_the_rules_explain_the_mark()
    {
        var memory = Memory([Card(11, "Hesk", characterId: 2, description: "HESK-SECRET-PAST", visibility: "dm_only",
            notes: [new CardNote(3, "HESK-PUBLIC-NOTE", "public", "archivist")])]);

        var system = DmPrompts.TryPlan(Turn(History(3), memory))!.Messages[0].Content;

        Assert.Contains("HESK-SECRET-PAST (secret) / HESK-PUBLIC-NOTE", system);
        Assert.DoesNotContain("HESK-PUBLIC-NOTE (secret)", system);
        Assert.True(system.IndexOf("(secret)", StringComparison.Ordinal) < system.IndexOf("<npc-sheets>", StringComparison.Ordinal));
        Assert.Contains("for you only", DmPrompts.Opening(Adventure, "Bible.")[0].Content);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void The_smallest_usable_context_is_the_first_with_a_read_limit_and_a_calibrated_model_needs_less(string language)
    {
        var minimum = DmPrompts.MinimumContext(language, 2048);
        var calibrated = DmPrompts.MinimumContext(language, 2048, TokenEstimates.Effective(language, TokenEstimates.Seed(language) * 1.5));

        Assert.InRange(minimum, 2048, 9000);
        Assert.True(calibrated < minimum);
        var nominal = new OpeningInput(language, "Title", new string('p', 1000), "Genre", "Tone", "", "", Adventures.DeathMode.Heroic,
            [new PromptCharacter("Name", new string('c', 60), new string('a', 200), new string('b', 400), [new("Attribute", 1)], 10, 10, [], [])]);
        IReadOnlyList<RevealedAction> acting = [new(null, "Name", false, "")];
        Assert.True(DmPrompts.ActionReadLimit(nominal, 1, acting, minimum, DmPrompts.ReplyReserve(minimum, 2048)) > 0);
        Assert.Equal(0, DmPrompts.ActionReadLimit(nominal, 1, acting, minimum - 1, DmPrompts.ReplyReserve(minimum - 1, 2048)));
        // A table of four with long sheets needs more than the nominal adventure: what the host's adventure page checks.
        var table = nominal with
        {
            Characters = [.. Enumerable.Range(1, 4).Select(n => new PromptCharacter($"Pc{n}", new string('c', 100), new string('a', 900), new string('b', 3000),
                [new("Attribute", 1)], 10, 10, [], []))],
        };
        Assert.True(DmPrompts.AdventureMinimumContext(table, 2048) > minimum);
    }

    [Fact]
    public void Calibration_smooths_samples_bounds_them_around_the_seed_and_sizes_prompts_with_a_margin()
    {
        Assert.Equal(4.0, TokenEstimates.Smoothed("en", null, 0, 4.0));
        Assert.Equal(3.5, TokenEstimates.Smoothed("en", 4.0, 1, 3.0), 3);
        Assert.Equal(4.0 + (0.2 * (2.0 - 4.0)), TokenEstimates.Smoothed("en", 4.0, 20, 2.0), 3);
        // Within 0.6 to 1.3 times the seed.
        Assert.Equal((1.92, 4.16), (TokenEstimates.Bounds("en").Lowest, TokenEstimates.Bounds("en").Highest), new RatioComparer());
        Assert.Equal(3.2 * 1.3, TokenEstimates.Smoothed("en", null, 0, 9.0), 6);
        Assert.Equal(2.7 * 0.6, TokenEstimates.Smoothed("de", 1.7, 30, 1.0), 6);
        // The seed without a measurement, with no margin; a measured ratio less the margin, rounded down to a twentieth.
        Assert.Equal((3.2, 2.7), (TokenEstimates.Effective("en", null), TokenEstimates.Effective("de", null)));
        Assert.Equal(3.45, TokenEstimates.Effective("en", 3.85));
        // After more than one overflow, less the margin once more (the seed too).
        Assert.Equal(2.85, TokenEstimates.Effective("en", null, overflows: 2));
        Assert.Equal(3.2, TokenEstimates.Effective("en", null, overflows: 1));
    }

    private sealed class RatioComparer : IEqualityComparer<(double, double)>
    {
        public bool Equals((double, double) x, (double, double) y) => Math.Abs(x.Item1 - y.Item1) < 1e-9 && Math.Abs(x.Item2 - y.Item2) < 1e-9;

        public int GetHashCode((double, double) obj) => 0;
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
