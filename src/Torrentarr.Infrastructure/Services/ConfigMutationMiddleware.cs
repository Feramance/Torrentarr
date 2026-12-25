using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

public static class ConfigMutationMiddleware
{
    private static string? Endpoint(HttpContext context) => context.Request.Path.Value?.TrimEnd('/').ToLowerInvariant();

    private static bool IsWrite(HttpContext context) => HttpMethods.IsPost(context.Request.Method) && Endpoint(context) is
        "/web/config" or "/api/config" or "/web/config/save" or "/web/config/reload" or "/web/auth/set-password";

    public static void UseConfigMutationGuard(this WebApplication app, string path)
    {
        ConfigMutationGuard.EnableProcessCoordination(path);
        app.Use(async (context, next) =>
        {
            try
            {
                var endpoint = Endpoint(context);
                var readsConfig = HttpMethods.IsGet(context.Request.Method) && endpoint is "/web/config" or "/api/config" or "/web/config/full";
                // Streams and job progress must remain available while processing drains for a rename.
                if (readsConfig || IsWrite(context) || endpoint is "/health" or "/web/config/events" or "/web/stats/events"
                    || endpoint != null && (endpoint.StartsWith("/web/logs/") || endpoint.StartsWith("/api/logs/")) && endpoint.EndsWith("/stream")
                    || endpoint != null && IsBackgroundOperationEndpoint(endpoint, context.Request.Method))
                {
                    using var snapshot = readsConfig ? context.RequestServices.GetService<TorrentarrConfig>()?.BeginOperation() : null;
                    await next(context);
                    return;
                }
                context.RequestAborted.ThrowIfCancellationRequested();
                using var acquired = ConfigMutationGuard.EnterProcessing(path);
                using var configuration = context.RequestServices.GetService<TorrentarrConfig>()?.BeginOperation();
                await next(context);
            }
            catch (ConfigurationBusyException ex) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = ex.Message });
            }
        });
    }

    private static bool IsBackgroundOperationEndpoint(string endpoint, string method)
    {
        var route = endpoint.StartsWith("/web/") || endpoint.StartsWith("/api/") ? endpoint[5..] : "";
        return HttpMethods.IsPost(method) && route == "torrent-tag-migration"
            || HttpMethods.IsGet(method) && (route is "config/status" or "torrent-tag-migration"
                || route.StartsWith("torrent-tag-migration/") || route.StartsWith("config/rename-jobs/"));
    }

    public static void UseConfigPublication(this WebApplication app, string path)
    {
        app.Use(async (context, next) =>
        {
            if (!IsWrite(context)) { await next(context); return; }
            await ConfigMutationGuard.RunPublicationAsync(path, async () =>
            {
                if (!context.HasCurrentWebUIStreamPolicy())
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    await context.Response.WriteAsJsonAsync(new { error = "Unauthorized" });
                    return false;
                }
                await next(context);
                return true;
            }, context.RequestAborted);
        });
    }
}
