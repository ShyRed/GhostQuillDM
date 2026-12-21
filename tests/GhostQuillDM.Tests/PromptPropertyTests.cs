using System.Text;
using System.Text.RegularExpressions;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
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
                    summaries, Enumerable.Range(0, rounds).Where(_ => random.Next(8) == 0).ToHashSet(), cards,
                    new AliasMatcher(cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, [.. pcs.Select(p => p.Name)])))),
                    [.. Enumerable.Range(0, random.Next(0, 30)).Select(i => new RetrievedMemory(i, 1, "fact", Words(random, random.Next(10, 600), language), 5, "public"))],
                    rounds == 0 ? 0 : random.Next(0, rounds), rounds == 0 ? 0 : random.Next(0, rounds));
            }
            var bible = Words(random, random.Next(4) switch { 0 => 1, 1 => 500, 2 => 5000, _ => 20_000 }, language);
            var input = new TurnInput(adventure, bible, rounds == 0 ? 1 : rounds, history, actions, context, maxTokens, checks, changes, perToken, memory);
            var acting = pcs.Select(c => new RevealedAction(null, c.Name, false, "")).ToList();
            var limit = DmPrompts.ActionReadLimit(adventure, input.Round, acting, context, maxTokens, perToken, checks, changes);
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
            foreach (var round in history.TakeLast(2))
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
    [InlineData("en", 8192, 300, 60)]
    [InlineData("de", 8192, 500, 110)]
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
            var memory = new DmMemory("", [], summaries, new HashSet<int>(), cards, matcher, [], from, sfrom);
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
}
