using GhostQuillDM.Accounts;

namespace GhostQuillDM.Diagnostics;

public static class DiagnosticsEndpoints
{
    public static void MapDiagnosticsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", () => TypedResults.Text("ok"));
        app.MapGet("/api/admin/diagnostics", () => TypedResults.Ok(SystemChecks.Run()))
            .RequireAuthorization(Policies.Admin);
    }
}
