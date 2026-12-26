using System.Security.Cryptography;

namespace GhostQuillDM.Adventures;

public enum AdventureState { Setup, Active, Paused, Finished }

public enum DeathMode { Heroic, Deadly }

/// <summary>
/// What a user is to one adventure. The host holds the host powers whether or not they play (they become one of the
/// players only with a character); <see cref="Requested"/> means the user has a join request waiting.
/// </summary>
public enum AdventureRole { None, Requested, Player, Host }

/// <summary>Everything the host configures in Setup (docs/spec.md §3), except the adventure language, which is fixed at creation.</summary>
public sealed record AdventureSettings(
    string Title,
    string Premise,
    string Genre,
    string Tone,
    string Lines,
    string Veils,
    long? ProviderId,
    DeathMode DeathMode,
    IReadOnlyList<string> Attributes,
    int AttributeMin,
    int AttributeMax,
    int MaxPlayers,
    int MaxHp);

/// <summary>
/// An adventure. <see cref="TurnDeadline"/>: the host's turn deadline per player phase (#12), if any; unlike <see cref="Settings"/> the host
/// may change it after the start too.
/// </summary>
public sealed record Adventure(
    long Id,
    long HostId,
    string HostName,
    AdventureState State,
    string Language,
    AdventureSettings Settings,
    string InviteCode,
    DateTimeOffset CreatedAt,
    TimeSpan? TurnDeadline = null);

/// <summary>A player of an adventure (the host only once they have a character).</summary>
public sealed record Player(long UserId, string Username, DateTimeOffset JoinedAt);

/// <summary>A join request waiting for the host.</summary>
public sealed record JoinRequest(long UserId, string Username, DateTimeOffset RequestedAt);

/// <summary>
/// An adventure as one user sees it in their adventure list. <see cref="NewestJoinRequestAt"/> and <see cref="JoinRequestCount"/> together tell
/// that the waiting join requests changed. <see cref="HasCharacter"/>: the user has a character in it, also a dead one. <see cref="Players"/>: for the
/// host only, else null.
/// </summary>
public sealed record AdventureSummary(
    long Id,
    string Title,
    AdventureState State,
    string Language,
    AdventureRole Role,
    string HostName,
    int PlayerCount,
    int MaxPlayers,
    int JoinRequestCount,
    DateTimeOffset? NewestJoinRequestAt,
    bool HasCharacter,
    DateTimeOffset CreatedAt,
    AdventureAttention Attention,
    List<PlayerMark>? Players);

/// <summary>A player and the character they have now, by their ids: from these the host's open page sees that somebody came, went or built one.</summary>
public sealed record PlayerMark(long Id, long? CharacterId);

/// <summary>
/// What one user's adventure list says about an adventure's newest round (#28): whether the user's character can act now and has not
/// (<see cref="YourTurn"/>: Active, the player phase open, the character with a player, not Down or dead); for the host, whether its DM turn
/// failed and waits for Retry (<see cref="RetryNeeded"/>), whether its turn deadline passed with nobody acting (<see cref="DeadlineWaiting"/>), and
/// whether the latest DM turn is still in its edit window (<see cref="EditWindow"/>). <see cref="Turn"/>: the newest DM turn the DM wrote (not
/// the host's edit), from which a browser tells that a new one was written. Players learn nothing here about the others' actions.
/// </summary>
public sealed record AdventureAttention(bool YourTurn, bool RetryNeeded, bool DeadlineWaiting, bool EditWindow, TurnMarker? Turn);

/// <summary>A DM turn by its round and attempt (<see cref="AdventureAttention.Turn"/>).</summary>
public sealed record TurnMarker(int Round, int Attempt);

/// <summary>
/// An adventure in the admins' list of every adventure (#30): who hosts it, its state and players, when it was created, its last activity
/// (when its newest stored feed event happened, or its creation if it has none) and how many of its turn final jobs were given up.
/// </summary>
public sealed record AdminAdventureSummary(
    long Id,
    string Title,
    AdventureState State,
    string HostName,
    int PlayerCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastActivityAt,
    int FailedJobs);

public static class AdventureText
{
    public static string ToDb(this AdventureState state) => state switch
    {
        AdventureState.Setup => "setup",
        AdventureState.Active => "active",
        AdventureState.Paused => "paused",
        AdventureState.Finished => "finished",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static AdventureState ParseState(string value) => value switch
    {
        "setup" => AdventureState.Setup,
        "active" => AdventureState.Active,
        "paused" => AdventureState.Paused,
        "finished" => AdventureState.Finished,
        _ => throw new InvalidDataException($"Unknown adventure state '{value}'."),
    };

    public static string ToDb(this DeathMode mode) => mode == DeathMode.Deadly ? "deadly" : "heroic";

    /// <summary>Reads a stored death mode; anything else means the database is corrupt.</summary>
    public static DeathMode ReadDeathMode(string value) =>
        ParseDeathMode(value) ?? throw new InvalidDataException($"Unknown death mode '{value}'.");

    public static DeathMode? ParseDeathMode(string? value) => value switch
    {
        "heroic" => DeathMode.Heroic,
        "deadly" => DeathMode.Deadly,
        _ => null,
    };

    /// <summary>Role names as both the API and the role queries in <see cref="AdventureStore"/> spell them.</summary>
    public static string ToApi(this AdventureRole role) => role switch
    {
        AdventureRole.Host => "host",
        AdventureRole.Player => "player",
        AdventureRole.Requested => "requested",
        _ => "none",
    };

    public static AdventureRole ParseRole(string? value) => value switch
    {
        "host" => AdventureRole.Host,
        "player" => AdventureRole.Player,
        "requested" => AdventureRole.Requested,
        _ => AdventureRole.None,
    };
}

/// <summary>Validation rules and defaults for adventure settings. Pure functions, no I/O.</summary>
public static class AdventureRules
{
    public const int TitleMax = 80;
    public const int ShortTextMax = 100;      // genre, tone
    public const int PremiseMax = 4000;
    public const int BoundariesMax = 2000;    // lines, veils (each)
    public const int AttributeNameMax = 32;
    public const int MaxAttributes = 12;
    public const int AttributeLimit = 10;     // attribute values lie within −10…+10
    public const int DefaultMaxPlayers = 4;
    public const int DefaultMaxHp = 10;
    public const int MaxHpLimit = 100;        // max HP lies within 1…100

    /// <summary>The spec's example attributes, in the adventure language, so a host can start right away.</summary>
    public static IReadOnlyList<string> DefaultAttributes(string language) => language == "de"
        ? ["Stärke", "Geschick", "Verstand", "Charisma"]
        : ["Strength", "Agility", "Wits", "Charm"];

    public static bool IsValidTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Trim().Length <= TitleMax && IsCleanLine(title);

    /// <summary>One line of text: no control characters at all (they would end up in DM prompts and on screen).</summary>
    public static bool IsCleanLine(string? text) => text is null || !text.Any(char.IsControl);

    /// <summary>Free text: line breaks and tabs are fine, other control characters (NUL, escape, bell, …) are not.</summary>
    public static bool IsCleanText(string? text) => text is null || !text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t'));

    /// <summary>
    /// The highest max players the host may save: the ceiling, or the adventure's current value if an admin has since
    /// lowered the ceiling below it (keeping a value is never a reason to lock the host out of the setup).
    /// </summary>
    public static int MaxPlayersLimit(int ceiling, int currentMaxPlayers) => Math.Max(ceiling, currentMaxPlayers);

    /// <summary>
    /// Checks the host's settings and normalizes them (trimmed text, trimmed attribute names).
    /// Returns an error code, or null and the settings to store.
    /// </summary>
    public static (string? Error, AdventureSettings? Settings) Check(AdventureSettingsInput input, int maxPlayersLimit)
    {
        if (!IsValidTitle(input.Title))
        {
            return (AdventureErrors.InvalidTitle, null);
        }
        var texts = new (string? Value, int Max, string Error)[]
        {
            (input.Premise, PremiseMax, AdventureErrors.PremiseTooLong),
            (input.Genre, ShortTextMax, AdventureErrors.GenreTooLong),
            (input.Tone, ShortTextMax, AdventureErrors.ToneTooLong),
            (input.Lines, BoundariesMax, AdventureErrors.LinesTooLong),
            (input.Veils, BoundariesMax, AdventureErrors.VeilsTooLong),
        };
        var tooLong = texts.FirstOrDefault(t => Clean(t.Value).Length > t.Max);
        if (tooLong.Error is not null)
        {
            return (tooLong.Error, null);
        }
        if (!IsCleanLine(input.Genre) || !IsCleanLine(input.Tone)
            || !IsCleanText(input.Premise) || !IsCleanText(input.Lines) || !IsCleanText(input.Veils))
        {
            return (AdventureErrors.InvalidCharacters, null);
        }
        if (AdventureText.ParseDeathMode(input.DeathMode) is not { } deathMode)
        {
            return (AdventureErrors.InvalidDeathMode, null);
        }
        var attributes = input.Attributes?.Select(Clean).ToList() ?? [];
        if (attributes.Count is 0 or > MaxAttributes
            || attributes.Exists(a => a.Length is 0 or > AttributeNameMax || !IsCleanLine(a))
            || attributes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != attributes.Count)
        {
            return (AdventureErrors.InvalidAttributes, null);
        }
        // Attribute names go into check tags ([[check: Mira | Agility | 13]], #13): brackets or the separator would break them.
        if (attributes.Exists(a => a.IndexOfAny(['[', ']', '|']) >= 0))
        {
            return (AdventureErrors.AttributeNameReserved, null);
        }
        if (input.AttributeMin is not { } min || input.AttributeMax is not { } max
            || min < -AttributeLimit || max > AttributeLimit || min >= max)
        {
            return (AdventureErrors.InvalidAttributeRange, null);
        }
        if (input.MaxPlayers is not { } maxPlayers || maxPlayers < 1 || maxPlayers > maxPlayersLimit)
        {
            return (AdventureErrors.InvalidMaxPlayers, null);
        }
        if (input.MaxHp is not { } maxHp || maxHp < 1 || maxHp > MaxHpLimit)
        {
            return (AdventureErrors.InvalidMaxHp, null);
        }
        return (null, new AdventureSettings(
            Title: input.Title!.Trim(),
            Premise: Clean(input.Premise),
            Genre: Clean(input.Genre),
            Tone: Clean(input.Tone),
            Lines: Clean(input.Lines),
            Veils: Clean(input.Veils),
            ProviderId: input.ProviderId,
            DeathMode: deathMode,
            Attributes: attributes,
            AttributeMin: min,
            AttributeMax: max,
            MaxPlayers: maxPlayers,
            MaxHp: maxHp));
    }

    private static string Clean(string? text) => text?.Trim() ?? string.Empty;
}

/// <summary>Invite codes: 8 characters from an alphabet without look-alikes (0/O, 1/I/L), shown as XXXX-XXXX.</summary>
public static class InviteCodes
{
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    public const int Length = 8;

    public static string New() => RandomNumberGenerator.GetString(Alphabet, Length);

    /// <summary>Accepts any case, spaces and dashes; returns the stored form, or null if it cannot be a code.</summary>
    public static string? Normalize(string? input)
    {
        if (input is null)
        {
            return null;
        }
        var code = new string(input.Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return code.Length == Length && code.All(Alphabet.Contains) ? code : null;
    }

    public static string Display(string code) => code.Length == Length ? $"{code[..4]}-{code[4..]}" : code;
}
