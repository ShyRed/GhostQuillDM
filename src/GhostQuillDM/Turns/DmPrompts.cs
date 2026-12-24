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
/// died). <see cref="CharsPerToken"/>: the narration model's calibrated estimate (#19, ADR-0025; the language's seed without one).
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
/// A DM turn's prompt as <see cref="DmPrompts.TryPlan"/> built it: the messages, what they show of each of this round's actions, the oldest round
/// of the verbatim window and the oldest round of the compacted summaries (null when the prompt read no memory), which the attempt records so the
/// next turn starts there.
/// </summary>
public sealed record TurnPlan(IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ActionRead> Reads, int? VerbatimFrom, int? SummariesFrom = null);

/// <summary>
/// Builds the DM's prompts from the templates of the adventure language (<see cref="PromptTemplates"/>). Deterministic: the same
/// input gives the same messages, byte for byte (stable order, no timestamps). The opening of #8 holds the rules and style, the content
/// boundaries, the adventure, the campaign bible and the characters; a DM turn (#9) assembles spec §6's sections within budgets (#19,
/// <see cref="TryPlan"/>, ADR-0025).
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
    /// <see cref="Opening(OpeningInput, string)"/> on a provider's context: a bible too long for what the context leaves beside the reply's reserve
    /// (<paramref name="maxTokens"/>) and the rest of the prompt, by <paramref name="charsPerToken"/>, is cut from its end with the marker, as in a
    /// DM turn's prompt; one that fits goes in whole. Nothing else is cut: if the rest does not fit even without the bible, the prompt is the uncut
    /// one, and the server decides.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Opening(OpeningInput input, string bible, int contextSize, int maxTokens, double charsPerToken)
    {
        var whole = Opening(input, bible);
        var text = bible.Trim();
        var over = whole.Sum(m => Length(m.Content) + Overhead(charsPerToken)) - Budget(charsPerToken, contextSize, maxTokens);
        var room = Length(text) - over;
        return over <= 0 || room < 0 ? whole : Opening(input, CutEnd(text, room, PromptTemplates.Text(input.Language, "cut-marker")));
    }

    /// <summary>
    /// The tokens a DM turn leaves for its reply and asks the model for: <c>GhostQuill:DmMaxTokens</c>, but at most a quarter of the
    /// provider's context, so a small context still leaves room for the prompt.
    /// </summary>
    public static int ReplyReserve(int contextSize, int dmMaxTokens) => Math.Max(1, Math.Min(dmMaxTokens, contextSize / 4));

    /// <summary>
    /// The token cap of the campaign bible's second call after one of <paramref name="first"/> tokens cut it off (#87): four times that, but at
    /// most half of the provider's context, and never more than the context leaves beside the prompt, estimated by
    /// <paramref name="charsPerToken"/>. Null when that is no larger than the first: another call would be cut off the same way.
    /// </summary>
    public static int? LargerReply(int contextSize, int first, IReadOnlyList<ChatMessage> prompt, double charsPerToken)
    {
        var promptTokens = prompt.Sum(m => MessageOverheadTokens + (int)Math.Ceiling(Length(m.Content) / charsPerToken));
        var larger = (int)Math.Min(4L * first, Math.Min(contextSize / 2, contextSize - promptTokens));
        return larger > first ? larger : null;
    }

    /// <summary>
    /// How long a chapter summary and the synopsis are asked to be (#21, ADR-0027), in characters, by the narration model's prompt budget: a chapter
    /// summary a quarter of the compacted rounds' cap (300 to 1,500), the synopsis its section's cap less the section's heading (300 to 4,000), so the
    /// DM's prompt shows several chapters, and the synopsis whole.
    /// </summary>
    public static (int Chapter, int Synopsis) MemoryLengths(string language, int contextSize, int maxTokens, double charsPerToken)
    {
        var budget = Budget(charsPerToken, contextSize, maxTokens);
        var heading = Length(PromptTemplates.Render(language, "synopsis-section", new Dictionary<string, string> { ["synopsis"] = "" }));
        return (Math.Clamp(Share(budget, PromptBudget.SummariesShare) / 4, 300, 1500), Math.Clamp(Share(budget, PromptBudget.SynopsisShare) - heading, 300, 4000));
    }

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
    /// Builds the prompt of the DM turn of round <see cref="TurnInput.Round"/> (spec §6, ADR-0025), in spec §6's order, most stable first:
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
    /// <item>The core block within its caps: the sheets as players wrote them (shared equally), the bible (cut from its end), the synopsis, whole
    /// threads, the current scene (with the notes' heading). If the room left is less than <see cref="PromptBudget.MinRoomShare"/> of the budget
    /// or <see cref="PromptBudget.MinRoomPerPart"/> per acting character and once more, there is no prompt (<c>context_too_small</c>).</item>
    /// <item>The last full round and the one before stay verbatim (each round's actions within <see cref="PromptBudget.PastActionsShare"/> of the
    /// budget, or at their floors where that would show one empty, #110), but give way to this round's actions down to the room the read limit
    /// promises (<see cref="PublicActionsRoom"/>): their DM turns are cut from their start, the older first, then their actions, never below their
    /// floors (but <see cref="LastResort"/>).</item>
    /// <item>This round's actions get what they need, by the reading rule of ADR-0016, cut to equal shares with the marker when they do not fit;
    /// never less than the read limit each.</item>
    /// <item>The cards within their cap, whole, in order; an NPC's card memory with its sheet out of the cards' room. The retrieved memories claim
    /// their whole cap (or what is left), so nothing after depends on what the retrieval offers; they are filled, whole and in its order, once the
    /// rest is known, less the round summaries the prompt shows (compacted, in the scene, or of a round shown verbatim).</item>
    /// <item>The older rounds verbatim and the compacted rounds' summaries share the rest (<see cref="Compacted"/>); only what they leave goes to
    /// the bible and the sheets beyond their caps (the bible in steps of <see cref="PromptBudget.BibleStep"/>).</item>
    /// </list>
    /// Without memory, older rounds go in newest first while they fit (#9). Null when the context is too small for a usable prompt; never when the
    /// read limit for the same adventure and round is above zero.
    /// </summary>
    public static TurnPlan? TryPlan(TurnInput input) => TryPlan(input, out _);

    /// <summary>
    /// <see cref="TryPlan(TurnInput)"/>, saying why there is no prompt: <see cref="TooLittleRoom"/> (the core block leaves less than the minimum room)
    /// or <see cref="FloorsDoNotFit"/> (the newest rounds and this round's actions do not fit even at their floors). Before the turn fails, what is
    /// least needed gives way, so a prompt is built wherever #9 built one (but for the two cases of #110 in ADR-0025): first the memory (the prompt is
    /// built as #9 built it, older rounds newest first; the window and summaries recorded before stay for the next turn), then the guarantee of the
    /// round before the newest one (it goes in only if it fits, as #9 had it), then the bible, by what the markers of the newest round's actions
    /// take. The failure is the last attempt's.
    /// </summary>
    public static TurnPlan? TryPlan(TurnInput input, out string? failure)
    {
        if (Plan(input, PromptBudget.VerbatimRounds, out failure) is { } plan)
        {
            return plan;
        }
        var bare = input with { Memory = null };
        var last = (input.Memory is null ? null : Plan(bare, PromptBudget.VerbatimRounds, out failure)) ?? Plan(bare, 1, out failure);
        // Room for a marker for each of the newest round's actions, which #9 could show empty, may be all that is missing (#110).
        return last is null && failure == FloorsDoNotFit && input.History.Count > 0
            ? Plan(bare, 1, out failure, input.History[^1].Actions.Count * Length(PromptTemplates.Text(input.Adventure.Language, "cut-marker")))
            : last;
    }

    /// <summary>The prompt with <paramref name="newest"/> rounds always verbatim and the bible shorter by <paramref name="fromBible"/>, or null and why.</summary>
    private static TurnPlan? Plan(TurnInput input, int newest, out string? failure, int fromBible = 0)
    {
        failure = null;
        var adventure = input.Adventure;
        var language = adventure.Language;
        var marker = PromptTemplates.Text(language, "cut-marker");
        var perToken = input.CharsPerToken ?? CharsPerToken(language);
        var budget = Budget(perToken, input.ContextSize, input.MaxTokens);
        var overhead = Overhead(perToken);
        var memory = input.Memory;
        var history = input.History;
        var guaranteed = history.Skip(Math.Max(0, history.Count - newest)).ToList();
        var older = history.Take(history.Count - guaranteed.Count).ToList();
        var end = guaranteed.Count > 0 ? guaranteed[0].Number : input.Round;

        // 1. The fixed text: the system message and the instruction without their variable parts, and their two messages' overhead.
        var checks = Checks(language, input.Checks ?? []);
        var state = State(adventure) + Changes(language, input.Changes ?? []);
        var fixedLength = Length(TurnSystem(adventure, "", "", "", "", "", "")) + (2 * overhead) + Length(PromptTemplates.Render(language, "turn-user",
            RoundValues(input.Round, RenderActions(language, input.Actions, new string[input.Actions.Count], new int[input.Actions.Count], ""), checks, state)));

        // 2. The core block within its caps.
        var sheetsCap = Share(budget, PromptBudget.SheetsShare);
        var sheets = Sheets(adventure, null);
        var sheetsShown = SheetsWithin(adventure, sheets, sheetsCap, marker);
        var bible = input.Bible.Trim();
        var bibleCap = Math.Max(0, Math.Min(Share(budget, PromptBudget.BibleShare), fromBible > 0 ? Length(bible) : int.MaxValue) - fromBible);
        var synopsis = memory is null ? "" : Section(language, memory.Synopsis.Trim(), Share(budget, PromptBudget.SynopsisShare), marker);
        var threads = memory is null ? "" : Threads(language, memory.Threads, Share(budget, PromptBudget.ThreadsShare));
        var notes = new Notes(language);
        var sceneRounds = memory is null ? [] : SceneRounds(memory, input.Round, end);
        var sceneClaim = sceneRounds.Count == 0 ? 0 : notes.Claim(Math.Min(Share(budget, PromptBudget.SceneShare), notes.Wrapper + SceneCost(language, sceneRounds)));
        var room = budget - fixedLength - sheetsShown.Length - Length(OrNone(language, CutEnd(bible, bibleCap, marker))) - Length(synopsis)
            - Length(threads) - sceneClaim;
        if (room < MinRoom(budget, input.Actions.Count(a => !a.HoldingBack)))
        {
            failure = TooLittleRoom;
            return null;
        }
        var minimum = PublicActionsRoom(adventure, input.Round, input.Checks ?? [], input.Changes ?? [], perToken, input.ContextSize, input.MaxTokens,
            synopsis.Length > 0, PastActors(history));
        // Whatever the read limit promises, every action keeps at least its floor: the newest rounds give way for that too (down to theirs).
        var floors = input.Actions.Sum(a => Math.Min(Length(Chosen(a)), MinKeptPerPart));

        // 3–4. The two newest rounds verbatim and this round's actions: the reading rule decides the actions' texts against the room they could
        // have; the newest rounds give way to what they need, but never below the promised minimum.
        var pastActions = Share(budget, PromptBudget.PastActionsShare);
        var kept = guaranteed.Select(r => new Shown(r, Asked(language, r, pastActions, marker), r.Narration)).ToList();
        // As #9 did, the actions may take up to half the room before the newest DM turns are cut for them.
        var half = Math.Min(input.Actions.Sum(a => Length(Chosen(a))), room / 2);
        var (texts, limits, condensed) = Fitted(input.Actions, Math.Max(Math.Max(Math.Max(minimum, floors), half), room - kept.Sum(k => k.Cost(overhead))));
        if (kept.Sum(k => k.Cost(overhead)) > room - limits.Sum())
        {
            kept = GiveWay(language, kept, kept.Sum(k => k.Cost(overhead)) - (room - limits.Sum()), overhead, marker);
            kept = LastResort(language, kept, kept.Sum(k => k.Cost(overhead)) - (room - floors), pastActions, overhead, marker);
            if (kept.Sum(k => k.Cost(overhead)) > room - limits.Sum())
            {
                (texts, limits, condensed) = Fitted(input.Actions, Math.Max(0, room - kept.Sum(k => k.Cost(overhead))));
            }
        }
        // The newest rounds alone may be too much too, when every character holds back and no action's floor shows it.
        if (texts.Where((text, i) => limits[i] < Math.Min(MinKeptPerPart, Length(text))).Any() || kept.Sum(k => k.Cost(overhead)) > room)
        {
            failure = FloorsDoNotFit;
            return null;
        }
        var left = room - kept.Sum(k => k.Cost(overhead)) - limits.Sum();

        // 5. The compacted rounds' summaries the turns before showed are set aside first (within their cap), so the section never has to shrink
        // for this turn's cards; a compaction this turn frees far more of the verbatim rounds' room than its summaries take. Then the triggered
        // cards, whole, within their cap; the NPCs' card memory goes with their sheets, out of the cards' room (its cards may be secret, so the
        // read limit never counts on it).
        var summariesClaim = memory is null ? 0 : Math.Clamp(EarlierCost(language, Earlier(language, memory, memory.SummariesFrom, Math.Min(end, memory.VerbatimFrom))),
            0, Math.Min(Share(budget, PromptBudget.SummariesShare), Math.Max(0, left)));
        left -= summariesClaim;
        if (memory is not null)
        {
            var cardsRoom = Math.Min(Share(budget, PromptBudget.CardsShare), Math.Max(0, left));
            var remembered = SheetsWithin(adventure, Sheets(adventure, memory), sheetsCap, marker);
            if (remembered.Length > sheetsShown.Length && remembered.Length - sheetsShown.Length <= cardsRoom
                && SheetsWithin(adventure, Sheets(adventure, memory), int.MaxValue / 2, marker).Length <= sheetsCap)
            {
                cardsRoom -= remembered.Length - sheetsShown.Length;
                left -= remembered.Length - sheetsShown.Length;
                (sheets, sheetsShown) = (Sheets(adventure, memory), remembered);
            }
            var listed = (adventure.Npcs ?? []).Where(n => n.Id is not null).Select(n => n.Id!.Value).ToHashSet();
            var cards = TriggeredCards(memory, input, sceneRounds).Where(c => c.CharacterId is not { } id || !listed.Contains(id));
            left -= notes.AddBlock("cards-block", "cards", cards.Select(c => Card(language, c)), cardsRoom);
        }
        // The retrieved memories (#20, ADR-0026), whole, within their cap, without the round summaries of the rounds from where the compaction starts
        // (all shown); they are filled once the rest of the prompt is known, as they also leave out the summaries the scene shows. Their room is what
        // the compacted rounds leave of the rest at their whole cap, up to the memories' own cap (#21's re-review): the compacted section, the story's
        // record and cached in the system message, keeps the room it may grow into first. The window, the section and the bible and sheets beyond
        // their caps count the memories at that room whatever they offer, so nothing in the system message, nor where the window starts, moves
        // with what the retrieval offers.
        var shownFrom = memory is null ? 0 : Math.Min(memory.SummariesFrom, Math.Min(end, Math.Max(memory.VerbatimFrom, older.Count > 0 ? older[0].Number : end)));
        List<RetrievedMemory> offered = memory is null ? [] : [.. memory.Memories.Where(m => m.Kind != ArchivistSchema.RoundSummary || m.Round < shownFrom)];
        var rest = Math.Max(0, left) + summariesClaim;
        var memoriesCap = memory is null ? 0
            : Math.Min(Share(budget, PromptBudget.MemoriesShare), Math.Max(0, rest - Math.Min(Share(budget, PromptBudget.SummariesShare), rest)));
        left -= memoriesCap;

        // 6. The older rounds verbatim and the summaries share the rest; only then do the bible and the sheets take what is left.
        var olderShown = older.Select(r => new Shown(r, Asked(language, r, pastActions, marker), r.Narration)).ToList();
        List<Shown> verbatim;
        var earlier = "";
        int? verbatimFrom = null;
        int? summariesFrom = null;
        if (memory is null)
        {
            verbatim = [];
            foreach (var r in olderShown.AsEnumerable().Reverse())
            {
                if (verbatim.Sum(v => v.Cost(overhead)) + r.Cost(overhead) > left)
                {
                    break;
                }
                verbatim.Insert(0, r);
            }
        }
        else
        {
            (verbatim, earlier, var from, var sfrom, var compacted) = Compacted(language, memory, olderShown, end, Math.Max(0, left) + summariesClaim,
                overhead, Share(budget, PromptBudget.SummariesShare));
            (verbatimFrom, summariesFrom) = (from, sfrom);
            var hidden = verbatim.Select(v => v.Round.Number).Concat(memory.Summaries.Where(s => s.Round >= sfrom && s.Round < from).Select(s => s.Round))
                .ToHashSet();
            var (scene, inScene) = Scene(language, [.. sceneRounds.Where(s => !hidden.Contains(s.Round))], sceneClaim - notes.Wrapper);
            notes.Scene(scene);
            // Exactly the round summaries the prompt shows, or whose round it shows verbatim, are left out of the memories.
            var shown = verbatim.Concat(kept).Select(v => v.Round.Number).Concat(compacted).Concat(inScene).ToHashSet();
            notes.AddBlock("memories-block", "memories",
                offered.Where(m => m.Kind != ArchivistSchema.RoundSummary || !shown.Contains(m.Round)).Select(m => MemoryLine(language, m)), memoriesCap);
        }
        // The verbatim rounds own the rest while any older round is not shown verbatim (the window grows into it); only beyond that may the bible
        // and the sheets take more, so their cut never moves with the window between compactions.
        left = verbatim.Count < older.Count ? 0 : left + summariesClaim - verbatim.Sum(v => v.Cost(overhead)) - Length(earlier);
        // What the bible and the sheets take beyond their caps is measured as cut, so a space trimmed at a cut never makes it more than is left.
        var bibleCost = Length(OrNone(language, CutEnd(bible, bibleCap, marker)));
        var bibleShown = BibleWithin(bible, bibleCap, Math.Max(0, left), Math.Max(1, Share(budget, PromptBudget.BibleStep)));
        while (bibleShown > bibleCap && Length(OrNone(language, CutEnd(bible, bibleShown, marker))) - bibleCost > left)
        {
            bibleShown = Math.Max(bibleCap, bibleShown - Math.Max(1, Share(budget, PromptBudget.BibleStep)));
        }
        left -= Length(OrNone(language, CutEnd(bible, bibleShown, marker))) - bibleCost;
        for (var wide = sheetsCap + left; left > 0 && wide > sheetsCap && sheetsShown.Length < SheetsWithin(adventure, sheets, int.MaxValue / 2, marker).Length;
            wide -= Math.Max(1, (wide - sheetsCap) / 2))
        {
            var wider = SheetsWithin(adventure, sheets, wide, marker);
            if (wider.Length - sheetsShown.Length <= left)
            {
                sheetsShown = wider;
                break;
            }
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
        return new TurnPlan(messages, reads, verbatimFrom, summariesFrom);
    }

    /// <summary>Why <see cref="TryPlan(TurnInput, out string?)"/> built no prompt: the core block leaves less than the minimum room.</summary>
    public const string TooLittleRoom = "too_little_room";

    /// <summary>Why <see cref="TryPlan(TurnInput, out string?)"/> built no prompt: the newest rounds and the actions do not fit even at their floors.</summary>
    public const string FloorsDoNotFit = "floors_do_not_fit";

    /// <summary>A past round as the prompt shows it: its user message and its DM turn (perhaps cut), and what both cost with their overhead.</summary>
    private sealed record Shown(PastRound Round, string Asked, string Narration)
    {
        public int Cost(int overhead) => Length(Asked) + Length(Narration) + (2 * overhead);
    }

    /// <summary>
    /// The two newest rounds made <paramref name="excess"/> shorter where they can: their DM turns cut from their start, the older first, then
    /// their actions, each never below its floor (<see cref="PromptBudget.MinKeptPerPart"/>, a DM turn with <see cref="PromptBudget.CutMargin"/>
    /// more, so whitespace at the cut cannot take it below).
    /// </summary>
    private static List<Shown> GiveWay(string language, List<Shown> kept, int excess, int overhead, string marker)
    {
        var shorter = new List<Shown>(kept);
        for (var i = 0; i < shorter.Count && excess > 0; i++)
        {
            var length = Length(shorter[i].Narration);
            var narration = CutStart(shorter[i].Narration, Math.Max(Math.Min(length, MinKeptPerPart + PromptBudget.CutMargin), length - excess), marker);
            excess -= length - Length(narration);
            shorter[i] = shorter[i] with { Narration = narration };
        }
        for (var i = 0; i < shorter.Count && excess > 0; i++)
        {
            // A round whose share is below its floors is shorter already: giving way never makes one longer.
            var floors = Asked(language, shorter[i].Round, AskedFloor(language, shorter[i].Round), marker);
            if (Length(floors) < Length(shorter[i].Asked))
            {
                excess -= Length(shorter[i].Asked) - Length(floors);
                shorter[i] = shorter[i] with { Asked = floors };
            }
        }
        return shorter;
    }

    /// <summary>
    /// When this round's actions do not fit even at their floors (<paramref name="excess"/> is what is missing), the newest rounds whose actions
    /// got their floors only because the share of <paramref name="share"/> left one of them empty (<see cref="Asked"/>) give that room back, the
    /// older first, down to a marker for each action: a small context that had a prompt with empty past actions still has one (#110).
    /// </summary>
    private static List<Shown> LastResort(string language, List<Shown> kept, int excess, int share, int overhead, string marker)
    {
        var shorter = new List<Shown>(kept);
        for (var i = 0; i < shorter.Count && excess > 0; i++)
        {
            var (round, before) = (shorter[i].Round, shorter[i].Cost(overhead));
            if (LeavesEmpty(round, share - AskedFrame(language, round), marker))
            {
                shorter[i] = shorter[i] with { Asked = Asked(language, round, Length(shorter[i].Asked) - excess, marker, Length(marker)) };
                excess -= before - shorter[i].Cost(overhead);
            }
        }
        return shorter;
    }

    /// <summary>What an action cut to its floor takes: <see cref="PromptBudget.MinKeptPerPart"/> of its text and the marker.</summary>
    private static int ActionFloor(string marker) => MinKeptPerPart + Length(marker) + 1;

    /// <summary>The room a past round's user message is cut to at the most: its frame and each action's floor.</summary>
    private static int AskedFloor(string language, PastRound round) =>
        AskedFrame(language, round) + (round.Actions.Count * ActionFloor(PromptTemplates.Text(language, "cut-marker")));

    /// <summary>What a past round's user message takes without the text of its actions.</summary>
    private static int AskedFrame(string language, PastRound round) =>
        Length(PromptTemplates.Render(language, "round-user",
            RoundValues(round.Number, RenderActions(language, round.Actions, new string[round.Actions.Count], new int[round.Actions.Count], ""))));

    /// <summary>Whether an action of the round would have neither text nor marker in <paramref name="room"/>, though its player wrote one.</summary>
    private static bool LeavesEmpty(PastRound round, int room, string marker)
    {
        var (texts, limits, _) = Fitted(round.Actions, Math.Max(0, room));
        return texts.Where((text, i) => limits[i] < Math.Min(Length(text), Length(marker))).Any();
    }

    /// <summary>
    /// The compaction of the older rounds (spec §6, ADR-0025), with memory: the rounds shown verbatim, the compacted rounds' section, where the
    /// window and the section now start, and the rounds the section shows (a chapter's included, #21), which the retrieved memories leave out (#20).
    /// Both starts are recorded with the attempt and only move on:
    /// <list type="bullet">
    /// <item>The verbatim window starts where the turns before left it (or at the oldest round loaded). When it and the section do not fit
    /// <paramref name="room"/>, its oldest rounds leave it at once, until it fills at most half of what the section leaves, so it then grows for
    /// several rounds before it moves again. A round that leaves it is compacted, into its chapter's summary or its own.</item>
    /// <item>The section shows the rounds from its own start up to the window's (<see cref="Earlier(string, DmMemory, int, int)"/>: each closed chapter
    /// within them by its summary, #21, the other rounds by theirs). When they pass their cap, its oldest half is dropped at once. It depends on
    /// nothing else, so it stays the same, byte for byte, between compactions, but for a chapter that closes within it: its rounds' summaries give way
    /// to the chapter's, once.</item>
    /// <item>A round between the two starts that neither a chapter's summary nor its own covers (the Archivist is behind, or dropped it as invalid) is
    /// shown verbatim before the window: more raw rounds, never a hole. Only if they do not fit are the oldest of them left out, and only then, as a
    /// last resort, the window's oldest rounds. The window does not wait for them (nor move back once they are summarized).</item>
    /// </list>
    /// </summary>
    private static (List<Shown> Verbatim, string Earlier, int From, int SummariesFrom, List<int> Compacted) Compacted(string language, DmMemory memory,
        List<Shown> older, int end, int room, int overhead, int cap)
    {
        var summaries = memory.Summaries.ToDictionary(s => s.Round);
        // The section's cap, or less when not even that is left: then its oldest half goes at once too, and stays gone.
        cap = Math.Min(cap, room);
        var from = Math.Min(end, Math.Max(memory.VerbatimFrom, older.Count > 0 ? older[0].Round.Number : end));
        List<Shown> Window(int start) => [.. older.Where(r => r.Round.Number >= start)];
        List<EarlierLine> Before(int start, int stop) => Earlier(language, memory, start, stop);
        int Capped(int start, int stop)
        {
            while (EarlierCost(language, Before(start, stop)) > cap)
            {
                var shown = Before(start, stop);
                var half = (shown.Count + 1) / 2;
                start = half < shown.Count ? shown[half].FirstRound : stop;
            }
            return start;
        }
        // The rounds between the two starts that no line covers (no summary): shown verbatim before the window, so they count when the window grows
        // (#21's re-review): they make it compact rather than being squeezed out by it.
        int Gap(int start, int stop) => older.Where(r => r.Round.Number >= start && r.Round.Number < stop && !summaries.ContainsKey(r.Round.Number))
            .Sum(r => r.Cost(overhead));
        var sfrom = Capped(Math.Min(memory.SummariesFrom, from), from);
        if (Window(from).Sum(r => r.Cost(overhead)) + EarlierCost(language, Before(sfrom, from)) + Gap(sfrom, from) > room)
        {
            // A round without a summary that the window leaves stays verbatim before it (below), so the window never waits for the Archivist.
            while (Window(from) is { Count: > 0 } window
                && window.Sum(r => r.Cost(overhead)) > (room - EarlierCost(language, Before(Capped(sfrom, from), from)) - Gap(Capped(sfrom, from), from)) / 2)
            {
                from = window.Count > 1 ? window[1].Round.Number : end;
            }
            sfrom = Capped(sfrom, from);
        }
        var earlier = Before(sfrom, from);
        var earlierCost = EarlierCost(language, earlier);
        // A chapter's line stands only for rounds that all have their summary (Earlier), so a round without one is never inside it.
        var verbatim = older.Where(r => r.Round.Number >= sfrom && r.Round.Number < from && !summaries.ContainsKey(r.Round.Number)).Concat(Window(from)).ToList();
        if (earlierCost > room)
        {
            // Not even the section fits: the newest of its lines that do, this turn only.
            earlier = [.. earlier.AsEnumerable().Reverse().Where((_, i) => EarlierCost(language, [.. earlier.TakeLast(i + 1)]) <= room).Reverse()];
            earlierCost = EarlierCost(language, earlier);
        }
        while (verbatim.Count > 0 && verbatim.Sum(r => r.Cost(overhead)) > room - earlierCost)
        {
            verbatim.RemoveAt(0);
        }
        return (verbatim, earlier.Count == 0 ? "" : PromptTemplates.Render(language, "earlier-section",
            new Dictionary<string, string> { ["summaries"] = string.Join("\n", earlier.Select(e => e.Line)) }), from, sfrom,
            // The rounds the section shows: by their own summaries, or by their chapter's, which stands for them (#21).
            [.. earlier.SelectMany(e => Enumerable.Range(e.FirstRound, e.LastRound - e.FirstRound + 1))]);
    }

    /// <summary>One line of the compacted rounds' section: a closed chapter's summary standing for its rounds, or one round's summary.</summary>
    private sealed record EarlierLine(int FirstRound, int LastRound, string Line, bool Chapter);

    /// <summary>
    /// The compacted rounds' section's lines for rounds <paramref name="start"/> to before <paramref name="stop"/>, oldest first (#21): each closed chapter
    /// whose rounds all lie there and that has a summary, by its summary; every other round there with a summary, by its own.
    /// </summary>
    private static List<EarlierLine> Earlier(string language, DmMemory memory, int start, int stop)
    {
        // Only a chapter whose every round has its summary stands for them: one with a round the Archivist left without (dropped or skipped) is not
        // in its summary either, so it is shown by its rounds' lines and that round verbatim (#19's "never a hole").
        var rounds = memory.Summaries.Select(s => s.Round).ToHashSet();
        var chapters = memory.Chapters.Where(c => c.Text.Length > 0 && c.FirstRound >= start && c.LastRound < stop
            && Enumerable.Range(c.FirstRound, c.LastRound - c.FirstRound + 1).All(rounds.Contains)).ToList();
        return [.. chapters.Select(c => new EarlierLine(c.FirstRound, c.LastRound, ChapterLine(language, c), Chapter: true))
            .Concat(memory.Summaries.Where(s => s.Round >= start && s.Round < stop && !chapters.Exists(c => c.FirstRound <= s.Round && s.Round <= c.LastRound))
                .Select(s => new EarlierLine(s.Round, s.Round, SummaryLine(language, s), Chapter: false)))
            .OrderBy(e => e.FirstRound)];
    }

    /// <summary>What the compacted rounds' section costs with these lines in it (0 without any).</summary>
    private static int EarlierCost(string language, IReadOnlyList<EarlierLine> lines) =>
        lines.Count == 0
            ? 0
            : Length(PromptTemplates.Render(language, "earlier-section", new Dictionary<string, string> { ["summaries"] = "" }))
                + lines.Sum(e => Length(e.Line) + 1) - 1;

    private static string SummaryLine(string language, RoundSummary summary) =>
        PromptTemplates.Render(language, "earlier-line", new Dictionary<string, string>
        {
            ["round"] = summary.Round.ToString(CultureInfo.InvariantCulture),
            ["text"] = Unfenced(summary.Text.Trim()),
        });

    private static string ChapterLine(string language, ChapterText chapter) =>
        PromptTemplates.Render(language, "earlier-chapter", new Dictionary<string, string>
        {
            ["number"] = chapter.Number.ToString(CultureInfo.InvariantCulture),
            ["first"] = chapter.FirstRound.ToString(CultureInfo.InvariantCulture),
            ["last"] = chapter.LastRound.ToString(CultureInfo.InvariantCulture),
            ["text"] = Unfenced(chapter.Text.Trim()),
        });

    /// <summary>
    /// The rounds of the current scene (#21): the open chapter's, the rounds after the newest closed chapter, by their summaries, before the two
    /// newest rounds, which are always verbatim.
    /// </summary>
    private static List<RoundSummary> SceneRounds(DmMemory memory, int round, int end)
    {
        var start = memory.Chapters.Where(c => c.LastRound < round).Select(c => c.LastRound).DefaultIfEmpty(-1).Max();
        return [.. memory.Summaries.Where(s => s.Round > start && s.Round < end)];
    }

    private static int SceneCost(string language, List<RoundSummary> rounds) =>
        Length(PromptTemplates.Render(language, "scene-block", new Dictionary<string, string> { ["scene"] = "" }))
        + rounds.Sum(s => Length(SummaryLine(language, s)) + 1);

    /// <summary>
    /// The scene block: the newest of its rounds' summaries that fit <paramref name="room"/>, oldest first; empty without any. With the rounds it
    /// shows.
    /// </summary>
    private static (string Block, List<int> Rounds) Scene(string language, List<RoundSummary> rounds, int room)
    {
        var shown = new List<RoundSummary>();
        foreach (var summary in rounds.AsEnumerable().Reverse())
        {
            if (SceneCost(language, [summary, .. shown]) > room)
            {
                break;
            }
            shown.Insert(0, summary);
        }
        return (shown.Count == 0
            ? ""
            : PromptTemplates.Render(language, "scene-block", new Dictionary<string, string> { ["scene"] = string.Join("\n", shown.Select(s => SummaryLine(language, s))) }),
            [.. shown.Select(s => s.Round)]);
    }

    /// <summary>
    /// The cards this round brings in (#18, ADR-0023, ADR-0025), as of now: those whose trigger terms this round's actions mention, then the two
    /// newest rounds (their actions and DM turns, the newest first), then the current scene's summaries, each group in the order of first mention.
    /// </summary>
    private static IEnumerable<EntityCard> TriggeredCards(DmMemory memory, TurnInput input, List<RoundSummary> scene)
    {
        var byId = memory.Cards.ToDictionary(c => c.Id);
        var actions = string.Join("\n", input.Actions.Where(a => !a.HoldingBack).SelectMany(a => new[] { a.Text, a.CondensedText ?? "" }));
        var recent = input.History.TakeLast(PromptBudget.VerbatimRounds).Reverse()
            .Select(r => string.Join("\n", r.Actions.Where(a => !a.HoldingBack).Select(a => a.Text).Append(r.Narration)));
        var groups = new[] { actions }.Concat(recent).Append(string.Join("\n", scene.Select(s => s.Text)));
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
                + (card.Visibility == ArchivistSchema.DmOnly ? PromptTemplates.Text(language, "card-secret") : ""),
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

    /// <summary>
    /// The round's notes in their fence: the current scene first, then the cards and the memories. The fence and its heading are paid once, by the
    /// scene's claim if it has one (<see cref="Claim"/>), else by the first block added.
    /// </summary>
    private sealed class Notes(string language)
    {
        private readonly List<string> _blocks = [];

        private string _scene = "";

        private bool _paid;

        /// <summary>What the fence and its heading cost, with the blank line after them.</summary>
        public int Wrapper { get; } = Length(PromptTemplates.Render(language, "notes-section", new Dictionary<string, string> { ["notes"] = "" })) + 2;

        /// <summary>Reserves <paramref name="room"/> for the scene, the fence included; returns it.</summary>
        public int Claim(int room)
        {
            _paid = true;
            return room;
        }

        /// <summary>The scene block, within the room claimed for it.</summary>
        public void Scene(string block) => _scene = block;

        /// <summary>Adds a block of whole items, as many as fit <paramref name="room"/> in their order (skipping those that do not); returns its cost.</summary>
        public int AddBlock(string template, string placeholder, IEnumerable<string> items, int room)
        {
            var (cost, shown) = Fill(template, placeholder, items, room);
            if (shown.Count == 0)
            {
                return 0;
            }
            _paid = true;
            _blocks.Add(PromptTemplates.Render(language, template, new Dictionary<string, string> { [placeholder] = string.Join("\n", shown) }));
            return cost;
        }

        /// <summary>The block's cost and items: as many as fit <paramref name="room"/> in their order, skipping those that do not.</summary>
        private (int Cost, List<string> Shown) Fill(string template, string placeholder, IEnumerable<string> items, int room)
        {
            var cost = (_paid ? 2 : Wrapper) + DmPrompts.Length(PromptTemplates.Render(language, template, new Dictionary<string, string> { [placeholder] = "" }));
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
            return (cost, shown);
        }

        /// <summary>The notes as the start of the last user message, or nothing.</summary>
        public string Render()
        {
            List<string> blocks = [.. new[] { _scene }.Where(s => s.Length > 0), .. _blocks];
            return blocks.Count == 0
                ? ""
                : PromptTemplates.Render(language, "notes-section", new Dictionary<string, string> { ["notes"] = string.Join("\n\n", blocks) }) + "\n\n";
        }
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

    /// <summary>
    /// The synopsis section within <paramref name="cap"/> with its heading; empty without a synopsis. A synopsis longer than its cap keeps its end, where
    /// the story stands now (#21), cut from its start at a sentence's start (<see cref="CutStartAtSentence"/>).
    /// </summary>
    private static string Section(string language, string text, int cap, string marker)
    {
        if (text.Length == 0)
        {
            return "";
        }
        var empty = Length(PromptTemplates.Render(language, "synopsis-section", new Dictionary<string, string> { ["synopsis"] = "" }));
        return cap - empty < MinKeptPerPart
            ? ""
            : PromptTemplates.Render(language, "synopsis-section", new Dictionary<string, string> { ["synopsis"] = CutStartAtSentence(Unfenced(text), cap - empty, marker) });
    }

    /// <summary>
    /// About how many characters of one action the DM reads at least in this round's prompt, if every character with a player acts at length: an
    /// equal share of the public actions room (<see cref="PublicActionsRoom"/>) among <paramref name="actions"/>' acting characters, rounded down to a
    /// hundred. It takes nothing secret: neither the bible nor the memory. 0 when the context is too small for a usable prompt.
    /// <paramref name="checks"/> and <paramref name="changes"/>: the round's check requests and cast changes, public once the round's turn starts.
    /// <paramref name="pastActors"/>: who acted or held back in the two newest rounds (<see cref="PastActors"/>), whose actions those rounds show
    /// also when they have left since.
    /// </summary>
    public static int ActionReadLimit(OpeningInput adventure, int round, IReadOnlyList<RevealedAction> actions, int contextSize, int maxTokens,
        double? charsPerToken = null, IReadOnlyList<CheckOutcome>? checks = null, IReadOnlyList<CastChange>? changes = null, bool synopsis = false,
        IReadOnlyList<string>? pastActors = null) =>
        PublicActionsRoom(adventure, round, checks ?? [], changes ?? [], charsPerToken ?? CharsPerToken(adventure.Language), contextSize, maxTokens,
            synopsis, pastActors ?? [])
        / Math.Max(1, actions.Count(a => !a.HoldingBack)) / 100 * 100;

    /// <summary>
    /// The room this round's actions always get together (ADR-0025): <see cref="PromptBudget.ActionsShare"/> of what the budget leaves after the
    /// fixed text at its longest (every character's action element or holding-back line, whichever is longer; each check at its longest result),
    /// the sheets as their players wrote them (within their cap), the full caps of the bible, the threads and the scene (and of the synopsis when
    /// the adventure has one: whether it has is no secret; one has once its first chapter closed, #21), and the two newest rounds at their floors.
    /// Public inputs only, so it says nothing about the bible or the memory, and the prompt always keeps it. 0 when that is less than the minimum room of a usable
    /// prompt.
    /// </summary>
    private static int PublicActionsRoom(OpeningInput adventure, int round, IReadOnlyList<CheckOutcome> checks, IReadOnlyList<CastChange> changes,
        double perToken, int contextSize, int maxTokens, bool synopsis, IReadOnlyList<string> pastActors)
    {
        var language = adventure.Language;
        var marker = PromptTemplates.Text(language, "cut-marker");
        var budget = Budget(perToken, contextSize, maxTokens);
        var overhead = Overhead(perToken);
        var names = adventure.Characters.Select(c => c.Name).ToList();
        var instruction = Length(PromptTemplates.Render(language, "turn-user",
            RoundValues(round, "", CheckReserve(language, checks), State(adventure) + Changes(language, changes)))) + Frames(language, names);
        var fixedLength = Length(TurnSystem(adventure, "", "", "", "", "", "")) + instruction + (2 * overhead);
        var sheets = SheetsWithin(adventure, Sheets(adventure, null), Share(budget, PromptBudget.SheetsShare), marker).Length;
        var room = budget - fixedLength - sheets
            - Share(budget, PromptBudget.BibleShare) - (synopsis ? Share(budget, PromptBudget.SynopsisShare) : 0) - Share(budget, PromptBudget.ThreadsShare)
            - Share(budget, PromptBudget.SceneShare);
        if (room < MinRoom(budget, names.Count))
        {
            return 0;
        }
        // The newest rounds show the actions of who acted then, also of characters who have left since (#21's re-review).
        List<string> actors = [.. names.Concat(pastActors).Distinct(StringComparer.Ordinal)];
        var roundFrame = Math.Max(Length(PromptTemplates.Text(language, "opening-user")),
            Length(PromptTemplates.Render(language, "round-user", RoundValues(round, ""))) + Frames(language, actors));
        var floor = PromptBudget.VerbatimRounds * (roundFrame + (actors.Count * ActionFloor(marker))
            + MinKeptPerPart + PromptBudget.CutMargin + (2 * overhead));
        return Math.Max(0, (int)(PromptBudget.ActionsShare * (room - floor)));
    }

    /// <summary>
    /// Who acted or held back in the two newest of <paramref name="history"/>'s rounds, as the read limit counts their floors
    /// (<see cref="ActionReadLimit"/>): the characters of today and those who have left since.
    /// </summary>
    public static IReadOnlyList<string> PastActors(IReadOnlyList<PastRound> history) =>
        [.. history.TakeLast(PromptBudget.VerbatimRounds).SelectMany(r => r.Actions.Select(a => a.CharacterName)).Distinct(StringComparer.Ordinal)];

    /// <summary>The action elements of these characters at their longest: each its empty element or its holding-back line, whichever is longer.</summary>
    private static int Frames(string language, IReadOnlyList<string> names) =>
        names.Count == 0
            ? Length(PromptTemplates.Text(language, "none"))
            : names.Sum(n => Math.Max(Length(RenderActions(language, [new RevealedAction(null, n, false, "")], [""], [0], "")),
                Length(RenderActions(language, [new RevealedAction(null, n, true, "")], [""], [0], "")))) + (2 * (names.Count - 1));

    /// <summary>The checks block with every check at its longest line (a roll of 20, or its other outcomes), which the real block never exceeds.</summary>
    private static string CheckReserve(string language, IReadOnlyList<CheckOutcome> checks) =>
        checks.Count == 0
            ? PromptTemplates.Text(language, "none")
            : string.Join("\n", checks.Select(c => new[] { c with { Die = 20, Unable = null }, c with { Die = 1, Unable = null }, c with { Die = null, Unable = null },
                    c with { Die = null, Unable = CheckUnable.Dead }, c with { Die = null, Unable = CheckUnable.Down } }
                .Select(v => Checks(language, [v])).MaxBy(Length)!));

    /// <summary>
    /// The smallest context size, in tokens, that leaves a usable DM prompt (<see cref="ActionReadLimit"/> above zero) for a nominal adventure in
    /// <paramref name="language"/>: a 1,000-character premise and one acting character with a short sheet, and a reply of
    /// <paramref name="dmMaxTokens"/> (at most a quarter of the context). The provider form warns below it (#19); an adventure's own minimum
    /// (<see cref="AdventureMinimumContext"/>) is what its host is warned of.
    /// </summary>
    public static int MinimumContext(string language, int dmMaxTokens, double? charsPerToken = null) =>
        AdventureMinimumContext(new OpeningInput(language, "Title", new string('p', 1000), "Genre", "Tone", "", "", DeathMode.Heroic,
            [new PromptCharacter("Name", new string('c', 60), new string('a', 200), new string('b', 400), [new("Attribute", 1)], 10, 10, [], [])]),
            dmMaxTokens, charsPerToken);

    /// <summary>
    /// The smallest context size, in tokens, with a usable DM prompt for <paramref name="adventure"/> as it is (its settings, its characters and
    /// NPCs, its bible at its full share), with a reply of <paramref name="dmMaxTokens"/>: the host's adventure page warns when its provider's
    /// context is smaller (#19).
    /// </summary>
    public static int AdventureMinimumContext(OpeningInput adventure, int dmMaxTokens, double? charsPerToken = null)
    {
        IReadOnlyList<RevealedAction> acting = [.. adventure.Characters.Select(c => new RevealedAction(null, c.Name, false, ""))];
        bool Usable(int context) => ActionReadLimit(adventure, 1, acting, context, ReplyReserve(context, dmMaxTokens), charsPerToken) > 0;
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

    /// <summary>The memories section's cap in code points for the turn (#20): what the retrieval offers enough memories to fill.</summary>
    public static int MemoriesCap(TurnInput input) =>
        Share(Budget(input.CharsPerToken ?? CharsPerToken(input.Adventure.Language), input.ContextSize, input.MaxTokens), PromptBudget.MemoriesShare);

    /// <summary>The prompt budget in characters: the context size less the reply's tokens, by <paramref name="charsPerToken"/>.</summary>
    private static int Budget(double charsPerToken, int contextSize, int maxTokens) =>
        (int)Math.Floor(Math.Max(0, contextSize - maxTokens) * charsPerToken);

    private static int Share(int total, double share) => (int)(total * share);

    private static int MinRoom(int budget, int acting) =>
        Math.Max((int)(budget * PromptBudget.MinRoomShare), PromptBudget.MinRoomPerPart * (acting + 1));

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

    /// <summary>The player characters' sheets and the NPCs' sheets (with what their cards remember, given memory), uncut.</summary>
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

    /// <summary>
    /// What an NPC's card remembers, shown with its sheet (ADR-0023): the card's description and newest notes, marked secret as the cards are (a
    /// DM-only card's description, DM-only notes).
    /// </summary>
    private static string NpcMemory(string language, EntityCard card)
    {
        var secret = PromptTemplates.Text(language, "secret-mark");
        var description = card.Description.Length == 0 ? "" : Unfenced(card.Description) + (card.Visibility == ArchivistSchema.DmOnly ? secret : "");
        var parts = new[] { description }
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

    /// <summary>
    /// The user message of a past round: the opening's request for round 0, else its actions within <paramref name="room"/>. Where that is too
    /// little for some text or the marker of every action, because the frame around them takes most of it, each action gets its floor instead
    /// (<paramref name="floor"/>, or <see cref="ActionFloor"/>), so the DM never reads an action as empty that its player wrote (#110). It depends
    /// on the round and the budget only, so the message stays the same from turn to turn.
    /// </summary>
    private static string Asked(string language, PastRound round, int room, string marker, int? floor = null)
    {
        if (round.Number == 0)
        {
            return PromptTemplates.Text(language, "opening-user");
        }
        var forTexts = Math.Max(0, room - AskedFrame(language, round));
        var each = floor ?? ActionFloor(marker);
        var (texts, limits, _) = LeavesEmpty(round, forTexts, marker) ? Fitted(round.Actions, round.Actions.Count * each, each) : Fitted(round.Actions, forTexts);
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
    /// <c>Condensed</c> says for each action whether its condensed version was chosen. No action gets more than <paramref name="most"/>.
    /// </summary>
    private static (string[] Texts, int[] Limits, bool[] Condensed) Fitted(IReadOnlyList<RevealedAction> actions, int room, int most = int.MaxValue)
    {
        var full = actions.Select(a => a.HoldingBack ? "" : Prepared(a.Text)).ToArray();
        // Shares only grow when other texts get shorter, so a full text that fits here still fits once the others are chosen.
        var fullLimits = Shares([.. full.Select(t => Math.Min(Length(t), most))], room);
        var condensed = actions.Select((a, i) => a.CondensedText is not null && (a.CondensedByAuthor || Length(full[i]) > fullLimits[i])).ToArray();
        var texts = actions.Select((a, i) => condensed[i] ? Prepared(a.CondensedText!) : full[i]).ToArray();
        return (texts, Shares([.. texts.Select(t => Math.Min(Length(t), most))], room), condensed);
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

    /// <summary>
    /// <see cref="CutStart"/>, then the kept part starts with the first sentence that begins in it (after a sentence's end and a space, or a line
    /// break), so the cut never leaves half a sentence at the start; as <see cref="CutStart"/> when the kept part has no such start.
    /// </summary>
    internal static string CutStartAtSentence(string text, int limit, string marker)
    {
        var cut = CutStart(text, limit, marker);
        if (cut == text || !cut.StartsWith(marker + " ", StringComparison.Ordinal))
        {
            return cut;
        }
        var kept = cut[(marker.Length + 1)..];
        for (var i = 0; i < kept.Length - 1; i++)
        {
            if (((kept[i] is '.' or '!' or '?' or '…') && char.IsWhiteSpace(kept[i + 1])) || kept[i] == '\n')
            {
                var rest = kept[(i + 1)..].TrimStart();
                return rest.Length == 0 ? cut : $"{marker} {rest}";
            }
        }
        return cut;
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
