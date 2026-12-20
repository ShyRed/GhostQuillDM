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
    public const string NotYourCharacter = "not_your_character";
    public const string AdventureFinished = "adventure_finished";
    public const string AttributesFixed = "attributes_fixed";

    /// <summary>The name holds a character reserved for mechanical tags and prompts: <c>[ ] | &lt; &gt; "</c> (#13).</summary>
    public const string NameReserved = "character_name_reserved";

    /// <summary>Another character of the adventure has this name already, ignoring case: names are how mechanical tags find a character (#13).</summary>
    public const string NameTaken = "character_name_taken";

    /// <summary>A rename while the DM writes a turn (#13): its tags find characters by the names its prompt showed, so names wait until it is stored.</summary>
    public const string DmTurnRunning = "dm_turn_running";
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

/// <summary>
/// A character sheet as the adventure's host and players see it. <see cref="Player"/> is missing once the player's user was
/// deleted; the character stays in the story. <see cref="Down"/> (heroic, 0 HP) and <see cref="Dead"/> (deadly, 0 HP) come from the
/// mechanics of final DM turns (#13).
/// </summary>
public sealed record CharacterSheetResponse(
    long Id,
    long AdventureId,
    UserRef? Player,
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
    DateTimeOffset UpdatedAt,
    bool Down,
    bool Dead)
{
    public static CharacterSheetResponse From(Character c) => new(
        c.Id, c.AdventureId, c.UserId is { } userId ? new UserRef(userId, c.Username!) : null,
        c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background,
        c.Attributes.Select(a => new AttributeValueView(a.Name, a.Value)).ToList(), c.AttributesNeedUpdating,
        c.Hp, c.MaxHp, [.. c.Conditions], [.. c.Inventory], c.Notes, c.CreatedAt, c.UpdatedAt, c.Down, c.Dead);
}
