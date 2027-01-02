using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;

namespace Torrentarr.Core.Services;

/// <summary>
/// Service for managing torrent seeding rules and Hit &amp; Run protection.
/// Matches qBitrr's qbit_category_manager.py implementation exactly.
/// </summary>
public enum TorrentRemovalIntent
{
    SeedingLimit,
    StalledDownload,
    RejectedByAllowlist,
    RejectedByCustomFormat,
    OrdinaryRetirement,
    UnregisteredDownload,
    RedundantUnprotectedDownload,
    OrphanedCompletedQueue
}

public interface ISeedingService
{
    /// <summary>
    /// Check if a torrent meets seeding requirements and can be removed
    /// </summary>
    Task<bool> MeetsSeedingRequirementsAsync(string hash, string category, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get seeding statistics for a torrent. Returns null if the torrent is not found.
    /// </summary>
    Task<SeedingStats?> GetSeedingStatsAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if torrent is protected by Hit &amp; Run rules
    /// </summary>
    Task<bool> IsHitAndRunProtectedAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Remove completed torrents that meet seeding requirements
    /// </summary>
    Task<RemovalResult> RemoveCompletedTorrentsAsync(string category, CancellationToken cancellationToken = default);
    Task<RemovalResult> RemoveCompletedTorrentsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Update seeding tags for all completed torrents in a category.
    /// Adds torrentarr-allowed_seeding tag when requirements are met.
    /// </summary>
    /// <exception cref="AggregateException">Failures are propagated after independent client and torrent maintenance completes.</exception>
    Task UpdateSeedingTagsAsync(string category, CancellationToken cancellationToken = default);
    Task UpdateSeedingTagsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Get the highest-priority matching tracker config for a torrent.
    /// Matches qBitrr's _get_tracker_config() exactly.
    /// </summary>
    Task<TrackerConfig?> GetTrackerConfigAsync(TorrentInfo torrent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if the H&amp;R-enabled tracker reports the torrent as unregistered/dead.
    /// Matches qBitrr's _hnr_tracker_is_dead() exactly.
    /// </summary>
    Task<bool> IsTrackerDeadAsync(TorrentInfo torrent, TrackerConfig config, CancellationToken cancellationToken = default);

    /// <summary>Evaluate ordinary seeding limits without H&amp;R deletion authorization.</summary>
    Task<bool> SeedingLimitsMetAsync(TorrentInfo torrent, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Check if torrent meets removal conditions based on RemoveMode.
    /// Matches qBitrr's _should_remove_torrent() exactly.
    /// RemoveMode: -1=Never, 1=Ratio only, 2=Time only, 3=OR, 4=AND.
    /// Includes HnR: when enabled, false until real seeding_time / ratio obligations are met.
    /// </summary>
    Task<bool> ShouldRemoveTorrentAsync(TorrentInfo torrent, CancellationToken cancellationToken = default);

    /// <summary>Return ordinary finished-upload removal eligibility from already refreshed tracker evidence.</summary>
    bool? FinishedUploadLimitsMet(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers) => null;

    /// <summary>Structured tracker obligations; unavailable implementations cannot authorize activity changes.</summary>
    List<ProtectionDecision> GetProtectionDecisions(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers, bool observe = false) => [];

    /// <summary>
    /// Check if HnR obligations allow deleting this torrent.
    /// Fetches tracker metadata and checks HnR. Returns true if deletion is allowed.
    /// Matches qBitrr's _hnr_allows_delete() exactly.
    /// </summary>
    bool HnrAllowsDelete(TorrentInfo torrent, IReadOnlyList<TorrentTracker> torrentTrackers);

    Task<bool> HnrAllowsDeleteAsync(TorrentInfo torrent, string reason, CancellationToken cancellationToken = default);

    /// <summary>Require HnR, effective age/stalled grace, and seeding policy clearance for any deletion.</summary>
    Task<bool> CanDeleteTorrentAsync(TorrentInfo torrent, string reason, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    Task<RemovalDecision> EvaluateRemovalAsync(TorrentInfo torrent, TorrentRemovalIntent intent, CancellationToken ct = default)
        => Task.FromResult(new RemovalDecision([new("removal.unsupported-evidence", "This protection service does not provide removal evidence.", "Use a protection service with diagnostic decision support.")]));

    /// <summary>Fail-closed final authorization for explicitly triggered removals.</summary>
    Task<bool> CanDeleteTorrentForIntentAsync(TorrentInfo torrent, TorrentRemovalIntent intent,
        string reason, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Apply seeding limits (ratio, time, rate limits) to a torrent.
    /// Matches qBitrr's _apply_seeding_limits() exactly.
    /// </summary>
    Task ApplySeedingLimitsAsync(TorrentInfo torrent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Apply tracker actions (add/remove trackers, tags, super-seed) to a torrent.
    /// In qBitrr this runs for ALL torrents as a pre-step before the state machine.
    /// </summary>
    Task ApplyTrackerActionsForTorrentAsync(TorrentInfo torrent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Announce-based tracker priority for <c>SortTorrents</c> (qBitrr <c>_get_torrent_tracker_priority(for_queue_sort=True)</c>).
    /// </summary>
    Task<int> GetQueueSortAnnouncePriorityAsync(TorrentInfo torrent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Blended queue-sort priority: max(tag-derived, announce) per qBitrr <c>_get_torrent_queue_sort_priority</c>.
    /// </summary>
    Task<int> GetTorrentQueueSortPriorityAsync(
        TorrentInfo torrent,
        IReadOnlyDictionary<string, int> tagToPriorityMax,
        CancellationToken cancellationToken = default);
}

public class SeedingStats
{
    public string Hash { get; set; } = "";
    public double Ratio { get; set; }
    public long SeedingTimeSeconds { get; set; }
    public long UploadedBytes { get; set; }
    public long DownloadedBytes { get; set; }
    public DateTime CompletionTime { get; set; }
    public bool MeetsTimeRequirement { get; set; }
    public bool MeetsRatioRequirement { get; set; }
    public List<string> TrackerRequirements { get; set; } = new();
}

public class RemovalResult
{
    public int TorrentsChecked { get; set; }
    public int TorrentsRemoved { get; set; }
    public int TorrentsProtected { get; set; }
    public List<string> RemovedHashes { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public HashSet<string> DeferredClients { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> BusyClients { get; } = new(StringComparer.OrdinalIgnoreCase);
}
