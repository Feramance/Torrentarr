using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Duplicate record retirement policy; tracker credentials are never transferred.</summary>
internal static class DuplicateTorrentPolicy
{
    internal static bool IsRemovalCandidate(TorrentInventoryItem item)
        => DuplicateTorrentPayload.IsCompleteCandidate(item) && item.TrackersComplete
            && SeedingService.HasVerifiedNoPeerTransfers(item.Torrent);

    internal static bool IsSurvivorCandidate(TorrentInventoryItem item)
        => DuplicateTorrentPayload.IsCompleteCandidate(item) && item.TrackersComplete;

    // Null means the original announce membership cannot be preserved safely.
    // Different info hashes are different swarms, even if their bytes match:
    // never copy their announce URLs. Each record's obligations remain independent.
    internal static IReadOnlyList<string>? PublicTrackerMerge(TorrentarrConfig config,
        TorrentInventoryItem candidate, TorrentInventoryItem survivor)
    {
        if (!candidate.TrackersComplete || !survivor.TrackersComplete) return null;
        var left = candidate.Torrent;
        var right = survivor.Torrent;
        if (!left.Hash.Equals(right.Hash, StringComparison.OrdinalIgnoreCase)) return [];
        var retained = survivor.Trackers.Where(t => t.Tier >= 0).Select(t => t.Url).ToHashSet(StringComparer.Ordinal);
        var missing = candidate.Trackers.Where(t => t.Tier >= 0).Select(t => t.Url)
            .Where(url => !retained.Contains(url)).Distinct(StringComparer.Ordinal).ToArray();
        if (missing.Length == 0) return [];
        if (left.IsPrivate != false || right.IsPrivate != false
            || config.GetTorrentClient(right.ClientInstanceId) is not { Disabled: false } retainedClient
            || MaintenancePolicies.Get(retainedClient.Maintenance, MaintenanceOperation.DuplicateTorrentCleanup)?.AllowPublicDedupMerge != true)
            return null;
        var rules = TrackerRules.ForTorrent(config, right).ToArray();
        foreach (var url in missing)
            if (!CredentialFreePublicAnnounce(url) || !rules.Any(rule => rule.AddTrackerIfMissing && !rule.RemoveIfExists
                && rule.Uri == url)) return null;
        return missing;
    }

    private static bool CredentialFreePublicAnnounce(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "udp") || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        // An arbitrary announce path can itself contain a private passkey.
        // Do not infer safety from a hostname or a public-torrent flag alone.
        return uri.AbsolutePath.TrimEnd('/') is "" or "/announce" or "/announce.php";
    }

    // Only a positively verified non-removing native limit policy can retain
    // the survivor. An inherited/unknown finite native remove action is unsafe.
    internal static async Task<bool> NativeRetentionKnownAsync(
        Torrentarr.Core.Interfaces.ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var limits = await TorrentProcessor.ResolveNativeLimitsAsync(client, torrent, ct);
        if (limits == null) return false;
        bool Valid(double? value) => value.HasValue && double.IsFinite(value.Value) && (value.Value == -1 || value.Value >= 0);
        bool Agrees(double? observed, double? resolved) => !observed.HasValue || observed == resolved;
        if (!Valid(limits.Ratio) || !Valid(limits.SeedingMinutes) || !Valid(limits.InactiveMinutes)
            || !Agrees(torrent.EffectiveRatioLimit, limits.Ratio) || !Agrees(torrent.EffectiveSeedingTimeLimit, limits.SeedingMinutes)
            || !Agrees(torrent.EffectiveInactiveSeedingTimeLimit, limits.InactiveMinutes)) return false;
        return limits is { Ratio: -1, SeedingMinutes: -1, InactiveMinutes: -1 }
            || limits.Action is "Stop" or "EnableSuperSeeding";
    }
}
