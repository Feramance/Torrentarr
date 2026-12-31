using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

public static class TorrentClientApiBuilder
{
    public static Dictionary<string, object> Status(TorrentarrConfig config, QBittorrentConnectionManager manager)
    {
        var observations = manager.GetConnectionInfo();
        return config.GetAllTorrentClients().ToDictionary(pair => pair.Key, pair =>
        {
            var cfg = pair.Value;
            var configured = !string.IsNullOrWhiteSpace(cfg.Host) && cfg.Host != "CHANGE_ME";
            var observation = observations.GetValueOrDefault(pair.Key);
            var alive = configured && !cfg.Disabled && observation?.ObservedAt != null;
            return (object)new
            {
                configured,
                alive,
                health = cfg.Disabled ? "disabled" : !configured ? "unconfigured" : alive ? "observed" : "unknown",
                host = cfg.Host,
                port = cfg.Port,
                version = alive ? observation?.Version : null,
                observedAt = alive ? observation?.ObservedAt : null,
                scanIntervalSeconds = cfg.TorrentScanIntervalSeconds
            };
        }, StringComparer.OrdinalIgnoreCase);
    }

    public static IEnumerable<object> Clients(TorrentarrConfig config, QBittorrentConnectionManager manager)
    {
        var observations = manager.GetConnectionInfo();
        return config.GetAllTorrentClients().Select(pair =>
        {
            var observation = observations.GetValueOrDefault(pair.Key);
            var configured = !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME";
            var connected = configured && !pair.Value.Disabled && observation?.ObservedAt != null;
            return new
            {
                id = pair.Key,
                QbitInstance = pair.Key,
                type = pair.Value.Type,
                configured,
                connected,
                health = pair.Value.Disabled ? "disabled" : !configured ? "unconfigured" : connected ? "observed" : "unknown",
                version = connected ? observation?.Version : null,
                observedAt = connected ? observation?.ObservedAt : null,
                capabilities = observation?.Capabilities ?? TorrentClientCapabilities.None,
                managedCategories = pair.Value.ManagedCategories
            };
        });
    }

    public static IEnumerable<object> ArrStatus(TorrentarrConfig config, IReadOnlyDictionary<string, ProcessStatus>? workers = null)
        => config.ArrInstances.Select(pair =>
        {
            var configured = !string.IsNullOrWhiteSpace(pair.Value.URI) && pair.Value.URI != "CHANGE_ME";
            var worker = workers?.GetValueOrDefault(pair.Key);
            return new
            {
                category = pair.Value.Category,
                name = pair.Key,
                type = pair.Value.Type,
                configured,
                alive = worker is { IsAlive: true, LastHeartbeat: not null },
                observedAt = worker?.LastHeartbeat,
                health = !configured ? "unconfigured" : !pair.Value.Managed ? "unmanaged" : workers == null ? "unknown"
                    : worker is { Status: "Stopped" or "Backoff" } ? "stopped"
                    : worker?.LastHeartbeat == null ? "unknown" : worker.IsAlive ? "observed" : "unhealthy"
            };
        });

    internal static HashSet<string> MonitoredCategories(TorrentClientInstanceConfig client, IEnumerable<string> arrCategories)
        => client.ManagedCategories.Concat(arrCategories)
            .Select(CategoryPathHelper.NormalizeCategory)
            .Where(category => category.Length != 0)
            .ToHashSet(StringComparer.Ordinal);

    public static async Task<List<object>> CategoriesAsync(TorrentarrConfig config, ITorrentClientRegistry registry, bool extendedPolicy = false, CancellationToken ct = default, TorrentStatisticsSnapshots? snapshots = null,
        IDictionary<string, TorrentStatisticsSnapshots.Observation>? observations = null)
    {
        snapshots?.Reconcile(config);
        var categories = new List<object>();
        Exception? failure = null;
        var inspected = 0;
        var arrCategories = config.ArrInstances.Values.Select(a => CategoryPathHelper.NormalizeCategory(a.Category))
            .Where(c => c.Length != 0).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, cfg) in config.GetAllTorrentClients())
        {
            if (cfg.Disabled || string.IsNullOrWhiteSpace(cfg.Host) || cfg.Host == "CHANGE_ME") continue;
            var client = registry.GetClient(id);
            if (client == null && snapshots == null) continue;
            var monitored = MonitoredCategories(cfg, arrCategories);
            var byCategory = monitored.ToDictionary(category => category, _ => new TorrentCategoryAggregate(), StringComparer.Ordinal);
            TorrentStatisticsSnapshots.Observation? observation = null;
            void Observe(TorrentInfo torrent)
            {
                var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, id);
                if (owner != null && byCategory.TryGetValue(owner, out var aggregate)) aggregate.Observe(torrent);
            }
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                if (snapshots != null)
                {
                    var result = await snapshots.VisitAsync(id, config, client, Observe, ct);
                    observation = result.Observation;
                    if (observations != null) observations[id] = observation;
                    if (!result.Complete) { failure = new IOException(observation.Error); continue; }
                }
                else
                    foreach (var torrent in await client!.GetTorrentsAsync(cancellationToken: timeout.Token)) Observe(torrent);
                inspected++;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failure = new TimeoutException("Torrent-client category inspection timed out.");
                if (observations != null) observations[id] = new(null, "Client statistics refresh timed out.", cfg.TorrentScanIntervalSeconds);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failure = ex;
                if (observations != null) observations[id] = new(null, "Client statistics could not be refreshed.", cfg.TorrentScanIntervalSeconds);
                continue;
            }
            foreach (var category in monitored)
            {
                var aggregate = byCategory[category];
                var row = new Dictionary<string, object?>
                {
                    ["category"] = category,
                    ["instance"] = id,
                    ["managedBy"] = arrCategories.Contains(category) ? "arr" : "qbit",
                    ["torrentCount"] = aggregate.Count,
                    ["downloadingCount"] = aggregate.Downloading,
                    ["observedAt"] = observation?.ObservedAt,
                    ["observationError"] = observation?.Error,
                    ["scanIntervalSeconds"] = cfg.TorrentScanIntervalSeconds,
                    ["seedingCount"] = aggregate.Seeding,
                    ["totalSize"] = aggregate.Size,
                    ["avgRatio"] = aggregate.AverageRatio,
                    ["seedingConfig"] = extendedPolicy
                        ? CategorySeedingApiResolver.ResolveAggregateCategoryPolicy(config, id, cfg, category, aggregate.ActualCategories)
                        : (object?)CategorySeedingApiResolver.ResolveAggregateCategories(config, id, cfg, category, aggregate.ActualCategories)
                };
                if (extendedPolicy) row["avgSeedingTimeDays"] = aggregate.AverageActiveSeedingDays;
                else row["avgSeedingTime"] = aggregate.AverageSeedingTime;
                categories.Add(row);
            }
        }
        if (inspected == 0 && failure != null && snapshots == null) throw failure;
        return categories;
    }
    internal static double AverageSeedingTime(IReadOnlyCollection<TorrentInfo> torrents, double unit = 1)
        => torrents.Count == 0 ? 0 : torrents.Where(t => t.SeedingTime >= 0).Select(t => t.SeedingTime / unit).DefaultIfEmpty(-1).Average();
}
