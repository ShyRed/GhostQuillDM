using GhostQuillDM.Adventures;

namespace GhostQuillDM.Characters;

/// <summary>Error codes of the character API; the browser translates them (ADR-0009).</summary>
public static class CharacterErrors
{
    public const string InvalidName = "invalid_character_name";
    public const string ConceptTooLong = "concept_too_long";
    public const string AppearanceTooLong = "appearance_too_long";
    public const string BackgroundTooLong = "background_too_long";
    public const string InvalidAttributeValues = "invalid_attribute_values";
    public const string CharacterExists = "character_exists";
    public const string NotCharacterOwner = "not_character_owner";
    public const string AdventureFinished = "adventure_finished";
    public const string AttributesFixed = "attributes_fixed";
}

public sealed record AttributeValueInput(string? Name, int? Value);

/// <summary>The character builder: the player-owned fields plus one value per attribute of the adventure.</summary>
public sealed record CreateCharacterRequest(
    string? Name,
    string? Concept,
    string? Appearance,
    string? Background,
    List<AttributeValueInput>? Attributes);

/// <summary>
/// What a player may change on their sheet. Anything else sent along (HP, attributes, conditions, …) is not part of this
/// type and is ignored.
/// </summary>
public sealed record UpdateCharacterRequest(string? Name, string? Concept, string? Appearance, string? Background);

/// <summary>New attribute values for an existing character, allowed while the adventure is in Setup.</summary>
public sealed record ReplaceAttributesRequest(List<AttributeValueInput>? Attributes);

public sealed record AttributeValueView(string Name, int Value);

/// <summary>A character sheet as every participant of the adventure sees it.</summary>
public sealed record CharacterSheetResponse(
    long Id,
    long AdventureId,
    UserRef Owner,
    string Name,
    string Concept,
    string Appearance,
    string Background,
    List<AttributeValueView> Attributes,
    bool AttributesNeedUpdating,
    int Hp,
    int MaxHp,
    List<string> Conditions,
    List<string> Inventory,
    string Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static CharacterSheetResponse From(Character c) => new(
        c.Id, c.AdventureId, new UserRef(c.UserId, c.Username),
        c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background,
        c.Attributes.Select(a => new AttributeValueView(a.Name, a.Value)).ToList(), c.AttributesNeedUpdating,
        c.Hp, c.MaxHp, [.. c.Conditions], [.. c.Inventory], c.Notes, c.CreatedAt, c.UpdatedAt);
}
