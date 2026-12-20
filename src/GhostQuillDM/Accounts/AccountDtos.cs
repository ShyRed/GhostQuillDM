using GhostQuillDM.Data;

namespace GhostQuillDM.Accounts;

public sealed record RegisterRequest(string? Username, string? Password, string? UiLanguage);
public sealed record LoginRequest(string? Username, string? Password);
public sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public sealed record LanguageRequest(string? Language);
public sealed record RegistrationInfo(bool Open, bool FirstUser);

public sealed record MeResponse(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword, string UiLanguage)
{
    public static MeResponse From(AppUser u) => new(u.Id, u.Username, u.IsAdmin, u.Status.ToDb(), u.MustChangePassword, u.UiLanguage);
}

public sealed record UserSummary(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword, DateTimeOffset CreatedAt)
{
    public static UserSummary From(AppUser u) => new(u.Id, u.Username, u.IsAdmin, u.Status.ToDb(), u.MustChangePassword, u.CreatedAt);
}

public sealed record SetAdminRequest(bool IsAdmin);
public sealed record TemporaryPasswordResponse(string TemporaryPassword);
public sealed record ServerSettings(bool RegistrationOpen, int MaxPlayersCeiling, int ActionMaxLength, int CallLogRetentionDays)
{
    public static ServerSettings From(StoredSettings s) => new(s.RegistrationOpen, s.MaxPlayersCeiling, s.ActionMaxLength, s.CallLogRetentionDays);
}

/// <summary>A partial update of the server settings: fields left out (null) keep their value.</summary>
public sealed record ServerSettingsInput(bool? RegistrationOpen, int? MaxPlayersCeiling, int? ActionMaxLength = null, int? CallLogRetentionDays = null);
