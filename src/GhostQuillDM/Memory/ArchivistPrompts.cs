using System.Globalization;
using GhostQuillDM.Llm;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>A roll of the round as the event log keeps it (#13): who rolled which attribute against which difficulty, and the result.</summary>
public sealed record ArchivedRoll(string CharacterName, string Attribute, int Difficulty, int Die, int Modifier, int Total, bool Success);

/// <summary>
/// Everything one Archivist job reads (ADR-0021): the round's every action in full (never its condensed version; holding back included), its
/// rolls, the final DM turn's narration (without its tags), the open threads, the player characters' names, the adventure language, and the
/// adventure's entity cards as of the round (#18; the prompt shows those the round involves, <see cref="ArchivistPrompts.InvolvedCards"/>), and
/// the character names no card may take (<see cref="NameHolders"/>: the round's player characters, and in a live pass today's too), and the
/// names of today's player characters (<see cref="Players"/>), whose mentions never trigger a card. <see cref="ContextSize"/> is the utility
/// model's context and <see cref="CharsPerToken"/> its calibration in the adventure language (#19, ADR-0025; the seed without one).
/// <see cref="HostTerms"/> are the names and aliases the host gave cards, taken for the Archivist in every round (#22, ADR-0030).
/// </summary>
public sealed record ArchivistInput(long AdventureId, int Round, string Language, long? ProviderId, int ContextSize, IReadOnlyList<string> Characters,
    IReadOnlyList<RevealedAction> Actions, IReadOnlyList<ArchivedRoll> Rolls, string Narration, IReadOnlyList<OpenThread> OpenThreads,
    IReadOnlyList<EntityCard> Cards, IReadOnlyList<string> NameHolders, IReadOnlyList<string> Players, double? CharsPerToken,
    IReadOnlyList<HostTerm> HostTerms)
{
    /// <summary>The memories of earlier rounds and the public cards' descriptions with their rounds, which the secret guard compares the reply with (#68).</summary>
    public IReadOnlyList<EarlierText> Earlier { get; init; } = [];

    /// <summary>The players' actions of the earlier rounds, for the same.</summary>
    public IReadOnlyList<EarlierAction> EarlierActions { get; init; } = [];

    /// <summary>The texts the secret guard withheld in earlier rounds: DM-only since, but no secrets themselves.</summary>
    public IReadOnlySet<string> Withheld { get; init; } = new HashSet<string>();
}

/// <summary>
/// Builds the Archivist's prompt from the templates of the adventure language (<c>archivist-system</c>, <c>archivist-user</c>,
/// <c>archivist-thread</c>, and the DM's <c>action</c> and <c>holding-back</c>). Deterministic. Everything the players and the DM wrote is
/// fenced as the DM's prompts fence it: each action in its own <c>&lt;action&gt;</c> element with <c>&lt; &gt; "</c> neutralised and
/// <c>[[ ]]</c> defused, the narration in <c>&lt;dm-turn&gt;</c>, all of it inside <c>&lt;round&gt;</c>, which the system message declares data.
/// </summary>
public static class ArchivistPrompts
{
    /// <summary>
    /// The reply's token cap: enough for a reasoning model to think first (docs/research/local-llm-servers.md §2: 2,000 was too few for
    /// Gemma 12B, 4,000 enough), but at most half the provider's context.
    /// </summary>
    public static int MaxTokens(int contextSize) => Math.Max(256, Math.Min(4000, contextSize / 2));

    /// <summary>The most cards the Archivist is shown for one round.</summary>
    public const int MaxCards = 12;

    /// <summary>The most notes shown per card: its newest.</summary>
    private const int NotesPerCard = 2;

    /// <summary>
    /// The cards the round involves, most involved first, at most <see cref="MaxCards"/> (#18, ADR-0023): those whose name or alias the round's
    /// actions or the narration mention (<see cref="AliasMatcher"/>, in the order of their first mention), then those the open threads mention
    /// (their titles and newest notes). Retired cards are included, so the Archivist does not create them again. A card's term that is a
    /// player character's name or a word of one is no trigger (<see cref="EntityCards.TriggerTerms"/>).
    /// </summary>
    private static IReadOnlyList<EntityCard> InvolvedCards(ArchivistInput input)
    {
        var matcher = new AliasMatcher(input.Cards.Select(c => (c.Id, EntityCards.TriggerTerms(c, input.Players))));
        var round = string.Join("\n", input.Actions.Where(a => !a.HoldingBack).Select(a => a.Text).Append(input.Narration));
        var threads = string.Join("\n", input.OpenThreads.Select(t => $"{t.Title}\n{t.Note}"));
        var byId = input.Cards.ToDictionary(c => c.Id);
        return [.. matcher.Find(round).Concat(matcher.Find(threads)).Distinct().Take(MaxCards).Select(id => byId[id])];
    }

    /// <summary>
    /// The messages for <paramref name="input"/>. Actions are read in full; only if the round would not fit the provider's context at all (by the
    /// DM prompt's estimate, after the reply's tokens) are the longest actions cut to an equal share, ending in the cut marker, so the round is
    /// still remembered.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Messages(ArchivistInput input)
    {
        var language = input.Language;
        var marker = PromptTemplates.Text(language, "cut-marker");
        var system = PromptTemplates.Text(language, "archivist-system");
        var texts = input.Actions.Select(a => a.HoldingBack ? "" : DmPrompts.UnfencedName(a.Text.Trim())).ToArray();
        var perToken = input.CharsPerToken ?? DmPrompts.CharsPerToken(language);
        var budget = (int)Math.Floor(Math.Max(0, input.ContextSize - MaxTokens(input.ContextSize)) * perToken);
        var cards = Cards(language, InvolvedCards(input), budget / 4);
        var empty = User(input, Render(language, input.Actions, new string[texts.Length]), cards);
        var fixedLength = DmPrompts.Length(LlmGateway.WithSchema([new ChatMessage("system", system)], ArchivistSchema.Schema, language)[0].Content)
            + DmPrompts.Length(empty) + (2 * (int)Math.Ceiling(DmPrompts.MessageOverheadTokens * perToken));
        var lengths = texts.Select(DmPrompts.Length).ToArray();
        var room = budget - fixedLength;
        if (lengths.Sum() > room)
        {
            var limits = DmPrompts.Shares(lengths, Math.Max(room, DmPrompts.MinKeptPerPart * Math.Max(1, texts.Count(t => t.Length > 0))));
            texts = [.. texts.Select((text, i) => DmPrompts.CutEnd(text, limits[i], marker))];
        }
        return
        [
            new ChatMessage("system", system),
            new ChatMessage("user", User(input, Render(language, input.Actions, texts), cards)),
        ];
    }

    /// <summary>
    /// The involved cards as the prompt shows them (<c>archivist-card</c>), most involved first, as many as fit in <paramref name="room"/>
    /// characters (a quarter of the prompt's budget, so the round itself keeps most of it).
    /// </summary>
    private static string Cards(string language, IReadOnlyList<EntityCard> cards, int room)
    {
        var shown = new List<string>();
        var used = 0;
        foreach (var text in cards.Select(c => Card(language, c)))
        {
            used += DmPrompts.Length(text) + 1;
            if (used > room)
            {
                break;
            }
            shown.Add(text);
        }
        return shown.Count == 0 ? PromptTemplates.Text(language, "none") : string.Join("\n", shown);
    }

    /// <summary>One card: its name, kind, status, visibility, aliases, description, pinned fields and newest notes; model text unfenced.</summary>
    private static string Card(string language, EntityCard card)
    {
        var none = PromptTemplates.Text(language, "none");
        var notes = card.Notes.TakeLast(NotesPerCard).Select(n => PromptTemplates.Render(language, "archivist-card-note", new Dictionary<string, string>
        {
            ["round"] = n.Round.ToString(CultureInfo.InvariantCulture),
            ["visibility"] = n.Visibility,
            ["text"] = DmPrompts.Unfenced(n.Text),
        })).ToList();
        return PromptTemplates.Render(language, "archivist-card", new Dictionary<string, string>
        {
            ["name"] = DmPrompts.UnfencedName(card.Name),
            // An NPC's card says so: it may share a name with another card, and the two must be told apart.
            ["kind"] = card.CharacterId is null ? card.Kind : $"{card.Kind}, {PromptTemplates.Text(language, "archivist-card-former")}",
            ["status"] = card.Status,
            ["visibility"] = card.Visibility,
            ["aliases"] = card.Aliases.Count == 0 ? none : string.Join(", ", card.Aliases.Select(DmPrompts.UnfencedName)),
            ["description"] = card.Description.Length == 0 ? none : DmPrompts.Unfenced(card.Description),
            ["pinned"] = card.Pinned.Count == 0 ? none : string.Join(", ", EntityCards.Fields.Where(card.IsPinned)),
            ["notes"] = notes.Count == 0 ? none : string.Join(" / ", notes),
        });
    }

    private static string User(ArchivistInput input, string actions, string cards)
    {
        var language = input.Language;
        return PromptTemplates.Render(language, "archivist-user", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["round"] = input.Round.ToString(CultureInfo.InvariantCulture),
            ["characters"] = input.Characters.Count == 0
                ? PromptTemplates.Text(language, "none")
                : string.Join(", ", input.Characters.Select(DmPrompts.UnfencedName)),
            ["threads"] = input.OpenThreads.Count == 0
                ? PromptTemplates.Text(language, "none")
                : string.Join("\n", input.OpenThreads.Select(t => PromptTemplates.Render(language, "archivist-thread", new Dictionary<string, string>
                {
                    ["id"] = t.Id.ToString(CultureInfo.InvariantCulture),
                    ["title"] = DmPrompts.Unfenced(t.Title),
                    ["note"] = DmPrompts.Unfenced(t.Note),
                }))),
            ["cards"] = cards,
            ["actions"] = actions,
            ["checks"] = Rolls(language, input.Rolls),
            ["narration"] = DmPrompts.Unfenced(input.Narration.Trim()),
        });
    }

    /// <summary>The actions, each in its own element (the DM's templates), with the given texts; the opening has none.</summary>
    private static string Render(string language, IReadOnlyList<RevealedAction> actions, string?[] texts) =>
        actions.Count == 0
            ? PromptTemplates.Text(language, "none")
            : string.Join("\n\n", actions.Select((a, i) => a.HoldingBack
                ? PromptTemplates.Render(language, "holding-back", new Dictionary<string, string> { ["name"] = DmPrompts.UnfencedName(a.CharacterName) })
                : PromptTemplates.Render(language, "action", new Dictionary<string, string>
                {
                    ["name"] = DmPrompts.UnfencedName(a.CharacterName),
                    ["text"] = texts[i] ?? "",
                })));

    /// <summary>The round's rolls, one line each, in the DM's words (<c>check-success</c>, <c>check-failure</c>).</summary>
    private static string Rolls(string language, IReadOnlyList<ArchivedRoll> rolls) =>
        rolls.Count == 0
            ? PromptTemplates.Text(language, "none")
            : string.Join("\n", rolls.Select(r => PromptTemplates.Render(language, r.Success ? "check-success" : "check-failure",
                new Dictionary<string, string>
                {
                    ["name"] = DmPrompts.UnfencedName(r.CharacterName),
                    ["attribute"] = DmPrompts.UnfencedName(r.Attribute),
                    ["difficulty"] = r.Difficulty.ToString(CultureInfo.InvariantCulture),
                    ["die"] = r.Die.ToString(CultureInfo.InvariantCulture),
                    ["modifier"] = r.Modifier.ToString("+0;-0;+0", CultureInfo.InvariantCulture),
                    ["total"] = r.Total.ToString(CultureInfo.InvariantCulture),
                })));
}
