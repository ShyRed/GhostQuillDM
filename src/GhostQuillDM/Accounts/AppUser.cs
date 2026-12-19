namespace GhostQuillDM.Accounts;

public enum UserStatus { Pending, Active, Locked }

public sealed record AppUser(
    long Id,
    string Username,
    string PasswordHash,
    bool IsAdmin,
    UserStatus Status,
    bool MustChangePassword,
    string UiLanguage,
    string SecurityStamp,
    DateTimeOffset CreatedAt);

public static class UserStatusText
{
    public static string ToDb(this UserStatus status) => status switch
    {
        UserStatus.Pending => "pending",
        UserStatus.Active => "active",
        UserStatus.Locked => "locked",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static UserStatus Parse(string value) => value switch
    {
        "pending" => UserStatus.Pending,
        "active" => UserStatus.Active,
        "locked" => UserStatus.Locked,
        _ => throw new InvalidDataException($"Unknown user status '{value}'."),
    };
}

public static class Languages
{
    public static readonly string[] Supported = ["en", "de"];

    public static bool IsSupported(string? language) => language is not null && Supported.Contains(language);
}
