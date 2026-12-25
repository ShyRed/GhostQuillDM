namespace GhostQuillDM;

/// <summary>
/// Error body returned by the API. The browser translates <see cref="Error"/> (ADR-0009). <see cref="Limit"/> carries the limit a
/// text broke, for codes that name one (e.g. <c>condensed_too_long</c>). <see cref="Fields"/> names the request's fields a code is about
/// (<c>settings_changed</c>). <see cref="AdventureId"/>: the adventure the user is in already (<c>already_joined</c>).
/// </summary>
public sealed record ApiError(string Error, int? Limit = null, IReadOnlyList<string>? Fields = null, long? AdventureId = null);

public static class ErrorCodes
{
    public const string InvalidUsername = "invalid_username";
    public const string InvalidPassword = "invalid_password";
    public const string UsernameTaken = "username_taken";
    public const string RegistrationClosed = "registration_closed";
    public const string InvalidCredentials = "invalid_credentials";
    public const string AccountLocked = "account_locked";
    public const string WrongPassword = "wrong_password";
    public const string InvalidLanguage = "invalid_language";
    public const string NotFound = "not_found";
    public const string CannotChangeSelf = "cannot_change_self";
    public const string InvalidProvider = "invalid_provider";

    /// <summary>A provider's embeddings endpoint is invalid (#24): a base URL that is not http(s), a model without a dimension of 1 to 8,192, an unknown prefix scheme.</summary>
    public const string InvalidEmbeddings = "invalid_embeddings";
    public const string LastAdmin = "last_admin";
    public const string UserHostsAdventures = "user_hosts_adventures";

    /// <summary>A rate limit was hit (sign-in, join requests, OOC messages, actions).</summary>
    public const string TooManyRequests = "too_many_requests";
}
