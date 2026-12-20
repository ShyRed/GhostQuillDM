using GhostQuillDM.Accounts;
using GhostQuillDM.Data;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Llm;

public static class CallLogErrors
{
    /// <summary>The call log's retention is outside 1–365 days.</summary>
    public const string InvalidCallLogRetention = "invalid_call_log_retention";
}

/// <summary>
/// The admins' call log inspector (spec §7, ADR-0020): per adventure, the calls newest first, and each call with its prompt and reply.
/// Also the token totals per provider (#29). Admins only: hosts and players get 403 like on every admin endpoint; a host sees only
/// their adventure's totals (<c>GET /api/adventures/{id}/usage</c>).
/// </summary>
public static class CallLogEndpoints
{
    /// <summary>Calls per page of the inspector.</summary>
    internal const int PageSize = 50;

    public static void MapCallLogEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(Policies.Admin);
        admin.MapGet("/adventures/{id:long}/calls", AdventureCalls);
        admin.MapGet("/calls", OtherCalls);
        admin.MapGet("/calls/{id:long}", Call);
        admin.MapGet("/usage", ProviderTotals);
    }

    private static async Task<Results<Ok<CallLogPage>, NotFound<ApiError>>> AdventureCalls(long id, long? before, CallLogStore store,
        SettingsStore settings, CancellationToken ct) =>
        await store.PageAsync(id, before, PageSize, await settings.GetCallLogRetentionDaysAsync(ct), ct) is { } page
            ? TypedResults.Ok(page)
            : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));

    /// <summary>The calls that belong to no adventure: an admin's provider tests.</summary>
    private static async Task<Ok<CallLogPage>> OtherCalls(long? before, CallLogStore store, SettingsStore settings, CancellationToken ct) =>
        TypedResults.Ok((await store.PageAsync(null, before, PageSize, await settings.GetCallLogRetentionDaysAsync(ct), ct))!);

    /// <summary>The token totals per provider over the call log's retention (#29).</summary>
    private static async Task<Ok<ProviderUsageReport>> ProviderTotals(CallLogStore store, SettingsStore settings, TimeProvider clock,
        CancellationToken ct)
    {
        var days = await settings.GetCallLogRetentionDaysAsync(ct);
        var since = clock.GetUtcNow() - TimeSpan.FromDays(days);
        return TypedResults.Ok(new ProviderUsageReport(days, since, await store.ProviderUsageAsync(since, ct)));
    }

    private static async Task<Results<Ok<CallDetail>, NotFound<ApiError>>> Call(long id, CallLogStore store, CancellationToken ct) =>
        await store.GetAsync(id, ct) is { } call ? TypedResults.Ok(call) : TypedResults.NotFound(new ApiError(ErrorCodes.NotFound));
}
