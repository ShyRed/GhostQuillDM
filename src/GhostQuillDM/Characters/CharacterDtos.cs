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

    /// <summary>
    /// An active entity card of the adventure has this name or alias (#18): a name stands for one thing, so a player character cannot take an
    /// NPC's, a place's or another card's name.
    /// </summary>
    public const string NameOfCard = "character_name_card";

    /// <summary>A rename while the DM writes a turn (#13): its tags find characters by the names its prompt showed, so names wait until it is stored.</summary>
    public const string DmTurnRunning = "dm_turn_running";

    /// <summary>The host's choice for a departed character is neither <c>written_out</c> nor <c>npc</c> (#14).</summary>
    public const string InvalidStatus = "invalid_character_status";

    /// <summary>The character still has its player, or lost it by dying (#14): there is nothing for the host to decide.</summary>
    public const string NotDeparted = "not_departed";

    /// <summary>The DM turn that is told how the character leaves has started (or the adventure finished): written out or NPC stays as it is.</summary>
    public const string DepartureSettled = "departure_settled";

    /// <summary>Only a Down character (0 HP in a heroic adventure) can be let die (#14).</summary>
    public const string NotDown = "character_not_down";

    /// <summary>Letting a character die must be confirmed (<c>confirm: true</c>), so a stray request cannot kill it.</summary>
    public const string ConfirmationRequired = "confirmation_required";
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
/// A character sheet as the adventure's host and players see it. <see cref="Player"/> is missing once the character lost its player
/// (#14): it left or was kicked, died and was replaced, or the player's user was deleted. Then <see cref="Status"/> says whether it is
/// written out or an NPC, <see cref="FormerPlayer"/> who played it (while that user exists) and <see cref="Departure"/> why; while
/// <see cref="DepartureOpen"/>, the host may still switch it between written out and NPC. <see cref="Down"/> (heroic, 0 HP) and
/// <see cref="Dead"/> (0 HP in a deadly adventure, or by its player's consent while Down) come from final DM turns (#13) and the player (#14).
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
    bool Dead,
    string Status,
    UserRef? FormerPlayer,
    string? Departure,
    bool DepartureOpen)
{
    public static CharacterSheetResponse From(Character c)
    {
        var cast = c.CastOrPlaying;
        return new(
            c.Id, c.AdventureId, c.UserId is { } userId ? new UserRef(userId, c.Username!) : null,
            c.Details.Name, c.Details.Concept, c.Details.Appearance, c.Details.Background,
            c.Attributes.Select(a => new AttributeValueView(a.Name, a.Value)).ToList(), c.AttributesNeedUpdating,
            c.Hp, c.MaxHp, [.. c.Conditions], [.. c.Inventory], c.Notes, c.CreatedAt, c.UpdatedAt, c.Down, c.Dead,
            cast.Status, cast.FormerUserId is { } former && cast.FormerUsername is { } name ? new UserRef(former, name) : null, cast.Departure,
            cast.DepartureOpen);
    }
}

/// <summary>The host's choice for a character whose player left or was kicked: <c>written_out</c> or <c>npc</c> (#14).</summary>
public sealed record CharacterStatusRequest(string? Status);

/// <summary>A Down character's player lets it die (#14, spec §4: never dead without the player's consent); <see cref="Confirm"/> must be true.</summary>
public sealed record LetDieRequest(bool? Confirm);
