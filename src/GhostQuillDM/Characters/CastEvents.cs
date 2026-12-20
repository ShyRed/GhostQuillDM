namespace GhostQuillDM.Characters;

/// <summary>The SSE event names of changes to an adventure's players and cast (#14, ADR-0013). All are persisted.</summary>
public static class CastEventTypes
{
    /// <summary>The host approved a join request after the start: the user is one of the players now (<see cref="PlayerJoinedEvent"/>).</summary>
    public const string PlayerJoined = "player_joined";

    /// <summary>A player left, was kicked or was deleted; their character, if any, is written out or an NPC (<see cref="PlayerLeftEvent"/>).</summary>
    public const string PlayerLeft = "player_left";

    /// <summary>A character was built after the start (<see cref="CharacterJoinedEvent"/>); the DM introduces it in its next turn.</summary>
    public const string CharacterJoined = "character_joined";

    /// <summary>The host switched a departed character between written out and NPC (<see cref="CharacterStatusEvent"/>).</summary>
    public const string CharacterStatus = "character_status";

    /// <summary>A Down character's player let it die (<see cref="CharacterDiedEvent"/>).</summary>
    public const string CharacterDied = "character_died";
}

public sealed record PlayerJoinedEvent(long UserId, string Username, DateTimeOffset At);

/// <summary>
/// Payload of a <see cref="CastEventTypes.PlayerLeft"/> event: <see cref="Kicked"/> by the host or left by themself. Their character (none if they
/// had not built one) lost its player; <see cref="Status"/> says whether it is written out or an NPC. <see cref="Deleted"/>: the player did not leave
/// but their user was deleted.
/// </summary>
public sealed record PlayerLeftEvent(long UserId, string Username, bool Kicked, long? CharacterId, string? CharacterName, string? Status, DateTimeOffset At,
    bool Deleted = false);

/// <summary>
/// Payload of a <see cref="CastEventTypes.CharacterJoined"/> event. <see cref="Round"/>: the round whose DM turn introduces it.
/// <see cref="Replaces"/>: the dead character its player played before, now written out.
/// </summary>
public sealed record CharacterJoinedEvent(long CharacterId, string Name, string Player, int Round, DateTimeOffset At, string? Replaces = null);

public sealed record CharacterStatusEvent(long CharacterId, string Name, string Status, DateTimeOffset At);

public sealed record CharacterDiedEvent(long CharacterId, string Name, DateTimeOffset At);
