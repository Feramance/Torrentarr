using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// qBitrr 5.14.2: tracker -1/unset must not wipe positive Arr SeedingMode or CategorySeeding limits.
/// Unlimited (-1) only when no source sets a positive value.
/// Merge order: CategorySeeding → Arr SeedingMode positives → tracker positives.
/// </summary>
public static class SeedingLimitMerge
{
    public static CategorySeedingConfig Merge(
        CategorySeedingConfig categorySeeding,
        SeedingModeConfig? arrSeedingMode,
        TrackerConfig? tracker)
    {
        var result = Clone(categorySeeding);
        OverlayArrSeedingMode(result, arrSeedingMode);
        OverlayTracker(result, tracker);
        if (categorySeeding.RemoveTorrent == -1 || arrSeedingMode?.RemoveTorrent == -1 || tracker?.RemoveTorrent == -1)
            result.RemoveTorrent = -1;
        return result;
    }

    internal static List<TrackerConfig> EffectiveTrackers(TorrentarrConfig config, TorrentInfo torrent)
    {
        var integration = config.ArrInstances.FirstOrDefault(pair => CategoryRoutingHelper.MatchesArrProcessingRoute(config, pair.Value, torrent));
        var overrides = integration.Value == null ? [] : TrackerRules.ForIntegration(config, integration.Key, integration.Value);
        var merged = new List<TrackerConfig>();
        foreach (var tracker in overrides.OrderByDescending(rule => rule.Priority)
                     .Concat(TrackerRules.ForClient(config, torrent.ClientInstanceId).OrderByDescending(rule => rule.Priority)))
        {
            var existing = merged.Where(rule => TrackerRules.Host(rule.Uri) == TrackerRules.Host(tracker.Uri)).ToArray();
            // A lower-scoped rule is still applicable to its own explicitly configured alternate hostname.
            if (existing.Length == 0 || tracker.Aliases.Any(alias => !existing.Any(rule => TrackerRules.Matches(rule, TrackerRules.Host(alias)))))
                merged.Add(tracker);
        }
        return merged;
    }

    internal static IEnumerable<TrackerConfig> MatchingTrackers(IEnumerable<TrackerConfig> rules,
        Func<TrackerConfig, bool> matches, bool includeUnmatched = false) => rules
        .GroupBy(rule => TrackerRules.Host(rule.Uri), StringComparer.OrdinalIgnoreCase)
        .Select(group => group.FirstOrDefault(matches) ?? (includeUnmatched ? group.First() : null))
        .OfType<TrackerConfig>();

    /// <summary>Tracker MaxETA of -1/unset keeps the Arr Torrent.MaximumETA when that is positive.</summary>
    public static int MergeMaxEta(int torrentMaximumEta, int? trackerMaxEta)
    {
        if (IsPositive(trackerMaxEta))
            return trackerMaxEta!.Value;
        if (IsPositive(torrentMaximumEta))
            return torrentMaximumEta;
        return trackerMaxEta ?? torrentMaximumEta;
    }

    public static bool IsPositive(int? value) => value.HasValue && value.Value > 0;

    public static bool IsPositive(int value) => value > 0;

    public static bool IsPositive(double? value) => value.HasValue && value.Value > 0;

    public static bool IsPositive(double value) => value > 0;

    private static CategorySeedingConfig Clone(CategorySeedingConfig src) => new()
    {
        Protection = src.Protection,
        MinimumReportedSeeders = src.MinimumReportedSeeders,
        MinimumUploadInactivitySeconds = src.MinimumUploadInactivitySeconds,
        DownloadRateLimitPerTorrent = src.DownloadRateLimitPerTorrent,
        UploadRateLimitPerTorrent = src.UploadRateLimitPerTorrent,
        MaxUploadRatio = src.MaxUploadRatio,
        MaxSeedingTime = src.MaxSeedingTime,
        RemoveTorrent = src.RemoveTorrent,
        StalledDelay = src.StalledDelay,
        IgnoreTorrentsYoungerThan = src.IgnoreTorrentsYoungerThan
    };

    private static void OverlayArrSeedingMode(CategorySeedingConfig result, SeedingModeConfig? arr)
    {
        if (arr == null) return;
        if (IsPositive(arr.MaxUploadRatio)) result.MaxUploadRatio = arr.MaxUploadRatio;
        if (IsPositive(arr.MaxSeedingTime)) result.MaxSeedingTime = arr.MaxSeedingTime;
        if (IsPositive(arr.DownloadRateLimitPerTorrent)) result.DownloadRateLimitPerTorrent = arr.DownloadRateLimitPerTorrent;
        if (IsPositive(arr.UploadRateLimitPerTorrent)) result.UploadRateLimitPerTorrent = arr.UploadRateLimitPerTorrent;
        if (IsPositive(arr.RemoveTorrent)) result.RemoveTorrent = arr.RemoveTorrent;
    }

    private static void OverlayTracker(CategorySeedingConfig result, TrackerConfig? tracker)
    {
        if (tracker == null) return;

        if (tracker.MaxUploadRatio is > 0 and var ratio)
            result.MaxUploadRatio = ratio;
        if (tracker.MaxSeedingTime is > 0 and var seedTime)
            result.MaxSeedingTime = seedTime;
        if (tracker.DownloadRateLimit is > 0 and var dl)
            result.DownloadRateLimitPerTorrent = dl;
        if (tracker.UploadRateLimit is > 0 and var ul)
            result.UploadRateLimitPerTorrent = ul;
        if (tracker.RemoveTorrent is > 0 and var remove)
            result.RemoveTorrent = remove;

    }
}
