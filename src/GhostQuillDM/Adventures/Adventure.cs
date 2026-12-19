using System.Security.Cryptography;

namespace GhostQuillDM.Adventures;

public enum AdventureState { Setup, Active, Paused, Finished }

public enum DeathMode { Heroic, Deadly }

/// <summary>What a user is to one adventure. Everyone but <see cref="None"/> and <see cref="Pending"/> is a participant.</summary>
public enum AdventureRole { None, Pending, Player, Host }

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
    int MaxPlayers);

public sealed record Adventure(
    long Id,
    long HostId,
    string HostName,
    AdventureState State,
    string Language,
    AdventureSettings Settings,
    string InviteCode,
    DateTimeOffset CreatedAt);

/// <summary>A player (the host included) or a pending join request.</summary>
public sealed record Member(long UserId, string Username, bool IsPending, DateTimeOffset RequestedAt);

/// <summary>An adventure as one user sees it in their adventure list.</summary>
public sealed record AdventureSummary(
    long Id,
    string Title,
    AdventureState State,
    string Language,
    AdventureRole Role,
    string HostName,
    int PlayerCount,
    int MaxPlayers,
    int PendingRequests,
    DateTimeOffset CreatedAt);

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

    public static DeathMode? ParseDeathMode(string? value) => value switch
    {
        "heroic" => DeathMode.Heroic,
        "deadly" => DeathMode.Deadly,
        _ => null,
    };

    public static string ToApi(this AdventureRole role) => role switch
    {
        AdventureRole.Host => "host",
        AdventureRole.Player => "player",
        AdventureRole.Pending => "pending",
        _ => "none",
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
    public const int DefaultMaxPlayersCeiling = 6;
    public const int CeilingLimit = 20;       // highest ceiling an admin may set

    /// <summary>The spec's example attributes, in the adventure language, so a host can start right away.</summary>
    public static IReadOnlyList<string> DefaultAttributes(string language) => language == "de"
        ? ["Stärke", "Geschick", "Verstand", "Charisma"]
        : ["Strength", "Agility", "Wits", "Charm"];

    public static bool IsValidTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && title.Trim().Length <= TitleMax;

    public static bool IsValidCeiling(int ceiling) => ceiling is >= 1 and <= CeilingLimit;

    /// <summary>
    /// Checks the host's settings and normalizes them (trimmed text, trimmed attribute names).
    /// Returns an error code, or null and the settings to store.
    /// </summary>
    public static (string? Error, AdventureSettings? Settings) Check(AdventureSettingsInput input, int maxPlayersCeiling)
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
        if (AdventureText.ParseDeathMode(input.DeathMode) is not { } deathMode)
        {
            return (AdventureErrors.InvalidDeathMode, null);
        }
        var attributes = input.Attributes?.Select(Clean).ToList() ?? [];
        if (attributes.Count is 0 or > MaxAttributes
            || attributes.Exists(a => a.Length is 0 or > AttributeNameMax)
            || attributes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != attributes.Count)
        {
            return (AdventureErrors.InvalidAttributes, null);
        }
        if (input.AttributeMin is not { } min || input.AttributeMax is not { } max
            || min < -AttributeLimit || max > AttributeLimit || min >= max)
        {
            return (AdventureErrors.InvalidAttributeRange, null);
        }
        if (input.MaxPlayers is not { } maxPlayers || maxPlayers < 1 || maxPlayers > maxPlayersCeiling)
        {
            return (AdventureErrors.InvalidMaxPlayers, null);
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
            MaxPlayers: maxPlayers));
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
