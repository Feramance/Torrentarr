using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public sealed record TagMigrationClient(string ClientId, List<string> LegacyTags);
public sealed record TagMigrationStatus(List<TagMigrationClient> Clients, List<string> UnavailableClients,
    BackgroundOperationStatus<List<TagMigrationResult>>? Job);
public sealed record TagMigrationRequest(List<TagMigrationClient> Clients);

public static class TorrentTagMigrationEndpoints
{
    public static void MapTorrentTagMigrationEndpoints(this WebApplication app, string prefix, bool standalone = false)
    {
        var route = prefix + "/torrent-tag-migration";
        app.MapGet(route, async (TorrentarrConfig config, ITorrentClientRegistry registry, BackgroundOperation<List<TagMigrationResult>> jobs, CancellationToken ct) =>
        {
            using var operation = config.BeginOperation();
            var candidates = config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled && pair.Value.Host != "CHANGE_ME");
            var clients = new List<TagMigrationClient>();
            var unavailable = new List<string>();
            foreach (var (id, _) in candidates)
            {
                var client = registry.GetClient(id);
                if (client == null) { unavailable.Add(id); continue; }
                if (!client.Capabilities.Tags) continue;
                try
                {
                    var tags = (await client.GetTorrentsAsync(cancellationToken: ct)).SelectMany(t => TorrentTags.Split(t.Tags))
                        .Where(TorrentTags.IsLegacy).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
                    if (tags.Count > 0) clients.Add(new(id, tags));
                }
                catch (Exception) when (!ct.IsCancellationRequested) { unavailable.Add(id); }
            }
            return new TagMigrationStatus(clients, unavailable, jobs.Status);
        });

        app.MapGet(route + "/{id:guid}", (Guid id, BackgroundOperation<List<TagMigrationResult>> jobs) =>
            jobs.Status is { } job && job.Id == id ? Results.Ok(job) : Results.NotFound());

        app.MapPost(route, (HttpContext context, TagMigrationRequest request, ConfigurationLoader loader, TorrentarrConfig config,
            ITorrentClientRegistry registry, IServiceScopeFactory scopes, BackgroundOperation<List<TagMigrationResult>> jobs,
            ILoggerFactory loggerFactory) =>
        {
            if (request.Clients is not { Count: > 0 } || request.Clients.Any(client => client == null
                || string.IsNullOrWhiteSpace(client.ClientId) || client.LegacyTags is not { Count: > 0 }
                || client.LegacyTags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Contains(',') || !TorrentTags.IsLegacy(tag)))
                || request.Clients.Select(client => client.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Clients.Count)
                return Results.BadRequest(new { error = "Confirm the detected legacy tags before migrating." });

            var targets = request.Clients.ToDictionary(client => client.ClientId,
                client => TorrentClientTagTarget.From(config.GetTorrentClient(client.ClientId)), StringComparer.OrdinalIgnoreCase);
            var key = System.Text.Json.JsonSerializer.Serialize(request.Clients.OrderBy(client => client.ClientId, StringComparer.OrdinalIgnoreCase)
                .Select(client => new TagMigrationClient(client.ClientId, client.LegacyTags.Order(StringComparer.Ordinal).ToList())));
            var job = jobs.Submit(key, async ct =>
            {
                if (standalone)
                    await ConfigMutationGuard.RunPublicationAsync(loader.ConfigPath, () =>
                    {
                        try { HostConfigOwnership.RequireStandaloneOwnership(loader.ConfigPath); }
                        catch (ConfigurationBusyException ex) { throw new BackgroundOperationException(ex.Message); }
                        return Task.FromResult(true);
                    }, ct);
                var results = new List<TagMigrationResult>();
                var logger = loggerFactory.CreateLogger("TorrentTagMigration");
                foreach (var candidate in request.Clients)
                {
                    try
                    {
                        results.Add(await ConfigMutationGuard.RunProcessingAsync(loader.ConfigPath, async () =>
                        {
                            var client = registry.GetClient(candidate.ClientId) as RegisteredTorrentClient;
                            var target = targets[candidate.ClientId];

                            void ConfirmTarget()
                            {
                                if (target == null || client?.TagTarget != target
                                    || TorrentClientTagTarget.From(config.GetTorrentClient(candidate.ClientId)) != target
                                    || !ReferenceEquals(client, registry.GetClient(candidate.ClientId)))
                                    throw new BackgroundOperationException("The torrent client changed or is unavailable. Review the current tags and retry.");
                            }

                            ConfirmTarget();
                            if (client is not { Capabilities.Tags: true })
                                return new TagMigrationResult(candidate.ClientId, 0, 0, "The torrent client does not support tags.");
                            await using var scope = scopes.CreateAsyncScope();
                            return await client.MigrateTagsAsync(client.Identity.InstanceId, candidate.LegacyTags.ToHashSet(StringComparer.Ordinal),
                                scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), ConfirmTarget, ct);
                        }, ct));
                    }
                    catch (BackgroundOperationException ex) { results.Add(new(candidate.ClientId, 0, 0, ex.Message)); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning("Tag migration interrupted on {Client} ({ErrorType})", candidate.ClientId, ex.GetType().Name);
                        results.Add(new(candidate.ClientId, 0, 0, "Could not verify the migration. Refresh the tag list and retry."));
                    }
                }
                return results;
            });
            return job == null
                ? Results.Conflict(new { error = "Another tag migration is already queued or running." })
                : Results.Accepted(context.Request.PathBase + route + "/" + job.Id, job);
        }).Produces<BackgroundOperationStatus<List<TagMigrationResult>>>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status409Conflict);
    }
}
