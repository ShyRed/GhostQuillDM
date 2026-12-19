using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace GhostQuillDM.Accounts;

public static class Policies
{
    /// <summary>Unlocked user who does not have to change their password first.</summary>
    public const string Active = "active";
    public const string Admin = "admin";
}

public static class AuthSetup
{
    public static IServiceCollection AddGhostQuillAuth(this IServiceCollection services)
    {
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "gq_session";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = AccountService.ValidatePrincipalAsync;
                // The UI is a JavaScript client: answer with status codes, never redirects.
                o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
                o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Active, p => p
                .RequireAuthenticatedUser()
                .RequireClaim(AccountService.StatusClaim, "active")
                .RequireAssertion(ctx => !ctx.User.HasClaim(AccountService.MustChangeClaim, "true")))
            .AddPolicy(Policies.Admin, p => p
                .RequireAuthenticatedUser()
                .RequireClaim(AccountService.StatusClaim, "active")
                .RequireAssertion(ctx => !ctx.User.HasClaim(AccountService.MustChangeClaim, "true"))
                .RequireRole(AccountService.AdminRole));

        return services;
    }
}
