using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public static class TorrentMaintenanceEndpoints
{
    public static void MapTorrentMaintenanceEndpoints(this WebApplication app, string prefix)
    {
        app.MapGet(prefix + "/maintenance/status", async (IMaintenanceCoordinator cleanup, CancellationToken ct) => Results.Ok(await cleanup.GetStatusAsync(ct)));
        app.MapGet(prefix + "/maintenance/history", (IMaintenanceCoordinator cleanup, int? limit) => Results.Ok(cleanup.GetHistory(limit ?? 50)));
        app.MapGet(prefix + "/torrent-automation/status", async (TorrentAutomationService automation, CancellationToken ct) => Results.Ok(await automation.GetStatusAsync(ct)));
        app.MapPost(prefix + "/maintenance/preview", async (MaintenancePreviewRequest request, IMaintenanceCoordinator cleanup, CancellationToken ct) =>
        {
            if (request.ClientInstanceIds == null || request.Operations == null || request.MaintenanceOverrides == null || request.Operations.Any(op => !Enum.IsDefined(op)))
                return Results.BadRequest(new { error = "Invalid cleanup selection." });
            try
            {
                return Results.Ok(await cleanup.PreviewAsync(request, ct));
            }
            catch (NotSupportedException ex) { return Results.Json(new { error = ex.Message }, statusCode: 410); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
        app.MapPost(prefix + "/maintenance/apply", async (MaintenanceApplyRequest request, IMaintenanceCoordinator cleanup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.PlanId)) return Results.BadRequest(new { error = "A reviewed preview is required." });
            try
            {
                return Results.Ok(request.AuthorizeOnce ? await cleanup.ApplyOnceAsync(request.PlanId, ct) : await cleanup.ApplyAsync(request.PlanId, ct));
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
        foreach (var command in new[] { "arm", "disarm" })
            app.MapPost(prefix + "/maintenance/" + command, () => Results.Json(new
            {
                error = "Temporary session authorization has been removed. Save Automatic mode to enable scheduling, or Manual mode to stop scheduling."
            }, statusCode: StatusCodes.Status410Gone));
        app.MapPost(prefix + "/maintenance/run", async (MaintenanceClientsRequest request, IMaintenanceCoordinator coordinator, CancellationToken ct) =>
        {
            if (request.ClientInstanceIds == null || request.Operations == null || request.Operations.Any(op => !Enum.IsDefined(op)))
                return Results.BadRequest(new { error = "Invalid maintenance selection." });
            try
            {
                return Results.Ok(await coordinator.RunAsync(request.ClientInstanceIds.Count == 0 ? null : request.ClientInstanceIds, ct: ct, operations: request.Operations.Count == 0 ? null : request.Operations));
            }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
        });
        app.MapPost(prefix + "/maintenance/cancel", (IMaintenanceCoordinator cleanup) => { cleanup.Cancel(); return Results.Accepted(); });
        app.MapPost(prefix + "/maintenance/cancel/{runId}", (string runId, IMaintenanceCoordinator cleanup) =>
            cleanup.Cancel(runId) ? Results.Accepted() : Results.NotFound());
    }

}
