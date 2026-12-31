using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class RemovalPolicyValidation
{
    internal sealed record Contradiction(string Client, string Category, string Tracker, string Requirement)
    {
        public string Description => $"{(Category.Length == 0 ? "client defaults" : $"category '{Category}'")}"
            + (Tracker.Length == 0 ? " without tracker override" : $" for tracker host '{Tracker}'")
            + $": {Requirement}";
    }

    internal static string? NewError(TorrentarrConfig current, TorrentarrConfig candidate)
    {
        var existing = Find(current).ToHashSet();
        var introduced = Find(candidate).FirstOrDefault(issue => !existing.Contains(issue));
        return introduced == null ? null : $"Client '{introduced.Client}', {introduced.Description}";
    }

    internal static IEnumerable<Contradiction> Find(TorrentarrConfig config)
    {
        var arrs = config.ArrInstances.Values.ToArray();
        foreach (var (id, client) in config.GetAllTorrentClients())
        {
            if (client.Disabled) continue;
            var categories = client.ManagedCategories.Concat(arrs.Select(arr => arr.Category))
                .Select(CategoryPathHelper.NormalizeCategory)
                .Concat(client.CategorySeeding.Categories.Select(category => CategoryPathHelper.SeedingOverrideCategory(category.Name)))
                .Prepend("").Distinct(StringComparer.Ordinal);
            foreach (var category in categories)
            {
                var torrent = new TorrentInfo { ClientInstanceId = id, Category = category };
                var categoryPolicy = SeedingService.ApplyCategoryOverride(client.CategorySeeding, category, client.MatchSubcategories);
                var arrPolicy = arrs.FirstOrDefault(arr => CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, torrent))?.Torrent.SeedingMode;
                if (Requirement(SeedingLimitMerge.Merge(categoryPolicy, arrPolicy, tracker: null)) is { } requirement)
                    yield return new(id, category, "", requirement);

                var vetoRules = TrackerRules.ForTorrent(config, torrent).Where(rule => rule.RemoveTorrent == -1).ToArray();
                var trackers = SeedingLimitMerge.EffectiveTrackers(config, torrent);
                foreach (var host in trackers.SelectMany(TrackerRules.Hosts).Distinct(StringComparer.Ordinal))
                {
                    // A Never Remove rule vetoes any matching tracker, regardless of its priority.
                    if (vetoRules.Any(veto => TrackerRules.Matches(veto, host))) continue;
                    var match = SeedingLimitMerge.MatchingTrackers(trackers, rule => TrackerRules.Matches(rule, host))
                        .OrderByDescending(rule => rule.Priority).First();
                    if (Requirement(SeedingLimitMerge.Merge(categoryPolicy, arrPolicy, match)) is { } trackerRequirement)
                        yield return new(id, category, host, trackerRequirement);
                }
            }
        }
    }

    private static string? Requirement(CategorySeedingConfig policy)
    {
        var ratio = double.IsFinite(policy.MaxUploadRatio) && policy.MaxUploadRatio > 0;
        var time = policy.MaxSeedingTime > 0;
        return policy.RemoveTorrent switch
        {
            1 when !ratio => "Ratio-only removal requires a finite, positive MaxUploadRatio.",
            2 when !time => "Time-only removal requires a positive MaxSeedingTime.",
            3 when !ratio && !time => "Ratio-or-time removal requires at least one positive limit (MaxUploadRatio or MaxSeedingTime).",
            4 when !ratio || !time => "Ratio-and-time removal requires both a finite, positive MaxUploadRatio and a positive MaxSeedingTime.",
            >= 1 and <= 4 when !double.IsFinite(policy.MaxUploadRatio) => "MaxUploadRatio must be finite even when its threshold is not used.",
            _ => null
        };
    }
}
