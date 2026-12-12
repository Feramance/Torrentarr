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
        var filter = (instanceFilter ?? "").Trim();
        var includeAll = string.IsNullOrEmpty(filter) || filter.Equals("all", StringComparison.OrdinalIgnoreCase);

        var instanceNames = cfg.GetAllTorrentClients().Keys
            .Where(name => includeAll || name.Equals(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var arrCategories = cfg.ArrInstances.Values
            .Select(a => a.Category)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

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

            List<TorrentInfo> torrents;
            var client = qbitManager.GetClient(instanceName);
            if (client == null)
            {
                if (snapshots != null)
                {
                    var unavailable = snapshots.Unavailable(instanceName, cfg);
                    observations[instanceName] = new { unavailable.ObservedAt, unavailable.Error, unavailable.ScanIntervalSeconds };
                    if (unavailable.ObservedAt == null) continue;
                    torrents = unavailable.Torrents.ToList();
                }
                else continue;
            }
            else
            {
                try
                {
                    if (snapshots != null)
                    {
                        var snapshot = await snapshots.GetAsync(instanceName, cfg, client, ct);
                        torrents = snapshot.Torrents.ToList();
                        observations[instanceName] = new { snapshot.ObservedAt, snapshot.Error, snapshot.ScanIntervalSeconds };
                        if (snapshot.ObservedAt == null) continue;
                    }
                    else torrents = await client.GetTorrentsAsync(cancellationToken: ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    continue;
                }
            }

            var monitored = MonitoredCategories(qbit, arrCategories);

            var matched = new Dictionary<string, TorrentInfo>(StringComparer.OrdinalIgnoreCase);
            var matching = new Dictionary<string, TorrentInfo>(StringComparer.OrdinalIgnoreCase);
            var byOwner = torrents.ToLookup(t => CategoryOwnershipHelper.ResolveOwningCategory(cfg, t.Category, instanceName) ?? "", StringComparer.OrdinalIgnoreCase);
            foreach (var catName in monitored.OrderBy(c => c, StringComparer.OrdinalIgnoreCase))
            {
                var inCat = byOwner[CategoryPathHelper.NormalizeCategory(catName)].ToList();
                foreach (var torrent in inCat) matched.TryAdd(torrent.Hash, torrent);
                var arrName = cfg.ArrInstances.FirstOrDefault(a => CategoryPathHelper.CategoryEquals(a.Value.Category, catName)).Key;
                var matchesCategory = CategoryMatches(query, catName, instanceName, arrName);
                var visible = !summaryOnly || matchesCategory ? inCat : inCat.Where(t => TorrentMatches(query, t)).ToList();
                if (summaryOnly && !matchesCategory && visible.Count == 0) continue;
                if (summaryOnly)
                    foreach (var torrent in visible) matching.TryAdd(torrent.Hash, torrent);
                var truncated = !summaryOnly && inCat.Count > MaxTorrentsPerCategory;
                List<object> slice = summaryOnly ? [] : inCat.Take(MaxTorrentsPerCategory).Select(SerializeTorrent).ToList();
                var seeding = visible.Count(t => t.IsSeeding);

                categories.Add(new
                {
                    category = catName,
                    instance = instanceName,
                    qbitInstance = instanceName,
                    arrName,
                    totalSize = visible.Sum(t => t.Size),
                    avgRatio = inCat.Count > 0 ? inCat.Average(t => t.Ratio) : 0.0,
                    avgSeedingTime = inCat.Count > 0 ? inCat.Average(t => (double)t.SeedingTime) : 0.0,
                    seedingConfig = CategorySeedingApiResolver.ResolveAggregate(cfg, instanceName, qbit, catName, inCat),
                    managedBy = arrCategories.Contains(catName) ? "arr" : "qbit",
                    torrentCount = visible.Count,
                    seedingCount = seeding,
                    truncated,
                    torrentsTruncated = truncated,
                    torrents = slice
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
        var entry = cfg.GetAllTorrentClients().FirstOrDefault(pair =>
            pair.Key.Equals(instance, StringComparison.OrdinalIgnoreCase));
        if (entry.Value is not { Disabled: false } config || string.IsNullOrEmpty(config.Host) || config.Host == "CHANGE_ME")
            return null;

        var monitored = MonitoredCategories(config, cfg.ArrInstances.Values.Select(arr => arr.Category));
        var categoryName = monitored.FirstOrDefault(name => CategoryPathHelper.CategoryEquals(name, category));
        if (categoryName is null) return null;

        var client = registry.GetClient(entry.Key);
        if (client is null)
        {
            await registry.EnsureAllConnectedAsync([entry], ct);
            client = registry.GetClient(entry.Key);
        }
        var snapshot = client is null
            ? snapshots.Unavailable(entry.Key, cfg)
            : await snapshots.GetAsync(entry.Key, cfg, client, ct);
        var arrName = cfg.ArrInstances.FirstOrDefault(arr =>
            CategoryPathHelper.CategoryEquals(arr.Value.Category, categoryName)).Key;
        var query = (search ?? "").Trim();
        var matchesCategory = CategoryMatches(query, categoryName, entry.Key, arrName);
        var matches = snapshot.Torrents
            .Where(torrent => CategoryPathHelper.CategoryEquals(
                CategoryOwnershipHelper.ResolveOwningCategory(cfg, torrent.Category, entry.Key), categoryName)
                && (matchesCategory || TorrentMatches(query, torrent)))
            .OrderBy(torrent => torrent.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var effectivePage = Math.Min(page, Math.Max(0, (matches.Count - 1) / pageSize));
        return new
        {
            torrents = matches.Skip(effectivePage * pageSize).Take(pageSize).Select(SerializeTorrent).ToList(),
            total = matches.Count,
            page = effectivePage,
            pageSize,
            observation = new { snapshot.ObservedAt, snapshot.Error, snapshot.ScanIntervalSeconds }
        };
    }

    private static HashSet<string> MonitoredCategories(TorrentClientInstanceConfig client, IEnumerable<string> arrCategories)
    {
        var monitored = new HashSet<string>(client.ManagedCategories, StringComparer.OrdinalIgnoreCase);
        monitored.UnionWith(arrCategories.Where(category => !string.IsNullOrWhiteSpace(category)));
        return monitored;
    }

    private static bool CategoryMatches(string query, string category, string instance, string? arrName) =>
        category.Contains(query, StringComparison.OrdinalIgnoreCase)
        || instance.Contains(query, StringComparison.OrdinalIgnoreCase)
        || arrName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private static bool TorrentMatches(string query, TorrentInfo torrent) =>
        torrent.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || torrent.Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(tag => tag.Contains(query, StringComparison.OrdinalIgnoreCase)) == true;

    private static object Summarize(string instance, ICollection<TorrentInfo> torrents) => new
    {
        instance,
        torrentCount = torrents.Count,
        totalSize = torrents.Sum(t => t.Size),
        downloading = torrents.Count(t => Activity(t) == "downloading"),
        seeding = torrents.Count(t => Activity(t) == "seeding"),
        stopped = torrents.Count(t => Activity(t) == "stopped"),
        other = torrents.Count(t => Activity(t) == "other")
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
