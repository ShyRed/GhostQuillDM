using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Accounts;

/// <summary>Registration, sign-in and password rules (docs/spec.md §2, ADR-0012).</summary>
public sealed class AccountService
{
    public const string StampClaim = "gq:stamp";
    public const string StatusClaim = "gq:status";
    public const string MustChangeClaim = "gq:must_change";
    public const string AdminRole = "admin";

    private const int MinPasswordLength = 8;
    private const int MaxPasswordLength = 256;

    private readonly UserStore _users;
    private readonly PasswordHasher<AppUser> _hasher;
    private readonly string _dummyHash;

    public AccountService(UserStore users, IOptions<GhostQuillOptions> options)
    {
        _users = users;
        _hasher = new PasswordHasher<AppUser>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = options.Value.PasswordIterations,
        }));
        _dummyHash = _hasher.HashPassword(null!, "dummy-password-for-timing");
    }

    public static bool IsValidUsername(string? username)
    {
        if (username is null)
        {
            return false;
        }
        var trimmed = username.Trim();
        return trimmed.Length is >= 3 and <= 32
            && trimmed.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.')
            && !MixesScripts(trimmed);
    }

    /// <summary>
    /// True when letters from Latin, Greek and Cyrillic are mixed, which allows look-alike names
    /// (Cyrillic "о" in "Jоrg" impersonating "Jorg"). Names written entirely in one script are fine.
    /// </summary>
    internal static bool MixesScripts(string name)
    {
        var scripts = 0;
        foreach (var c in name)
        {
            if (!char.IsLetter(c))
            {
                continue;
            }
            scripts |= c switch
            {
                <= '\u024F' => 1,                    // Latin, including umlauts and ß
                >= '\u0370' and <= '\u03FF' => 2,   // Greek
                >= '\u0400' and <= '\u052F' => 4,   // Cyrillic
                _ => 8,
            };
        }
        return scripts is not (0 or 1 or 2 or 4 or 8);
    }

    public static bool IsValidPassword(string? password) =>
        password is { Length: >= MinPasswordLength and <= MaxPasswordLength };

    public string Hash(string password) => _hasher.HashPassword(null!, password);

    public async Task<(string? Error, AppUser? User)> RegisterAsync(string? username, string? password, string? uiLanguage, CancellationToken ct)
    {
        if (!IsValidUsername(username))
        {
            return (ErrorCodes.InvalidUsername, null);
        }
        if (!IsValidPassword(password))
        {
            return (ErrorCodes.InvalidPassword, null);
        }

        var language = Languages.IsSupported(uiLanguage) ? uiLanguage! : "en";
        var (result, user) = await _users.CreateAsync(username!, Hash(password!), language, ct);
        return result switch
        {
            UserStore.CreateResult.Created => (null, user),
            UserStore.CreateResult.UsernameTaken => (ErrorCodes.UsernameTaken, null),
            UserStore.CreateResult.RegistrationClosed => (ErrorCodes.RegistrationClosed, null),
            _ => throw new InvalidOperationException(),
        };
    }

    public async Task<(string? Error, AppUser? User)> SignInCheckAsync(string? username, string? password, CancellationToken ct)
    {
        var user = string.IsNullOrWhiteSpace(username) ? null : await _users.FindByUsernameAsync(username, ct);
        if (user is null || password is null)
        {
            // Spend the same work as a real check so timing does not reveal which usernames exist.
            _hasher.VerifyHashedPassword(null!, _dummyHash, password ?? string.Empty);
            return (ErrorCodes.InvalidCredentials, null);
        }

        var verdict = _hasher.VerifyHashedPassword(user, user.PasswordHash, password);
        if (verdict == PasswordVerificationResult.Failed)
        {
            return (ErrorCodes.InvalidCredentials, null);
        }
        if (verdict == PasswordVerificationResult.SuccessRehashNeeded)
        {
            await _users.UpdatePasswordAsync(user.Id, Hash(password), user.MustChangePassword, newStamp: false, ct);
        }
        if (user.Status == UserStatus.Locked)
        {
            return (ErrorCodes.AccountLocked, null);
        }
        return (null, user);
    }

    public async Task<string?> ChangePasswordAsync(AppUser user, string? currentPassword, string? newPassword, CancellationToken ct)
    {
        if (currentPassword is null || _hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
        {
            return ErrorCodes.WrongPassword;
        }
        if (!IsValidPassword(newPassword))
        {
            return ErrorCodes.InvalidPassword;
        }
        await _users.UpdatePasswordAsync(user.Id, Hash(newPassword!), mustChange: false, newStamp: true, ct);
        return null;
    }

    /// <summary>Sets a random temporary password that must be changed at next sign-in, and ends the user's sessions.</summary>
    public async Task<string> ResetPasswordAsync(long userId, CancellationToken ct)
    {
        var temporary = GenerateTemporaryPassword();
        await _users.UpdatePasswordAsync(userId, Hash(temporary), mustChange: true, newStamp: true, ct);
        return temporary;
    }

    private static string GenerateTemporaryPassword()
    {
        // Unambiguous characters only, so it can be read out or copied by hand.
        const string alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return RandomNumberGenerator.GetString(alphabet, 14);
    }

    public static ClaimsPrincipal CreatePrincipal(AppUser user)
    {
        List<Claim> claims =
        [
            new(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.Username),
            new(StampClaim, user.SecurityStamp),
            new(StatusClaim, user.Status.ToDb()),
        ];
        if (user.MustChangePassword)
        {
            claims.Add(new Claim(MustChangeClaim, "true"));
        }
        if (user.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, AdminRole));
        }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static Task SignInAsync(HttpContext http, AppUser user) =>
        http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, CreatePrincipal(user),
            new AuthenticationProperties { IsPersistent = true });

    public static long? UserId(ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>
    /// Runs on every authenticated request: rejects cookies of deleted or locked users and of
    /// sessions ended by a password change or reset; refreshes role and status changes made by an admin.
    /// </summary>
    public static async Task ValidatePrincipalAsync(CookieValidatePrincipalContext context)
    {
        var users = context.HttpContext.RequestServices.GetRequiredService<UserStore>();
        var id = context.Principal is null ? null : UserId(context.Principal);
        var user = id is null ? null : await users.FindByIdAsync(id.Value, context.HttpContext.RequestAborted);

        if (user is null
            || user.Status == UserStatus.Locked
            || user.SecurityStamp != context.Principal!.FindFirstValue(StampClaim))
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var current = CreatePrincipal(user);
        if (!SameClaims(context.Principal!, current))
        {
            context.ReplacePrincipal(current);
            context.ShouldRenew = true;
        }
    }

    private static bool SameClaims(ClaimsPrincipal a, ClaimsPrincipal b) =>
        a.FindFirstValue(StatusClaim) == b.FindFirstValue(StatusClaim)
        && a.IsInRole(AdminRole) == b.IsInRole(AdminRole)
        && a.HasClaim(MustChangeClaim, "true") == b.HasClaim(MustChangeClaim, "true")
        && a.FindFirstValue(ClaimTypes.Name) == b.FindFirstValue(ClaimTypes.Name);
}
