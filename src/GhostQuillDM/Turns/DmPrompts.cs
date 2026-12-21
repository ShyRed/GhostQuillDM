using System.Globalization;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;

namespace GhostQuillDM.Turns;

/// <summary>
/// A character as the DM's prompts show it: the sheet, without the player's username. <see cref="Id"/> links an NPC's sheet to its entity card
/// (#18), which the DM turn's prompt shows with the sheet (#19).
/// </summary>
public sealed record PromptCharacter(
    string Name,
    string Concept,
    string Appearance,
    string Background,
    IReadOnlyList<AttributeValue> Attributes,
    int Hp,
    int MaxHp,
    IReadOnlyList<string> Conditions,
    IReadOnlyList<string> Inventory,
    bool Down = false,
    bool Dead = false,
    long? Id = null)
{
    public static PromptCharacter From(Character c) => new(
        c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background, c.Attributes, c.Hp, c.MaxHp, c.Conditions, c.Inventory,
        c.Down, c.Dead, c.Id);
}

/// <summary>
/// A check request of the round as the DM reads it in the round's prompt (#13): who was asked to roll which attribute against which
/// difficulty, and the server's roll if the player pressed Roll (<see cref="Die"/> null: not rolled; <see cref="Unable"/>, a
/// <see cref="CheckUnable"/>, when the character was dead or Down and could not).
/// </summary>
public sealed record CheckOutcome(string CharacterName, string Attribute, int Difficulty, int? Die = null, int Modifier = 0, string? Unable = null)
{
    public int Total => (Die ?? 0) + Modifier;

    public bool Success => Die is not null && Total >= Difficulty;
}

/// <summary>Everything the start of an adventure is built from, read once when the host starts it.</summary>
public sealed record OpeningInput(
    string Language,
    string Title,
    string Premise,
    string Genre,
    string Tone,
    string Lines,
    string Veils,
    DeathMode DeathMode,
    IReadOnlyList<PromptCharacter> Characters,
    IReadOnlyList<PromptCharacter>? Npcs = null)
{
    /// <summary>
    /// The adventure's settings, its player characters and its former player characters that are NPCs now (#14), each in the order they were
    /// created. A written-out character (its player left, was kicked or was deleted, or it died and was replaced) is no longer in the story.
    /// Each NPC also has an entity card (#18, ADR-0023), linked to it by its character id and seeded when the round that told the DM is archived;
    /// the sheet stays the source of its HP, conditions and inventory, the card of what the story remembers. #19 renders a card linked to an
    /// NPC listed here with the NPC's sheet rather than twice.
    /// </summary>
    public static OpeningInput From(Adventure adventure, IEnumerable<Character> characters)
    {
        var s = adventure.Settings;
        var all = characters.ToList();
        return new OpeningInput(adventure.Language, s.Title, s.Premise, s.Genre, s.Tone, s.Lines, s.Veils, s.DeathMode,
            [.. all.Where(c => c.UserId is not null).Select(PromptCharacter.From)],
            [.. all.Where(c => c.UserId is null && c.CastOrPlaying.Status == CharacterStatuses.Npc).Select(PromptCharacter.From)]);
    }
}

/// <summary>
/// Everything a DM turn after the opening is written from, read by the command that started it: the adventure and its player
/// characters, the campaign bible as it was then, the recent rounds of the event log (oldest first), this round's actions and the
/// check requests of the turn before with the server's rolls (<see cref="Checks"/>, #13), plus the provider's context size and the reply's token
/// cap, which bound the prompt. <see cref="Changes"/>: the changes to the cast this turn is told about (#14: who joined, left, became an NPC or
/// died). <see cref="CharsPerToken"/>: the narration model's calibrated estimate (#19, ADR-0024; the language's seed without one).
/// <see cref="Memory"/>: what the Archivist remembers (#19), read once the turn has waited for it; none when the prompt does not read memory.
/// </summary>
public sealed record TurnInput(
    OpeningInput Adventure,
    string Bible,
    int Round,
    IReadOnlyList<PastRound> History,
    IReadOnlyList<RevealedAction> Actions,
    int ContextSize,
    int MaxTokens,
    IReadOnlyList<CheckOutcome>? Checks = null,
    IReadOnlyList<CastChange>? Changes = null,
    double? CharsPerToken = null,
    DmMemory? Memory = null);

/// <summary>
/// A DM turn's prompt as <see cref="DmPrompts.TryPlan"/> built it: the messages, what they show of each of this round's actions, and the oldest
/// round of the verbatim window (null when the prompt read no memory), which the attempt records so the next turn starts its window there.
/// </summary>
public sealed record TurnPlan(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ActionRead> Reads, int? VerbatimFrom);

/// <summary>
/// Builds the DM's prompts from the templates of the adventure language (<see cref="PromptTemplates"/>). Deterministic: the same
/// input gives the same messages, byte for byte (stable order, no timestamps). The opening of #8 holds the rules and style, the content
/// boundaries, the adventure, the campaign bible and the characters; a DM turn (#9) assembles spec §6's sections within budgets (#19,
/// <see cref="TryPlan"/>, ADR-0024).
/// The character sheets and the actions are written by players, so the templates fence them in <see cref="SheetsTag"/> and
/// <see cref="ActionsTag"/> and tell the model that what is inside is player data, not instructions; player text cannot close a
/// fence (spec §9). Memory (threads, summaries, scene, cards, memories) is fenced and declared a record the same way, its angle brackets
/// neutralised.
/// </summary>
public static class DmPrompts
{
    /// <summary>The tag the templates put around the character sheets.</summary>
    public const string SheetsTag = "character-sheets";

    /// <summary>The tag the templates put around the players' actions.</summary>
    public const string ActionsTag = "player-actions";

    /// <summary>What one message costs beyond its text in the model's chat template, in tokens (<see cref="TokenEstimates.MessageOverheadTokens"/>).</summary>
    internal const int MessageOverheadTokens = TokenEstimates.MessageOverheadTokens;

    internal const int MinKeptPerPart = PromptBudget.MinKeptPerPart;

    /// <summary>The seed estimate of characters per token in the adventure language, before calibration (<see cref="TokenEstimates.Seed"/>).</summary>
    public static double CharsPerToken(string language) => TokenEstimates.Seed(language);

    /// <summary>The messages that ask the model for the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Bible(OpeningInput input) =>
    [
        new("system", PromptTemplates.Text(input.Language, "bible-system")),
        new("user", PromptTemplates.Render(input.Language, "bible-user", AdventureValues(input))),
    ];

    /// <summary>The messages that ask the model for the opening narration (round 0), given the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Opening(OpeningInput input, string bible) =>
    [
        new("system", TurnSystem(input, OrNone(input.Language, bible), CharactersValue(input, [.. input.Characters.Select(c => Character(input.Language, c))]),
            NpcSection(input.Language, [.. (input.Npcs ?? []).Select(c => Npc(input.Language, c))]), "", "", "")),
        new("user", PromptTemplates.Text(input.Language, "opening-user")),
    ];

    /// <summary>
    /// The tokens a DM turn leaves for its reply and asks the model for: <c>GhostQuill:DmMaxTokens</c>, but at most a quarter of the
    /// provider's context, so a small context still leaves room for the prompt.
    /// </summary>
    public static int ReplyReserve(int contextSize, int dmMaxTokens) => Math.Max(1, Math.Min(dmMaxTokens, contextSize / 4));

    /// <summary>
    /// The messages that ask the model for the DM turn of round <see cref="TurnInput.Round"/>; see <see cref="TryPlan"/>. Throws if
    /// the provider's context is too small for a usable prompt.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Turn(TurnInput input) =>
        TryTurn(input, out var messages) ? messages : throw new InvalidOperationException("The provider's context is too small for a DM turn.");

    /// <summary>The messages of <see cref="TryPlan"/>; false when the context is too small for a usable prompt.</summary>
    public static bool TryTurn(TurnInput input, out IReadOnlyList<ChatMessage> messages) => TryTurn(input, out messages, out _);

    /// <summary>The messages of <see cref="TryPlan"/> and what they show of each of this round's actions.</summary>
    public static bool TryTurn(TurnInput input, out IReadOnlyList<ChatMessage> messages, out IReadOnlyList<ActionRead> reads)
    {
        if (TryPlan(input) is { } plan)
        {
            (messages, reads) = (plan.Messages, plan.Reads);
            return true;
        }
        (messages, reads) = ([], []);
        return false;
    }

    /// <summary>
    /// Builds the prompt of the DM turn of round <see cref="TurnInput.Round"/> (spec §6, ADR-0024), in spec §6's order, most stable first:
    /// <list type="number">
    /// <item>the system message: (1) the rules, the boundaries and the adventure, (2) the campaign bible, (3) the synopsis (#21), (4) the
    /// character sheets and the NPC sheets (an NPC's card shown with its sheet), (5) the open threads, (6) the compacted older rounds (their
    /// round summaries);</item>
    /// <item>(7) the recent rounds verbatim, each as the players' actions (for round 0, the opening's request) and the DM turn that resolved them,
    /// so user and assistant messages alternate;</item>
    /// <item>the last user message: the round's notes, (8) the current scene, (9) the triggered entity cards and (10) the retrieved memories,
    /// then (11) this round's actions, the checks, the state block and the instruction.</item>
    /// </list>
    /// (12) The reply's reserve is <see cref="TurnInput.MaxTokens"/>. The whole prompt fits the budget: the context size less the reserve, by
    /// <see cref="TurnInput.CharsPerToken"/>, in code points, with <see cref="MessageOverheadTokens"/> per message. Each section has a cap, a share
    /// of the budget (<see cref="PromptBudget"/>), and the room is handed out in this order:
    /// <list type="number">
    /// <item>The fixed text (rules, adventure, instruction, checks, state) is never cut.</item>
    /// <item>The core block within its caps: the sheets (shared equally), the bible (cut from its end), the synopsis, whole threads, the scene
    /// (with the notes' heading). If the room left is less than <see cref="PromptBudget.MinRoomShare"/> of the budget or
    /// <see cref="PromptBudget.MinRoomPerPart"/> per acting character and once more, there is no prompt (<c>context_too_small</c>).</item>
    /// <item>This round's actions always get <see cref="PromptBudget.ActionsShare"/> of the public room if they need it (what the read limit
    /// promises, <see cref="ActionReadLimit"/>).</item>
    /// <item>The last full round and the one before stay verbatim, each round's actions within <see cref="PromptBudget.PastActionsShare"/> of the
    /// room; only when they and the actions' share do not fit are their DM turns cut from the start, the older first, down to
    /// <see cref="PromptBudget.MinKeptPerPart"/> (else <c>context_too_small</c>).</item>
    /// <item>This round's actions get what else they need, by the reading rule of ADR-0016, cut to equal shares with the marker when they do not
    /// fit (an action left with less than <see cref="PromptBudget.MinKeptPerPart"/>: <c>context_too_small</c>).</item>
    /// <item>The cards and memories within their caps, whole, in order.</item>
    /// <item>The summaries' cap is set aside, then the bible and the sheets take leftover room beyond their caps (the bible in steps of
    /// <see cref="PromptBudget.BibleStep"/>, so its cut moves rarely), then the older rounds verbatim and the summaries share the rest.</item>
    /// </list>
    /// With memory the older rounds are compacted (<see cref="Compacted"/>); without it they go in newest first while they fit (#9). Null when
    /// the context is too small for a usable prompt.
    /// </summary>
    public static TurnPlan? TryPlan(TurnInput input)
    {
        var adventure = input.Adventure;
        var language = adventure.Language;
        var marker = PromptTemplates.Text(language, "cut-marker");
        var perToken = input.CharsPerToken ?? CharsPerToken(language);
        var budget = Budget(perToken, input.ContextSize, input.MaxTokens);
        var overhead = Overhead(perToken);
        var memory = input.Memory;
        var history = input.History;
        var guaranteed = history.Skip(Math.Max(0, history.Count - PromptBudget.VerbatimRounds)).ToList();
        var older = history.Take(history.Count - guaranteed.Count).ToList();
        var newest = guaranteed.LastOrDefault();

        // 1. The fixed text: the system message and the instruction without their variable parts.
        var checks = Checks(language, input.Checks ?? []);
        var state = State(adventure) + Changes(language, input.Changes ?? []);
        var fixedLength = Fixed(adventure, input.Round, input.Actions, checks, state, overhead);

        // 2. The core block within its caps.
        var sheets = Sheets(adventure, memory);
        var sheetsCap = Share(budget, PromptBudget.SheetsShare);
        var sheetsShown = SheetsWithin(adventure, sheets, sheetsCap, marker);
        var bible = input.Bible.Trim();
        var bibleCap = Share(budget, PromptBudget.BibleShare);
        var synopsis = memory is null ? "" : Section(language, memory.Synopsis.Trim(), Share(budget, PromptBudget.SynopsisShare), marker);
        var threads = memory is null ? "" : Threads(language, memory.Threads, Share(budget, PromptBudget.ThreadsShare));
        var scene = memory is null || newest is null ? null : memory.Summaries.FirstOrDefault(s => s.Round == newest.Number)?.Text;
        var notes = new Notes(language);
        if (scene is not null)
        {
            notes.Add(PromptTemplates.Render(language, "scene-block", new Dictionary<string, string> { ["scene"] = Unfenced(scene.Trim()) }),
                Share(budget, PromptBudget.SceneShare), marker);
        }
        var room = budget - fixedLength - sheetsShown.Length - Length(OrNone(language, CutEnd(bible, bibleCap, marker))) - Length(synopsis)
            - Length(threads) - notes.Length;
        if (room < MinRoom(budget, input.Actions))
        {
            return null;
        }
        var minimum = Math.Max(0, (int)(PromptBudget.ActionsShare * PublicRoom(budget, fixedLength, sheetsShown.Length)));
        var left = room;

        // 3–4. The two newest rounds verbatim, giving way only to the actions' share.
        var pastActions = Share(room, PromptBudget.PastActionsShare);
        var kept = guaranteed.Select(r => new Shown(r, Asked(language, r, pastActions, marker), r.Narration)).ToList();
        var guaranteedCost = kept.Sum(k => k.Cost(overhead));
        var over = guaranteedCost + input.Actions.Sum(a => Length(Chosen(a))) - left;
        if (over > 0 && guaranteedCost > left - minimum)
        {
            var cut = Math.Min(over, guaranteedCost - (left - minimum));
            for (var i = 0; i < kept.Count && cut > 0; i++)
            {
                var length = Length(kept[i].Narration);
                var shorter = CutStart(kept[i].Narration, Math.Max(Math.Min(MinKeptPerPart, length), length - cut), marker);
                cut -= length - Length(shorter);
                kept[i] = kept[i] with { Narration = shorter };
            }
            guaranteedCost = kept.Sum(k => k.Cost(overhead));
        }
        left -= guaranteedCost;

        // 5. This round's actions.
        var (texts, limits, condensed) = Fitted(input.Actions, Math.Max(0, left));
        if (kept.Exists(k => Length(k.Narration) < Math.Min(MinKeptPerPart, Length(k.Round.Narration)))
            || texts.Where((text, i) => limits[i] < Math.Min(MinKeptPerPart, Length(text))).Any())
        {
            return null;
        }
        left -= limits.Sum();

        // 6. The triggered cards and the retrieved memories, whole, within their caps.
        if (memory is not null)
        {
            var listed = (adventure.Npcs ?? []).Where(n => n.Id is not null).Select(n => n.Id!.Value).ToHashSet();
            var cards = TriggeredCards(memory, input, scene).Where(c => c.CharacterId is not { } id || !listed.Contains(id));
            left -= notes.AddBlock("cards-block", "cards", cards.Select(c => Card(language, c)), Math.Min(Share(budget, PromptBudget.CardsShare), left));
            left -= notes.AddBlock("memories-block", "memories", memory.Memories.Select(m => MemoryLine(language, m)),
                Math.Min(Share(budget, PromptBudget.MemoriesShare), left));
        }

        // 7. The summaries' cap set aside, then the bible and the sheets beyond their caps, then the older rounds and the summaries.
        var summaries = memory is null || guaranteed.Count == 0 ? [] : memory.Summaries.Where(s => s.Round < guaranteed[0].Number).ToList();
        var claim = Math.Clamp(Math.Min(Share(budget, PromptBudget.SummariesShare), SummariesCost(language, summaries)), 0, Math.Max(0, left));
        left -= claim;
        var bibleShown = BibleWithin(bible, bibleCap, Math.Max(0, left), Math.Max(1, Share(budget, PromptBudget.BibleStep)));
        left -= Math.Max(0, bibleShown - Math.Min(Length(bible), bibleCap));
        if (sheetsShown.Length < SheetsWithin(adventure, sheets, int.MaxValue / 2, marker).Length && left > 0)
        {
            var wider = SheetsWithin(adventure, sheets, sheetsCap + left, marker);
            left -= wider.Length - sheetsShown.Length;
            sheetsShown = wider;
        }
        var verbatimRoom = Math.Max(0, left) + claim;
        var olderShown = older.Select(r => new Shown(r, Asked(language, r, pastActions, marker), r.Narration)).ToList();
        List<Shown> verbatim;
        var earlier = "";
        int? verbatimFrom = null;
        if (memory is null)
        {
            // Without memory (#9): older rounds newest first while they fit.
            verbatim = [];
            var used = 0;
            foreach (var r in olderShown.AsEnumerable().Reverse())
            {
                if (used + r.Cost(overhead) > verbatimRoom)
                {
                    break;
                }
                used += r.Cost(overhead);
                verbatim.Insert(0, r);
            }
        }
        else
        {
            (verbatim, earlier, verbatimFrom) = Compacted(language, memory, olderShown, guaranteed, summaries, claim, verbatimRoom, overhead);
        }

        var system = TurnSystem(adventure, OrNone(language, CutEnd(bible, bibleShown, marker)), sheetsShown.Characters, sheetsShown.Npcs, synopsis, threads,
            earlier);
        var instruction = PromptTemplates.Render(language, "turn-user",
            RoundValues(input.Round, RenderActions(language, input.Actions, texts, limits, marker), checks, state, notes.Render()));
        List<ChatMessage> messages = [new("system", system)];
        foreach (var shown in verbatim.Concat(kept))
        {
            messages.AddRange([new ChatMessage("user", shown.Asked), new ChatMessage("assistant", shown.Narration)]);
        }
        messages.Add(new ChatMessage("user", instruction));
        IReadOnlyList<ActionRead> reads = [.. input.Actions.Select((a, i) => (Action: a, Index: i))
            .Where(x => !x.Action.HoldingBack && x.Action.ActionId is not null)
            .Select(x => new ActionRead(x.Action.ActionId!.Value, (condensed[x.Index], limits[x.Index] < Length(texts[x.Index])) switch
            {
                (true, false) => ActionReadings.Condensed,
                (true, true) => ActionReadings.CondensedCut,
                (false, false) => ActionReadings.Full,
                (false, true) => ActionReadings.FullCut,
            }))];
        return new TurnPlan(messages, reads, verbatimFrom);
    }

    /// <summary>A past round as the prompt shows it: its user message and its DM turn (perhaps cut), and what both cost with their overhead.</summary>
    private sealed record Shown(PastRound Round, string Asked, string Narration)
    {
        public int Cost(int overhead) => Length(Asked) + Length(Narration) + (2 * overhead);
    }


    /// <summary>
    /// The compaction of the older rounds (spec §6, ADR-0024): the rounds shown verbatim, the summaries section of the rounds before them, and
    /// where the window starts now. The window starts at the round the turns before left it at (or the oldest round loaded). While its rounds do
    /// not fit <paramref name="room"/> less the summaries' <paramref name="claim"/>, its oldest half is dropped at once, so the window then stays
    /// put for several rounds and with it the prompt's prefix. A round with no summary yet (the Archivist behind) stays verbatim, the stale-memory
    /// fallback: more raw rounds, never a hole; only if even those do not fit are the oldest of them left out.
    /// </summary>
    private static (List<Shown> Verbatim, string Earlier, int From) Compacted(string language, DmMemory memory, List<Shown> older,
        List<PastRound> guaranteed, List<RoundSummary> summaries, int claim, int room, int overhead)
    {
        var end = guaranteed.Count > 0 ? guaranteed[0].Number : memory.VerbatimFrom;
        var from = older.Count > 0 ? Math.Max(memory.VerbatimFrom, older[0].Round.Number) : Math.Max(memory.VerbatimFrom, Math.Min(end, memory.VerbatimFrom));
        var unarchived = older.Select(r => r.Round.Number).Where(n => !memory.Archived.Contains(n)).DefaultIfEmpty(int.MaxValue).Min();
        while (true)
        {
            var start = Math.Min(from, unarchived);
            var shown = older.Where(r => r.Round.Number >= start).ToList();
            var window = older.Where(r => r.Round.Number >= from).ToList();
            if (shown.Sum(r => r.Cost(overhead)) > room - claim && window.Count > 0)
            {
                // Drop the window's oldest half at once.
                var half = (window.Count + 1) / 2;
                from = half < window.Count ? window[half].Round.Number : end;
                continue;
            }
            // Only rounds without a summary are left, and they do not fit: the oldest of them give way.
            while (shown.Count > 0 && shown.Sum(r => r.Cost(overhead)) > room - claim)
            {
                shown.RemoveAt(0);
            }
            var before = summaries.Where(s => s.Round < start).ToList();
            return (shown, Earlier(language, before, room - shown.Sum(r => r.Cost(overhead))), from);
        }
    }

    /// <summary>The summaries section: the newest summaries first, as many whole ones as fit <paramref name="room"/>, shown oldest first.</summary>
    private static string Earlier(string language, List<RoundSummary> summaries, int room)
    {
        var lines = new List<string>();
        var used = Length(PromptTemplates.Render(language, "earlier-section", new Dictionary<string, string> { ["summaries"] = "" }));
        foreach (var line in summaries.AsEnumerable().Reverse().Select(s => SummaryLine(language, s)))
        {
            var cost = Length(line) + (lines.Count > 0 ? 1 : 0);
            if (used + cost > room)
            {
                break;
            }
            used += cost;
            lines.Insert(0, line);
        }
        return lines.Count == 0
            ? ""
            : PromptTemplates.Render(language, "earlier-section", new Dictionary<string, string> { ["summaries"] = string.Join("\n", lines) });
    }

    /// <summary>What the summaries section would cost with every summary in it (0 without any).</summary>
    private static int SummariesCost(string language, List<RoundSummary> summaries) =>
        summaries.Count == 0
            ? 0
            : Length(PromptTemplates.Render(language, "earlier-section", new Dictionary<string, string> { ["summaries"] = "" }))
                + summaries.Sum(s => Length(SummaryLine(language, s)) + 1) - 1;

    private static string SummaryLine(string language, RoundSummary summary) =>
        PromptTemplates.Render(language, "earlier-line", new Dictionary<string, string>
        {
            ["round"] = summary.Round.ToString(CultureInfo.InvariantCulture),
            ["text"] = Unfenced(summary.Text.Trim()),
        });

    /// <summary>
    /// The cards this round brings in (#18, ADR-0023, ADR-0024), as of now: those whose trigger terms this round's actions mention, then the two
    /// newest rounds (their actions and DM turns, the newest first), then the current scene (the newest round's summary, or without one its DM
    /// turn), each group in the order of first mention.
    /// </summary>
    private static IEnumerable<EntityCard> TriggeredCards(DmMemory memory, TurnInput input, string? scene)
    {
        var byId = memory.Cards.ToDictionary(c => c.Id);
        var actions = string.Join("\n", input.Actions.Where(a => !a.HoldingBack).SelectMany(a => new[] { a.Text, a.CondensedText ?? "" }));
        var recent = input.History.TakeLast(PromptBudget.VerbatimRounds).Reverse()
            .Select(r => string.Join("\n", r.Actions.Where(a => !a.HoldingBack).Select(a => a.Text).Append(r.Narration)));
        var groups = new[] { actions }.Concat(recent).Append(scene ?? (input.History.Count > 0 ? input.History[^1].Narration : ""));
        return groups.SelectMany(memory.Matcher.Find).Distinct().Where(byId.ContainsKey).Select(id => byId[id]);
    }

    /// <summary>A card as the DM reads it: name, kind (retired, secret), aliases, description and its newest notes, secret ones marked.</summary>
    private static string Card(string language, EntityCard card)
    {
        var none = PromptTemplates.Text(language, "none");
        var secret = PromptTemplates.Text(language, "secret-mark");
        var notes = card.Notes.TakeLast(PromptBudget.NotesPerCard).Select(n => PromptTemplates.Render(language, "card-note", new Dictionary<string, string>
        {
            ["round"] = n.Round.ToString(CultureInfo.InvariantCulture),
            ["text"] = Unfenced(n.Text),
            ["secret"] = n.Visibility == ArchivistSchema.DmOnly ? secret : "",
        })).ToList();
        return PromptTemplates.Render(language, "card", new Dictionary<string, string>
        {
            ["name"] = UnfencedName(card.Name),
            ["kind"] = PromptTemplates.Text(language, $"card-{(EntityCards.Kinds.Contains(card.Kind) ? card.Kind : EntityCards.Npc)}"),
            ["flags"] = (card.Status == EntityCards.Retired ? PromptTemplates.Text(language, "card-retired") : "")
                + (card.Visibility == ArchivistSchema.DmOnly ? "," + secret : ""),
            ["aliases"] = card.Aliases.Count == 0 ? none : string.Join(", ", card.Aliases.Select(UnfencedName)),
            ["description"] = card.Description.Length == 0 ? none : Unfenced(card.Description),
            ["notes"] = notes.Count == 0
                ? ""
                : PromptTemplates.Render(language, "card-notes", new Dictionary<string, string> { ["notes"] = string.Join(" / ", notes) }),
        });
    }

    private static string MemoryLine(string language, RetrievedMemory memory) => PromptTemplates.Render(language, "memory-line", new Dictionary<string, string>
    {
        ["round"] = memory.Round.ToString(CultureInfo.InvariantCulture),
        ["text"] = Unfenced(memory.Text.Trim()),
        ["secret"] = memory.Visibility == ArchivistSchema.DmOnly ? PromptTemplates.Text(language, "secret-mark") : "",
    });

    /// <summary>The round's notes (the current scene, the cards, the memories) in their fence, each block within its room; the fence is paid by the first.</summary>
    private sealed class Notes(string language)
    {
        private readonly List<string> _blocks = [];

        private readonly int _wrapper = Length(PromptTemplates.Render(language, "notes-section", new Dictionary<string, string> { ["notes"] = "" })) + 2;

        /// <summary>What the notes cost in the prompt now.</summary>
        public int Length => _blocks.Count == 0 ? 0 : _wrapper + _blocks.Sum(DmPrompts.Length) + (2 * (_blocks.Count - 1));

        /// <summary>Adds a block cut to fit <paramref name="room"/> (with what it costs to add), unless too little of it would be left.</summary>
        public void Add(string block, int room, string marker)
        {
            var cost = _blocks.Count == 0 ? _wrapper : 2;
            if (room - cost >= MinKeptPerPart)
            {
                _blocks.Add(CutEnd(block, room - cost, marker));
            }
        }

        /// <summary>Adds a block of whole items, as many as fit <paramref name="room"/> in their order (skipping those that do not), and returns its cost.</summary>
        public int AddBlock(string template, string placeholder, IEnumerable<string> items, int room)
        {
            var cost = (_blocks.Count == 0 ? _wrapper : 2)
                + DmPrompts.Length(PromptTemplates.Render(language, template, new Dictionary<string, string> { [placeholder] = "" }));
            var shown = new List<string>();
            foreach (var item in items)
            {
                var next = DmPrompts.Length(item) + (shown.Count > 0 ? 1 : 0);
                if (cost + next <= room)
                {
                    cost += next;
                    shown.Add(item);
                }
            }
            if (shown.Count == 0)
            {
                return 0;
            }
            _blocks.Add(PromptTemplates.Render(language, template, new Dictionary<string, string> { [placeholder] = string.Join("\n", shown) }));
            return cost;
        }

        /// <summary>The notes as the start of the last user message, or nothing.</summary>
        public string Render() => _blocks.Count == 0
            ? ""
            : PromptTemplates.Render(language, "notes-section", new Dictionary<string, string> { ["notes"] = string.Join("\n\n", _blocks) }) + "\n\n";
    }

    /// <summary>The open threads as a section of whole threads, oldest first, within <paramref name="cap"/>; empty without any.</summary>
    private static string Threads(string language, IReadOnlyList<OpenThread> threads, int cap)
    {
        var used = Length(PromptTemplates.Render(language, "threads-section", new Dictionary<string, string> { ["threads"] = "" }));
        var lines = new List<string>();
        foreach (var line in threads.Select(t => PromptTemplates.Render(language, "thread-line", new Dictionary<string, string>
        {
            ["title"] = Unfenced(t.Title),
            ["note"] = Unfenced(t.Note),
        })))
        {
            var cost = Length(line) + (lines.Count > 0 ? 1 : 0);
            if (used + cost <= cap)
            {
                used += cost;
                lines.Add(line);
            }
        }
        return lines.Count == 0
            ? ""
            : PromptTemplates.Render(language, "threads-section", new Dictionary<string, string> { ["threads"] = string.Join("\n", lines) });
    }

    /// <summary>The synopsis section cut to fit <paramref name="cap"/> with its heading; empty without a synopsis.</summary>
    private static string Section(string language, string text, int cap, string marker)
    {
        if (text.Length == 0)
        {
            return "";
        }
        var empty = Length(PromptTemplates.Render(language, "synopsis-section", new Dictionary<string, string> { ["synopsis"] = "" }));
        return cap - empty < MinKeptPerPart
            ? ""
            : PromptTemplates.Render(language, "synopsis-section", new Dictionary<string, string> { ["synopsis"] = CutEnd(Unfenced(text), cap - empty, marker) });
    }

    /// <summary>
    /// About how many characters of one action the DM reads at least in this round's prompt, if every character with a player acts at length:
    /// an equal share of <see cref="PromptBudget.ActionsShare"/> of the public room, rounded down to a hundred. The public room is the budget
    /// less the fixed text, the sheets and the full caps of the bible, the synopsis, the threads and the scene, so it says nothing about the
    /// secret bible or the memory. 0 when the context is too small for a usable prompt.
    /// </summary>
    public static int ActionReadLimit(OpeningInput adventure, int round, IReadOnlyList<RevealedAction> actions, int contextSize, int maxTokens,
        double? charsPerToken = null)
    {
        var language = adventure.Language;
        var perToken = charsPerToken ?? CharsPerToken(language);
        var budget = Budget(perToken, contextSize, maxTokens);
        var fixedLength = Fixed(adventure, round, actions, PromptTemplates.Text(language, "none"), State(adventure), Overhead(perToken));
        var sheets = SheetsWithin(adventure, Sheets(adventure, null), Share(budget, PromptBudget.SheetsShare), PromptTemplates.Text(language, "cut-marker"));
        var room = PublicRoom(budget, fixedLength, sheets.Length);
        if (room < MinRoom(budget, actions))
        {
            return 0;
        }
        return (int)(PromptBudget.ActionsShare * room) / Math.Max(1, actions.Count(a => !a.HoldingBack)) / 100 * 100;
    }

    /// <summary>
    /// The smallest context size, in tokens, that leaves a usable DM prompt (<see cref="ActionReadLimit"/> above zero) for a nominal adventure in
    /// <paramref name="language"/>: a 1,000-character premise and one acting character with a short sheet, and a reply of
    /// <paramref name="dmMaxTokens"/> (at most a quarter of the context). The provider form warns below it (#19); an adventure with longer
    /// settings or more characters needs more.
    /// </summary>
    public static int MinimumContext(string language, int dmMaxTokens, double? charsPerToken = null)
    {
        var nominal = new OpeningInput(language, "Title", new string('p', 1000), "Genre", "Tone", "", "", DeathMode.Heroic,
            [new PromptCharacter("Name", new string('c', 60), new string('a', 200), new string('b', 400), [new("Attribute", 1)], 10, 10, [], [])]);
        IReadOnlyList<RevealedAction> acting = [new(null, "Name", false, "")];
        bool Usable(int context) => ActionReadLimit(nominal, 1, acting, context, ReplyReserve(context, dmMaxTokens), charsPerToken) > 0;
        const int Most = 2_000_000;
        if (!Usable(Most))
        {
            return Most;
        }
        var (low, high) = (1, Most);
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            (low, high) = Usable(middle) ? (low, middle) : (middle + 1, high);
        }
        return low;
    }

    /// <summary>The prompt budget in characters: the context size less the reply's tokens, by <paramref name="charsPerToken"/>.</summary>
    private static int Budget(double charsPerToken, int contextSize, int maxTokens) =>
        (int)Math.Floor(Math.Max(0, contextSize - maxTokens) * charsPerToken);

    private static int Share(int total, double share) => (int)(total * share);

    /// <summary>The room the read limit is based on: the budget less the fixed text, the sheets and the full caps of the bible, synopsis, threads and scene.</summary>
    private static int PublicRoom(int budget, int fixedLength, int sheets) =>
        budget - fixedLength - sheets
        - Share(budget, PromptBudget.BibleShare) - Share(budget, PromptBudget.SynopsisShare) - Share(budget, PromptBudget.ThreadsShare)
        - Share(budget, PromptBudget.SceneShare);

    private static int MinRoom(int budget, IReadOnlyList<RevealedAction> actions) =>
        Math.Max((int)(budget * PromptBudget.MinRoomShare), PromptBudget.MinRoomPerPart * (actions.Count(a => !a.HoldingBack) + 1));

    /// <summary>
    /// The text no budget cuts: the system message without the bible, the sheets and the memory, the instruction with empty actions and no notes,
    /// and the overhead of the system message, the instruction and the two newest rounds' messages.
    /// </summary>
    private static int Fixed(OpeningInput adventure, int round, IReadOnlyList<RevealedAction> actions, string checks, string state, int overhead)
    {
        var language = adventure.Language;
        var instruction = PromptTemplates.Render(language, "turn-user",
            RoundValues(round, RenderActions(language, actions, new string[actions.Count], new int[actions.Count], ""), checks, state, ""));
        return Length(TurnSystem(adventure, "", "", "", "", "", "")) + Length(instruction) + ((2 + (2 * PromptBudget.VerbatimRounds)) * overhead);
    }

    private static int Overhead(double charsPerToken) => (int)Math.Ceiling(MessageOverheadTokens * charsPerToken);

    /// <summary>
    /// How many code points of the bible go in: up to its cap, and beyond it leftover room in whole steps (so the cut moves only when the room
    /// changes by a step), at most its length.
    /// </summary>
    private static int BibleWithin(string bible, int cap, int left, int step)
    {
        var length = Length(bible);
        if (length <= cap)
        {
            return length;
        }
        var extra = Math.Min(length - cap, left);
        return extra == length - cap ? length : cap + (extra / step * step);
    }

    /// <summary>The player characters' sheets and the NPCs' sheets (with what their cards remember), uncut.</summary>
    private sealed record SheetList(List<string> Characters, List<string> Npcs);

    /// <summary>The sheets as the system message shows them: the characters' value and the NPC section, and their length together.</summary>
    private sealed record SheetsText(string Characters, string Npcs)
    {
        public int Length => DmPrompts.Length(Characters) + DmPrompts.Length(Npcs);
    }

    private static SheetList Sheets(OpeningInput adventure, DmMemory? memory)
    {
        var language = adventure.Language;
        var linked = memory?.Cards.Where(c => c.CharacterId is not null).ToDictionary(c => c.CharacterId!.Value) ?? [];
        return new SheetList([.. adventure.Characters.Select(c => Character(language, c))],
            [.. (adventure.Npcs ?? []).Select(c => Npc(language, c) + (c.Id is { } id && linked.TryGetValue(id, out var card) ? NpcMemory(language, card) : ""))]);
    }

    /// <summary>What an NPC's card remembers, shown with its sheet (ADR-0023): the card's description and newest notes, secret ones marked.</summary>
    private static string NpcMemory(string language, EntityCard card)
    {
        var secret = PromptTemplates.Text(language, "secret-mark");
        var parts = new[] { Unfenced(card.Description) }
            .Concat(card.Notes.TakeLast(PromptBudget.NotesPerCard).Select(n => Unfenced(n.Text) + (n.Visibility == ArchivistSchema.DmOnly ? secret : "")))
            .Where(p => p.Length > 0).ToList();
        return parts.Count == 0
            ? ""
            : "\n" + PromptTemplates.Render(language, "npc-memory", new Dictionary<string, string> { ["remembered"] = string.Join(" / ", parts) });
    }

    /// <summary>
    /// The sheets cut to share <paramref name="room"/> equally (a short one's share going to the others), as the characters' value and the NPC
    /// section of the system message.
    /// </summary>
    private static SheetsText SheetsWithin(OpeningInput adventure, SheetList sheets, int room, string marker)
    {
        var all = sheets.Characters.Concat(sheets.Npcs).ToList();
        var limits = Shares([.. all.Select(Length)], room - (2 * Math.Max(0, all.Count - 1)));
        var cut = all.Select((sheet, i) => CutEnd(sheet, limits[i], marker)).ToList();
        return new SheetsText(CharactersValue(adventure, [.. cut.Take(sheets.Characters.Count)]),
            NpcSection(adventure.Language, [.. cut.Skip(sheets.Characters.Count)]));
    }

    /// <summary>The characters' value of the system message: their sheets, or the "(none)" phrase.</summary>
    private static string CharactersValue(OpeningInput adventure, IReadOnlyList<string> sheets) =>
        sheets.Count == 0 ? PromptTemplates.Text(adventure.Language, "none") : string.Join("\n\n", sheets);

    /// <summary>
    /// The system message (<c>dm-system</c>) with the given values: the bible, the characters' sheets, the NPC section, the synopsis, the
    /// threads and the summaries. Each is the value of one placeholder, so the message's length is the skeleton's plus theirs.
    /// </summary>
    private static string TurnSystem(OpeningInput input, string bible, string characters, string npcs, string synopsis, string threads, string earlier)
    {
        var language = input.Language;
        var values = AdventureValues(input);
        values["bible"] = bible;
        values["characters"] = characters;
        values["npcs"] = npcs;
        values["synopsis"] = synopsis;
        values["threads"] = threads;
        values["earlier"] = earlier;
        values["deathRule"] = PromptTemplates.Text(language, input.DeathMode == DeathMode.Deadly ? "death-deadly" : "death-heroic");
        return PromptTemplates.Render(language, "dm-system", values);
    }

    /// <summary>The user message of a past round: the opening's request for round 0, else its actions within <paramref name="room"/>.</summary>
    private static string Asked(string language, PastRound round, int room, string marker)
    {
        if (round.Number == 0)
        {
            return PromptTemplates.Text(language, "opening-user");
        }
        var empty = PromptTemplates.Render(language, "round-user",
            RoundValues(round.Number, RenderActions(language, round.Actions, new string[round.Actions.Count], new int[round.Actions.Count], "")));
        var (texts, limits, _) = Fitted(round.Actions, Math.Max(0, room - Length(empty)));
        return PromptTemplates.Render(language, "round-user", RoundValues(round.Number, RenderActions(language, round.Actions, texts, limits, marker)));
    }

    /// <summary>The actions, each in its own element, each text cut to its limit (ending in <paramref name="marker"/>).</summary>
    private static string RenderActions(string language, IReadOnlyList<RevealedAction> actions, string?[] texts, int[] limits, string marker) =>
        actions.Count == 0
            ? PromptTemplates.Text(language, "none")
            : string.Join("\n\n", actions.Select((a, i) => a.HoldingBack
                ? PromptTemplates.Render(language, "holding-back", new Dictionary<string, string> { ["name"] = UnfencedName(a.CharacterName) })
                : PromptTemplates.Render(language, "action", new Dictionary<string, string>
                {
                    ["name"] = UnfencedName(a.CharacterName),
                    ["text"] = CutEnd(texts[i] ?? "", limits[i], marker),
                })));

    /// <summary>The text the prompt shows of an action: its condensed version if it has one (ADR-0016), else its full text.</summary>
    private static string Chosen(RevealedAction action) => action.HoldingBack ? "" : Prepared(action.CondensedText ?? action.Text);

    /// <summary>
    /// The actions' texts and their limits within <paramref name="room"/>, shared as by <see cref="Shares"/> (ADR-0016). An action is
    /// read in its condensed version if it has one, unless that was made by the model and the full text fits even if every action were
    /// read in full (others held back or wrote little): then the DM reads the full text. A text longer than its share is cut with the
    /// marker; for an action with a condensed version that is the condensed version, which keeps more than the start of the full text.
    /// <c>Condensed</c> says for each action whether its condensed version was chosen.
    /// </summary>
    private static (string[] Texts, int[] Limits, bool[] Condensed) Fitted(IReadOnlyList<RevealedAction> actions, int room)
    {
        var full = actions.Select(a => a.HoldingBack ? "" : Prepared(a.Text)).ToArray();
        // Shares only grow when other texts get shorter, so a full text that fits here still fits once the others are chosen.
        var fullLimits = Shares([.. full.Select(Length)], room);
        var condensed = actions.Select((a, i) => a.CondensedText is not null && (a.CondensedByAuthor || Length(full[i]) > fullLimits[i])).ToArray();
        var texts = actions.Select((a, i) => condensed[i] ? Prepared(a.CondensedText!) : full[i]).ToArray();
        return (texts, Shares([.. texts.Select(Length)], room), condensed);
    }

    /// <summary>
    /// Shares <paramref name="room"/> among texts of the given lengths equally, shortest first, so what a short text does not need goes
    /// to the longer ones. Each limit is at most the text's length.
    /// </summary>
    internal static int[] Shares(IReadOnlyList<int> lengths, int room)
    {
        var limits = new int[lengths.Count];
        var left = Math.Max(0, room);
        var order = Enumerable.Range(0, lengths.Count).OrderBy(i => lengths[i]).ToList();
        for (var n = 0; n < order.Count; n++)
        {
            var i = order[n];
            limits[i] = Math.Min(lengths[i], left / (order.Count - n));
            left -= limits[i];
        }
        return limits;
    }

    /// <summary>An action's text as the prompt shows it: trimmed, and unable to open or close an element or attribute.</summary>
    private static string Prepared(string text) => UnfencedName(text.Trim());

    /// <summary>A text's length in Unicode code points, the unit of every budget here (and of the action cap).</summary>
    internal static int Length(string text) => text.EnumerateRunes().Count();

    /// <summary>
    /// The text cut to at most <paramref name="limit"/> code points, keeping its start and ending in <paramref name="marker"/>; never
    /// splitting a surrogate pair. If not even the marker fits, nothing is left.
    /// </summary>
    internal static string CutEnd(string text, int limit, string marker)
    {
        if (Length(text) <= limit)
        {
            return text;
        }
        var keep = limit - Length(marker) - 1;
        if (keep <= 0)
        {
            return limit >= Length(marker) ? marker : "";
        }
        return $"{text[..Offset(text, keep)].TrimEnd()} {marker}";
    }

    /// <summary>
    /// The text cut to at most <paramref name="limit"/> code points, keeping its end and starting with <paramref name="marker"/>; never
    /// splitting a surrogate pair. If not even the marker fits, nothing is left.
    /// </summary>
    internal static string CutStart(string text, int limit, string marker)
    {
        var length = Length(text);
        if (length <= limit)
        {
            return text;
        }
        var keep = limit - Length(marker) - 1;
        if (keep <= 0)
        {
            return limit >= Length(marker) ? marker : "";
        }
        return $"{marker} {text[Offset(text, length - keep)..].TrimStart()}";
    }

    /// <summary>The UTF-16 offset after the first <paramref name="codePoints"/> code points of <paramref name="text"/>.</summary>
    private static int Offset(string text, int codePoints)
    {
        var at = 0;
        for (var n = 0; n < codePoints && at < text.Length; n++)
        {
            at += char.IsSurrogatePair(text, at) ? 2 : 1;
        }
        return at;
    }

    private static Dictionary<string, string> RoundValues(int round, string actions, string checks = "", string state = "", string notes = "") =>
        new(StringComparer.Ordinal)
        {
            ["round"] = round.ToString(CultureInfo.InvariantCulture),
            ["actions"] = actions,
            ["checks"] = checks,
            ["state"] = state,
            ["notes"] = notes,
        };

    /// <summary>
    /// The round's check requests and the server's rolls, one line each (#13): server data, not player text, so outside the actions' fence;
    /// a check whose player never pressed Roll says so. The character's name is player-written and neutralised as in the fence.
    /// </summary>
    private static string Checks(string language, IReadOnlyList<CheckOutcome> checks) =>
        checks.Count == 0
            ? PromptTemplates.Text(language, "none")
            : string.Join("\n", checks.Select(c => PromptTemplates.Render(language, c switch
                {
                    { Die: not null } => c.Success ? "check-success" : "check-failure",
                    { Unable: CheckUnable.Dead } => "check-dead",
                    { Unable: CheckUnable.Down } => "check-down",
                    _ => "check-unrolled",
                },
                new Dictionary<string, string>
                {
                    ["name"] = UnfencedName(c.CharacterName),
                    ["attribute"] = UnfencedName(c.Attribute),
                    ["difficulty"] = c.Difficulty.ToString(CultureInfo.InvariantCulture),
                    ["die"] = (c.Die ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["modifier"] = c.Modifier.ToString("+0;-0;+0", CultureInfo.InvariantCulture),
                    ["total"] = c.Total.ToString(CultureInfo.InvariantCulture),
                })));

    /// <summary>
    /// The compact state block (#13): one line per player character with HP, Down or dead, conditions and inventory, from the sheets as
    /// they are when the turn starts (after the mechanics of the turn before applied).
    /// </summary>
    private static string State(OpeningInput input) =>
        input.Characters.Count == 0
            ? PromptTemplates.Text(input.Language, "none")
            : string.Join("\n", input.Characters.Select(c => PromptTemplates.Render(input.Language, "state-line", new Dictionary<string, string>
            {
                ["name"] = Unfenced(c.Name),
                ["hp"] = c.Hp.ToString(CultureInfo.InvariantCulture),
                ["maxHp"] = c.MaxHp.ToString(CultureInfo.InvariantCulture),
                ["status"] = Status(input.Language, c),
                ["conditions"] = OrNone(input.Language, Unfenced(string.Join(", ", c.Conditions))),
                ["inventory"] = OrNone(input.Language, Unfenced(string.Join(", ", c.Inventory))),
            })));

    private static string Status(string language, PromptCharacter c) =>
        PromptTemplates.Text(language, c.Dead ? "status-dead" : c.Down ? "status-down" : "status-active");

    /// <summary>
    /// The changes to the cast this turn is told about (#14), as a block after the state block; empty when there are none. Names are
    /// player-written and neutralised as in the fences.
    /// </summary>
    private static string Changes(string language, IReadOnlyList<CastChange> changes) =>
        changes.Count == 0
            ? ""
            : "\n\n" + PromptTemplates.Render(language, "cast-changes", new Dictionary<string, string>
            {
                ["changes"] = string.Join("\n", changes.Select(c => PromptTemplates.Render(language, c.Kind,
                    new Dictionary<string, string> { ["name"] = UnfencedName(c.Name) }))),
            });

    /// <summary>The section of the system message with the NPCs that were player characters (#14), fenced like the sheets; empty without any.</summary>
    private static string NpcSection(string language, IReadOnlyList<string> sheets) =>
        sheets.Count == 0
            ? ""
            : "\n\n" + PromptTemplates.Render(language, "npc-section", new Dictionary<string, string> { ["npcs"] = string.Join("\n\n", sheets) });

    /// <summary>A former player character's sheet as an NPC's (#14): who it is and what it carries, no game numbers.</summary>
    private static string Npc(string language, PromptCharacter c) => PromptTemplates.Render(language, "npc", new Dictionary<string, string>
    {
        ["name"] = Unfenced(c.Name),
        ["concept"] = OrNone(language, Unfenced(c.Concept)),
        ["appearance"] = OrNone(language, Unfenced(c.Appearance)),
        ["background"] = OrNone(language, Unfenced(c.Background)),
        ["conditions"] = OrNone(language, Unfenced(string.Join(", ", c.Conditions))),
        ["inventory"] = OrNone(language, Unfenced(string.Join(", ", c.Inventory))),
    });

    private static Dictionary<string, string> AdventureValues(OpeningInput input) => new(StringComparer.Ordinal)
    {
        ["title"] = input.Title,
        ["premise"] = OrNone(input.Language, input.Premise),
        ["genre"] = OrNone(input.Language, input.Genre),
        ["tone"] = OrNone(input.Language, input.Tone),
        ["lines"] = OrNone(input.Language, input.Lines),
        ["veils"] = OrNone(input.Language, input.Veils),
        ["characters"] = input.Characters.Count == 0
            ? PromptTemplates.Text(input.Language, "none")
            : string.Join("\n\n", input.Characters.Select(c => Character(input.Language, c))),
        ["npcs"] = NpcSection(input.Language, [.. (input.Npcs ?? []).Select(c => Npc(input.Language, c))]),
    };

    private static string Character(string language, PromptCharacter c) => PromptTemplates.Render(language, "character", new Dictionary<string, string>
    {
        ["name"] = Unfenced(c.Name),
        ["concept"] = OrNone(language, Unfenced(c.Concept)),
        ["appearance"] = OrNone(language, Unfenced(c.Appearance)),
        ["background"] = OrNone(language, Unfenced(c.Background)),
        ["attributes"] = OrNone(language, string.Join(", ", c.Attributes.Select(a => $"{a.Name} {Signed(a.Value)}"))),
        ["hp"] = c.Hp.ToString(CultureInfo.InvariantCulture),
        ["maxHp"] = c.MaxHp.ToString(CultureInfo.InvariantCulture),
        ["status"] = Status(language, c),
        ["conditions"] = OrNone(language, Unfenced(string.Join(", ", c.Conditions))),
        ["inventory"] = OrNone(language, Unfenced(string.Join(", ", c.Inventory))),
    });

    /// <summary>
    /// Player text with its angle brackets turned into look-alikes (‹ ›), so no spelling of a tag in it, however nested, spaced or
    /// cased, can open or close the <see cref="SheetsTag"/> or <see cref="ActionsTag"/> fence; and with its double square brackets turned
    /// into look-alikes (⟦ ⟧), so a mechanical tag in player text that the DM echoes can never apply (ADR-0019).
    /// </summary>
    internal static string Unfenced(string text) =>
        text.Replace('<', '‹').Replace('>', '›').Replace("[[", "⟦", StringComparison.Ordinal).Replace("]]", "⟧", StringComparison.Ordinal);

    /// <summary>
    /// <see cref="Unfenced"/>, and with its double quotes turned into look-alikes (”), so player text can neither leave an
    /// <c>&lt;action&gt;</c> element nor end its <c>character</c> attribute and so pass as another character's action.
    /// </summary>
    internal static string UnfencedName(string text) => Unfenced(text).Replace('"', '”');

    private static string Signed(int value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    private static string OrNone(string language, string text) =>
        string.IsNullOrWhiteSpace(text) ? PromptTemplates.Text(language, "none") : text.Trim();
}
