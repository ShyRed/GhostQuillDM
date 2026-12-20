using GhostQuillDM.Adventures;

namespace GhostQuillDM.Characters;

/// <summary>One attribute value of a character, e.g. Agility +2.</summary>
public sealed record AttributeValue(string Name, int Value);

/// <summary>The fields of a character sheet that are its player's to write and edit (docs/spec.md §4).</summary>
public sealed record CharacterDetails(string Name, string Concept, string Appearance, string Background);

/// <summary>
/// A player's character in one adventure, with its whole character sheet. HP, conditions, inventory and notes are changed
/// by the DM (#13), never by the player. <see cref="AttributesNeedUpdating"/> is set when the host has since changed the
/// attribute list or range so that the stored values no longer fit; the character's player re-sets them during Setup.
/// <see cref="UserId"/> is null once the player's user was deleted: the character stays in the story without a player.
/// <see cref="Dead"/>: killed at 0 HP in a deadly adventure, for good; it holds back for the rest of the adventure. <see cref="Down"/>: at
/// 0 HP in a heroic adventure, out of action but never dead without the player's consent (derived, never stored).
/// </summary>
public sealed record Character(
    long Id,
    long AdventureId,
    long? UserId,
    string? Username,
    CharacterDetails Details,
    IReadOnlyList<AttributeValue> Attributes,
    bool AttributesNeedUpdating,
    int Hp,
    int MaxHp,
    IReadOnlyList<string> Conditions,
    IReadOnlyList<string> Inventory,
    string Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool Dead = false,
    bool Down = false);

/// <summary>Validation rules for characters. Pure functions, no I/O.</summary>
public static class CharacterRules
{
    public const int NameMax = 60;
    public const int ConceptMax = 120;
    public const int AppearanceMax = 1000;
    public const int BackgroundMax = 4000;

    /// <summary>
    /// Characters a name may not hold (#13, ADR-0019): names are written into mechanical tags (<c>[[hp: Mira | -3]]</c>) and into the DM's
    /// prompts, so brackets, the argument separator, angle brackets and double quotes could forge or break a tag or a fence.
    /// </summary>
    public const string NameReserved = "[]|<>\"";

    /// <summary>Checks and trims the player-owned fields. Returns an error code, or null and the fields to store.</summary>
    public static (string? Error, CharacterDetails? Details) CheckDetails(string? name, string? concept, string? appearance, string? background)
    {
        var cleanName = Clean(name);
        if (cleanName.Length is 0 or > NameMax || !AdventureRules.IsCleanLine(name))
        {
            return (CharacterErrors.InvalidName, null);
        }
        if (cleanName.IndexOfAny(NameReserved.ToCharArray()) >= 0)
        {
            return (CharacterErrors.NameReserved, null);
        }
        var texts = new (string? Value, int Max, string Error)[]
        {
            (concept, ConceptMax, CharacterErrors.ConceptTooLong),
            (appearance, AppearanceMax, CharacterErrors.AppearanceTooLong),
            (background, BackgroundMax, CharacterErrors.BackgroundTooLong),
        };
        var tooLong = texts.FirstOrDefault(t => Clean(t.Value).Length > t.Max);
        if (tooLong.Error is not null)
        {
            return (tooLong.Error, null);
        }
        if (!AdventureRules.IsCleanLine(concept) || !AdventureRules.IsCleanText(appearance) || !AdventureRules.IsCleanText(background))
        {
            return (AdventureErrors.InvalidCharacters, null);
        }
        return (null, new CharacterDetails(cleanName, Clean(concept), Clean(appearance), Clean(background)));
    }

    /// <summary>
    /// Checks a character's attribute values against the adventure: exactly one value for each attribute of its list
    /// (names as the host spelled them), each within its range. Returns the values in the adventure's order, or null.
    /// </summary>
    public static List<AttributeValue>? CheckAttributes(IReadOnlyList<AttributeValueInput>? values, IReadOnlyList<string> attributes,
        int min, int max)
    {
        if (values is null || values.Count != attributes.Count || values.Any(v => v is null))
        {
            return null;
        }
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var value in values)
        {
            if (value.Name is null || value.Value is not { } number || number < min || number > max || !byName.TryAdd(value.Name, number))
            {
                return null;
            }
        }
        return attributes.All(byName.ContainsKey) ? attributes.Select(a => new AttributeValue(a, byName[a])).ToList() : null;
    }

    /// <summary>
    /// The stored values in the adventure's current order if they still fit its attribute list and range (the host may
    /// have changed them during Setup), otherwise null.
    /// </summary>
    public static List<AttributeValue>? Fit(IReadOnlyList<AttributeValue> stored, IReadOnlyList<string> attributes, int min, int max) =>
        CheckAttributes(stored.Select(v => new AttributeValueInput(v.Name, v.Value)).ToList(), attributes, min, max);

    /// <summary>Whether two character names are the same name in an adventure: equal ignoring case (any script) and surrounding spaces.</summary>
    public static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Clean(string? text) => text?.Trim() ?? string.Empty;
}
