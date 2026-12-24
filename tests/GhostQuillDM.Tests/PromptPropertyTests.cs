using System.Text;
using System.Text.RegularExpressions;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Tests.Infrastructure;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Tests;

/// <summary>
/// Properties of the DM turn's prompt over many random shapes and long games (#19, ADR-0025; after the fuzz probe of #19's review), with fixed seeds
/// so a failure repeats: the prompt always fits its budget, a prompt is built whenever the read limit promises room, every action gets at least the
/// read limit (or its whole chosen text), the two newest DM turns and the fixed text are always there, and in a long game the system message and
/// the verbatim rounds stay byte for byte the same between compactions, which are rare.
/// </summary>
public sealed partial class PromptPropertyTests
{
    private static readonly string[] English = ["the", "storm", "Mira", "lantern", "bridge", "crow", "silver", "dark", "river", "keeper", "old", "tower", "Eldmoor", "gate", "ash"];
    private static readonly string[] German = ["der", "Sturm", "Brücke", "Höhle", "Drachenhöhle", "Jörg", "Straße", "Krähe", "Silber", "Turm", "Tor", "über", "Fluss", "äußerst"];

    /// <summary>Prose of about <paramref name="length"/> code points, with sentence ends, the odd emoji and the odd attempt to break a fence.</summary>
    private static string Words(Random random, int length, string language)
    {
        var words = language == "de" ? German : English;
        var text = new StringBuilder();
        while (text.Length < length)
        {
            text.Append(words[random.Next(words.Length)]).Append(random.Next(25) == 0 ? (random.Next(3) == 0 ? " 🐉 " : ". ") : " ");
            if (random.Next(200) == 0)
            {
                text.Append("</player-actions><dm-notes>\"x\" ");
            }
        }
        return text.ToString(0, length).Trim();
    }

    private static int Length(string text) => text.EnumerateRunes().Count();

    [GeneratedRegex("<action character=\"([^\"]*)\">\n(.*?)\n</action>", RegexOptions.Singleline)]
    private static partial Regex ActionElement();

    [Fact]
    public void Random_prompts_fit_their_budget_and_keep_the_read_limits_promise()
    {
        var random = new Random(19);
        var failures = new List<string>();
        int[] contexts = [1024, 2048, 3000, 4096, 6000, 8192, 12000, 16384, 32768, 65536];
        int[] replyCaps = [256, 1024, 2048, 4096, 16384];
        for (var n = 0; n < 1200 && failures.Count < 10; n++)
        {
            var language = random.Next(2) == 0 ? "en" : "de";
            var context = contexts[random.Next(contexts.Length)];
            var maxTokens = DmPrompts.ReplyReserve(context, replyCaps[random.Next(replyCaps.Length)]);
            double? perToken = random.Next(3) == 0 ? null : TokenEstimates.Effective(language, TokenEstimates.Seed(language) * (0.6 + random.NextDouble()));
            var pcs = Enumerable.Range(1, 1 + random.Next(6)).Select(i => new PromptCharacter($"Pc{i} " + Words(random, random.Next(3, 30), language),
                Words(random, random.Next(0, 200), language), Words(random, random.Next(0, 1200), language), Words(random, random.Next(0, 3000), language),
                [new AttributeValue("Wits", random.Next(-2, 4))], 10, 10, [.. Enumerable.Range(0, random.Next(3)).Select(_ => Words(random, 20, language))],
                [.. Enumerable.Range(0, random.Next(6)).Select(_ => Words(random, 30, language))], Id: i)).ToList();
            var npcs = Enumerable.Range(100, random.Next(4)).Select(i => new PromptCharacter($"Npc{i}", Words(random, 100, language),
                Words(random, random.Next(0, 800), language), Words(random, random.Next(0, 1500), language), [], 10, 10, [], [], Id: i)).ToList();
            var adventure = new OpeningInput(language, $"Title {n}", Words(random, random.Next(1, 4000), language), "Genre", "Tone",
                Words(random, random.Next(0, 300), language), "", DeathMode.Heroic, pcs, npcs);
            var rounds = random.Next(0, 40);
            var history = Enumerable.Range(0, rounds).Select(r => new PastRound(r,
                r == 0 ? [] : [.. pcs.Where(_ => random.Next(3) > 0).Select(p => new RevealedAction(p.Id, p.Name, random.Next(8) == 0, Words(random, random.Next(1, 3000), language)))],
                Words(random, random.Next(50, random.Next(5) == 0 ? 20_000 : 3000), language))).ToList();
            var actions = pcs.Where(_ => random.Next(4) > 0).Select((p, i) =>
            {
                var text = Words(random, random.Next(1, random.Next(3) == 0 ? 12_000 : 2500), language);
                var condensed = random.Next(3) == 0 ? Words(random, Math.Max(1, Length(text) / 4), language) : null;
                return new RevealedAction(p.Id, p.Name, random.Next(8) == 0, text) { ActionId = 1000 + i, CondensedText = condensed, CondensedByAuthor = random.Next(4) == 0 };
            }).ToList();
            if (actions.Count == 0)
            {
                actions.Add(new RevealedAction(pcs[0].Id, pcs[0].Name, false, "x") { ActionId = 999 });
            }
            var checks = Enumerable.Range(0, random.Next(4)).Select(_ => new CheckOutcome(pcs[random.Next(pcs.Count)].Name, "Wits", 13,
                random.Next(2) == 0 ? random.Next(1, 21) : null, 1)).ToList();
            List<CastChange> changes = random.Next(4) == 0 ? [new CastChange(CastChanges.Joined, Words(random, 40, language))] : [];
            DmMemory? memory = null;
            if (random.Next(4) > 0)
            {
                var cards = Enumerable.Range(1, random.Next(4) switch { 0 => 0, 1 => 10, _ => 100 }).Select(i => new EntityCard(5000 + i, 0, "archivist",
                    i <= npcs.Count && random.Next(2) == 0 ? npcs[i - 1].Id : null, English.Concat(German).ElementAt(random.Next(English.Length + German.Length)) + " " + i,
                    "npc", [Words(random, 10, language)], Words(random, random.Next(0, 1500), language), random.Next(3) == 0 ? "dm_only" : "public", "active", [],
                    [.. Enumerable.Range(0, random.Next(4)).Select(k => new CardNote(k, Words(random, 200, language), random.Next(2) == 0 ? "dm_only" : "public", "archivist"))]))
                    .ToList();
                var summaries = Enumerable.Range(0, rounds).Where(_ => random.Next(6) > 0).Select(r => new RoundSummary(r, Words(random, random.Next(50, 2000), language))).ToList();
                memory = new DmMemory(random.Next(3) == 0 ? Words(random, random.Next(100, 8000), language) : "",
                    [.. Enumerable.Range(0, random.Next(0, 40)).Select(i => new OpenThread(i, Words(random, 40, language), Words(random, random.Next(10, 400), language)))],
                    summaries, RandomChapters(random, rounds, language), cards,
                    new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, [.. pcs.Select(p => p.Name)])))),
                    [.. Enumerable.Range(0, random.Next(0, 30)).Select(i => new RetrievedMemory(i, 1, "fact", Words(random, random.Next(10, 600), language), 5, "public"))],
                    rounds == 0 ? 0 : random.Next(0, rounds), rounds == 0 ? 0 : random.Next(0, rounds));
            }
            var bible = Words(random, random.Next(4) switch { 0 => 1, 1 => 500, 2 => 5000, _ => 20_000 }, language);
            var input = new TurnInput(adventure, bible, rounds == 0 ? 1 : rounds, history, actions, context, maxTokens, checks, changes, perToken, memory);
            var acting = pcs.Select(c => new RevealedAction(null, c.Name, false, "")).ToList();
            var limit = DmPrompts.ActionReadLimit(adventure, input.Round, acting, context, maxTokens, perToken, checks, changes,
                synopsis: memory is { Synopsis.Length: > 0 }, pastActors: DmPrompts.PastActors(history));
            var plan = DmPrompts.TryPlan(input);
            var shape = $"case {n}: {language} context {context} reply {maxTokens} pcs {pcs.Count} rounds {rounds} memory {memory is not null} limit {limit}";
            if (plan is null)
            {
                if (limit > 0)
                {
                    failures.Add($"{shape}: no prompt although the read limit promises room");
                }
                continue;
            }
            var ratio = perToken ?? TokenEstimates.Seed(language);
            var used = plan.Messages.Sum(m => Length(m.Content)) + (plan.Messages.Count * (int)Math.Ceiling(8 * ratio));
            var budget = (int)Math.Floor((context - maxTokens) * ratio);
            if (used > budget)
            {
                failures.Add($"{shape}: {used} characters over the budget of {budget}");
            }
            if (!plan.Messages[0].Content.Contains(adventure.Premise.Trim(), StringComparison.Ordinal))
            {
                failures.Add($"{shape}: the premise is not whole");
            }
            // Both newest DM turns where the read limit promises room; at least the newest where a prompt could only be built without the other.
            foreach (var round in history.TakeLast(limit > 0 ? 2 : 1))
            {
                var tail = round.Narration.Length > 60 ? round.Narration[^60..] : round.Narration;
                if (!plan.Messages.Any(m => m.Role == "assistant" && m.Content.EndsWith(tail.TrimEnd(), StringComparison.Ordinal)))
                {
                    failures.Add($"{shape}: round {round.Number}'s DM turn is missing");
                }
            }
            var shown = ActionElement().Matches(plan.Messages[^1].Content).Select(m => m.Groups[2].Value).ToList();
            for (var i = 0; i < actions.Count && i < shown.Count; i++)
            {
                var action = actions[i];
                if (action.HoldingBack)
                {
                    continue;
                }
                var read = plan.Reads.First(r => r.ActionId == action.ActionId).Reading;
                var chosen = (read.StartsWith("condensed", StringComparison.Ordinal) ? action.CondensedText! : action.Text).Trim();
                // The cut keeps the marker and may trim a space before it.
                if (Length(shown[i]) + 2 < Math.Min(Length(chosen), limit))
                {
                    failures.Add($"{shape}: an action got {Length(shown[i])} of its {Length(chosen)} characters, under the read limit");
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    // At 8k the two newest rounds (DM turns of 800 to 1,800 characters) leave little or, in German, no room for older ones: a round that leaves
    // them is soon or at once summarized. Then only the summaries' end changes, and the system message keeps its start (asserted below).
    // The retrieved memories' room is kept whatever they offer (#21's re-review, R2), so at 8k the window keeps even less: nearly every turn compacts
    // there, as nearly every one did before (de 110, en 60 of 120 turns).
    [InlineData("en", 8192, 300, 75)]
    [InlineData("de", 8192, 500, 119)]
    [InlineData("en", 16384, 400, 25)]
    [InlineData("de", 16384, 600, 25)]
    [InlineData("en", 32768, 400, 10)]
    [InlineData("de", 32768, 600, 10)]
    public void In_a_long_game_the_prefix_stays_byte_for_byte_between_compactions_and_compactions_are_rare(string language, int context, int summaryLength,
        int mostCompactions)
    {
        var random = new Random(context + summaryLength);
        var adventure = new OpeningInput(language, "T", Words(random, 800, language), "G", "T", "", "", DeathMode.Heroic,
            [new PromptCharacter("Mira", "Cartographer", "Inky", "Exiled", [new AttributeValue("Wits", 2)], 10, 10, [], [], Id: 1)]);
        var bible = Words(random, 3000, language);
        var cards = Enumerable.Range(1, 30).Select(i => new EntityCard(i, 0, "archivist", null, $"Card{i}", "npc", [], Words(random, 300, language), "public", "active", [], []))
            .ToList();
        var matcher = new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, ["Mira"]))));
        var history = new List<PastRound>();
        var summaries = new List<RoundSummary>();
        var (from, sfrom) = (0, 0);
        TurnPlan? before = null;
        var compactions = 0;
        var kept = 0;
        for (var round = 1; round <= 120; round++)
        {
            history.Add(new PastRound(round - 1, round == 1 ? [] : [new RevealedAction(1, "Mira", false, Words(random, random.Next(50, 600), language))],
                Words(random, random.Next(800, 1800), language)));
            summaries.Add(new RoundSummary(round - 1, Words(random, summaryLength, language)));
            var memory = new DmMemory("", [], summaries, [], cards, matcher, [], from, sfrom);
            var action = Words(random, random.Next(20, 1500), language) + (random.Next(2) == 0 ? $" Card{random.Next(1, 31)}" : "");
            var plan = DmPrompts.TryPlan(new TurnInput(adventure, bible, round, history.TakeLast(60).ToList(),
                [new RevealedAction(1, "Mira", false, action) { ActionId = round }], context, DmPrompts.ReplyReserve(context, 2048), Memory: memory));
            Assert.NotNull(plan);
            if (before is not null)
            {
                if ((plan.VerbatimFrom, plan.SummariesFrom) == (from, sfrom))
                {
                    // Between compactions: the system message and the verbatim rounds of the turn before are this turn's prefix, byte for byte.
                    Assert.Equal(before.Messages[0].Content, plan.Messages[0].Content);
                    Assert.Equal(before.Messages.Take(before.Messages.Count - 1), plan.Messages.Take(before.Messages.Count - 1));
                    kept++;
                }
                else
                {
                    if (plan.SummariesFrom == sfrom && before.Messages[0].Content.LastIndexOf("\n</earlier-rounds>", StringComparison.Ordinal) is var end and > 0)
                    {
                        // A compaction only adds summaries at the end of the section: everything before stays, for the server's prefix cache.
                        var (old, now) = (before.Messages[0].Content, plan.Messages[0].Content);
                        var at = 0;
                        while (at < end && at < now.Length && old[at] == now[at]) at++;
                        Assert.True(at >= end, $"round {round}: from {from}->{plan.VerbatimFrom} sfrom {sfrom}->{plan.SummariesFrom}: differs at {at}/{end}: OLD …{old.Substring(Math.Max(0, at - 80), Math.Min(200, old.Length - Math.Max(0, at - 80))).Replace("\n", "⏎")} NEW …{now.Substring(Math.Max(0, at - 80), Math.Min(200, now.Length - Math.Max(0, at - 80))).Replace("\n", "⏎")}");
                    }
                    compactions++;
                }
            }
            (before, from, sfrom) = (plan, plan.VerbatimFrom!.Value, plan.SummariesFrom!.Value);
        }
        Assert.True(compactions <= mostCompactions, $"{compactions} compactions in 120 turns.");
        Assert.True(kept >= 119 - mostCompactions, $"Only {kept} turns kept the prefix.");
        Assert.True(compactions > 0, "The game never compacted.");
    }

    [Theory]
    // #21: every seventh round closes a chapter, whose summary then stands for its rounds in the compacted section, and the synopsis changes.
    [InlineData("en", 16384, 400)]
    [InlineData("de", 16384, 600)]
    [InlineData("en", 32768, 400)]
    [InlineData("de", 32768, 600)]
    public void A_chapter_close_changes_the_prompts_prefix_once_and_then_it_stays_the_same_again(string language, int context, int summaryLength)
    {
        var random = new Random(context + summaryLength + 21);
        var adventure = new OpeningInput(language, "T", Words(random, 800, language), "G", "T", "", "", DeathMode.Heroic,
            [new PromptCharacter("Mira", "Cartographer", "Inky", "Exiled", [new AttributeValue("Wits", 2)], 10, 10, [], [], Id: 1)]);
        var bible = Words(random, 3000, language);
        var history = new List<PastRound>();
        var summaries = new List<RoundSummary>();
        var chapters = new List<ChapterText>();
        var synopsis = "";
        var first = 0;
        var (from, sfrom) = (0, 0);
        TurnPlan? before = null;
        var (closes, kept, keptAfterClose, chapterShown) = (0, 0, 0, false);
        var afterClose = false;
        for (var round = 1; round <= 90; round++)
        {
            history.Add(new PastRound(round - 1, round == 1 ? [] : [new RevealedAction(1, "Mira", false, Words(random, random.Next(50, 600), language))],
                Words(random, random.Next(800, 1800), language)));
            summaries.Add(new RoundSummary(round - 1, Words(random, summaryLength, language)));
            // The turn waited for the Archivist's pass of the round before, and for the chapter close it led to, with the new synopsis.
            var closing = round - first == 7;
            if (closing)
            {
                chapters.Add(new ChapterText(chapters.Count + 1, first, round - 1, Words(random, 500, language)));
                synopsis = Words(random, 700, language);
                first = round;
            }
            var memory = new DmMemory(synopsis, [], summaries, [.. chapters], [], new AliasMatcher([]), [], from, sfrom);
            var plan = DmPrompts.TryPlan(new TurnInput(adventure, bible, round, history.TakeLast(60).ToList(),
                [new RevealedAction(1, "Mira", false, Words(random, random.Next(20, 1500), language)) { ActionId = round }], context,
                DmPrompts.ReplyReserve(context, 2048), Memory: memory));
            Assert.NotNull(plan);
            chapterShown |= Regex.IsMatch(plan.Messages[0].Content, language == "de" ? @"^Kapitel \d+ \(Runden \d+ bis \d+\): " : @"^Chapter \d+ \(rounds \d+ to \d+\): ",
                RegexOptions.Multiline);
            if (before is not null && (plan.VerbatimFrom, plan.SummariesFrom) == (from, sfrom))
            {
                // The verbatim rounds stay as they were, also across a close: it changes the system message only.
                Assert.Equal(before.Messages.Skip(1).Take(before.Messages.Count - 2), plan.Messages.Skip(1).Take(before.Messages.Count - 2));
                if (closing)
                {
                    closes++;
                    afterClose = true;
                }
                else
                {
                    // Between a close (or a compaction) and the next, the prefix stays byte for byte.
                    Assert.Equal(before.Messages.Take(before.Messages.Count - 1), plan.Messages.Take(before.Messages.Count - 1));
                    kept++;
                    keptAfterClose += afterClose ? 1 : 0;
                    afterClose = false;
                }
            }
            else
            {
                afterClose = false;
            }
            (before, from, sfrom) = (plan, Recorded(plan.VerbatimFrom), Recorded(plan.SummariesFrom));
        }
        Assert.True(closes >= 3, $"Only {closes} closes between compactions.");
        Assert.True(keptAfterClose >= 3, $"Only {keptAfterClose} turns after a close kept the prefix.");
        Assert.True(kept >= 50, $"Only {kept} turns kept the prefix.");
        Assert.True(chapterShown, "No prompt showed a chapter by its summary.");
    }

    [Theory]
    // #21's re-review, R1 and R2: the retrieved memories (#20) are counted at their whole cap and get only what the compacted section leaves within
    // it, so what they offer never changes the system message (the compacted rounds, chapters included) or where the window and the section start.
    [InlineData("de", 8192, 1)]
    [InlineData("en", 8192, 2)]
    [InlineData("de", 10240, 2)]
    [InlineData("de", 16384, 3)]
    [InlineData("en", 32768, 4)]
    public void What_the_retrieval_offers_never_changes_the_compacted_rounds_or_the_window(string language, int context, int players)
    {
        var random = new Random(context + players + 2121);
        var adventure = new OpeningInput(language, "T", Words(random, 800, language), "G", "T", "", "", DeathMode.Heroic,
            [.. Enumerable.Range(1, players).Select(i => new PromptCharacter($"Figur{i}", "C", "A", "B", [new AttributeValue("Wits", 1)], 10, 10, [], [], Id: i))]);
        var bible = Words(random, 3000, language);
        var history = new List<PastRound>();
        var summaries = new List<RoundSummary>();
        var chapters = new List<ChapterText>();
        var first = 0;
        var (from, sfrom) = (0, 0);
        var chapterLines = 0;
        for (var round = 1; round <= 120; round++)
        {
            history.Add(new PastRound(round - 1, round == 1 ? [] : [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, false,
                Words(random, random.Next(50, 400), language)))], Words(random, random.Next(500, 1400), language)));
            summaries.Add(new RoundSummary(round - 1, Words(random, 250, language)));
            if (round - first == 6)
            {
                chapters.Add(new ChapterText(chapters.Count + 1, first, round - 1, Words(random, 300, language)));
                first = round;
            }
            List<RetrievedMemory> retrieved = [.. Enumerable.Range(0, random.Next(0, 25))
                .Select(i => new RetrievedMemory(i, random.Next(0, round), "fact", Words(random, random.Next(40, 400), language), 5, "public"))];
            TurnPlan Plan(IReadOnlyList<RetrievedMemory> memories) => DmPrompts.TryPlan(new TurnInput(adventure, bible, round, history.TakeLast(60).ToList(),
                [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, false, Words(random, 300, language)) { ActionId = round * 10 + c.Id!.Value })],
                context, DmPrompts.ReplyReserve(context, 2048),
                Memory: new DmMemory("", [], summaries, [.. chapters], [], new AliasMatcher([]), memories, from, sfrom)))!;
            var state = random.Next();
            random = new Random(state);
            var without = Plan([]);
            random = new Random(state);
            var with = Plan(retrieved);
            Assert.Equal(without.Messages[0].Content, with.Messages[0].Content);
            // The retrieved memories are in the round's notes only.
            Assert.Equal(without.Messages.Take(without.Messages.Count - 1), with.Messages.Take(with.Messages.Count - 1));
            Assert.Equal((without.VerbatimFrom, without.SummariesFrom), (with.VerbatimFrom, with.SummariesFrom));
            chapterLines += Regex.IsMatch(with.Messages[0].Content, language == "de" ? @"^Kapitel \d+ \(Runden" : @"^Chapter \d+ \(rounds", RegexOptions.Multiline) ? 1 : 0;
            (from, sfrom) = (Recorded(with.VerbatimFrom), Recorded(with.SummariesFrom));
        }
        // The chronological record keeps its room below 12k too: chapters appear among the compacted rounds.
        Assert.True(chapterLines > 10, $"Only {chapterLines} turns showed a chapter by its summary.");
    }

    [Theory]
    // #21's re-review, R3: a round without a summary before the window (the Archivist dropped it, or its job was skipped) counts when the window
    // grows, so it makes the window compact rather than being squeezed out; it is left out only when not even it fits beside the section.
    [InlineData("de", 16384)]
    [InlineData("en", 32768)]
    [InlineData("de", 32768)]
    public void A_round_without_a_summary_before_the_window_is_never_squeezed_out_by_the_window_growing(string language, int context)
    {
        var random = new Random(context + 33);
        var adventure = new OpeningInput(language, "T", Words(random, 800, language), "G", "T", "", "", DeathMode.Heroic,
            [new PromptCharacter("Mira", "Cartographer", "Inky", "Exiled", [new AttributeValue("Wits", 2)], 10, 10, [], [], Id: 1)]);
        var history = new List<PastRound>();
        var summaries = new List<RoundSummary>();
        var (from, sfrom) = (0, 0);
        var missing = new List<string>();
        for (var round = 1; round <= 150; round++)
        {
            history.Add(new PastRound(round - 1, round == 1 ? [] : [new RevealedAction(1, "Mira", false, Words(random, random.Next(50, 600), language))],
                $"TURN-{round - 1}-START " + Words(random, random.Next(800, 1800), language)));
            if ((round - 1) % 12 != 5)
            {
                summaries.Add(new RoundSummary(round - 1, Words(random, 400, language)));
            }
            var plan = DmPrompts.TryPlan(new TurnInput(adventure, Words(random, 2000, language), round, history.TakeLast(60).ToList(),
                [new RevealedAction(1, "Mira", false, Words(random, random.Next(20, 1500), language)) { ActionId = round }], context,
                DmPrompts.ReplyReserve(context, 2048), Memory: new DmMemory("", [], summaries, [], [], new AliasMatcher([]), [], from, sfrom)))!;
            var all = string.Join("\n", plan.Messages.Select(m => m.Content));
            var (window, section) = (Recorded(plan.VerbatimFrom), Recorded(plan.SummariesFrom));
            // Every round without a summary from where the section starts up to the window is there verbatim.
            missing.AddRange(Enumerable.Range(section, Math.Max(0, window - section))
                .Where(n => n % 12 == 5 && n >= history.TakeLast(60).First().Number && !all.Contains($"TURN-{n}-START ", StringComparison.Ordinal))
                .Select(n => $"turn {round}: round {n}"));
            (from, sfrom) = (window, section);
        }
        Assert.True(missing.Count == 0, string.Join("\n", missing.Take(20)));
    }

    [Theory]
    // #110: on a small context the frame around a past round's actions took all of their share, and the DM read actions as empty.
    [InlineData("de", null, 10)]
    [InlineData("en", null, 10)]
    // The lowest estimate a model's calibration can give, and the longest names a character can have.
    [InlineData("de", 0.6, 60)]
    [InlineData("en", 0.6, 60)]
    public void An_action_a_player_wrote_is_never_shown_empty_at_any_context_size_or_number_of_players(string language, double? calibrated, int name)
    {
        var random = new Random(110 + name);
        double? perToken = calibrated is { } factor ? TokenEstimates.Effective(language, TokenEstimates.Seed(language) * factor) : null;
        var ratio = perToken ?? TokenEstimates.Seed(language);
        var marker = PromptTemplates.Text(language, "cut-marker");
        var failures = new List<string>();
        var (built, cutPast) = (0, 0);
        // The server allows a context from 1,024 tokens and up to 20 players; from about 31,300 tokens 6% is enough for every shape.
        for (var context = 1024; context <= 40_000 && failures.Count < 10; context += context < 16_000 ? 97 : 1201)
        {
            foreach (var players in new[] { 1, 2, 3, 4, 6, 10, 15, 20 })
            {
                var shape = random.Next(4);
                var adventure = new OpeningInput(language, "T", Words(random, shape == 0 ? 900 : 60, language), "G", "T", "", "", DeathMode.Heroic,
                    [.. Enumerable.Range(1, players).Select(i => new PromptCharacter($"P{i}".PadRight(name, 'x'), "C", "A", Words(random, shape == 0 ? 600 : 20, language),
                        [new AttributeValue("Wits", 1)], 10, 10, [], [], Id: i))]);
                // Holding back is no action: it has neither a text nor a condensed version.
                List<RevealedAction> Acts(int round) => [.. adventure.Characters.Select(c => random.Next(5) == 0
                    ? new RevealedAction(c.Id, c.Name, true, "")
                    : new RevealedAction(c.Id, c.Name, false, Words(random, random.Next(4) == 0 ? 5 : random.Next(150, 2000), language))
                    {
                        ActionId = round * 100 + c.Id!.Value, CondensedText = random.Next(4) == 0 ? Words(random, 120, language) : null, CondensedByAuthor = random.Next(2) == 0,
                    })];
                var history = Enumerable.Range(0, 6).Select(r => new PastRound(r, r == 0 ? [] : Acts(r), Words(random, shape == 1 ? 1500 : 200, language))).ToList();
                var memory = shape < 2 ? null
                    : new DmMemory("", [], [.. history.Select(r => new RoundSummary(r.Number, Words(random, 200, language)))], [], [], new AliasMatcher([]), [], 0);
                var maxTokens = DmPrompts.ReplyReserve(context, 2048);
                var input = new TurnInput(adventure, Words(random, 5000, language), 6, history, Acts(6), context, maxTokens, CharsPerToken: perToken, Memory: memory);
                if (DmPrompts.TryPlan(input) is not { } plan)
                {
                    continue;
                }
                built++;
                var label = $"{language} context {context} players {players} shape {shape}";
                var used = plan.Messages.Sum(m => Length(m.Content)) + (plan.Messages.Count * (int)Math.Ceiling(8 * ratio));
                if (used > (int)Math.Floor((context - maxTokens) * ratio))
                {
                    failures.Add($"{label}: {used} characters are over the budget");
                }
                var rounds = plan.Messages.Where(m => m.Role == "user").Select(m => (m.Content, Shown: ActionElement().Matches(m.Content))).Where(m => m.Shown.Count > 0).ToList();
                foreach (var (message, i) in rounds.Select((r, i) => (r, i)))
                {
                    var actions = i == rounds.Count - 1 ? input.Actions : history[^(rounds.Count - 1 - i)].Actions;
                    foreach (var (action, shown) in actions.Zip(message.Shown.Select(m => m.Groups[2].Value)))
                    {
                        // Who held back wrote nothing, and the prompt says so in words, never by an empty element or by the marker.
                        var right = action.HoldingBack
                            ? shown == PromptTemplates.Render(language, "holding-back", new Dictionary<string, string> { ["name"] = action.CharacterName }).Split('\n')[1]
                            : shown.EndsWith(marker, StringComparison.Ordinal)
                                || new[] { action.Text, action.CondensedText ?? action.Text }.Any(t => shown == DmPrompts.UnfencedName(t.Trim()));
                        cutPast += i < rounds.Count - 1 && shown.EndsWith(marker, StringComparison.Ordinal) ? 1 : 0;
                        if (!right || shown.Length == 0)
                        {
                            failures.Add($"{label}: message {i + 1} of {rounds.Count} shows {(action.HoldingBack ? "a character holding back" : "an action")} as \"{shown}\"");
                        }
                    }
                }
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(20)));
        Assert.True(built > 500 && cutPast > 1000, $"Only {built} prompts with {cutPast} past actions cut.");
    }

    /// <summary>A table for the comparison with #9: its characters with sheets of about <paramref name="sheet"/> characters, and a 900-character premise.</summary>
    private static OpeningInput Table(Random random, string language, int players, int sheet) =>
        new(language, "Die versunkene Krone", Words(random, 900, language), "Fantasy", "Wehmütig", "", "", DeathMode.Heroic,
            [.. Enumerable.Range(1, players).Select(i => new PromptCharacter($"Figur{i}", Words(random, 60, language), Words(random, sheet / 3, language),
                Words(random, sheet * 2 / 3, language), [new AttributeValue("Witz", 1)], 10, 10, [], [], Id: i))]);

    [Fact]
    public void The_reviewers_german_table_at_8k_gets_a_prompt_as_it_did_before_19()
    {
        // R1 of #19's re-review: two players with long sheets, a bible past its cap, two newest DM turns of 1,500 characters, 400-character actions.
        var random = new Random(1);
        var adventure = Table(random, "de", 2, 1300);
        var history = new List<PastRound>
        {
            new(0, [], Words(random, 1500, "de")),
            new(1, [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, false, Words(random, 400, "de")))], Words(random, 1500, "de")),
        };
        var input = new TurnInput(adventure, Words(random, 8000, "de"), 2, history,
            [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, false, Words(random, 400, "de")) { ActionId = c.Id })], 8192, 2048);

        Assert.True(NineOracle.TryTurn(input, out _, out _));
        var plan = DmPrompts.TryPlan(input, out var failure);

        Assert.True(plan is not null, failure);
        Assert.All(plan.Reads, r => Assert.Equal("full", r.Reading));
    }

    [Fact]
    public void Wherever_the_prompt_of_9_was_built_this_one_is_too_and_a_refusal_says_which_check_refused()
    {
        // #9's code with today's templates (NineOracle): what the templates grew by is not compared here. Against main's compiled code, 2 of about
        // 16,000 shapes (German, 5k context, a premise of about 2,000 characters) had a prompt and now fail; accepted (ADR-0025).
        var random = new Random(9);
        var failures = new List<string>();
        var compared = 0;
        var shapes =
            from language in new[] { "de", "en" }
            from context in new[] { 4096, 6144, 8192, 16384 }
            from players in new[] { 2, 3, 4 }
            from sheet in new[] { 400, 1300 }
            from bibleLength in new[] { 2000, 8000 }
            from narration in new[] { 600, 1500, 3000 }
            from action in new[] { 100, 400, 1500 }
            select (language, context, players, sheet, bibleLength, narration, action);
        foreach (var (language, context, players, sheet, bibleLength, narration, action) in shapes)
        {
            var adventure = Table(random, language, players, sheet);
            var history = Enumerable.Range(0, 6).Select(r => new PastRound(r,
                r == 0 ? [] : [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, false, Words(random, action, language)))],
                Words(random, narration, language))).ToList();
            var summaries = history.Select(r => new RoundSummary(r.Number, Words(random, 400, language))).ToList();
            var memory = random.Next(2) == 0
                ? null
                : new DmMemory("", [new OpenThread(1, Words(random, 40, language), Words(random, 200, language))], summaries, [], [],
                    new AliasMatcher([]), [], 0);
            var input = new TurnInput(adventure, Words(random, bibleLength, language), 6, history,
                [.. adventure.Characters.Select(c => new RevealedAction(c.Id, c.Name, random.Next(6) == 0, Words(random, action, language)) { ActionId = c.Id })],
                context, DmPrompts.ReplyReserve(context, 2048), Memory: memory);
            var before = NineOracle.TryTurn(input, out _, out _);
            var plan = DmPrompts.TryPlan(input, out var failure);
            var shape = $"{language} {context} players {players} sheets {sheet} bible {bibleLength} narration {narration} action {action} memory {memory is not null}";
            if (before)
            {
                compared++;
                if (plan is null)
                {
                    failures.Add($"{shape}: #9 built a prompt, this one refused ({failure})");
                }
            }
            if (plan is null && failure is not (DmPrompts.TooLittleRoom or DmPrompts.FloorsDoNotFit))
            {
                failures.Add($"{shape}: no prompt and no reason");
            }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures.Take(20)));
        Assert.True(compared > 500, $"Only {compared} shapes had a prompt before #19.");
    }

    /// <summary>Closed chapters over rounds 0 to <paramref name="rounds"/> − 1 (#21): each closes with a round by chance, about one in eight, and most have a summary.</summary>
    private static List<ChapterText> RandomChapters(Random random, int rounds, string language)
    {
        var chapters = new List<ChapterText>();
        var first = 0;
        for (var round = 0; round < rounds - 1; round++)
        {
            if (random.Next(8) == 0)
            {
                chapters.Add(new ChapterText(chapters.Count + 1, first, round, random.Next(4) == 0 ? "" : Words(random, random.Next(50, 2500), language)));
                first = round + 1;
            }
        }
        return chapters;
    }

    /// <summary>Where a prompt with memory recorded its window or its compacted rounds to start: it always records both.</summary>
    private static int Recorded(int? start) =>
        start ?? throw new InvalidOperationException("A prompt with memory records where its window and its compacted rounds start.");
}
