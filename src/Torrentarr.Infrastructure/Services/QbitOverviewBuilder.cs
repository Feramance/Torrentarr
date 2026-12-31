using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;

namespace Torrentarr.Infrastructure.Services;

/// <summary>qBitrr <c>GET /web/qbit/overview</c> payload: monitored categories with torrent lists.</summary>
public static class QbitOverviewBuilder
{
    public const int MaxTorrentsPerCategory = 500;

    public static async Task<object> BuildAsync(
        TorrentarrConfig cfg,
        ITorrentClientRegistry qbitManager,
        string? instanceFilter,
        CancellationToken ct = default, TorrentStatisticsSnapshots? snapshots = null,
        bool summaryOnly = false, string? search = null)
    {
        snapshots?.Reconcile(cfg);
        var configuredClients = cfg.GetAllTorrentClients();
        var includeAll = string.IsNullOrEmpty(instanceFilter) ||
            (instanceFilter.Equals("all", StringComparison.OrdinalIgnoreCase) && !configuredClients.ContainsKey(instanceFilter));

        var instanceNames = configuredClients.Keys
            .Where(name => includeAll || name.Equals(instanceFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var arrCategories = cfg.ArrInstances.Values
            .Select(a => CategoryPathHelper.NormalizeCategory(a.Category))
            .Where(c => c.Length != 0)
            .ToHashSet(StringComparer.Ordinal);

        var categories = new List<object>();
        var summaries = new List<object>();
        var matchingSummaries = new List<object>();
        var query = (search ?? "").Trim();
        var observations = new Dictionary<string, object>();
        foreach (var instanceName in instanceNames)
        {
            var qbit = cfg.GetTorrentClient(instanceName);
            if (qbit == null)
                continue;
            if (qbit.Disabled || qbit.Host == "CHANGE_ME" || string.IsNullOrEmpty(qbit.Host))
                continue;

            var monitored = TorrentClientApiBuilder.MonitoredCategories(qbit, arrCategories).OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToArray();
            var byCategory = monitored.Select((name, rank) => new CategoryDisplay(name, rank,
                cfg.ArrInstances.FirstOrDefault(arr => CategoryPathHelper.CategoryEquals(arr.Value.Category, name)).Key,
                query, instanceName)).ToDictionary(category => category.Name, StringComparer.Ordinal);
            var matched = new Dictionary<string, CompactTorrent>(StringComparer.OrdinalIgnoreCase);
            var matching = new Dictionary<string, CompactTorrent>(StringComparer.OrdinalIgnoreCase);
            void Keep(Dictionary<string, CompactTorrent> target, TorrentInfo torrent, int rank)
            {
                if (!target.TryGetValue(torrent.Hash, out var previous) || rank < previous.Rank)
                    target[torrent.Hash] = new(rank, torrent.Size, Activity(torrent));
            }
            void Observe(TorrentInfo torrent)
            {
                var owner = CategoryRoutingHelper.ResolveProcessingCategory(cfg, torrent.Category, instanceName);
                if (owner == null || !byCategory.TryGetValue(owner, out var display)) return;
                var visible = !summaryOnly || display.MatchesCategory || TorrentMatches(query, torrent);
                display.Aggregate.Observe(torrent, visible);
                Keep(matched, torrent, display.Rank);
                if (summaryOnly && visible) Keep(matching, torrent, display.Rank);
                if (!summaryOnly && display.Rows.Count < MaxTorrentsPerCategory) display.Rows.Add(SerializeTorrent(torrent));
            }
            var client = qbitManager.GetClient(instanceName);
            try
            {
                if (snapshots != null)
                {
                    var result = await snapshots.VisitAsync(instanceName, cfg, client, Observe, ct);
                    observations[instanceName] = result.Observation;
                    if (!result.Complete) continue;
                }
                else
                {
                    if (client == null) continue;
                    foreach (var torrent in await client.GetTorrentsAsync(cancellationToken: ct)) Observe(torrent);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested) { continue; }
            foreach (var catName in monitored)
            {
                var display = byCategory[catName]; var aggregate = display.Aggregate;
                if (summaryOnly && !display.MatchesCategory && aggregate.Count == 0) continue;
                var truncated = !summaryOnly && aggregate.AllCount > MaxTorrentsPerCategory;
                categories.Add(new
                {
                    category = catName,
                    instance = instanceName,
                    qbitInstance = instanceName,
                    arrName = display.ArrName,
                    totalSize = aggregate.Size,
                    avgRatio = aggregate.AverageRatio,
                    avgSeedingTime = aggregate.AverageSeedingTime,
                    seedingConfig = CategorySeedingApiResolver.ResolveAggregateCategories(cfg, instanceName, qbit, catName, aggregate.ActualCategories),
                    managedBy = arrCategories.Contains(catName) ? "arr" : "qbit",
                    torrentCount = aggregate.Count,
                    seedingCount = aggregate.Seeding,
                    truncated,
                    torrentsTruncated = truncated,
                    torrents = display.Rows
                });
            }
            summaries.Add(Summarize(instanceName, matched.Values));
            if (summaryOnly) matchingSummaries.Add(Summarize(instanceName, matching.Values));
        }

        if (summaryOnly)
            return new { instances = instanceNames, categories, summaries, matchingSummaries, observations, ready = true };

        return new { instances = instanceNames, categories, summaries, observations, ready = true };
    }

    public static async Task<object?> BuildTorrentPageAsync(
        TorrentarrConfig cfg, ITorrentClientRegistry registry, TorrentStatisticsSnapshots snapshots,
        string instance, string category, int page, int pageSize, string? search, CancellationToken ct)
    {
        snapshots.Reconcile(cfg);
        var entry = cfg.GetAllTorrentClients().FirstOrDefault(pair =>
            pair.Key.Equals(instance, StringComparison.OrdinalIgnoreCase));
        if (entry.Value is not { Disabled: false } config || string.IsNullOrEmpty(config.Host) || config.Host == "CHANGE_ME")
            return null;

        var monitored = TorrentClientApiBuilder.MonitoredCategories(config, cfg.ArrInstances.Values.Select(arr => arr.Category));
        var categoryName = CategoryPathHelper.NormalizeCategory(category);
        if (!monitored.Contains(categoryName)) return null;

        var client = registry.GetClient(entry.Key);
        var arrName = cfg.ArrInstances.FirstOrDefault(arr =>
            CategoryPathHelper.CategoryEquals(arr.Value.Category, categoryName)).Key;
        var query = (search ?? "").Trim();
        var matchesCategory = CategoryMatches(query, categoryName, entry.Key, arrName);
        var result = await snapshots.GetPageAsync(entry.Key, cfg, client, categoryName, query, matchesCategory, page, pageSize, ct);
        return new
        {
            torrents = result.Torrents.Select(SerializeTorrent).ToList(),
            total = result.Total,
            page = result.Index,
            pageSize,
            observation = new { result.Observation.ObservedAt, result.Observation.Error, result.Observation.ScanIntervalSeconds }
        };
    }

    private static bool CategoryMatches(string query, string category, string instance, string? arrName) =>
        category.Contains(query, StringComparison.OrdinalIgnoreCase)
        || instance.Contains(query, StringComparison.OrdinalIgnoreCase)
        || arrName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private static bool TorrentMatches(string query, TorrentInfo torrent) =>
        torrent.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || torrent.Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;

    private sealed record CompactTorrent(int Rank, long Size, string Activity);
    private sealed class CategoryDisplay(string name, int rank, string? arrName, string query, string instance)
    {
        internal string Name { get; } = name;
        internal int Rank { get; } = rank;
        internal string? ArrName { get; } = arrName;
        internal bool MatchesCategory { get; } = CategoryMatches(query, name, instance, arrName);
        internal TorrentCategoryAggregate Aggregate { get; } = new();
        internal List<object> Rows { get; } = [];
    }

    private static object Summarize(string instance, ICollection<CompactTorrent> torrents) => new
    {
        instance,
        torrentCount = torrents.Count,
        totalSize = torrents.Sum(t => t.Size),
        downloading = torrents.Count(t => t.Activity == "downloading"),
        seeding = torrents.Count(t => t.Activity == "seeding"),
        stopped = torrents.Count(t => t.Activity == "stopped"),
        other = torrents.Count(t => t.Activity == "other")
    };

    private static string Activity(TorrentInfo torrent)
    {
        var state = torrent.State.ToLowerInvariant();
        if (torrent.IsStopped || state.StartsWith("paused")) return "stopped";
        if (torrent.IsDownloading || state is "stalleddl" or "forceddl" or "queueddl" or "metadl" or "forcedmetadl") return "downloading";
        return torrent.IsSeeding ? "seeding" : "other";
    }

    private static object SerializeTorrent(TorrentInfo t) => new
    {
        hash = t.Hash,
        name = t.Name,
        size = t.Size,
        progress = t.Progress,
        state = t.State,
        category = t.Category,
        ratio = t.Ratio,
        seedingTime = t.SeedingTime,
        addedOn = t.AddedOn,
        completionOn = t.CompletionOn,
        tags = t.Tags,
        eta = t.Eta,
        amountLeft = t.AmountLeft,
        priority = t.Priority,
        totalSize = t.TotalSize > 0 ? t.TotalSize : t.Size,
        downloaded = t.Downloaded,
        uploaded = t.Uploaded,
        dlspeed = t.DownloadSpeed,
        upspeed = t.UploadSpeed,
        numSeeds = t.NumSeeds,
        numLeechs = t.NumLeechs,
        numComplete = t.CompletePeers,
        numIncomplete = t.IncompletePeers,
        availability = t.Availability,
        timeActive = t.TimeActive,
        lastActivity = t.LastActivity,
        ratioLimit = t.RatioLimit,
        seedingTimeLimit = t.SeedingTimeLimit,
        dlLimit = t.DownloadLimit,
        upLimit = t.UploadLimit
    };
}
