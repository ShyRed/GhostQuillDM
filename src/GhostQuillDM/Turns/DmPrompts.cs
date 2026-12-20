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
    IReadOnlyList<string> Inventory)
{
    public static PromptCharacter From(Character c) => new(
        c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background, c.Attributes, c.Hp, c.MaxHp, c.Conditions, c.Inventory);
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
    IReadOnlyList<PromptCharacter> Characters)
{
    /// <summary>
    /// The adventure's settings and its player characters, in the order they were created. A character whose player was deleted
    /// stays in the story (#14 writes it out) but is nobody's to play, so it is left out.
    /// </summary>
    public static OpeningInput From(Adventure adventure, IEnumerable<Character> characters)
    {
        var s = adventure.Settings;
        return new OpeningInput(adventure.Language, s.Title, s.Premise, s.Genre, s.Tone, s.Lines, s.Veils, s.DeathMode,
            [.. characters.Where(c => c.UserId is not null).Select(PromptCharacter.From)]);
    }
}

/// <summary>
/// Everything a DM turn after the opening is written from, read by the command that started it: the adventure and its player
/// characters, the campaign bible as it was then, the recent rounds of the event log (oldest first) and this round's actions, plus
/// the provider's context size and the reply's token cap, which bound how many recent rounds fit.
/// </summary>
public sealed record TurnInput(
    OpeningInput Adventure,
    string Bible,
    int Round,
    IReadOnlyList<PastRound> History,
    IReadOnlyList<RevealedAction> Actions,
    int ContextSize,
    int MaxTokens);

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

    /// <summary>
    /// The messages that ask the model for the DM turn of round <see cref="TurnInput.Round"/> (spec §6, without memory yet):
    /// <list type="number">
    /// <item>the system message of the opening (rules, boundaries, the adventure, the campaign bible, the player characters);</item>
    /// <item>recent rounds verbatim, each as the players' actions (for round 0, the opening's request) and the DM turn that resolved
    /// them, so user and assistant messages alternate;</item>
    /// <item>this round's actions, naming the characters holding back, and the instruction.</item>
    /// </list>
    /// Recent rounds are kept newest first for as long as the whole prompt fits the provider's context size, leaving room for
    /// <see cref="TurnInput.MaxTokens"/>, by the estimate of <see cref="CharsPerToken"/>. The system message and this round always
    /// go in, even if they alone do not fit.
    /// </summary>
    public static IReadOnlyList<ChatMessage> Turn(TurnInput input)
    {
        var language = input.Adventure.Language;
        var system = new ChatMessage("system", DmSystem(input.Adventure, input.Bible));
        var current = new ChatMessage("user", PromptTemplates.Render(language, "turn-user", RoundValues(language, input.Round, input.Actions)));
        var perToken = CharsPerToken(language);
        var budget = (input.ContextSize - input.MaxTokens) * perToken;
        var overhead = MessageOverheadTokens * perToken;
        var used = system.Content.Length + current.Content.Length + (2 * overhead);
        var kept = new List<ChatMessage>();
        foreach (var round in input.History.Reverse())
        {
            var asked = round.Number == 0
                ? PromptTemplates.Text(language, "opening-user")
                : PromptTemplates.Render(language, "round-user", RoundValues(language, round.Number, round.Actions));
            var cost = asked.Length + round.Narration.Length + (2 * overhead);
            if (used + cost > budget)
            {
                break;
            }
            used += cost;
            kept.InsertRange(0, [new ChatMessage("user", asked), new ChatMessage("assistant", round.Narration)]);
        }
        return [system, .. kept, current];
    }

    private static string DmSystem(OpeningInput input, string bible)
    {
        var values = AdventureValues(input);
        values["bible"] = OrNone(input.Language, bible);
        values["deathRule"] = PromptTemplates.Text(input.Language, input.DeathMode == DeathMode.Deadly ? "death-deadly" : "death-heroic");
        return PromptTemplates.Render(input.Language, "dm-system", values);
    }

    private static Dictionary<string, string> RoundValues(string language, int round, IReadOnlyList<RevealedAction> actions) =>
        new(StringComparer.Ordinal)
        {
            ["round"] = round.ToString(CultureInfo.InvariantCulture),
            ["actions"] = actions.Count == 0
                ? PromptTemplates.Text(language, "none")
                : string.Join("\n\n", actions.Select(a => a.HoldingBack
                    ? PromptTemplates.Render(language, "holding-back", new Dictionary<string, string> { ["name"] = Unfenced(a.CharacterName) })
                    : PromptTemplates.Render(language, "action", new Dictionary<string, string>
                    {
                        ["name"] = Unfenced(a.CharacterName),
                        ["text"] = Unfenced(a.Text.Trim()),
                    }))),
        };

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
        ["conditions"] = OrNone(language, string.Join(", ", c.Conditions)),
        ["inventory"] = OrNone(language, string.Join(", ", c.Inventory)),
    });

    /// <summary>
    /// Player text with its angle brackets turned into look-alikes (‹ ›), so no spelling of a tag in it, however nested, spaced or
    /// cased, can open or close the <see cref="SheetsTag"/> or <see cref="ActionsTag"/> fence.
    /// </summary>
    internal static string Unfenced(string text) => text.Replace('<', '‹').Replace('>', '›');

    private static string Signed(int value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    private static string OrNone(string language, string text) =>
        string.IsNullOrWhiteSpace(text) ? PromptTemplates.Text(language, "none") : text.Trim();
}
