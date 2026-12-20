using GhostQuillDM.Adventures;
using GhostQuillDM.Data;
using GhostQuillDM.Llm;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Accounts;

public static class AccountEndpoints
{
    public const string AuthRateLimit = "auth";

    public static void MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapGet("/registration", GetRegistration);
        auth.MapPost("/register", Register).RequireRateLimiting(AuthRateLimit);
        auth.MapPost("/login", Login).RequireRateLimiting(AuthRateLimit);
        auth.MapPost("/logout", (Delegate)Logout);
        auth.MapGet("/me", Me).RequireAuthorization();
        auth.MapPost("/password", ChangePassword).RequireAuthorization().RequireRateLimiting(AuthRateLimit);
        auth.MapPut("/me/language", SetLanguage).RequireAuthorization();

        var admin = app.MapGroup("/api/admin").RequireAuthorization(Policies.Admin);
        admin.MapGet("/users", ListUsers);
        admin.MapPost("/users/{id:long}/unlock", Unlock);
        admin.MapPost("/users/{id:long}/lock", Lock);
        admin.MapPost("/users/{id:long}/admin", SetAdmin);
        admin.MapPost("/users/{id:long}/reset-password", ResetPassword);
        admin.MapDelete("/users/{id:long}", DeleteUser);
        admin.MapGet("/settings", GetSettings);
        admin.MapPut("/settings", PutSettings);
    }

    private static async Task<Ok<RegistrationInfo>> GetRegistration(UserStore users, SettingsStore settings, CancellationToken ct)
    {
        var count = await users.CountAsync(ct);
        return TypedResults.Ok(new RegistrationInfo(Open: count == 0 || await settings.GetRegistrationOpenAsync(ct), FirstUser: count == 0));
    }

    private static async Task<Results<Created<MeResponse>, BadRequest<ApiError>, Conflict<ApiError>, JsonHttpResult<ApiError>>> Register(
        RegisterRequest request, AccountService accounts, HttpContext http, CancellationToken ct)
    {
        var (error, user) = await accounts.RegisterAsync(request.Username, request.Password, request.UiLanguage, ct);
        switch (error)
        {
            case null:
                await AccountService.SignInAsync(http, user!);
                return TypedResults.Created("/api/auth/me", MeResponse.From(user!));
            case ErrorCodes.UsernameTaken:
                return TypedResults.Conflict(new ApiError(error));
            case ErrorCodes.RegistrationClosed:
                return TypedResults.Json(new ApiError(error), AppJsonContext.Default.ApiError, statusCode: StatusCodes.Status403Forbidden);
            default:
                return TypedResults.BadRequest(new ApiError(error));
        }
    }

    private static async Task<Results<Ok<MeResponse>, JsonHttpResult<ApiError>>> Login(
        LoginRequest request, AccountService accounts, HttpContext http, CancellationToken ct)
    {
        var (error, user) = await accounts.SignInCheckAsync(request.Username, request.Password, ct);
        if (error is not null)
        {
            var status = error == ErrorCodes.AccountLocked ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            return TypedResults.Json(new ApiError(error), AppJsonContext.Default.ApiError, statusCode: status);
        }
        await AccountService.SignInAsync(http, user!);
        return TypedResults.Ok(MeResponse.From(user!));
    }

    private static async Task<NoContent> Logout(HttpContext http)
    {
        await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return TypedResults.NoContent();
    }

    private static async Task<Results<Ok<MeResponse>, UnauthorizedHttpResult>> Me(HttpContext http, UserStore users, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, users, ct);
        return user is null ? TypedResults.Unauthorized() : TypedResults.Ok(MeResponse.From(user));
    }

    private static async Task<Results<NoContent, BadRequest<ApiError>, UnauthorizedHttpResult>> ChangePassword(
        ChangePasswordRequest request, HttpContext http, UserStore users, AccountService accounts, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, users, ct);
        if (user is null)
        {
            return TypedResults.Unauthorized();
        }
        var error = await accounts.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword, ct);
        if (error is not null)
        {
            return TypedResults.BadRequest(new ApiError(error));
        }
        // The password change ended every session (new security stamp); keep this one signed in.
        await AccountService.SignInAsync(http, (await users.FindByIdAsync(user.Id, ct))!);
        return TypedResults.NoContent();
    }

    private static async Task<Results<NoContent, BadRequest<ApiError>>> SetLanguage(
        LanguageRequest request, HttpContext http, UserStore users, CancellationToken ct)
    {
        if (!Languages.IsSupported(request.Language))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.InvalidLanguage));
        }
        await users.SetLanguageAsync(AccountService.UserId(http.User)!.Value, request.Language!, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<List<UserSummary>>> ListUsers(UserStore users, CancellationToken ct) =>
        TypedResults.Ok((await users.ListAsync(ct)).Select(UserSummary.From).ToList());

    private static async Task<Results<NoContent, NotFound<ApiError>>> Unlock(long id, UserStore users, CancellationToken ct) =>
        await users.ActivateAsync(id, ct) == UserStore.ChangeResult.Done ? TypedResults.NoContent() : NotFoundError();

    private static async Task<Results<NoContent, NotFound<ApiError>, BadRequest<ApiError>>> Lock(long id, HttpContext http, UserStore users, CancellationToken ct)
    {
        if (IsSelf(http, id))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.CannotChangeSelf));
        }
        return ToResult(await users.LockAsync(id, ct));
    }

    private static async Task<Results<NoContent, NotFound<ApiError>, BadRequest<ApiError>>> SetAdmin(
        long id, SetAdminRequest request, HttpContext http, UserStore users, CancellationToken ct)
    {
        // Admins cannot demote themselves, so the server always keeps at least one admin.
        if (IsSelf(http, id))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.CannotChangeSelf));
        }
        return ToResult(await users.SetAdminAsync(id, request.IsAdmin, ct));
    }

    private static async Task<Results<Ok<TemporaryPasswordResponse>, NotFound<ApiError>, BadRequest<ApiError>>> ResetPassword(
        long id, HttpContext http, UserStore users, AccountService accounts, CancellationToken ct)
    {
        if (IsSelf(http, id))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.CannotChangeSelf));
        }
        if (await users.FindByIdAsync(id, ct) is null)
        {
            return NotFoundError();
        }
        return TypedResults.Ok(new TemporaryPasswordResponse(await accounts.ResetPasswordAsync(id, ct)));
    }

    private static async Task<Results<NoContent, NotFound<ApiError>, BadRequest<ApiError>, Conflict<ApiError>>> DeleteUser(
        long id, HttpContext http, AdventureService adventures, CancellationToken ct)
    {
        if (IsSelf(http, id))
        {
            return TypedResults.BadRequest(new ApiError(ErrorCodes.CannotChangeSelf));
        }
        // Deleting a user takes them out of the adventures they play in, like leaving (#14).
        return await adventures.DeleteUserAsync(id, ct) switch
        {
            UserStore.ChangeResult.Done => TypedResults.NoContent(),
            UserStore.ChangeResult.NotFound => NotFoundError(),
            UserStore.ChangeResult.HostsAdventures => TypedResults.Conflict(new ApiError(ErrorCodes.UserHostsAdventures)),
            _ => TypedResults.BadRequest(new ApiError(ErrorCodes.LastAdmin)),
        };
    }

    private static async Task<Ok<ServerSettings>> GetSettings(SettingsStore settings, CancellationToken ct) =>
        TypedResults.Ok(ServerSettings.From(await settings.GetAsync(ct)));

    /// <summary>A partial update: fields left out keep their value. The settings change in one transaction.</summary>
    private static async Task<Results<Ok<ServerSettings>, BadRequest<ApiError>>> PutSettings(
        ServerSettingsInput input, SettingsStore settings, CallLogPruner pruner, CancellationToken ct)
    {
        if (input.MaxPlayersCeiling is { } ceiling && !AdventureRules.IsValidCeiling(ceiling))
        {
            return TypedResults.BadRequest(new ApiError(AdventureErrors.InvalidMaxPlayersCeiling));
        }
        if (input.ActionMaxLength is { } cap && !SettingsStore.IsValidActionMaxLength(cap))
        {
            return TypedResults.BadRequest(new ApiError(Turns.PlayErrors.InvalidActionMaxLength));
        }
        if (input.CallLogRetentionDays is { } days && !SettingsStore.IsValidCallLogRetention(days))
        {
            return TypedResults.BadRequest(new ApiError(CallLogErrors.InvalidCallLogRetention));
        }
        var saved = await settings.UpdateAsync(input.RegistrationOpen, input.MaxPlayersCeiling, input.ActionMaxLength, input.CallLogRetentionDays, ct);
        if (input.CallLogRetentionDays is not null)
        {
            // A shorter retention applies soon rather than at the next scheduled pruning, without holding up the request.
            pruner.PruneSoon();
        }
        return TypedResults.Ok(ServerSettings.From(saved));
    }

    private static Results<NoContent, NotFound<ApiError>, BadRequest<ApiError>> ToResult(UserStore.ChangeResult result) => result switch
    {
        UserStore.ChangeResult.Done => TypedResults.NoContent(),
        UserStore.ChangeResult.NotFound => NotFoundError(),
        _ => TypedResults.BadRequest(new ApiError(ErrorCodes.LastAdmin)),
    };

    private static NotFound<ApiError> NotFoundError() => TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    private static bool IsSelf(HttpContext http, long id) => AccountService.UserId(http.User) == id;

    private static async Task<AppUser?> CurrentUserAsync(HttpContext http, UserStore users, CancellationToken ct) =>
        AccountService.UserId(http.User) is { } id ? await users.FindByIdAsync(id, ct) : null;
}
