using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public static class QbitOverviewEndpoints
{
    public static void MapQbitOverviewEndpoints(this WebApplication app)
    {
        app.MapGet("/web/qbit/overview", async (TorrentarrConfig config, ITorrentClientRegistry registry,
            TorrentStatisticsSnapshots snapshots, CancellationToken ct, string? instance, bool? summary_only, string? q) =>
        {
            using var operation = config.BeginOperation();
            // Reconnection belongs to the background registry; the overview must report what it can observe.
            return Results.Ok(await QbitOverviewBuilder.BuildAsync(config, registry, instance, ct, snapshots, summary_only == true, q));
        });

        app.MapGet("/web/qbit/overview/torrents", async (TorrentarrConfig config, ITorrentClientRegistry registry,
            TorrentStatisticsSnapshots snapshots, CancellationToken ct, string? instance, string? category, int? page, int? page_size, string? q) =>
        {
            if (string.IsNullOrWhiteSpace(instance) || string.IsNullOrWhiteSpace(category) || page < 0 || page_size < 1)
                return Results.BadRequest(new { error = "Provide a client and category, a nonnegative page, and a positive page size." });

            using var operation = config.BeginOperation();
            var result = await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry, snapshots,
                instance.Trim(), category.Trim(), page ?? 0, Math.Min(page_size ?? 50, 100), q, ct);
            return result is null ? Results.NotFound(new { error = "Monitored category not found for this client." }) : Results.Ok(result);
        });
    }
}
