using System.Globalization;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Llm;

namespace GhostQuillDM.Turns;

/// <summary>A character as the DM's prompts show it: the sheet, without the player's username.</summary>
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
    bool Dead = false)
{
    public static PromptCharacter From(Character c) => new(
        c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background, c.Attributes, c.Hp, c.MaxHp, c.Conditions, c.Inventory,
        c.Down, c.Dead);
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
/// check requests of the turn before with the server's rolls (<see cref="Checks"/>, #13), plus the provider's context size and the reply's token cap, which bound how many recent rounds fit.
/// <see cref="Changes"/>: the changes to the cast this turn is told about (#14: who joined, left, became an NPC or died).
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
    IReadOnlyList<CastChange>? Changes = null);

/// <summary>
/// Builds the DM's prompts from the templates of the adventure language (<see cref="PromptTemplates"/>). Deterministic: the same
/// input gives the same messages. This is the simple prompt of #8 (rules and style, content boundaries, the adventure, the
/// campaign bible and the characters), and the DM turn of #9, which adds the recent rounds verbatim and this round's actions;
/// memory and real budgets come with milestone 3.
/// The character sheets and the actions are written by players, so the templates fence them in <see cref="SheetsTag"/> and
/// <see cref="ActionsTag"/> and tell the model that what is inside is player data, not instructions; player text cannot close a
/// fence (spec §9).
/// </summary>
public static class DmPrompts
{
    /// <summary>The tag the templates put around the character sheets.</summary>
    public const string SheetsTag = "character-sheets";

    /// <summary>The tag the templates put around the players' actions.</summary>
    public const string ActionsTag = "player-actions";

    /// <summary>
    /// What one message costs beyond its text in the model's chat template, in tokens (measured: 8 on Granite, 16 on Gemma, see
    /// docs/research/local-llm-servers.md §5; the smaller value, since the characters-per-token estimate is already cautious).
    /// </summary>
    internal const int MessageOverheadTokens = 8;

    /// <summary>
    /// A cautious estimate of characters per token for text in the adventure language, until #19 calibrates it per model
    /// (docs/research/local-llm-servers.md §5: name-heavy text measured about 3.5 in English and 2.8 in German).
    /// </summary>
    public static double CharsPerToken(string language) => language == "de" ? 2.7 : 3.2;

    /// <summary>The messages that ask the model for the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Bible(OpeningInput input) =>
    [
        new("system", PromptTemplates.Text(input.Language, "bible-system")),
        new("user", PromptTemplates.Render(input.Language, "bible-user", AdventureValues(input))),
    ];

    /// <summary>The messages that ask the model for the opening narration (round 0), given the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Opening(OpeningInput input, string bible) =>
    [
        new("system", DmSystem(input, bible)),
        new("user", PromptTemplates.Text(input.Language, "opening-user")),
    ];

    /// <summary>The share of the prompt budget the campaign bible may take in a DM turn's prompt; a longer one is cut there.</summary>
    internal const double BibleShare = 0.25;

    /// <summary>The share of the prompt budget the character sheets together may take in a DM turn's prompt.</summary>
    internal const double SheetsShare = 0.25;

    /// <summary>The least share of the budget that must stay for the recent rounds and this round's actions.</summary>
    internal const double MinRoomShare = 0.15;

    /// <summary>
    /// The least room, in characters, per acting character (and once more for the newest DM turn); and the least of its text an
    /// action or the newest DM turn must keep, unless it is shorter. Below that a usable prompt cannot be built.
    /// </summary>
    internal const int MinRoomPerPart = 200;

    internal const int MinKeptPerPart = 100;

    /// <summary>
    /// The tokens a DM turn leaves for its reply and asks the model for: <c>GhostQuill:DmMaxTokens</c>, but at most a quarter of the
    /// provider's context, so a small context still leaves room for the prompt.
    /// </summary>
    public static int ReplyReserve(int contextSize, int dmMaxTokens) => Math.Max(1, Math.Min(dmMaxTokens, contextSize / 4));

    /// <summary>
    /// The messages that ask the model for the DM turn of round <see cref="TurnInput.Round"/>; see <see cref="TryTurn"/>. Throws if
    /// the provider's context is too small for a usable prompt.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Turn(TurnInput input) =>
        TryTurn(input, out var messages) ? messages : throw new InvalidOperationException("The provider's context is too small for a DM turn.");

    /// <summary>
    /// Builds the messages that ask the model for the DM turn of round <see cref="TurnInput.Round"/> (spec §6, without memory yet):
    /// <list type="number">
    /// <item>the system message (rules, boundaries, the adventure, the campaign bible, the player characters);</item>
    /// <item>recent rounds verbatim, each as the players' actions (for round 0, the opening's request) and the DM turn that resolved
    /// them, so user and assistant messages alternate;</item>
    /// <item>this round's actions, naming the characters holding back, and the instruction.</item>
    /// </list>
    /// The whole prompt fits the budget: the provider's context size less <see cref="TurnInput.MaxTokens"/>, by the estimate of
    /// <see cref="CharsPerToken"/>, counting characters as Unicode code points. In it:
    /// <list type="bullet">
    /// <item>The campaign bible and the character sheets each take at most a quarter of the budget (<see cref="BibleShare"/>,
    /// <see cref="SheetsShare"/>); longer ones are cut with the cut marker, the sheets sharing their quarter equally. The rest of
    /// the system message is never cut.</item>
    /// <item>The room left (<c>R</c>) is shared in this order. (1) The newest past round always goes in; its actions together get at
    /// most a quarter of <c>R</c>. (2) This round's actions share what the newest round leaves equally, a share one does not need
    /// going to the others; an action longer than its share is cut and ends in the marker. Only if they would get less than half
    /// of <c>R</c> is the newest DM turn shortened, from its start. (3) Older rounds go in, newest first, while they fit.</item>
    /// </list>
    /// False, and no prompt, when the context is too small for a usable one: less room than <see cref="MinRoomShare"/> of the
    /// budget or <see cref="MinRoomPerPart"/> per acting character, or an action or the newest DM turn left with less than
    /// <see cref="MinKeptPerPart"/> of its text. The turn then fails with <c>context_too_small</c> instead of running without the
    /// players' actions. An action with a condensed version (#23) is read in that version (see <see cref="Fitted"/>); the event log
    /// keeps everything whole.
    /// </summary>
    public static bool TryTurn(TurnInput input, out IReadOnlyList<ChatMessage> messages) => TryTurn(input, out messages, out _);

    /// <summary>
    /// <see cref="TryTurn(TurnInput, out IReadOnlyList{ChatMessage})"/>, also saying what the prompt shows of each of this round's actions
    /// that has a row (<see cref="RevealedAction.ActionId"/>): the full text or the condensed version, whole or cut
    /// (<see cref="ActionReadings"/>). Holding back is not an action and has none.
    /// </summary>
    public static bool TryTurn(TurnInput input, out IReadOnlyList<ChatMessage> messages, out IReadOnlyList<ActionRead> reads)
    {
        messages = [];
        reads = [];
        var language = input.Adventure.Language;
        var marker = PromptTemplates.Text(language, "cut-marker");
        var budget = Budget(language, input.ContextSize, input.MaxTokens);
        var system = TurnSystem(input.Adventure, input.Bible, budget, marker);
        var newest = input.History.Count > 0 ? input.History[^1] : null;
        var checks = Checks(language, input.Checks ?? []);
        var state = State(input.Adventure) + Changes(language, input.Changes ?? []);
        var room = Room(language, Length(system), input.Round, input.Actions, checks, state, newest is null ? 2 : 4, budget);
        if (room < MinRoom(budget, input.Actions))
        {
            return false;
        }

        // 1. The newest past round, its actions within a quarter of the room.
        var (newestAsked, newestNarration) = newest is null ? ("", "") : (Asked(language, newest, room / 4, marker), newest.Narration);
        var newestCost = Length(newestAsked) + Length(newestNarration);
        // 2. This round's actions get what the newest round leaves; the newest DM turn gives way only down to half of the room.
        var lengths = input.Actions.Select(a => Length(Chosen(a))).ToArray();
        var over = newestCost + lengths.Sum() - room;
        if (newest is not null && over > 0 && newestCost > room / 2)
        {
            var cut = Math.Min(over, newestCost - (room / 2));
            newestNarration = CutStart(newestNarration, Math.Max(0, Length(newestNarration) - cut), marker);
            newestCost = Length(newestAsked) + Length(newestNarration);
        }
        var (texts, limits, condensed) = Fitted(input.Actions, Math.Max(0, room - newestCost));
        if (newest is not null && Length(newestNarration) < Math.Min(MinKeptPerPart, Length(newest.Narration))
            || texts.Where((text, i) => limits[i] < Math.Min(MinKeptPerPart, Length(text))).Any())
        {
            return false;
        }
        var current = RenderActions(language, input.Actions, texts, limits, marker);
        var used = newestCost + limits.Sum();
        // 3. Older rounds, newest first, in what is left.
        var overhead = Overhead(language);
        var kept = new List<ChatMessage>();
        foreach (var round in input.History.Take(Math.Max(0, input.History.Count - 1)).Reverse())
        {
            var asked = Asked(language, round, room / 4, marker);
            var cost = Length(asked) + Length(round.Narration) + (2 * overhead);
            if (used + cost > room)
            {
                break;
            }
            used += cost;
            kept.InsertRange(0, [new ChatMessage("user", asked), new ChatMessage("assistant", round.Narration)]);
        }
        if (newest is not null)
        {
            kept.AddRange([new ChatMessage("user", newestAsked), new ChatMessage("assistant", newestNarration)]);
        }
        var instruction = PromptTemplates.Render(language, "turn-user", RoundValues(input.Round, current, checks, state));
        messages = [new ChatMessage("system", system), .. kept, new ChatMessage("user", instruction)];
        reads = [.. input.Actions.Select((a, i) => (Action: a, Index: i))
            .Where(x => !x.Action.HoldingBack && x.Action.ActionId is not null)
            .Select(x => new ActionRead(x.Action.ActionId!.Value, (condensed[x.Index], limits[x.Index] < Length(texts[x.Index])) switch
            {
                (true, false) => ActionReadings.Condensed,
                (true, true) => ActionReadings.CondensedCut,
                (false, false) => ActionReadings.Full,
                (false, true) => ActionReadings.FullCut,
            }))];
        return true;
    }

    /// <summary>
    /// About how many characters of one action the DM reads at least in this round's prompt, if every character with a player acts at
    /// length: an equal share of half the room (see <see cref="TryTurn"/>), rounded down to a hundred. It assumes the campaign bible
    /// fills its whole share, so it says nothing about the secret bible. 0 when the context is too small for a usable prompt.
    /// </summary>
    public static int ActionReadLimit(OpeningInput adventure, int round, IReadOnlyList<RevealedAction> actions, int contextSize, int maxTokens)
    {
        var language = adventure.Language;
        var budget = Budget(language, contextSize, maxTokens);
        var system = Length(TurnSystem(adventure, "", budget, PromptTemplates.Text(language, "cut-marker"))) + (int)(budget * BibleShare);
        var room = Room(language, system, round, actions, PromptTemplates.Text(language, "none"), State(adventure), 4, budget);
        if (room < MinRoom(budget, actions))
        {
            return 0;
        }
        return room / 2 / Math.Max(1, actions.Count(a => !a.HoldingBack)) / 100 * 100;
    }

    /// <summary>The prompt budget in characters: the context size less the reply's tokens, by the estimate of <see cref="CharsPerToken"/>.</summary>
    private static int Budget(string language, int contextSize, int maxTokens) =>
        (int)Math.Floor(Math.Max(0, contextSize - maxTokens) * CharsPerToken(language));

    private static int MinRoom(int budget, IReadOnlyList<RevealedAction> actions) =>
        Math.Max((int)(budget * MinRoomShare), MinRoomPerPart * (actions.Count(a => !a.HoldingBack) + 1));

    /// <summary>
    /// The characters left for the rounds and this round's action texts: the budget less the system message, the instruction with
    /// empty actions and the overhead of <paramref name="messages"/> messages.
    /// </summary>
    private static int Room(string language, int systemLength, int round, IReadOnlyList<RevealedAction> actions, string checks, string state,
        int messages, int budget)
    {
        var empty = PromptTemplates.Render(language, "turn-user",
            RoundValues(round, RenderActions(language, actions, new string[actions.Count], new int[actions.Count], ""), checks, state));
        return budget - systemLength - Length(empty) - (messages * Overhead(language));
    }

    private static int Overhead(string language) => (int)Math.Ceiling(MessageOverheadTokens * CharsPerToken(language));

    /// <summary>The opening's system message: rules, boundaries, the adventure, the campaign bible and the player characters.</summary>
    private static string DmSystem(OpeningInput input, string bible)
    {
        var values = AdventureValues(input);
        values["bible"] = OrNone(input.Language, bible);
        values["deathRule"] = PromptTemplates.Text(input.Language, input.DeathMode == DeathMode.Deadly ? "death-deadly" : "death-heroic");
        return PromptTemplates.Render(input.Language, "dm-system", values);
    }

    /// <summary>The system message of a DM turn: the opening's, with the bible and the sheets each cut to their share of the budget.</summary>
    private static string TurnSystem(OpeningInput input, string bible, int budget, string marker)
    {
        var language = input.Language;
        var values = AdventureValues(input);
        var npcs = input.Npcs ?? [];
        if (input.Characters.Count + npcs.Count > 0)
        {
            // The player characters' and the NPCs' sheets share the sheets' quarter of the budget.
            var sheets = input.Characters.Select(c => Character(language, c)).Concat(npcs.Select(c => Npc(language, c))).ToList();
            var sheetLimits = Shares([.. sheets.Select(Length)], (int)(budget * SheetsShare) - (2 * (sheets.Count - 1)));
            var cut = sheets.Select((sheet, i) => CutEnd(sheet, sheetLimits[i], marker)).ToList();
            if (input.Characters.Count > 0)
            {
                values["characters"] = string.Join("\n\n", cut.Take(input.Characters.Count));
            }
            values["npcs"] = NpcSection(language, cut.Skip(input.Characters.Count).ToList());
        }
        values["bible"] = OrNone(language, CutEnd(bible.Trim(), (int)(budget * BibleShare), marker));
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

    private static Dictionary<string, string> RoundValues(int round, string actions, string checks = "", string state = "") => new(StringComparer.Ordinal)
    {
        ["round"] = round.ToString(CultureInfo.InvariantCulture),
        ["actions"] = actions,
        ["checks"] = checks,
        ["state"] = state,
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
