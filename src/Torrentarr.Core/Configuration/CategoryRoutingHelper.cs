using Torrentarr.Core.Models;

namespace Torrentarr.Core.Configuration;

/// <summary>
/// qBitrr <c>ArrManager.resolve_owning_category</c> and managed-object registry parity.
/// </summary>
public static class CategoryRoutingHelper
{
    public static bool MatchesArrProcessingRoute(TorrentarrConfig config, ArrInstanceConfig arr, TorrentInfo torrent)
        => MatchesArrCategoryRoute(config, arr, torrent.Category, torrent.ClientInstanceId);

    public static bool MatchesArrCategoryRoute(TorrentarrConfig config, ArrInstanceConfig arr, string? category, string clientId)
        => ResolveProcessingCategory(config, category, clientId) is { Length: > 0 } route
            && string.Equals(CategoryPathHelper.NormalizeCategory(arr.Category), route, StringComparison.Ordinal);

    /// <summary>All category keys with active torrent processing (Arr categories + qBit-only managed).</summary>
    public static HashSet<string> BuildManagedObjectKeys(TorrentarrConfig config)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in config.ArrInstances.Values)
        {
            var cat = CategoryPathHelper.NormalizeCategory(a.Category);
            if (!string.IsNullOrEmpty(cat) && !ConfigValidationHelper.IsConflictingSpecialCategory(config, cat))
                keys.Add(cat);
        }

        foreach (var cat in GetQBitOnlyManagedCategories(config))
            keys.Add(cat);

        var failed = CategoryPathHelper.SpecialCategoryTarget(config.Settings.FailedCategory);
        var recheck = CategoryPathHelper.SpecialCategoryTarget(config.Settings.RecheckCategory);
        if (!string.IsNullOrEmpty(failed) && !ConfigValidationHelper.IsConflictingSpecialCategory(config, failed)) keys.Add(failed);
        if (!string.IsNullOrEmpty(recheck) && !ConfigValidationHelper.IsConflictingSpecialCategory(config, recheck)) keys.Add(recheck);

        return keys;
    }

    /// <summary>ManagedCategories not already routed to an Arr instance category.</summary>
    public static List<string> GetQBitOnlyManagedCategories(TorrentarrConfig config)
    {
        var arrCategories = config.ArrInstances.Values
            .Select(a => CategoryPathHelper.NormalizeCategory(a.Category))
            .Where(c => !string.IsNullOrEmpty(c))
            .ToHashSet(StringComparer.Ordinal);

        var result = new List<string>();
        foreach (var (_, qbit) in config.GetAllTorrentClients())
        {
            foreach (var raw in qbit.ManagedCategories)
            {
                var norm = CategoryPathHelper.NormalizeCategory(raw);
                if (string.IsNullOrEmpty(norm) || ConfigValidationHelper.IsConflictingSpecialCategory(config, norm))
                    continue;
                if (!arrCategories.Contains(norm))
                    result.Add(norm);
            }
        }

        return result.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Find Arr section name for a processing category.</summary>
    public static string? FindArrForProcessingCategory(TorrentarrConfig config, string processingCategory)
    {
        if (ConfigValidationHelper.IsConflictingSpecialCategory(config, processingCategory)) return null;
        // A raw special category must not alias a different canonical Arr route.
        if (IsSpecialCategory(config, processingCategory) && processingCategory != CategoryPathHelper.NormalizeCategory(processingCategory)) return null;
        if (ConfigValidationHelper.IsConflictingSpecialCategory(config, CategoryPathHelper.NormalizeCategory(processingCategory))
            || HasConflictingArrRoutes(config, CategoryPathHelper.NormalizeCategory(processingCategory))) return null;
        foreach (var (name, arr) in config.ArrInstances)
        {
            if (CategoryPathHelper.CategoryEquals(arr.Category, processingCategory))
                return name;
        }
        return null;
    }

    private static bool IsSpecialCategory(TorrentarrConfig config, string category)
        => CategoryPathHelper.MatchesSpecialCategory(category, config.Settings.FailedCategory)
            || CategoryPathHelper.MatchesSpecialCategory(category, config.Settings.RecheckCategory);

    private static bool HasConflictingArrRoutes(TorrentarrConfig config, string category) =>
        config.ArrInstances.Values.Where(arr => string.Equals(CategoryPathHelper.NormalizeCategory(arr.Category),
            category, StringComparison.OrdinalIgnoreCase)).Skip(1).Any();

    public static bool QBitMatchSubcategories(TorrentarrConfig config, string qbitSection)
    {
        if (config.GetTorrentClient(qbitSection) is { } qbit)
            return qbit.MatchSubcategories;
        return false;
    }

    /// <summary>
    /// Per-Arr override when set; otherwise inherits from the qBit instance default.
    /// </summary>
    public static bool ArrMatchSubcategoriesEffective(
        TorrentarrConfig config,
        string arrSectionName,
        string qbitSection)
    {
        if (config.ArrInstances.TryGetValue(arrSectionName, out var arr)
            && arr.MatchSubcategories.HasValue)
            return arr.MatchSubcategories.Value;

        return QBitMatchSubcategories(config, qbitSection);
    }

    /// <summary>
    /// Whether prefix/subcategory matching is enabled for <paramref name="processingCategory"/>.
    /// </summary>
    public static bool PrefixMatchAllowedForRoute(
        TorrentarrConfig config,
        string processingCategory,
        string? qbitSection = null)
    {
        if (IsSpecialCategory(config, processingCategory)) return false;
        var norm = CategoryPathHelper.NormalizeCategory(processingCategory);
        if (string.IsNullOrEmpty(norm))
            return false;

        foreach (var (arrName, arr) in config.ArrInstances)
        {
            if (!CategoryPathHelper.CategoryEquals(arr.Category, norm))
                continue;
            var section = qbitSection ?? "qBit";
            return ArrMatchSubcategoriesEffective(config, arrName, section);
        }

        if (config.ArrInstances.Values.Any(a =>
                CategoryPathHelper.CategoryEquals(a.Category, norm)))
            return false;

        if (qbitSection != null)
            return QBitMatchSubcategories(config, qbitSection);

        return config.GetAllTorrentClients().Values.Any(q => q.MatchSubcategories);
    }

    /// <summary>
    /// Return the managed-object key that routes <paramref name="torrentCategory"/> (or null).
    /// </summary>
    public static string? ResolveProcessingCategory(
        TorrentarrConfig config,
        string? torrentCategory,
        string? qbitSection = null)
    {
        if (string.IsNullOrWhiteSpace(torrentCategory) || ConfigValidationHelper.IsConflictingSpecialCategory(config, torrentCategory))
            return null;

        var managed = BuildManagedObjectKeys(config);
        if (qbitSection != null)
        {
            var local = config.GetTorrentClient(qbitSection);
            managed.RemoveWhere(category => FindArrForProcessingCategory(config, category) == null
                && !IsSpecialCategory(config, category)
                && !(local?.ManagedCategories.Any(c => CategoryPathHelper.CategoryEquals(c, category)) ?? false));
        }
        if (managed.Contains(torrentCategory))
            return HasConflictingArrRoutes(config, torrentCategory) ? null : torrentCategory;

        var eligible = managed
            .Where(k => PrefixMatchAllowedForRoute(config, k, qbitSection))
            .ToList();

        if (eligible.Count == 0)
            return null;

        var match = CategoryPathHelper.MatchesObserved(torrentCategory, eligible, prefix: true);
        return match != null && managed.Contains(match) && !HasConflictingArrRoutes(config, match) ? match : null;
    }

    /// <summary>Check that a nonempty native category query returned only its exact category or descendants.</summary>
    public static bool InventoryMatchesCategoryScope(string? category, IReadOnlyList<TorrentInfo> torrents)
    {
        if (string.IsNullOrEmpty(category)) return true;
        // qBittorrent's belongsToCategory includes case-sensitive descendants; older versions
        // include descendants when native subcategories are enabled. Torrentarr resolves their processing routes separately.
        var prefix = category + CategoryPathHelper.Separator;
        return torrents.All(t => t != null && t.HasObservedCategory
            && (t.Category.Equals(category, StringComparison.Ordinal) || t.Category.StartsWith(prefix, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Gather torrents for a processing category across all qBit clients (MatchSubcategories-aware).
    /// </summary>
    public static async Task<List<TorrentInfo>> GatherTorrentsForRouteAsync(
        TorrentarrConfig config,
        string processingCategory,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<List<TorrentInfo>>>> fetchAllByInstance,
        IReadOnlyDictionary<string, Func<string, CancellationToken, Task<List<TorrentInfo>>>> fetchByCategory,
        CancellationToken ct = default)
    {
        // Special categories are processed by the Host, not by normal category gathering.
        if (IsSpecialCategory(config, processingCategory)) return [];
        var target = CategoryPathHelper.NormalizeCategory(processingCategory);
        var results = new List<TorrentInfo>();

        foreach (var (instanceName, fetchAll) in fetchAllByInstance)
        {
            if (config.GetTorrentClient(instanceName)?.Disabled == true || ResolveProcessingCategory(config, target, instanceName) != target) continue;
            var usePrefix = PrefixMatchAllowedForRoute(config, target, instanceName);
            List<TorrentInfo> torrents;
            if (usePrefix)
                torrents = await fetchAll(ct);
            else
            {
                torrents = await fetchByCategory[instanceName](target, ct);
                if (!InventoryMatchesCategoryScope(target, torrents))
                    throw new IOException("Client inventory returned entries outside the requested category.");
            }

            foreach (var t in torrents.Where(t => ResolveProcessingCategory(config, t.Category, instanceName) == target))
            {
                t.QBitInstanceName = instanceName;
                results.Add(t);
            }
        }

        return results;
    }
}
