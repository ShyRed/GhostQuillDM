using GhostQuillDM.Llm;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Adventures;

/// <summary>Error codes of the adventure API; the browser translates them (ADR-0009).</summary>
public static class AdventureErrors
{
    public const string InvalidTitle = "invalid_title";
    public const string InvalidAdventureLanguage = "invalid_adventure_language";
    public const string AdventureLanguageFixed = "adventure_language_fixed";
    public const string PremiseTooLong = "premise_too_long";
    public const string GenreTooLong = "genre_too_long";
    public const string ToneTooLong = "tone_too_long";
    public const string LinesTooLong = "lines_too_long";
    public const string VeilsTooLong = "veils_too_long";
    public const string UnknownProvider = "unknown_provider";
    public const string InvalidDeathMode = "invalid_death_mode";
    public const string InvalidAttributes = "invalid_attributes";
    public const string InvalidAttributeRange = "invalid_attribute_range";

    /// <summary>An attribute name holds <c>[</c>, <c>]</c> or <c>|</c>, which would break the check tags that name it (#13).</summary>
    public const string AttributeNameReserved = "attribute_name_reserved";
    public const string InvalidMaxPlayers = "invalid_max_players";
    public const string MaxPlayersBelowPlayers = "max_players_below_players";
    public const string InvalidMaxHp = "invalid_max_hp";
    public const string InvalidInviteCode = "invalid_invite_code";
    public const string AlreadyJoined = "already_joined";
    public const string AdventureFull = "adventure_full";
    public const string NotHost = "not_host";
    public const string InvalidCharacters = "invalid_characters";
    public const string NotInSetup = "not_in_setup";

    /// <summary>Somebody else changed the settings named in <see cref="ApiError.Fields"/> since the host saw them (ADR-0033); nothing was saved.</summary>
    public const string SettingsChanged = "settings_changed";
    public const string AdventureFinished = "adventure_finished";

    /// <summary>The host cannot leave their own adventure (#14): they finish or delete it instead.</summary>
    public const string HostCannotLeave = "host_cannot_leave";

    /// <summary>The host cannot kick themself (#14).</summary>
    public const string CannotKickHost = "cannot_kick_host";

    /// <summary>The host kicked this user and blocked them from asking to join again (#14), until the host clears it.</summary>
    public const string JoinBlocked = "join_blocked";
}

public sealed record CreateAdventureRequest(string? Title, string? Language);

/// <summary>All settings of an adventure at once (<c>PUT</c>; the setup in the browser changes them one by one). <see cref="Language"/> may be sent back unchanged; changing it is rejected.</summary>
public sealed record AdventureSettingsInput(
    string? Title,
    string? Premise,
    string? Genre,
    string? Tone,
    string? Lines,
    string? Veils,
    long? ProviderId,
    string? DeathMode,
    List<string>? Attributes,
    int? AttributeMin,
    int? AttributeMax,
    int? MaxPlayers,
    int? MaxHp,
    string? Language = null);

public sealed record UserRef(long Id, string Username);

public sealed record JoinRequestView(long UserId, string Username, DateTimeOffset RequestedAt);

/// <summary>
/// One adventure as its host and players see it. The invite code and join requests are only sent to the host.
/// <see cref="MaxPlayersLimit"/> is the highest max players the host may save now (see <see cref="AdventureRules.MaxPlayersLimit"/>).
/// <see cref="TurnDeadlineSeconds"/>: the host's turn deadline per player phase (#12), none if null. <see cref="Blocked"/>: the users the host
/// kicked and blocked from asking to join again (#14), only sent to the host.
/// </summary>
public sealed record AdventureResponse(
    long Id,
    string Title,
    string State,
    string Language,
    string Role,
    UserRef Host,
    string Premise,
    string Genre,
    string Tone,
    string Lines,
    string Veils,
    long? ProviderId,
    string DeathMode,
    List<string> Attributes,
    int AttributeMin,
    int AttributeMax,
    int MaxPlayers,
    int MaxPlayersLimit,
    int MaxHp,
    string? InviteCode,
    List<UserRef> Players,
    List<JoinRequestView>? JoinRequests,
    DateTimeOffset CreatedAt,
    StartFailure? StartFailure,
    long? TurnDeadlineSeconds = null,
    List<UserRef>? Blocked = null)
{
    public static AdventureResponse From(AdventureDetails d)
    {
        var a = d.Adventure;
        var s = a.Settings;
        var isHost = d.Role == AdventureRole.Host;
        return new AdventureResponse(
            a.Id, s.Title, a.State.ToDb(), a.Language, d.Role.ToApi(), new UserRef(a.HostId, a.HostName),
            s.Premise, s.Genre, s.Tone, s.Lines, s.Veils, s.ProviderId, s.DeathMode.ToDb(),
            [.. s.Attributes], s.AttributeMin, s.AttributeMax, s.MaxPlayers, d.MaxPlayersLimit, s.MaxHp,
            isHost ? InviteCodes.Display(a.InviteCode) : null,
            d.Players.Select(p => new UserRef(p.UserId, p.Username)).ToList(),
            isHost ? d.JoinRequests.Select(r => new JoinRequestView(r.UserId, r.Username, r.RequestedAt)).ToList() : null,
            a.CreatedAt, d.StartFailure, a.TurnDeadline is { } deadline ? (long)deadline.TotalSeconds : null,
            isHost ? d.Blocked?.Select(p => new UserRef(p.UserId, p.Username)).ToList() ?? [] : null);
    }
}

/// <summary>
/// An adventure in the user's list. For the host and the players (#28): <see cref="YourTurn"/>, the user's character can act in the open
/// player phase and has not yet, and <see cref="Turn"/>, the newest DM turn the DM wrote (null before the opening). A user who only asked to
/// join gets neither: the adventure's progress is none of their business yet. For the host only: <see cref="JoinRequestCount"/>,
/// <see cref="Needs"/> (what waits for them, <see cref="HostNeeds"/>) and <see cref="EditWindow"/> (the latest DM turn may still be regenerated
/// or edited; shown quietly, it needs nobody), and <see cref="NewestJoinRequestAt"/>, which with the count tells an open page that the requests
/// changed, and <see cref="Players"/>, from which it sees that somebody came, went or built a character. For a player only: <see cref="NeedsCharacter"/>, they have none yet and can still build one (the host need not play).
/// </summary>
public sealed record AdventureListItem(
    long Id,
    string Title,
    string State,
    string Language,
    string Role,
    string HostName,
    int PlayerCount,
    int MaxPlayers,
    int? JoinRequestCount,
    DateTimeOffset CreatedAt,
    bool? YourTurn,
    List<string>? Needs,
    bool? EditWindow,
    TurnMarker? Turn,
    bool? NeedsCharacter,
    DateTimeOffset? NewestJoinRequestAt,
    List<PlayerMark>? Players)
{
    public static AdventureListItem From(AdventureSummary s)
    {
        var isHost = s.Role == AdventureRole.Host;
        var plays = isHost || s.Role == AdventureRole.Player;
        var attention = s.Attention;
        return new(
            s.Id, s.Title, s.State.ToDb(), s.Language, s.Role.ToApi(), s.HostName, s.PlayerCount, s.MaxPlayers,
            isHost ? s.JoinRequestCount : null, s.CreatedAt,
            plays ? attention.YourTurn : null,
            isHost ? HostNeeds.Of(s) : null,
            isHost ? attention.EditWindow : null,
            plays ? attention.Turn : null,
            s.Role == AdventureRole.Player ? !s.HasCharacter && s.State != AdventureState.Finished : null,
            isHost ? s.NewestJoinRequestAt : null,
            isHost ? s.Players : null);
    }
}

/// <summary>What waits for an adventure's host (<see cref="AdventureListItem.Needs"/>, #28), in this order.</summary>
public static class HostNeeds
{
    /// <summary>The newest DM turn failed: the host's Retry starts it again.</summary>
    public const string Retry = "retry";

    /// <summary>Users ask to join.</summary>
    public const string JoinRequests = "join_requests";

    /// <summary>The turn deadline passed with nobody acting: no DM turn starts until the first action, or the host starts it.</summary>
    public const string DeadlineWaiting = "deadline_waiting";

    public static List<string> Of(AdventureSummary s)
    {
        var needs = new List<string>();
        if (s.Attention.RetryNeeded)
        {
            needs.Add(Retry);
        }
        if (s.JoinRequestCount > 0)
        {
            needs.Add(JoinRequests);
        }
        if (s.Attention.DeadlineWaiting)
        {
            needs.Add(DeadlineWaiting);
        }
        return needs;
    }
}

public sealed record JoinByCodeRequest(string? Code);

/// <summary>
/// The host kicks a player (#14): their character becomes an NPC if <see cref="Npc"/> (else it is written out); <see cref="Block"/> stops them asking
/// again. Without a body: written out, not blocked.
/// </summary>
public sealed record KickRequest(bool? Npc, bool? Block);

/// <summary>The host's choice of provider (<c>PUT /api/adventures/{id}/provider</c>), allowed after the start too.</summary>
public sealed record ProviderChangeRequest(long? ProviderId);

public sealed record JoinResponse(long AdventureId, string Title, string Status);

public sealed record InviteCodeResponse(string InviteCode);

/// <summary>A provider as offered in the setup: no URL, models or key.</summary>
public sealed record ProviderChoice(long Id, string Name);

/// <summary>
/// An adventure in the admin's list, with its last activity (its newest stored feed event, or its creation), how many of its turn final jobs
/// were given up (#30) and its token totals over all its calls (#29).
/// </summary>
public sealed record AdminAdventureItem(long Id, string Title, string State, string HostName, int PlayerCount, DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt, int FailedJobs, UsageTotals Usage);
