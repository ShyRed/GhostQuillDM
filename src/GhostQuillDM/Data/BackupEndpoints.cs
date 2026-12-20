using GhostQuillDM.Accounts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace GhostQuillDM.Data;

/// <summary>"Backup now" for admins: backups are written on the server, never downloaded through the browser.</summary>
public static class BackupEndpoints
{
    public static void MapBackupEndpoints(this IEndpointRouteBuilder app)
    {
        var backups = app.MapGroup("/api/admin/backups").RequireAuthorization(Policies.Admin);
        backups.MapGet("", List);
        backups.MapPost("", Create);
        backups.MapDelete("/{name}", Delete);
    }

    private static Results<Ok<List<BackupInfo>>, JsonHttpResult<ApiError>> List(BackupService backups) =>
        backups.List() is { } list ? TypedResults.Ok(list) : Failed();

    private static async Task<Results<Created<BackupInfo>, JsonHttpResult<ApiError>>> Create(BackupService backups, CancellationToken ct) =>
        await backups.CreateAsync(ct) is { } backup
            ? TypedResults.Created($"/api/admin/backups/{Uri.EscapeDataString(backup.Name)}", backup)
            : Failed();

    private static Results<NoContent, NotFound<ApiError>, JsonHttpResult<ApiError>> Delete(string name, BackupService backups) =>
        backups.Delete(name) switch
        {
            BackupService.DeleteResult.Done => TypedResults.NoContent(),
            BackupService.DeleteResult.NotFound => TypedResults.NotFound(new ApiError(ErrorCodes.NotFound)),
            _ => Failed(),
        };

    private static JsonHttpResult<ApiError> Failed() =>
        TypedResults.Json(new ApiError(BackupErrors.Failed), AppJsonContext.Default.ApiError, statusCode: StatusCodes.Status500InternalServerError);
}
