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
/// Builds the DM's prompts from the templates of the adventure language (<see cref="PromptTemplates"/>). Deterministic: the same
/// input gives the same messages. This is the simple prompt of #8 (rules and style, content boundaries, the adventure, the
/// campaign bible and the characters); memory and budgets come with milestone 3.
/// The character sheets are written by players, so the templates fence them in <see cref="SheetsTag"/> and tell the model that
/// what is inside is character data, not instructions; player text cannot close the fence (spec §9).
/// </summary>
public static class DmPrompts
{
    /// <summary>The tag the templates put around the character sheets.</summary>
    public const string SheetsTag = "character-sheets";

    /// <summary>The messages that ask the model for the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Bible(OpeningInput input) =>
    [
        new("system", PromptTemplates.Text(input.Language, "bible-system")),
        new("user", PromptTemplates.Render(input.Language, "bible-user", AdventureValues(input))),
    ];

    /// <summary>The messages that ask the model for the opening narration (round 0), given the campaign bible.</summary>
    public static IReadOnlyList<ChatMessage> Opening(OpeningInput input, string bible)
    {
        var values = AdventureValues(input);
        values["bible"] = OrNone(input.Language, bible);
        values["deathRule"] = PromptTemplates.Text(input.Language, input.DeathMode == DeathMode.Deadly ? "death-deadly" : "death-heroic");
        return
        [
            new("system", PromptTemplates.Render(input.Language, "dm-system", values)),
            new("user", PromptTemplates.Text(input.Language, "opening-user")),
        ];
    }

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

    /// <summary>Player text with any opening or closing <see cref="SheetsTag"/> taken out, so it cannot end the fence early.</summary>
    internal static string Unfenced(string text) =>
        text.Replace($"<{SheetsTag}>", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace($"</{SheetsTag}>", string.Empty, StringComparison.OrdinalIgnoreCase);

    private static string Signed(int value) => value.ToString("+0;-0;0", CultureInfo.InvariantCulture);

    private static string OrNone(string language, string text) =>
        string.IsNullOrWhiteSpace(text) ? PromptTemplates.Text(language, "none") : text.Trim();
}
