using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public sealed record TagMigrationClient(string ClientId, List<string> LegacyTags);
public sealed record TagMigrationStatus(List<TagMigrationClient> Clients, List<string> UnavailableClients);
public sealed record TagMigrationRequest(List<TagMigrationClient> Clients);

public static class TorrentTagMigrationEndpoints
{
    public static void MapTorrentTagMigrationEndpoints(this WebApplication app, string prefix, bool standalone = false)
    {
        var route = prefix + "/torrent-tag-migration";
        app.MapGet(route, async (TorrentarrConfig config, ITorrentClientRegistry registry, CancellationToken ct) =>
        {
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
                    var tags = (await client.GetTagsAsync(ct)).Where(TorrentTags.IsLegacy).Order(StringComparer.Ordinal).ToList();
                    if (tags.Count > 0) clients.Add(new(id, tags));
                }
                catch (Exception) when (!ct.IsCancellationRequested) { unavailable.Add(id); }
            }
            return new TagMigrationStatus(clients, unavailable);
        });

        app.MapPost(route, async (TagMigrationRequest request, ConfigurationLoader loader, TorrentarrConfig config,
            ITorrentClientRegistry registry, TorrentarrDbContext db, ILoggerFactory loggerFactory, CancellationToken ct) =>
        {
            if (request.Clients is not { Count: > 0 } || request.Clients.Any(client => client == null
                || string.IsNullOrWhiteSpace(client.ClientId) || client.LegacyTags is not { Count: > 0 }
                || client.LegacyTags.Any(tag => string.IsNullOrWhiteSpace(tag) || tag.Contains(',') || !TorrentTags.IsLegacy(tag)))
                || request.Clients.Select(client => client.ClientId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Clients.Count)
                return Results.BadRequest(new { error = "Confirm the detected legacy tags before migrating." });

            using var ownership = standalone ? HostConfigOwnership.Acquire(loader.ConfigPath) : null;
            using var exclusive = ConfigMutationGuard.EnterMutation(loader.ConfigPath);
            using var operation = config.BeginOperation();
            var results = new List<TagMigrationResult>();
            var logger = loggerFactory.CreateLogger("TorrentTagMigration");
            foreach (var candidate in request.Clients)
            {
                var settings = config.GetTorrentClient(candidate.ClientId);
                if (settings is not { Disabled: false } || settings.Host == "CHANGE_ME"
                    || registry.GetClient(candidate.ClientId) is not RegisteredTorrentClient { Capabilities.Tags: true } client)
                {
                    results.Add(new(candidate.ClientId, 0, 0, "The torrent client is unavailable."));
                    continue;
                }
                try
                {
                    results.Add(await client.MigrateTagsAsync(client.Identity.InstanceId, candidate.LegacyTags.ToHashSet(StringComparer.Ordinal), db, ct));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Tag migration interrupted on {Client} ({ErrorType})", client.Identity.InstanceId, ex.GetType().Name);
                    results.Add(new(candidate.ClientId, 0, 0, "Could not verify the migration. Refresh the tag list and retry."));
                }
            }
            return Results.Ok(results);
        }).Produces<List<TagMigrationResult>>().Produces(StatusCodes.Status400BadRequest).Produces(StatusCodes.Status409Conflict);
    }
}
