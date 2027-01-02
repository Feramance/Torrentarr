using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NativePolicyTarget = Torrentarr.Infrastructure.Services.TorrentStateCommands.NativePolicyTarget;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Service for managing torrent seeding rules and Hit &amp; Run protection.
/// Ordinary seeding limits remain separate from conservative tracker protection.
/// </summary>
public class SeedingService : ISeedingService
{
    private const string AllowedSeedingTag = TorrentTags.AllowedSeeding;
    private const string FreeSpacePausedTag = TorrentTags.FreeSpacePaused;
    private const string IgnoredTag = TorrentInfo.ManualIgnoreTag;
    private const string HnrActiveTag = TorrentTags.HnrActive;

    private static readonly HashSet<string> DeadTrackerKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "unregistered torrent",
        "torrent not registered",
        "torrent is not registered",
        "info hash is not authorized",
        "torrent is not authorized",
        "torrent not found",
        "torrent not authorized",
        "torrent has been deleted",
        "torrent does not exist"
    };

    /// <summary>Returns true when a tracker status message indicates the torrent is unregistered/dead on that tracker.</summary>
    internal static bool TrackerMessageIndicatesDead(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;
        return DeadTrackerKeywords.Any(keyword => MatchesTrackerMessage(message, keyword));
    }

    internal static bool MatchesTrackerMessage(string message, string keyword) =>
        message.Contains(keyword, StringComparison.OrdinalIgnoreCase)
        || keyword.Equals("torrent not found", StringComparison.OrdinalIgnoreCase)
            && (message.Contains("infohash not found", StringComparison.OrdinalIgnoreCase)
                || message.Contains("info hash not found", StringComparison.OrdinalIgnoreCase));

    private readonly ILogger<SeedingService> _logger;
    private readonly TorrentarrDbContext _dbContext;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly StalledUploadTracker _stalledUploads;
    private readonly TimeProvider _clock;
    private readonly ISafeDeletionService? _safeDeletion;
    private readonly SharedFileFilterService? _sharedFilters;
    private readonly IOperationalIssueReporter? _issues;
    private readonly AsyncLocal<TrackerScan?> _trackerScan = new();

    internal readonly record struct TrackerActionScope(string Client, string Hash, string? Endpoint, long AddedOn)
    {
        internal static TrackerActionScope From(TorrentInfo torrent) => new(torrent.ClientInstanceId.ToUpperInvariant(),
            torrent.Hash.ToUpperInvariant(), torrent.EndpointBinding, torrent.AddedOn);
    }

    private sealed class TrackerScan(string instance, string client, ISet<TrackerActionScope>? failedActions)
    {
        internal ISet<TrackerActionScope>? FailedActions { get; } = failedActions;
        internal readonly List<TrackerIssueObservation> Observations = new(MaintenancePersistence.TrackerObservationBatchSize);
        internal readonly HashSet<string> PendingClients = new(StringComparer.OrdinalIgnoreCase);
        internal readonly HashSet<string> BusyClients = new(StringComparer.OrdinalIgnoreCase);
        internal string Instance { get; } = instance;
        internal string Client { get; } = client;
        internal bool Deferred { get; set; }
    }

    public SeedingService(
        ILogger<SeedingService> logger,
        TorrentarrDbContext dbContext,
        TorrentarrConfig config,
        ITorrentClientRegistry qbitManager,
        StalledUploadTracker? stalledUploads = null, TimeProvider? clock = null, ISafeDeletionService? safeDeletion = null,
        IOperationalIssueReporter? issues = null, SharedFileFilterService? sharedFilters = null)
    {
        _logger = logger;
        _dbContext = dbContext;
        _config = config;
        _qbitManager = qbitManager;
        _stalledUploads = stalledUploads ?? new StalledUploadTracker();
        _clock = clock ?? TimeProvider.System;
        _safeDeletion = safeDeletion;
        _sharedFilters = sharedFilters;
        _issues = issues;
    }

    public Task<IReadOnlySet<string>> CollectTrackerObservationsAsync(string instance, string client, Func<Task> scan, CancellationToken ct)
        => CollectTrackerObservationsAsync(instance, client, scan, ct, null);

    internal async Task<IReadOnlySet<string>> CollectTrackerObservationsAsync(string instance, string client, Func<Task> scan, CancellationToken ct,
        ISet<TrackerActionScope>? failedActions)
    {
        var previous = _trackerScan.Value;
        var current = new TrackerScan(instance, client, failedActions);
        _trackerScan.Value = current;
        try
        {
            await scan();
            await FlushTrackerObservationsAsync(current, ct);
            return current.BusyClients;
        }
        finally { _trackerScan.Value = previous; }
    }

    private async Task FlushTrackerObservationsAsync(TrackerScan scan, CancellationToken ct)
    {
        if (scan.Observations.Count == 0) return;
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
        {
            scan.Observations.Clear();
            scan.PendingClients.Clear();
            scan.Deferred = true;
            return;
        }
        try
        {
            await MaintenancePersistence.UpdateTrackerIssuesAsync(_dbContext, scan.Observations, ct, _logger, _issues,
                scan.Instance, scan.Client);
        }
        catch (SqliteWriteBusyException)
        {
            // The next scan supplies fresh evidence. Avoid repeating a full busy budget for every torrent in this scan.
            scan.BusyClients.UnionWith(scan.PendingClients);
            scan.Deferred = true;
        }
        finally { scan.Observations.Clear(); scan.PendingClients.Clear(); }
    }

    /// <summary>Returns the seeding config for the owning qBit instance with category overrides applied.</summary>
    private CategorySeedingConfig GetSeedingConfig(TorrentInfo torrent)
    {
        var qbit = _config.GetTorrentClient(torrent.QBitInstanceName);
        var baseConfig = qbit?.CategorySeeding ?? new CategorySeedingConfig();
        return ApplyCategoryOverride(baseConfig, torrent.Category, qbit?.MatchSubcategories ?? false);
    }

    public static CategorySeedingConfig ApplyCategoryOverride(
        CategorySeedingConfig baseConfig,
        string? category,
        bool matchSubcategories)
    {
        var categoryOverride = CategoryPathHelper.FindSeedingOverride(baseConfig, category, matchSubcategories);
        if (categoryOverride == null)
            return baseConfig;

        return new CategorySeedingConfig
        {
            MinimumReportedSeeders = categoryOverride.MinimumReportedSeeders ?? baseConfig.MinimumReportedSeeders,
            MinimumUploadInactivitySeconds = categoryOverride.MinimumUploadInactivitySeconds ?? baseConfig.MinimumUploadInactivitySeconds,
            DownloadRateLimitPerTorrent = categoryOverride.DownloadRateLimitPerTorrent ?? baseConfig.DownloadRateLimitPerTorrent,
            UploadRateLimitPerTorrent = categoryOverride.UploadRateLimitPerTorrent ?? baseConfig.UploadRateLimitPerTorrent,
            MaxUploadRatio = categoryOverride.MaxUploadRatio ?? baseConfig.MaxUploadRatio,
            MaxSeedingTime = categoryOverride.MaxSeedingTime ?? baseConfig.MaxSeedingTime,
            RemoveTorrent = baseConfig.RemoveTorrent == -1 ? -1 : categoryOverride.RemoveTorrent ?? baseConfig.RemoveTorrent,
            StalledDelay = categoryOverride.StalledDelay ?? baseConfig.StalledDelay,
            IgnoreTorrentsYoungerThan = categoryOverride.IgnoreTorrentsYoungerThan ?? baseConfig.IgnoreTorrentsYoungerThan,
            Protection = ProtectionOverrideConfig.Merge(baseConfig.Protection, categoryOverride.Protection),
            Categories = baseConfig.Categories
        };
    }

    /// <summary>
    /// §3.3: Returns the merged tracker list: qBit-level as base, Arr-level overrides on host collision.
    /// Matches qBitrr's _merge_trackers() — Arr-level wins when both define the same host.
    /// </summary>
    private List<TrackerConfig> GetTrackerList(TorrentInfo torrent)
        => SeedingLimitMerge.EffectiveTrackers(_config, torrent);

    /// <summary>Returns the connected client for whichever qBit instance the torrent belongs to.</summary>
    private ITorrentClient? GetClient(TorrentInfo torrent)
        => _qbitManager.GetClient(torrent.QBitInstanceName);

    public Task<bool> MeetsSeedingRequirementsAsync(string hash, string category, CancellationToken cancellationToken = default)
        => MeetsSeedingRequirementsAsync(hash, category, null, cancellationToken);

    private async Task<bool> MeetsSeedingRequirementsAsync(string hash, string category, string? instanceId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Checking seeding requirements for hash {Hash} in category {Category}", hash, category);

        var stats = await GetSeedingStatsAsync(hash, instanceId, cancellationToken);

        if (stats == null)
        {
            _logger.LogInformation("No seeding stats found for {Hash} - returning false", hash);
            return false;
        }

        _logger.LogInformation("Seeding stats for {Hash}: Ratio={Ratio}, SeedingTime={Time}s, MeetsTime={MeetsTime}, MeetsRatio={MeetsRatio}",
            hash, stats.Ratio, stats.SeedingTimeSeconds, stats.MeetsTimeRequirement, stats.MeetsRatioRequirement);

        // This optional ordinary minimum is separate from the effective qBittorrent category
        // overrides and tracker-specific H&R rules.
        var categoryConfig = _config.Settings.CategorySeedingRules?.FirstOrDefault(r => r.Category == category);
        _logger.LogInformation("Optional category seeding minimum for {Category}: {Status} (qBit/category and tracker policies are evaluated independently)",
            category, categoryConfig != null ? "configured" : "not configured");

        if (categoryConfig != null)
        {
            if (categoryConfig.MinimumSeedingTime > 0)
            {
                var seedingTime = TimeSpan.FromSeconds(stats.SeedingTimeSeconds);
                var requiredTime = TimeSpan.FromMinutes(categoryConfig.MinimumSeedingTime);

                _logger.LogInformation("Checking minimum seeding time: {Current} vs required {Required}", seedingTime, requiredTime);

                if (seedingTime < requiredTime)
                {
                    _logger.LogInformation("Torrent {Hash} has not met minimum seeding time ({Current} < {Required})",
                        hash, seedingTime, requiredTime);
                    return false;
                }
            }

            if (categoryConfig.MinimumRatio > 0 && stats.Ratio < categoryConfig.MinimumRatio)
            {
                _logger.LogInformation("Torrent {Hash} has not met minimum ratio ({Current} < {Required})",
                    hash, stats.Ratio, categoryConfig.MinimumRatio);
                return false;
            }
        }

        foreach (var trackerReq in stats.TrackerRequirements)
        {
            _logger.LogInformation("Tracker requirement for {Hash}: {Requirement}", hash, trackerReq);
        }

        var result = stats.MeetsTimeRequirement && stats.MeetsRatioRequirement;
        _logger.LogInformation("Seeding requirements result for {Hash}: {Result}", hash, result);

        return result;
    }

    public Task<SeedingStats?> GetSeedingStatsAsync(string hash, CancellationToken cancellationToken = default)
        => GetSeedingStatsAsync(hash, null, cancellationToken);

    private async Task<SeedingStats?> GetSeedingStatsAsync(string hash, string? instanceId, CancellationToken cancellationToken)
    {
        var torrent = await TorrentClientLookup.FindAsync(_qbitManager, hash, instanceId, _logger, cancellationToken);

        if (torrent == null)
        {
            return null;
        }

        if (GetClient(torrent) is { } propertiesClient)
        {
            try { await TrackerObservation.RefreshPropertiesAsync(propertiesClient, torrent, cancellationToken, readSeedingTime: true); }
            catch (NativeTorrentAbsentException) { return null; }
        }
        IReadOnlyList<TorrentTracker> announces = [];
        if (_config.Settings.TrackerRules is { Count: > 0 })
        {
            var client = GetClient(torrent) ?? throw new InvalidOperationException("Tracker evidence is unavailable.");
            try { announces = await TrackerObservation.ReadAsync(client, torrent, cancellationToken); }
            catch (NativeTorrentAbsentException) { return null; }
        }
        return GetSeedingStats(torrent, announces);
    }

    private SeedingStats GetSeedingStats(TorrentInfo torrent, IReadOnlyList<TorrentTracker> announces)
    {
        announces = TrackerRecovery.WithoutLostRegistrations(announces);
        var stats = new SeedingStats
        {
            Hash = torrent.Hash,
            Ratio = torrent.Ratio,
            SeedingTimeSeconds = torrent.SeedingTime,
            UploadedBytes = torrent.Uploaded,
            DownloadedBytes = torrent.Downloaded,
            CompletionTime = TrackerProtectionEvaluator.HasObservedCompletion(torrent, _clock.GetUtcNow())
                ? DateTimeOffset.FromUnixTimeSeconds(torrent.CompletionOn).UtcDateTime : DateTime.MinValue
        };

        var categoryConfig = _config.Settings.CategorySeedingRules?.FirstOrDefault(r => r.Category == torrent.Category);

        if (categoryConfig != null)
        {
            stats.MeetsTimeRequirement = categoryConfig.MinimumSeedingTime == 0 ||
                stats.SeedingTimeSeconds >= categoryConfig.MinimumSeedingTime * 60;

            stats.MeetsRatioRequirement = categoryConfig.MinimumRatio == 0 ||
                stats.Ratio >= categoryConfig.MinimumRatio;
        }
        else
        {
            stats.MeetsTimeRequirement = true;
            stats.MeetsRatioRequirement = true;
        }

        var trackerConfigs = _config.Settings.TrackerRules?.Where(rule => announces.Any(t => t.Tier >= 0
            && TrackerHostMatches(ExtractTrackerHost(t.Url), ExtractTrackerHost(rule.TrackerUrl))));
        if (trackerConfigs != null)
        {
            foreach (var tracker in trackerConfigs)
            {
                var meetsTrackerTime = tracker.MinimumSeedingTime == 0 ||
                    stats.SeedingTimeSeconds >= tracker.MinimumSeedingTime * 60;

                var meetsTrackerRatio = tracker.MinimumRatio == 0 ||
                    stats.Ratio >= tracker.MinimumRatio;

                if (!meetsTrackerTime)
                    stats.MeetsTimeRequirement = false;
                if (!meetsTrackerRatio)
                    stats.MeetsRatioRequirement = false;

                stats.TrackerRequirements.Add(
                    $"{TrackerLogHost(tracker.TrackerUrl)}: Ratio {tracker.MinimumRatio}, Time {tracker.MinimumSeedingTime}min");
            }
        }

        return stats;
    }

    public async Task<bool> IsHitAndRunProtectedAsync(string hash, CancellationToken cancellationToken = default)
    {
        try
        {
            var torrent = await TorrentClientLookup.FindAsync(_qbitManager, hash, null, _logger, cancellationToken);

            if (torrent == null)
            {
                return true;
            }

            return !await HnrAllowsDeleteAsync(torrent, "seeding interruption", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            _logger.LogError(ex, "Error checking H&R protection for torrent {Hash}", hash);
            return true;
        }
    }

    private async Task<List<TorrentInfo>> ReadInventoryAsync(string clientId, ITorrentClient client, string? category, CancellationToken ct, bool authoritative = true)
    {
        try { return await AutomationInventoryObservation.ReadAsync(_dbContext, _config, clientId, client, category, _clock, ct, _logger, _issues, authoritative); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _stalledUploads.ForgetDisconnected(clientId);
            throw;
        }
    }

    private Task<TorrentInfo?> ReadMutationTargetAsync(ITorrentClient client, TorrentInfo expected, CancellationToken ct,
        bool exactRemovalCandidate = false)
        => ReadMutationTargetAsync(_config, _qbitManager, client, expected, ct, exactRemovalCandidate);

    public static async Task<TorrentInfo?> ReadMutationTargetAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo expected, CancellationToken ct, bool exactRemovalCandidate = false)
    {
        bool Current() => config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && config.GetTorrentClient(expected.ClientInstanceId) is { Disabled: false }
            && ReferenceEquals(registry.GetClient(expected.ClientInstanceId), client);
        if (!Current() || expected.AddedOn <= 0 || expected.IsAutomationExcluded()) return null;

        var current = await client.GetTorrentAsync(expected.Hash, ct);
        if (!Current() || current == null || current.IsAutomationExcluded()
            || !current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
            || current.EndpointBinding != expected.EndpointBinding || current.AddedOn != expected.AddedOn
            || current.EndpointBinding != null && (!current.HasObservedCategory || client.Capabilities.Tags && !current.HasObservedTags)
            || current.Category != expected.Category || current.SavePath != expected.SavePath
            || current.ContentPath != expected.ContentPath
            || exactRemovalCandidate && !SameRemovalCandidate(expected, current)) return null;
        current.ClientInstanceId = expected.ClientInstanceId;
        return current;
    }

    internal static async Task<TorrentInfo?> ReadHnrAuthorizedTargetAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo current, Func<TorrentInfo, CancellationToken, Task<bool>> authorizeProtection, CancellationToken ct)
    {
        var ratio = current.Ratio;
        var seedTime = current.SeedingTime;
        if (!await authorizeProtection(current, ct)) return null;
        ratio = Math.Max(ratio, current.Ratio);
        seedTime = Math.Max(seedTime, current.SeedingTime);
        if (!double.IsFinite(ratio) || ratio < 0 || seedTime < 0) return null;
        var latest = await ReadMutationTargetAsync(config, registry, client, current, ct, exactRemovalCandidate: true);
        if (latest == null) return null;
        if (latest.SeedingTime < 0)
        {
            await TrackerObservation.RefreshPropertiesAsync(client, latest, ct, readSeedingTime: true);
            if (latest.SeedingTime < seedTime) return null;
            var final = await ReadMutationTargetAsync(config, registry, client, current, ct, exactRemovalCandidate: true);
            if (final == null) return null;
            // The older client omitted list seeding time; this exact-incarnation native properties read supplies it.
            if (final.SeedingTime < 0) final.SeedingTime = latest.SeedingTime;
            latest = final;
        }
        if (!double.IsFinite(latest.Ratio) || latest.Ratio < ratio || latest.SeedingTime < seedTime
            || latest.CompletionOn != current.CompletionOn || latest.ObservedAmountLeft != current.ObservedAmountLeft
            || latest.ObservedDownloaded != current.ObservedDownloaded
            || current.ObservedUploaded.HasValue && (!latest.ObservedUploaded.HasValue || latest.ObservedUploaded < current.ObservedUploaded)
            || latest.Tags != current.Tags || latest.AutoManaged != current.AutoManaged
            || latest.Tracker != current.Tracker || latest.SuperSeeding != current.SuperSeeding
            || current.HasObservedSuperSeeding && !latest.HasObservedSuperSeeding
            || current.ReportedHasMetadata.HasValue && latest.ReportedHasMetadata != current.ReportedHasMetadata
            || latest.IsPrivate.HasValue && latest.IsPrivate != current.IsPrivate) return null;
        return latest;
    }

    private async Task<List<TorrentTracker>> ReadTrackerEvidenceAsync(ITorrentClient client, TorrentInfo torrent,
        CancellationToken ct, bool readPrivacy = false)
    {
        try { return await TrackerObservation.ReadAsync(client, torrent, ct, readPrivacy); }
        catch
        {
            _stalledUploads.Evict(torrent.ClientInstanceId, torrent.Hash);
            throw;
        }
    }

    /// <summary>
    /// Get the highest-priority matching tracker config for a torrent.
    /// Matches qBitrr's _get_tracker_config() exactly.
    /// Supports subdomain/apex matching (e.g., announce.tracker.example matches tracker.example config).
    /// </summary>
    public async Task<TrackerConfig?> GetTrackerConfigAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        var trackers = GetTrackerList(torrent);
        if (!trackers.Any()) return null;

        var client = GetClient(torrent);
        if (client == null)
        {
            if (QueueReceiptEndpointScope.Known(torrent.EndpointBinding)) throw new RetiredTorrentClientException();
            throw new IOException("Tracker policy cannot be verified without a connected client.");
        }
        if (client is RegisteredTorrentClient registered && registered.EndpointBinding != torrent.EndpointBinding)
        {
            if (QueueReceiptEndpointScope.Known(torrent.EndpointBinding)) throw new RetiredTorrentClientException();
            throw new ConfigurationBusyException("Tracker policy endpoint binding is unverified.");
        }
        var torrentTrackers = await ReadTrackerEvidenceAsync(client, torrent, cancellationToken);
        if (!ReferenceEquals(GetClient(torrent), client)) throw new RetiredTorrentClientException();
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            throw new ConfigurationBusyException("Configuration changed during tracker policy inspection.");
        return SelectTrackerConfig(trackers, torrentTrackers);
    }

    private static TrackerConfig? SelectTrackerConfig(IEnumerable<TrackerConfig> trackers, IReadOnlyList<TorrentTracker> torrentTrackers)
    {
        var torrentHosts = TrackerRecovery.WithoutLostRegistrations(torrentTrackers)
            .Where(t => t.Tier >= 0 && !string.IsNullOrEmpty(t.Url))
            .Select(t => ExtractTrackerHost(t.Url))
            .Where(h => !string.IsNullOrEmpty(h))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return SeedingLimitMerge.MatchingTrackers(trackers, rule => torrentHosts.Any(host => TrackerRules.Matches(rule, host)))
            .OrderByDescending(rule => rule.Priority).FirstOrDefault();
    }

    public static bool MatchesTracker(TrackerConfig rule, IReadOnlyList<TorrentTracker> trackers) =>
        trackers.Any(t => t.Tier >= 0 && TrackerRules.Matches(rule, ExtractTrackerHost(t.Url)));

    internal static bool TrackerHostMatches(string host, string configuredHost) =>
        TrackerRules.HostMatches(host, configuredHost);

    public bool HnrAllowsDelete(TorrentInfo torrent, IReadOnlyList<TorrentTracker> torrentTrackers)
    {
        if (!_config.IsOperationCurrent() || !double.IsFinite(torrent.Progress)
            || torrent.Progress is < 0 or > 1 || !double.IsFinite(torrent.Ratio) || torrent.Ratio < 0 || torrent.SeedingTime < 0)
            return false;
        return GetProtectionDecisions(torrent, torrentTrackers).All(d => d.State == "eligible");
    }

    // Terminal native registration evidence does not depend on accounting receipts. Keep the same healthy-alias exclusion as the full evaluation.
    internal List<ProtectionDecision> IncompleteRegistrationRisks(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers)
    {
        var allTrackers = trackers.Where(t => t.Tier >= 0).ToArray();
        var lostHosts = TrackerRecovery.LostRegistrationHosts(allTrackers);
        if (lostHosts.Count == 0) return [];
        return LostRegistrationDecisions(torrent, allTrackers, TrackerRecovery.WithoutLostRegistrations(allTrackers),
            lostHosts, TrackerRules.ForTorrent(_config, torrent).ToList(), incomplete: true);
    }

    private static List<ProtectionDecision> LostRegistrationDecisions(TorrentInfo torrent, IReadOnlyList<TorrentTracker> allTrackers,
        IReadOnlyList<TorrentTracker> torrentTrackers, HashSet<string> lostHosts, IReadOnlyList<TrackerConfig> obligations, bool incomplete = false)
    {
        return lostHosts.Where(host => !obligations.Any(rule => rule.Aliases.Count > 0
            && TrackerRules.Matches(rule, host) && torrentTrackers.Any(t => TrackerRules.Matches(rule, ExtractTrackerHost(t.Url))
                && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg)))).Select(host =>
        {
            var response = allTrackers.First(t => ExtractTrackerHost(t.Url) == host);
            return new ProtectionDecision
            {
                ClientInstanceId = torrent.ClientInstanceId,
                TorrentHash = torrent.Hash,
                TorrentName = torrent.Name,
                Tracker = host,
                TrackerStatus = response.Status,
                TrackerMessage = DiagnosticText.Safe(response.Msg),
                TrackerRegistrationRejected = true,
                State = incomplete ? "unknown" : "eligible",
                UnknownReason = incomplete ? "invalid-protection-evidence" : null,
                TrackerReviewRequired = incomplete,
                Reason = incomplete ? "The tracker reports that the torrent registration no longer exists, but protection accounting did not complete. Preserve the torrent until fresh evidence is verified."
                    : "The tracker reports that the torrent registration no longer exists. Its protection and seeding overrides do not apply."
            };
        }).ToList();
    }

    public List<ProtectionDecision> GetProtectionDecisions(TorrentInfo torrent, IReadOnlyList<TorrentTracker> torrentTrackers, bool observe = false)
    {
        // Negative tiers are qBittorrent's synthetic DHT/PeX/LSD entries, not tracker obligations.
        torrentTrackers = torrentTrackers.Where(t => t.Tier >= 0).ToList();
        var allTrackers = torrentTrackers;
        var lostHosts = TrackerRecovery.LostRegistrationHosts(allTrackers);
        torrentTrackers = TrackerRecovery.WithoutLostRegistrations(allTrackers);
        var obligations = TrackerRules.ForTorrent(_config, torrent).ToList();
        var decisions = LostRegistrationDecisions(torrent, allTrackers, torrentTrackers, lostHosts, obligations);
        if (HasAmbiguousCategoryProtection(torrent))
            decisions.Add(new ProtectionDecision
            {
                ClientInstanceId = torrent.ClientInstanceId,
                TorrentHash = torrent.Hash,
                TorrentName = torrent.Name,
                State = "unknown",
                UnknownReason = "invalid-protection-evidence",
                Reason = "The native category has an ambiguous configured seeding protection override. Verify its exact category spelling before allowing removal.",
                NativeStopLimitRisk = !NativeLimitsUnlimited(torrent)
            });
        if (!observe && lostHosts.Count > 0 && torrentTrackers.Count == 0) return decisions;
        // All configured obligations apply, including different policies for the same tracker.
        var matched = obligations.Where(cfg => MatchesTracker(cfg, torrentTrackers)).ToList();
        var waived = obligations.Where(cfg => !matched.Contains(cfg) && MatchesTracker(cfg, allTrackers)).ToList();
        var now = _clock.GetUtcNow();
        // Urgent inspections run each minute and a large inventory can consume a 55-second sweep.
        var maximumGap = TimeSpan.FromSeconds(Math.Max(180, 2 * (_config.GetTorrentClient(torrent.ClientInstanceId)?.TorrentScanIntervalSeconds ?? 30)));
        var peakKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "protection-progress");
        // Retain the native progress watermark for private torrents even before a
        // tracker-specific rule exists; later policy changes must not erase prior progress.
        var tracksProgress = torrent.IsPrivate == true || matched.Concat(waived).Any(rule => rule.Protection != null) || GetSeedingConfig(torrent).Protection != null;
        var peak = tracksProgress ? MaintenancePersistence.Read<ProtectionObservation>(_dbContext, peakKey) : new();
        if (tracksProgress && peak.AddedOn != torrent.AddedOn)
        {
            peak = new ProtectionObservation { AddedOn = torrent.AddedOn };
            // Preserve threshold evidence from old policies without importing their seeding credit.
            var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "protection:");
            var historical = _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix))
                .Select(row => row.Data).ToList();
            foreach (var json in historical)
            {
                var previous = Newtonsoft.Json.JsonConvert.DeserializeObject<ProtectionObservation>(json)
                    ?? throw new InvalidDataException("Invalid historical protection evidence.");
                if (previous.AddedOn != torrent.AddedOn) continue;
                if (!double.IsFinite(previous.MaximumDownloadPercent) || previous.MaximumDownloadPercent is < 0 or > 100)
                    throw new InvalidDataException("Invalid historical download threshold evidence.");
                peak.MaximumDownloadPercent = Math.Max(peak.MaximumDownloadPercent,
                    previous.CompletionOn > 0 ? 100 : previous.MaximumDownloadPercent);
                peak.EverSeeded |= previous.EverSeeded || previous.CompletionOn > 0;
                peak.EverSeededOrTransferred |= previous.EverSeededOrTransferred || peak.EverSeeded;
                peak.InvalidHistoricalEvidence |= previous.InvalidHistoricalEvidence;
            }
            peak.AddedOn = torrent.AddedOn;
        }
        var progress = TrackerProtectionEvaluator.HasObservedCompletion(torrent, now) ? 1
            : Math.Max(ObservedNativeProgress(torrent), peak.AddedOn == torrent.AddedOn ? peak.MaximumDownloadPercent / 100 : 0);
        if (tracksProgress && double.IsFinite(progress) && progress is >= 0 and <= 1)
        {
            var seeded = peak.EverSeeded || torrent.SeedingTime > 0 || TrackerProtectionEvaluator.HasObservedCompletion(torrent, now);
            var active = peak.EverSeededOrTransferred || seeded || torrent.Ratio > 0;
            var changed = peak.LastObserved == null || peak.EndpointBinding != torrent.EndpointBinding
                || progress * 100 > peak.MaximumDownloadPercent || seeded != peak.EverSeeded || active != peak.EverSeededOrTransferred;
            peak.MaximumDownloadPercent = Math.Max(peak.MaximumDownloadPercent, progress * 100);
            peak.EverSeeded = seeded;
            peak.EverSeededOrTransferred = active;
            if (observe && changed)
            {
                peak.EndpointBinding = torrent.EndpointBinding;
                peak.LastObserved = now;
                MaintenancePersistence.Write(_dbContext, peakKey, peak);
            }
        }
        ProtectionDecision Decide(TrackerProtectionConfig policy, string host, bool healthy, TrackerConfig? rule = null)
        {
            // The fingerprint scopes independent tracker accounting grace, not native seed time.
            var policyFingerprint = "protection-v3:" + Newtonsoft.Json.JsonConvert.SerializeObject(policy);
            if (torrent.EndpointBinding is { } endpoint)
            {
                var announces = allTrackers.Where(t => host.Length == 0 || (rule == null ? TrackerHostMatches(ExtractTrackerHost(t.Url), host) : TrackerRules.Matches(rule, ExtractTrackerHost(t.Url))))
                    .Select(t => t.Url).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                // Do not store raw announce URLs or carry healthy grace across account/endpoint changes.
                healthy &= announces.Length > 0 && announces.All(url => Uri.TryCreate(url, UriKind.Absolute, out var address)
                    && !string.IsNullOrEmpty(address.Host));
                policyFingerprint += ":endpoint:" + endpoint + ":announce:"
                    + TagAssignmentCommands.Scope(Newtonsoft.Json.JsonConvert.SerializeObject(announces));
            }
            var key = ObservationKey(torrent, host, policyFingerprint);
            using var transaction = observe ? _dbContext.Database.BeginTransaction() : null;
            var observation = MaintenancePersistence.Read<ProtectionObservation>(_dbContext, key);
            if (observation.AddedOn != torrent.AddedOn)
                observation = new ProtectionObservation { AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding };
            if (peak.AddedOn == torrent.AddedOn)
            {
                observation.MaximumDownloadPercent = Math.Max(observation.MaximumDownloadPercent, peak.MaximumDownloadPercent);
                observation.EverSeeded |= peak.EverSeeded;
                observation.EverSeededOrTransferred |= peak.EverSeededOrTransferred;
                observation.InvalidHistoricalEvidence |= peak.InvalidHistoricalEvidence;
            }
            if (observe)
            {
                TrackerProtectionEvaluator.Observe(observation, torrent, healthy, now, maximumGap);
                observation.PolicyFingerprint = policyFingerprint;
                var checking = TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, now, healthy, checkingRequirements: true, maximumDownloadPercent: peak.MaximumDownloadPercent);
                observation.EligibleSince = checking.State == "eligible" && healthy ? observation.EligibleSince ?? now : null;
                MaintenancePersistence.Write(_dbContext, key, observation);
                transaction!.Commit();
            }
            return TrackerProtectionEvaluator.Evaluate(torrent, policy, observation, now, healthy, maximumGap, maximumDownloadPercent: peak.MaximumDownloadPercent);
        }
        var categoryPolicy = GetSeedingConfig(torrent).Protection;
        if (observe)
        {
            // A rejected registration breaks accounting continuity if it is later restored.
            foreach (var cfg in waived)
                if (ProtectionOverrideConfig.Merge(categoryPolicy, cfg.Protection)?.Resolve() is { } policy)
                    Decide(policy, ExtractTrackerHost(cfg.Uri), false, cfg);
            if (torrentTrackers.Count == 0 && lostHosts.Count > 0 && torrent.IsPrivate == false && categoryPolicy != null && waived.Count == 0)
                Decide(categoryPolicy.Resolve(), "", false);
        }
        foreach (var cfg in matched)
        {
            var host = ExtractTrackerHost(cfg.Uri);
            var healthy = torrentTrackers.Any(t => TrackerRules.Matches(cfg, ExtractTrackerHost(t.Url))
                && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg));
            var policy = ProtectionOverrideConfig.Merge(categoryPolicy, cfg.Protection)?.Resolve();
            var decision = policy == null ? new ProtectionDecision
            {
                State = "eligible",
                Reason = "Configured tracker has no active clearance requirements.",
                HnrObligationTriggered = false
            } : Decide(policy, host, healthy, cfg);
            var response = torrentTrackers.Where(t => TrackerRules.Matches(cfg, ExtractTrackerHost(t.Url)))
                .OrderByDescending(t => TorrentTracker.IsFailureStatus(t.Status)).FirstOrDefault();
            decision.TrackerStatus = healthy ? 2 : response?.Status;
            decision.TrackerMessage = healthy ? null : DiagnosticText.Safe(response?.Msg);
            decision.ClientInstanceId = torrent.ClientInstanceId;
            decision.TorrentHash = torrent.Hash; decision.TorrentName = torrent.Name; decision.Tracker = TrackerLogHost(cfg.Uri);
            decisions.Add(decision);
        }
        var unmatchedHosts = torrentTrackers.Select(t => ExtractTrackerHost(t.Url)).Distinct()
            .Where(host => !matched.Any(c => TrackerRules.Matches(c, host))).ToArray();
        if ((torrentTrackers.Count > 0 || lostHosts.Count == 0)
            && (matched.Count == 0 || torrent.IsPrivate != false && unmatchedHosts.Length > 0))
        {
            var knownPublic = torrent.IsPrivate == false;
            var healthy = torrentTrackers.Any(t => t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg));
            var unidentified = !unmatchedHosts.Any(host => host.Length > 0);
            var decision = knownPublic && categoryPolicy != null ? Decide(categoryPolicy.Resolve(), "", healthy) : new ProtectionDecision
            {
                State = knownPublic ? "eligible" : "unknown",
                HnrObligationTriggered = knownPublic ? false : null,
                UnknownReason = knownPublic ? null : unidentified ? "no-tracker-reported" : "no-matching-tracker-rule",
                Reason = knownPublic ? "Public torrent without configured HnR obligations."
                    : unidentified ? "The torrent client returned no identifiable tracker hostname for this decision."
                    : "No configured tracker rule applies to the listed hostname and this torrent."
            };
            decision.Tracker = string.Join(", ", unmatchedHosts.Where(host => host.Length > 0));
            decision.ClientInstanceId = torrent.ClientInstanceId;
            decision.TorrentHash = torrent.Hash; decision.TorrentName = torrent.Name;
            decisions.Add(decision);
        }
        foreach (var decision in decisions.Where(d => d.State != "eligible"))
        {
            decision.NativeStopLimitRisk = !NativeLimitsUnlimited(torrent);
            if (decision.NativeStopLimitRisk) decision.Reason += " Native stop limits may interrupt seeding; changes require verification.";
        }
        foreach (var decision in decisions)
            _logger.LogTrace("Tracker protection decision for {Hash}: tracker={Tracker}; state={State}; deadline={Deadline:O}; risk={Risk}; nativeStopRisk={NativeStopRisk}; reason={Reason}",
                torrent.Hash, decision.Tracker, decision.State, decision.Deadline, decision.DeadlineRisk, decision.NativeStopLimitRisk, decision.Reason);
        return decisions;
    }

    private static string TrackerDigest(string url) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)));

    private static NativePolicyTarget TrackerPolicyTarget(IEnumerable<string> urls)
        => new(urls.Select(TrackerDigest).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());

    private async Task<bool> NativePolicyObservedAsync(ITorrentClient client, TorrentInfo expected,
        string kind, NativePolicyTarget target, CancellationToken ct)
    {
        var current = await ReadMutationTargetAsync(client, expected, ct);
        if (current == null) return false;
        if (kind is TorrentStateCommands.NativeTrackerAdd or TorrentStateCommands.NativeTrackerRemove)
        {
            if (target.TrackerDigests is not { Length: > 0 } hashes) return false;
            var trackers = await client.GetTorrentTrackersAsync(current.Hash, ct);
            if (trackers == null || trackers.Any(tracker => tracker == null || tracker.Tier >= 0 && string.IsNullOrEmpty(tracker.Url))) return false;
            var actual = trackers.Where(tracker => tracker.Tier >= 0).Select(tracker => TrackerDigest(tracker.Url)).ToHashSet(StringComparer.Ordinal);
            return await ReadMutationTargetAsync(client, current, ct) != null
                && (kind == TorrentStateCommands.NativeTrackerAdd ? hashes.All(actual.Contains) : hashes.All(hash => !actual.Contains(hash)));
        }
        if (kind == TorrentStateCommands.NativeSuperSeed)
            return target.SuperSeeding.HasValue && current.HasObservedSuperSeeding && current.SuperSeeding == target.SuperSeeding.Value;
        return kind == TorrentStateCommands.NativeShareLimit && target.Ratio.HasValue && target.SeedingMinutes.HasValue
            && current.ReportedRatioLimit == target.Ratio && current.ReportedSeedingTimeLimit == target.SeedingMinutes
            && (!target.InactiveMinutes.HasValue || current.InactiveSeedingTimeLimit == target.InactiveMinutes);
    }

    internal async Task ReconcileNativePolicyAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var pending = TorrentStateCommands.PendingNativePolicyCommand(_dbContext, torrent);
        if (TorrentStateCommands.IsUnreadableNativePolicy(pending))
        {
            if (_issues != null && !ct.IsCancellationRequested && _config.IsOperationCurrent())
            {
                try { await _issues.ReportAsync(TorrentStateCommands.NativePolicyUnreadableIssue(torrent), ct); }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                { _logger.LogDebug("Native policy evidence issue could not be published ({ErrorType}); the durable hold remains active.", ex.GetType().Name); }
            }
            return;
        }
        var observed = DateTime.UtcNow.Ticks;
        if (pending == null || !TorrentStateCommands.IsNativePolicyKind(pending.Kind)) return;
        try
        {
            // An older native observation or an active dispatch is not outcome
            // evidence. It still needs an actionable warning when overdue.
            if (pending.AddedOn > torrent.AddedOn || pending.EndpointBinding != torrent.EndpointBinding
                || !TorrentStateCommands.CanObserveOutcome(pending, observed) || pending.TargetCategory == null) return;
            if (pending.AddedOn < torrent.AddedOn)
            {
                if (await ReadMutationTargetAsync(client, torrent, ct) is { } current)
                    TorrentStateCommands.SupersedeNativePolicy(_dbContext, current, pending, observed);
                return;
            }
            var target = TorrentStateCommands.ReadNativePolicyTarget(pending.Kind, pending.TargetCategory);
            if (target != null && await NativePolicyObservedAsync(client, torrent, pending.Kind, target, ct))
                TorrentStateCommands.ObserveNativePolicy(_dbContext, torrent, pending, observed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Native tracker/share-limit command remains awaiting observation for {Hash}", torrent.Hash);
        }
        finally
        {
            if (_issues != null && !ct.IsCancellationRequested && _config.IsOperationCurrent()
                && observed - pending.RecordedAt >= TimeSpan.FromMinutes(10).Ticks)
            {
                try
                {
                    if (TorrentStateCommands.PendingNativePolicyCommand(_dbContext, torrent) == pending)
                        await _issues.ReportAsync(TorrentStateCommands.NativePolicyIssue(torrent, pending), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                { _logger.LogDebug("Native policy reconciliation issue could not be published ({ErrorType}); the durable hold remains active.", ex.GetType().Name); }
            }
        }
    }

    private async Task<bool> DispatchNativePolicyAsync(ITorrentClient client, TorrentInfo expected, string kind,
        NativePolicyTarget target, Func<Task<bool>> dispatch, CancellationToken ct, Func<Task<bool>>? authorize = null)
    {
        // Unregistered/test adapters retain their existing path; real paired
        // removal is never admitted without a bound native client incarnation.
        if (!_dbContext.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(expected))
        {
            if (authorize != null && !await authorize()) throw new MutationNotDispatchedException("Native policy authorization changed before dispatch.");
            return await dispatch();
        }
        await ReconcileNativePolicyAsync(client, expected, ct);
        var current = await ReadMutationTargetAsync(client, expected, ct);
        if (current == null) return false;
        var command = TorrentStateCommands.TryDispatchNativePolicy(_dbContext, current, kind,
            Newtonsoft.Json.JsonConvert.SerializeObject(target));
        if (command == null)
            throw new ConfigurationBusyException("Native policy change deferred while another exact safety command requires reconciliation.", transient: true);
        var stage = "not-dispatched";
        try
        {
            if (await ReadMutationTargetAsync(client, current, ct) == null) return false;
            if (authorize != null && !await authorize()) throw new MutationNotDispatchedException("Native policy authorization changed before dispatch.");
            stage = "uncertain";
            bool accepted;
            FailureDiagnosis? failure;
            using (var observation = FailureObservation.Begin())
            {
                accepted = await dispatch();
                failure = observation.Failure;
            }
            if (failure != null) FailureObservation.Record(failure);
            if (!accepted)
            {
                if (failure != null && TorrentStateCommands.IsDefinitiveRejection(failure)) stage = "rejected";
                // The verified share-limit transport returns false only before
                // dispatch; an unqualified tracker boolean is not a refusal.
                else if (failure == null && kind == TorrentStateCommands.NativeShareLimit) stage = "not-dispatched";
                return false;
            }
            stage = "awaiting-observation";
            try
            {
                if (await NativePolicyObservedAsync(client, current, kind, target, ct)) stage = "confirmed";
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Accepted native policy command remains awaiting observation for {Hash}", current.Hash);
            }
            return true;
        }
        catch (MutationNotDispatchedException) when (stage != "awaiting-observation")
        {
            stage = "not-dispatched";
            throw;
        }
        finally
        {
            if (command.Persisted) TorrentStateCommands.RecordOutcome(_dbContext, command, stage);
        }
    }

    internal Task<bool> MergeApprovedDuplicateTrackersAsync(ITorrentClient client, TorrentInfo survivor,
        IReadOnlyList<string> urls, CancellationToken ct)
        => DispatchNativePolicyAsync(client, survivor, TorrentStateCommands.NativeTrackerAdd,
            TrackerPolicyTarget(urls), () => client.AddTrackersAsync(survivor.Hash, urls.ToList(), ct), ct);

    private static async Task RequireTrackerMutationAsync(Func<Task<bool>> dispatch, string operation)
    {
        using var observation = FailureObservation.Begin();
        if (await dispatch()) return;
        if (observation.Failure is { } diagnosis) throw new DependencyHttpException(diagnosis);
        throw new IOException($"Torrent client did not confirm tracker {operation}.");
    }

    private async Task<bool> RemoveAnnounceUrlsAsync(ITorrentClient client, TorrentInfo torrent,
        IReadOnlyCollection<string> requested, CancellationToken ct)
    {
        if (!client.Capabilities.TrackerMutation || requested.Count == 0) return false;
        var current = await ReadMutationTargetAsync(client, torrent, ct, exactRemovalCandidate: true);
        if (current == null) return false;
        var announces = (await ReadTrackerEvidenceAsync(client, current, ct, readPrivacy: true))
            .Where(t => t.Tier >= 0 && ExtractTrackerHost(t.Url).Length != 0).ToList();
        if (!HnrAllowsDelete(current, announces)) return false;
        var remaining = announces.Select(t => t.Url).ToHashSet(StringComparer.Ordinal);
        var remove = new List<string>();
        foreach (var tracker in announces)
        {
            if (!requested.Contains(tracker.Url) || !remaining.Contains(tracker.Url) ||
                PreservesPrivateAnnounceUrl(current, tracker, remaining)) continue;
            remaining.Remove(tracker.Url);
            remove.Add(tracker.Url);
        }
        if (remove.Count == 0) return false;
        var latest = await ReadMutationTargetAsync(client, current, ct, exactRemovalCandidate: true);
        if (latest == null || latest.IsPrivate.HasValue && latest.IsPrivate != current.IsPrivate) return false;
        latest.IsPrivate ??= current.IsPrivate;
        if (!HnrAllowsDelete(latest, announces)) return false;
        async Task<bool> AuthorizeRemovalAsync()
        {
            var target = await ReadMutationTargetAsync(client, latest, ct, exactRemovalCandidate: true);
            if (target == null) return false;
            var fresh = (await ReadTrackerEvidenceAsync(client, target, ct, readPrivacy: true))
                .Where(t => t.Tier >= 0 && ExtractTrackerHost(t.Url).Length != 0).ToList();
            var membership = fresh.Select(t => t.Url).ToHashSet(StringComparer.Ordinal);
            if (!remove.All(membership.Contains) || !HnrAllowsDelete(target, fresh)) return false;
            foreach (var url in remove)
            {
                var tracker = fresh.First(t => t.Url == url);
                if (PreservesPrivateAnnounceUrl(target, tracker, membership)) return false;
                membership.Remove(url);
            }
            var checkedTarget = await ReadMutationTargetAsync(client, target, ct, exactRemovalCandidate: true);
            if (checkedTarget == null || checkedTarget.Tracker != target.Tracker || checkedTarget.Tags != target.Tags
                || checkedTarget.IsPrivate.HasValue && checkedTarget.IsPrivate != target.IsPrivate) return false;
            checkedTarget.IsPrivate ??= target.IsPrivate;
            return HnrAllowsDelete(checkedTarget, fresh);
        }
        await RequireTrackerMutationAsync(() => DispatchNativePolicyAsync(client, latest, TorrentStateCommands.NativeTrackerRemove,
            TrackerPolicyTarget(remove), () => client.RemoveTrackersAsync(latest.Hash, remove, ct), ct, AuthorizeRemovalAsync), "removal");
        return true;
    }

    /// <summary>
    /// Check if the H&R-enabled tracker reports the torrent as unregistered/dead.
    /// Matches qBitrr's _hnr_tracker_is_dead() exactly.
    /// </summary>
    public async Task<bool> IsTrackerDeadAsync(TorrentInfo torrent, TrackerConfig config, CancellationToken cancellationToken = default)
    {
        var client = GetClient(torrent);
        if (client == null) return false;

        var uri = (config.Uri ?? "").Trim().TrimEnd('/');
        var cfgHost = ExtractTrackerHost(uri);

        if (string.IsNullOrEmpty(cfgHost))
        {
            return false;
        }

        try
        {
            var torrentTrackers = await ReadTrackerEvidenceAsync(client, torrent, cancellationToken);

            if (config.Aliases.Count > 0 && torrentTrackers.Any(t => t.Tier >= 0 && TrackerRules.Matches(config, ExtractTrackerHost(t.Url))
                && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg))) return false;
            foreach (var tracker in torrentTrackers)
            {
                var trackerUrl = (tracker.Url ?? "").TrimEnd('/');
                if (!TrackerRules.Matches(config, ExtractTrackerHost(trackerUrl)))
                {
                    continue;
                }

                if (TrackerMessageIndicatesDead(tracker.Msg))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error checking if tracker is dead for torrent {Hash}", torrent.Hash);
        }

        return false;
    }

    /// <summary>
    /// Check if Hit and Run obligations are met for this torrent.
    /// Matches qBitrr's _hnr_safe_to_remove() exactly.
    /// </summary>
    private static string ObservationKey(TorrentInfo torrent, string host, string fingerprint)
    {
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fingerprint)));
        return MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "protection:" + host + ":" + id);
    }

    public async Task<bool> HnrAllowsDeleteAsync(TorrentInfo torrent, string reason, CancellationToken cancellationToken = default)
    {
        var client = GetClient(torrent);
        if (client == null || torrent.AddedOn <= 0 || torrent.AddedOn > DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            || DateTimeOffset.UtcNow.ToUnixTimeSeconds() - torrent.AddedOn < _config.Settings.IgnoreTorrentsYoungerThan)
        {
            _logger.LogDebug("HnR check blocked {Reason} of {Hash} on {Client}: client unavailable or torrent age is unverified/too young", reason, torrent.Hash, torrent.ClientInstanceId);
            return false;
        }
        var trackerEvidence = await ReadTrackerEvidenceAsync(client, torrent, cancellationToken, readPrivacy: true);
        var allowed = HnrAllowsDelete(torrent, trackerEvidence);
        if (!allowed) _logger.LogDebug("HnR protection blocked {Reason} of {Hash}: {Evidence}", reason, torrent.Hash,
            DiagnosticText.Safe(string.Join("; ", GetProtectionDecisions(torrent, trackerEvidence).Where(d => d.State != "eligible").Select(d => $"{d.Tracker}: {d.State}; {d.Reason}"))));
        if (allowed) _logger.LogDebug("HnR obligations cleared for {Reason} of {Hash} on {Client}", reason, torrent.Hash, torrent.ClientInstanceId);
        return allowed;
    }

    public Task<bool> CanDeleteTorrentAsync(TorrentInfo torrent, string reason, CancellationToken cancellationToken = default)
        => CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.SeedingLimit, reason, cancellationToken);

    public async Task<bool> CanDeleteTorrentForIntentAsync(TorrentInfo torrent, TorrentRemovalIntent intent,
        string reason, CancellationToken cancellationToken = default)
        => (await EvaluateRemovalAsync(torrent, intent, cancellationToken)).Allowed;

    internal static bool IsIdleDuplicateCandidate(TorrentInfo torrent) => TorrentLibraryIdentity.IsBound(torrent)
        && torrent.Progress is >= 0 and <= 1 && torrent.ObservedTotalSize is > 0 && torrent.Size == torrent.ObservedTotalSize && torrent.ObservedAmountLeft is >= 0
        && torrent.ObservedAmountLeft <= torrent.ObservedTotalSize && torrent.ObservedDownloaded is >= 0 && torrent.ObservedUploaded is >= 0
        && torrent.ReportedDownloadSpeed == 0 && torrent.ReportedUploadSpeed == 0 && torrent.ObservedConnectedSeeds == 0
        && torrent.ObservedConnectedLeechers == 0 && torrent.IsPrivate.HasValue && torrent.HasObservedSuperSeeding && !torrent.SuperSeeding
        && !torrent.IsAutomationExcluded() && double.IsFinite(torrent.Ratio) && torrent.Ratio >= 0 && torrent.SeedingTime >= 0
        && (torrent.Progress < 1 ? torrent.State.ToLowerInvariant() is "stalleddl" or "stoppeddl" or "pauseddl"
                && torrent.ObservedAmountLeft > 0 && torrent.CompletionOn <= 0 && torrent.ObservedUploaded == 0 && torrent.Ratio == 0 && torrent.SeedingTime == 0
            : TorrentStateCommands.StorageDownloadCompleted(torrent) && torrent.ReportedUploadSpeed == 0
                && torrent.State.ToLowerInvariant() is "stalledup" or "stoppedup" or "pausedup");

    // Amount left refers to the selected size. Compare it to total size only when
    // the whole payload is selected, so excluded files cannot manufacture progress.
    private static double ObservedNativeProgress(TorrentInfo torrent)
        => torrent.ObservedTotalSize is > 0 and var total && torrent.Size == total
            && torrent.ObservedAmountLeft is >= 0 and var left && left <= total
            ? Math.Max(torrent.Progress, (total - left) / (double)total) : torrent.Progress;

    internal sealed record DuplicateProgressEvidence(double MaximumPercent, bool HasPeak, bool HadTriggeredProtection, bool HasSeedOrCompletion);

    // Prior policy observations are durable evidence even when a tracker rule has since changed.
    internal static DuplicateProgressEvidence? ReadDuplicateProgress(TorrentarrDbContext db, TorrentInfo torrent, DateTimeOffset now)
    {
        if (!db.Database.IsSqlite() || !IsIdleDuplicateCandidate(torrent)) return null;
        var maximum = Math.Max(ObservedNativeProgress(torrent) * 100, Math.Min(100, 100d * torrent.ObservedDownloaded!.Value / torrent.ObservedTotalSize!.Value));
        var seeded = torrent.CompletionOn > 0 || torrent.SeedingTime > 0 || torrent.ObservedUploaded > 0 || torrent.Ratio > 0;
        var triggered = false; var hasPeak = false;
        var peakKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "protection-progress");
        var prefix = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "protection:");
        try
        {
            var rows = db.MaintenanceState.AsNoTracking().Where(row => row.Key == peakKey || row.Key.StartsWith(prefix)).Select(row => new { row.Key, row.Data }).ToArray();
            foreach (var row in rows)
            {
                var parsed = Newtonsoft.Json.Linq.JObject.Parse(row.Data);
                if (parsed["AddedOn"] is not Newtonsoft.Json.Linq.JValue { Type: Newtonsoft.Json.Linq.JTokenType.Integer, Value: long added } || added <= 0 || added > torrent.AddedOn) return null;
                if (added != torrent.AddedOn) continue;
                var record = parsed.ToObject<ProtectionObservation>();
                if (record == null || !double.IsFinite(record.MaximumDownloadPercent) || record.MaximumDownloadPercent is < 0 or > 100
                    || record.LastObserved is not { } last || last.ToUnixTimeSeconds() < added || last > now
                    || record.InvalidHistoricalEvidence
                    || new[] { "MaximumDownloadPercent", "CompletionOn" }.Any(field => parsed[field]?.Type is not (Newtonsoft.Json.Linq.JTokenType.Integer or Newtonsoft.Json.Linq.JTokenType.Float))
                    || parsed["EverSeededOrTransferred"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean) return null;
                maximum = Math.Max(maximum, record.MaximumDownloadPercent);
                var recordSeeded = record.EverSeededOrTransferred || record.EverSeeded || record.CompletionOn > 0;
                seeded |= recordSeeded;
                if (row.Key == peakKey) { hasPeak = record.EndpointBinding == torrent.EndpointBinding; continue; }
                const string version = "protection-v3:";
                const string legacyVersion = "protection-v2:";
                var fingerprint = record.PolicyFingerprint;
                if (fingerprint == null || !fingerprint.StartsWith(version, StringComparison.Ordinal) && !fingerprint.StartsWith(legacyVersion, StringComparison.Ordinal))
                { if (record.MaximumDownloadPercent > 0 || recordSeeded) return null; continue; }
                var json = fingerprint[version.Length..].Split(":endpoint:", 2, StringSplitOptions.None)[0];
                var policy = Newtonsoft.Json.JsonConvert.DeserializeObject<TrackerProtectionConfig>(json);
                if (policy == null || policy.Policy != "custom" || !double.IsFinite(policy.DownloadThresholdPercent) || policy.DownloadThresholdPercent is < 0 or > 100) return null;
                triggered |= policy.Enabled && (recordSeeded || record.MaximumDownloadPercent / 100 >= policy.DownloadThresholdPercent / 100);
            }
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { return null; }
        return new(maximum, hasPeak, triggered, seeded);
    }

    public Task<RemovalDecision> EvaluateRemovalAsync(TorrentInfo torrent, TorrentRemovalIntent intent, CancellationToken ct = default)
        => EvaluateRemovalAsync(torrent, intent, ct, null);

    internal Task<RemovalDecision> EvaluateDuplicateRemovalAsync(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers, CancellationToken ct)
        => EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RedundantUnprotectedDownload, ct, trackers);

    private async Task<RemovalDecision> EvaluateRemovalAsync(TorrentInfo torrent, TorrentRemovalIntent intent, CancellationToken ct, IReadOnlyList<TorrentTracker>? observedTrackers)
    {
        var blockers = new List<RemovalBlocker>();
        int? slowDownloadMaxEta = null;
        Exception? inspectionError = null;
        string? trackerAuthorizationDigest = null;
        RemovalDecision Result(bool registrationLoss = false) => new(blockers)
        {
            TrackerAuthorizationDigest = trackerAuthorizationDigest,
            RegistrationLossRetirement = registrationLoss,
            SlowDownloadMaxEta = slowDownloadMaxEta,
            InspectionError = inspectionError
        };
        void Block(string code, string evidence, string next)
        {
            blockers.Add(new(code, DiagnosticText.Safe(evidence), next));
            _logger.LogDebug("Removal blocked for [{Name}] ({Hash}) on {Client}, category={Category}, intent={Intent}: {Code}; {Evidence}",
                torrent.Name, torrent.Hash, torrent.ClientInstanceId, torrent.Category, intent, code, DiagnosticText.Safe(evidence));
        }
        var cfg = _config.GetTorrentClient(torrent.ClientInstanceId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (cfg?.Disabled != false) Block("client.disabled", $"Client '{torrent.ClientInstanceId}' is {(cfg == null ? "not configured" : "disabled")}", "Enable/configure this client before requesting removal.");
        if (!_config.IsOperationCurrent()) Block("config.pending", $"Applied revision {_config.Revision}; accepted revision {_config.LatestRevision}", "Wait for configuration activation to complete.");
        if (ConfigValidationHelper.IsConflictingSpecialCategory(_config, torrent.Category))
            Block("config.special-category-conflict", "The torrent category has conflicting processing roles.", "Assign distinct native category names in Config and wait for a fresh scan.");
        if (torrent.AddedOn <= 0 || torrent.AddedOn > now) Block("torrent.added-on", $"Invalid AddedOn={torrent.AddedOn}; now={now}", "Refresh torrent metadata from the client.");
        if (!double.IsFinite(torrent.Ratio) || torrent.Ratio < 0)
            Block("torrent.invalid-evidence", $"Progress={torrent.Progress}, ratio={torrent.Ratio}, seedingTime={torrent.SeedingTime}s", "Refresh invalid client statistics; removal remains blocked until evidence is valid.");
        if (!HasConsistentRemovalProgress(torrent, intent))
        {
            Block("torrent.invalid-evidence", $"Progress={torrent.Progress}, remaining bytes={torrent.ObservedAmountLeft?.ToString() ?? "unknown"}; these observations do not establish complete or incomplete payload.",
                "Wait for a complete fresh client sample.");
            return Result();
        }
        try
        {
            var duplicate = intent == TorrentRemovalIntent.RedundantUnprotectedDownload;
            var duplicateProgress = duplicate ? ReadDuplicateProgress(_dbContext, torrent, _clock.GetUtcNow()) : null;
            if (duplicate && (duplicateProgress == null || duplicateProgress.HadTriggeredProtection))
            { Block("duplicate.history-unverified", "The idle duplicate or its previous HnR obligation cannot be cleared.", "Retain the torrent until exact protection evidence is verified."); return Result(); }
            IReadOnlyList<TorrentTracker> trackers = [];
            var client = GetClient(torrent);
            if (client == null)
            {
                Block("client.disconnected", $"Client '{torrent.ClientInstanceId}' has no connected session", "Reconnect this client in configuration.");
            }
            else
            {
                trackers = observedTrackers ?? await ReadTrackerEvidenceAsync(client, torrent, ct, readPrivacy: true);
                trackerAuthorizationDigest = TrackerObservation.RemovalAuthorizationDigest(trackers);
                var protectionDecisions = GetProtectionDecisions(torrent, trackers);
                if (duplicate && protectionDecisions.Count == 0) Block("duplicate.hnr-unverified", "No protection decisions were verified.", "Retain the torrent.");
                foreach (var decision in protectionDecisions)
                {
                    if (duplicate && duplicateProgress is { } history)
                    {
                        if (decision.State == "unknown" && decision.UnknownReason == "no-matching-tracker-rule" && torrent.IsPrivate == true
                            && history.HasPeak && history.MaximumPercent == 0 && !history.HasSeedOrCompletion && !decision.NativeStopLimitRisk
                            && torrent.Progress == 0 && torrent.ObservedDownloaded == 0 && torrent.ObservedAmountLeft == torrent.ObservedTotalSize
                            && GetSeedingConfig(torrent).Protection?.Resolve() is not { Enabled: true, DownloadThresholdPercent: <= 0 })
                            continue; // User-approved exemption only for the proven never-started duplicate intent.
                        if (decision.State == "eligible" && decision.HnrObligationTriggered == false
                            && (decision.HnrTriggerThresholdPercent == null || history.HasPeak && !history.HasSeedOrCompletion
                                && double.IsFinite(decision.HnrTriggerThresholdPercent.Value) && history.MaximumPercent / 100 < decision.HnrTriggerThresholdPercent.Value / 100)) continue;
                        if (decision.State == "eligible")
                        { Block("duplicate.hnr-triggered", "HnR protection has already triggered or its absence could not be verified.", "Retain the independent tracker registration."); continue; }
                    }
                    else if (decision.State == "eligible") continue;
                    var code = "hnr." + decision.State;
                    if (decision.NativeStopLimitRisk) code += ".native-stop-risk";
                    if (decision.DeadlineRisk is "warning" or "critical" or "unachievable") code += ".deadline-" + decision.DeadlineRisk;
                    Block(code, $"Tracker={decision.Tracker}; state={decision.State}; {decision.Reason}; native stop risk={decision.NativeStopLimitRisk}; deadline risk={decision.DeadlineRisk}",
                        "Meet this tracker/category's configured obligations and verify healthy tracker accounting.");
                }
            }
            if (torrent.SeedingTime < 0)
                Block("torrent.invalid-evidence", "Native seeding time is unavailable.", "Refresh exact client statistics before removal.");
            if (torrent.IsAutomationExcluded())
                Block("torrent.protected-tag", "Torrent is excluded from automation", "Review the torrent’s tags in qBittorrent.");
            var pause = FreeSpacePauseGuard.Read(_dbContext, torrent);
            if (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent, pause))
                Block("torrent.free-space-paused", "The torrent has a free-space pause marker or attribution record.", "Wait for the free-space policy to resume the torrent.");
            if (torrent.SuperSeeding || torrent.State.Equals("forcedUP", StringComparison.OrdinalIgnoreCase))
                Block("torrent.protected-state", $"SuperSeeding={torrent.SuperSeeding}; state={torrent.State}", "Disable forced/super-seeding intentionally before removal.");
            var arr = _config.ArrInstances.Values.FirstOrDefault(a => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, a, torrent));
            var (delay, age) = TorrentProcessor.ResolveStalledSettings(_config, torrent, arr);
            age = Math.Max(age, GetSeedingConfig(torrent).IgnoreTorrentsYoungerThan);
            var requiredAge = Math.Max(age, _config.Settings.IgnoreTorrentsYoungerThan);
            if (age < 0 || now - torrent.AddedOn < requiredAge)
                Block("torrent.minimum-age", $"Age={now - torrent.AddedOn}s; effective IgnoreTorrentsYoungerThan={requiredAge}s; category/Arr value={age}s", "Wait until the minimum age is met or correct the effective age policy.");
            if (intent is not (TorrentRemovalIntent.SeedingLimit or TorrentRemovalIntent.StalledDownload
                or TorrentRemovalIntent.RejectedByAllowlist or TorrentRemovalIntent.RejectedByCustomFormat or TorrentRemovalIntent.OrdinaryRetirement
                or TorrentRemovalIntent.UnregisteredDownload or TorrentRemovalIntent.RedundantUnprotectedDownload or TorrentRemovalIntent.OrphanedCompletedQueue))
            {
                Block("removal.unsupported-intent", $"Unknown removal intent '{intent}'", "Use a supported removal intent.");
                return Result();
            }
            var tracker = SelectTrackerConfig(GetTrackerList(torrent), trackers);
            var policy = GetEffectiveSeedingConfig(torrent, tracker);
            if (client != null && arr is { Managed: true, SearchOnly: false, Torrent.DoNotRemoveSlow: false })
                slowDownloadMaxEta = SeedingLimitMerge.MergeMaxEta(arr.Torrent.MaximumETA, tracker?.MaxETA);
            if (policy.RemoveTorrent is not (>= 1 and <= 4) ||
                TrackerRules.ForTorrent(_config, torrent).Any(rule => rule.RemoveTorrent == -1 && MatchesTracker(rule, TrackerRecovery.WithoutLostRegistrations(trackers))))
                Block("seeding.removal-disabled", $"Removal is disabled by an applicable policy (effective mode={policy.RemoveTorrent}).", "Review the applicable removal modes.");
            if (duplicate)
            {
                if (!TorrentProcessor.IsUnregisteredCleanupScope(_config, torrent) || cfg == null
                    || MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, cfg.Maintenance.ErrorRecovery))
                    Block("duplicate.cleanup-disabled", "The duplicate is outside automatic removal scope or has unresolved recovery.", "Review its configured category and recovery state.");
                return Result();
            }
            if (intent == TorrentRemovalIntent.UnregisteredDownload)
            {
                var current = client == null ? null : (await ReadInventoryAsync(torrent.ClientInstanceId, client, null, ct, authoritative: false))
                    .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
                if (current != null) current.ClientInstanceId = torrent.ClientInstanceId;
                if (!TorrentProcessor.IsInactiveIncompleteDownload(torrent) || !TrackerRecovery.AllRegistrationsLost(trackers)
                    || current == null || !SameRemovalCandidate(torrent, current)
                    || !TorrentProcessor.IsInactiveIncompleteDownload(current) || current.Downloaded != torrent.Downloaded
                    || current.AmountLeft != torrent.AmountLeft || current.IsAutomationExcluded())
                    Block("registration.trigger-cleared", "The torrent is no longer an inactive incomplete download with every tracker registration rejected.", "Wait for fresh torrent and tracker evidence.");
                if (!TorrentProcessor.IsUnregisteredCleanupScope(_config, torrent) || current != null && !TorrentProcessor.IsUnregisteredCleanupScope(_config, current))
                    Block("torrent.protected-category", "The torrent is outside automatic download cleanup scope or is excluded.", "Review its configured category and tags.");
                if (current != null && FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current))
                    Block("torrent.free-space-paused", "A fresh free-space pause marker or attribution record prevents cleanup.", "Wait for the free-space policy to resume the torrent.");
                if (current?.SuperSeeding == true)
                    Block("torrent.protected-state", "The torrent is now super-seeding.", "Disable super-seeding intentionally before removal.");
                if (cfg != null && MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, cfg.Maintenance.ErrorRecovery))
                    Block("torrent.recovery", "A recovery incident prevents automatic cleanup.", "Wait for recovery to complete.");
                return Result();
            }
            if (intent == TorrentRemovalIntent.OrphanedCompletedQueue)
            {
                // A proven orphan has no managed import destination. Ordinary retirement
                // ratio/time and inactivity guards do not apply; all HnR and explicit
                // no-removal, exclusion, pause and recovery checks above still apply.
                if (arr is not { Managed: true, SearchOnly: false }
                    || !TorrentProcessor.IsUnregisteredCleanupScope(_config, torrent)
                    || !TorrentStateCommands.StorageDownloadCompleted(torrent))
                    Block("orphan.scope", "The torrent is no longer a completed, managed automatic cleanup candidate.", "Wait for a fresh queue and client observation.");
                if (cfg != null && MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, cfg.Maintenance.ErrorRecovery))
                    Block("torrent.recovery", "A recovery incident prevents orphaned queue retirement.", "Wait for recovery to complete.");
                return Result();
            }
            if (torrent.Progress >= 1)
            {
                if (TorrentProcessor.IsFinishedPausedUpload(torrent) && !StalledUploadTracker.HasVerifiedIdlePayload(torrent))
                    Block("torrent.invalid-evidence", "The paused upload is not confirmed complete and inactive.",
                        "Wait for a consistent client sample reporting zero remaining bytes and upload speed.");
                if (intent == TorrentRemovalIntent.StalledDownload)
                    Block("stalled.completed", $"Progress={torrent.Progress:P2}", "Use completed-torrent seeding policy.");
                var registrationLossRetirement = RegistrationLossPrecludesSeeding(torrent, trackers);
                if (registrationLossRetirement && client != null)
                {
                    var current = (await ReadInventoryAsync(torrent.ClientInstanceId, client, null, ct, authoritative: false))
                        .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
                    if (current != null)
                    {
                        current.ClientInstanceId = torrent.ClientInstanceId;
                        await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readSeedingTime: true);
                    }
                    if (current == null || !SameRemovalCandidate(torrent, current, torrent.ObservedRetirementState)
                        || !RegistrationLossPrecludesSeeding(current, trackers) || FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current)
                        || current.ObservedUploaded != torrent.ObservedUploaded || !double.IsFinite(current.Ratio)
                        || current.Ratio < 0 || current.SeedingTime < 0)
                    {
                        Block("registration.trigger-cleared", "The completed torrent or its peer activity changed during registration-loss retirement.", "Wait for fresh torrent and tracker evidence.");
                        return Result();
                    }
                }
                else
                {
                    var stats = GetSeedingStats(torrent, trackers);
                    if (!stats.MeetsTimeRequirement || !stats.MeetsRatioRequirement)
                        Block("seeding.minimum", "The ordinary minimum seeding requirements are unmet.", "Meet the minimum seeding requirements.");
                }
                if (!await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => RemovalLimitsMet(torrent, policy, trackers), ct, _logger, _issues))
                    Block("seeding.limit", $"RemoveTorrent={policy.RemoveTorrent}; ratio={torrent.Ratio:F3}/{policy.MaxUploadRatio}; seed={torrent.SeedingTime}/{policy.MaxSeedingTime}s; state={torrent.State}", "Meet the effective ratio/time removal limits.");
                if (intent == TorrentRemovalIntent.OrdinaryRetirement && client != null && blockers.Count == 0)
                {
                    var current = (await ReadInventoryAsync(torrent.ClientInstanceId, client, null, ct, authoritative: false))
                        .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
                    if (current != null)
                    {
                        current.ClientInstanceId = torrent.ClientInstanceId;
                        await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readSeedingTime: true);
                    }
                    if (current == null || current.ObservedAmountLeft != 0 || !SameRemovalCandidate(torrent, current, torrent.ObservedRetirementState)
                        || TorrentProcessor.IsFinishedPausedUpload(current) && !StalledUploadTracker.HasVerifiedIdlePayload(current)
                        || !double.IsFinite(current.Ratio) || current.Ratio < torrent.Ratio || current.SeedingTime < torrent.SeedingTime)
                        Block("retirement.changed", "The completed torrent changed before final retirement authorization.", "Wait for a fresh evaluation.");
                    else
                    {
                        current.ClientInstanceId = torrent.ClientInstanceId;
                        if (!await PersistedTorrentTimers.RetryAsync(_dbContext, current, () => RemovalLimitsMet(current, policy, trackers, torrent.State), ct, _logger, _issues))
                            Block("seeding.limit", "The current ratio/time evidence does not meet the retirement limits.", "Wait until the effective limits are met.");
                        foreach (var guard in await RetirementGuard.EvaluateAsync(_dbContext, _config, current,
                            _clock.GetUtcNow().ToUnixTimeSeconds(), ct))
                            Block(guard.Code, guard.Reason, guard.Remediation);
                    }
                }
                return Result(registrationLossRetirement);
            }
            if (intent == TorrentRemovalIntent.OrdinaryRetirement)
            {
                Block("retirement.incomplete", "The torrent is incomplete.", "Allow it to finish before retirement.");
                return Result();
            }
            var metadata = DownloadStallTracker.IsMetadata(torrent);
            var stalled = torrent.State.Equals("stalledDL", StringComparison.OrdinalIgnoreCase);
            var unavailable = TorrentProcessor.AvailabilityIndicatesStall(torrent, arr);
            var stalledIntent = intent == TorrentRemovalIntent.StalledDownload;
            var persisted = stalledIntent && _dbContext.Database.IsSqlite();
            if (stalledIntent && !metadata && !stalled && !unavailable)
                Block("stalled.trigger-cleared", $"State={torrent.State}; availability={torrent.Availability}; progress={torrent.Progress:P1}", "Wait for a fresh stalled-download evaluation; the original trigger no longer applies.");
            if (persisted && delay >= 0 && (metadata || stalled || unavailable) && !torrent.IsAutomationExcluded()
                && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent, pause))
            {
                var timerNow = _clock.GetUtcNow().ToUnixTimeSeconds();
                var additional = DownloadStallTracker.AdditionalGraceSeconds(torrent, arr, delay);
                var expiry = await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => DownloadStallTracker.ObserveDeadline(_dbContext, cfg, torrent, timerNow,
                    pause.ResumedAt, Math.Max(age, delay * 60L), additional: false), ct, _logger, _issues);
                var additionalExpiry = additional > 0
                    ? await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => DownloadStallTracker.ObserveDeadline(_dbContext, cfg, torrent, timerNow, pause.ResumedAt, additional, additional: true), ct, _logger, _issues)
                    : expiry;
                if (expiry is not { } baseDeadline || additionalExpiry is not { } additionalDeadline)
                    Block("torrent.stall-evidence-unavailable", "Fresh persisted stall proof is unavailable.", "Wait for a fresh stall evaluation.");
                else if (Math.Max(baseDeadline, additionalDeadline) is var deadline && deadline > timerNow)
                    Block("stalled.grace", $"Persisted stall timer expires at {DateTimeOffset.FromUnixTimeSeconds(deadline):O}.",
                        "Wait for the effective stall deadline and refresh torrent evidence.");
            }
            var reference = metadata ? torrent.AddedOn : torrent.LastActivity;
            if (stalledIntent) reference = Math.Max(reference, pause.ResumedAt);
            // The persisted base deadline includes the minimum inactivity safeguard; other intents still require native evidence.
            var minimumIdle = Math.Max(age, delay * 60L);
            if (delay < 0 || !persisted && (reference <= 0 || reference > now || now - reference < minimumIdle))
                Block("stalled.grace", $"StalledDelay={delay}min; reference={(metadata ? "AddedOn" : "LastActivity")}={reference}; idle={now - reference}s; required={minimumIdle}s", "Wait for the configured stalled grace; a negative delay disables stalled removal.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ConfigurationBusyException ex) when (AutomationInventoryObservation.IsConfigurationDeferral(ex))
        {
            inspectionError = ex;
            Block("config.pending", "Configuration changed during removal authorization.", "Wait for a fresh scan.");
        }
        catch (SqliteWriteBusyException ex) when (ex.Diagnosis.Operation == PersistedTorrentTimers.Operation) { Block("database.timer-contention", "Required timer evidence could not be persisted.", "Wait for the next successful inspection; removal remains blocked."); }
        catch (Exception ex)
        {
            inspectionError = ex;
            Block("removal.inspection-failed", DiagnosticText.Error(ex), "Restore client/storage access and retry inspection; missing evidence cannot authorize deletion.");
        }
        return Result();
    }

    internal static string DescribeRemovalChanges(TorrentInfo expected, TorrentInfo current)
    {
        var fields = new (string Name, object? Before, object? After)[]
        {
            ("AddedOn", expected.AddedOn, current.AddedOn), ("Category", expected.Category, current.Category),
            ("State", expected.State, current.State), ("Progress", expected.Progress, current.Progress),
            ("RemainingBytes", expected.ObservedAmountLeft, current.ObservedAmountLeft),
            ("LastActivity", expected.LastActivity, current.LastActivity), ("SavePath", expected.SavePath, current.SavePath),
            ("ContentPath", expected.ContentPath, current.ContentPath)
        };
        return string.Join("; ", fields.Where(f => !Equals(f.Before, f.After)).Select(f => $"{f.Name}: '{f.Before}' -> '{f.After}'"));
    }

    internal static bool IsMetadataWithoutPayload(TorrentInfo torrent) => DownloadStallTracker.IsMetadata(torrent)
        && torrent.ReportedHasMetadata != true && torrent.Progress == 0 && torrent.ObservedAmountLeft == 0;

    internal static bool HasConsistentRemovalProgress(TorrentInfo torrent, TorrentRemovalIntent intent)
        => torrent.Progress is >= 0 and <= 1 && (DownloadStallTracker.IsMetadata(torrent)
            ? intent == TorrentRemovalIntent.StalledDownload && IsMetadataWithoutPayload(torrent)
            : torrent.ReportedHasMetadata != false && (torrent.Progress == 1
                ? torrent.ObservedAmountLeft == 0 : torrent.ObservedAmountLeft is > 0));

    internal static bool SameRemovalCandidate(TorrentInfo expected, TorrentInfo current, string? expectedState = null)
        => expected.EndpointBinding == current.EndpointBinding && expected.AddedOn == current.AddedOn && expected.Category == current.Category
            && (expectedState ?? expected.State) == current.State && expected.Progress == current.Progress && expected.LastActivity == current.LastActivity
            && expected.SavePath == current.SavePath && expected.ContentPath == current.ContentPath
            && expected.ReportedDownloadPath == current.ReportedDownloadPath && expected.HasVerifiedNoContentPath == current.HasVerifiedNoContentPath
            && (expected.Progress < 1 || expected.ObservedAmountLeft == current.ObservedAmountLeft);

    internal static async Task<TorrentInfo?> ReadRemovalTargetAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo authorized, TorrentRemovalIntent intent, bool registrationLossRetirement, CancellationToken ct)
    {
        if (intent == TorrentRemovalIntent.StalledDownload && IsMetadataWithoutPayload(authorized))
        {
            try
            {
                if (await client.GetTorrentFilesAsync(authorized.Hash, ct) is not { Count: 0 }) return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }
        if ((registrationLossRetirement || intent == TorrentRemovalIntent.UnregisteredDownload)
            && !TrackerRecovery.AllRegistrationsLost(await TrackerObservation.ReadAsync(client, authorized, ct)))
            return null;
        var current = await ReadMutationTargetAsync(config, registry, client, authorized, ct);
        return current == null ? null : await ValidateRemovalTargetAsync(config, registry, client, authorized, current, intent, registrationLossRetirement, ct);
    }

    // Reuse the same native evidence checks at every final removal fence.
    internal static async Task<TorrentInfo?> ValidateRemovalTargetAsync(TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient client, TorrentInfo authorized, TorrentInfo current, TorrentRemovalIntent intent, bool registrationLossRetirement, CancellationToken ct)
    {
        if (authorized.SeedingTime >= 0 && current.SeedingTime < 0)
        {
            await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readSeedingTime: true);
            if (current.SeedingTime < authorized.SeedingTime) return null;
            var latest = await ReadMutationTargetAsync(config, registry, client, authorized, ct);
            if (latest == null) return null;
            // A legacy list may omit the counter; the intervening properties sample verified this incarnation.
            if (latest.SeedingTime < 0) latest.SeedingTime = current.SeedingTime;
            current = latest;
        }
        if (!HasConsistentRemovalProgress(current, intent)
            || authorized.ReportedHasMetadata.HasValue && current.ReportedHasMetadata != authorized.ReportedHasMetadata
            || !SameRemovalCandidate(authorized, current, authorized.ObservedRetirementState)
            || current.CompletionOn != authorized.CompletionOn
            || current.ObservedAmountLeft != authorized.ObservedAmountLeft
            || current.ObservedDownloaded != authorized.ObservedDownloaded
            || authorized.ObservedUploaded.HasValue && (!current.ObservedUploaded.HasValue || current.ObservedUploaded < authorized.ObservedUploaded)
            || current.Tags != authorized.Tags || current.SuperSeeding
            || authorized.HasObservedSuperSeeding && !current.HasObservedSuperSeeding
            || current.IsPrivate.HasValue && current.IsPrivate != authorized.IsPrivate
            || !double.IsFinite(current.Ratio) || current.Ratio < authorized.Ratio
            || current.SeedingTime < authorized.SeedingTime
            || registrationLossRetirement && (!HasVerifiedNoPeerTransfers(current) || current.ObservedUploaded != authorized.ObservedUploaded)
            || intent == TorrentRemovalIntent.UnregisteredDownload && !TorrentProcessor.IsInactiveIncompleteDownload(current)
            || intent == TorrentRemovalIntent.RedundantUnprotectedDownload && (!IsIdleDuplicateCandidate(current)
                || current.Size != authorized.Size || current.ObservedTotalSize != authorized.ObservedTotalSize)
            || intent == TorrentRemovalIntent.StalledDownload && authorized.ObservedRetirementState == null
                && !DownloadStallTracker.IsMetadata(current) && !TorrentProcessor.HasExplicitStalledState(current)
                && !TorrentProcessor.AvailabilityIndicatesStall(current, config.ArrInstances.Values
                    .FirstOrDefault(arr => CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, current))))
            return null;
        return current;
    }

    /// <summary>
    /// Check if torrent meets removal conditions based on RemoveMode.
    /// Matches qBitrr's _should_remove_torrent() / torrent_limit_check (5.14.4 stalledUP clock).
    /// RemoveMode: -1=Never, 1=Ratio only, 2=Time only, 3=OR, 4=AND
    /// When HnR is enabled, returns false until real seeding_time / ratio obligations are met.
    /// Callers should trust this result and not repeat <see cref="HnrAllowsDeleteAsync"/>.
    /// </summary>
    public async Task<bool> SeedingLimitsMetAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        if (!double.IsFinite(torrent.Ratio) || torrent.Ratio < 0 || !double.IsFinite(torrent.Progress)
            || torrent.Progress is < 0 or > 1 || !IsUploadingState(torrent.State)) return false;
        if (!_dbContext.Database.IsSqlite()) _stalledUploads.Touch(torrent);
        return await ObservedRemovalLimitsMetAsync(torrent, cancellationToken);
    }

    public async Task<bool> ShouldRemoveTorrentAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        if (!IsUploadingState(torrent.State)
            || MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig()))
        {
            _stalledUploads.Evict(torrent.ClientInstanceId, torrent.Hash);
            _logger.LogDebug("Seeding removal withheld for {Hash}: state={State} or unresolved error recovery", torrent.Hash, torrent.State);
            return false;
        }
        if (!_dbContext.Database.IsSqlite()) _stalledUploads.Touch(torrent);

        var limitsMet = await ObservedRemovalLimitsMetAsync(torrent, cancellationToken);
        if (RetirementGuard.Intent(_config, torrent) == TorrentRemovalIntent.OrdinaryRetirement)
        {
            if (torrent.Progress < 1 || torrent.ObservedAmountLeft != 0) return false;
            var guards = await RetirementGuard.EvaluateAsync(_dbContext, _config, torrent,
                _clock.GetUtcNow().ToUnixTimeSeconds(), cancellationToken);
            foreach (var guard in guards)
                _logger.LogDebug("Retirement withheld for {Hash} on {Client}: {Reason}", torrent.Hash, torrent.ClientInstanceId, guard.Reason);
            if (guards.Count > 0) return false;
        }
        if (!limitsMet) return false;
        var allowed = await HnrAllowsDeleteAsync(torrent, "seeding limit", cancellationToken);
        _logger.LogDebug("Seeding removal decision for {Hash}: limits met; HnR clearance={Allowed}", torrent.Hash, allowed);
        return allowed;
    }

    public bool? FinishedUploadLimitsMet(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers)
    {
        var rules = GetTrackerList(torrent);
        var policy = GetEffectiveSeedingConfig(torrent, SelectTrackerConfig(rules, trackers));
        if (policy.RemoveTorrent == -1) return false;
        if (!StalledUploadTracker.HasVerifiedIdlePayload(torrent)) return null;
        if (!double.IsFinite(torrent.Ratio) || torrent.Ratio < 0 || torrent.SeedingTime < 0) return null;
        if (rules.Count > 0 && torrent.IsPrivate != false && !trackers.Any(t => t.Tier >= 0)) return null;
        return RemovalLimitsMet(torrent, policy, trackers);
    }

    private async Task<bool> ObservedRemovalLimitsMetAsync(TorrentInfo torrent, CancellationToken ct)
    {
        var requiresTrackerEvidence = StalledUploadTracker.CanObserveDisconnected(torrent, torrent.State) || HasVerifiedNoPeerTransfers(torrent);
        var rules = GetTrackerList(torrent);
        if (!requiresTrackerEvidence && rules.Count == 0)
        {
            var policy = GetEffectiveSeedingConfig(torrent, null);
            if (TimeApplies(policy) && GetClient(torrent) is { } timedClient)
                await TrackerObservation.RefreshPropertiesAsync(timedClient, torrent, ct, readSeedingTime: true);
            return await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => RemovalLimitsMet(torrent, policy, null), ct, _logger, _issues);
        }

        var client = GetClient(torrent);
        if (client == null) return false;
        // A failed configured lookup is not equivalent to having no configured tracker rule.
        var trackers = await ReadTrackerEvidenceAsync(client, torrent, ct);
        var trackerPolicy = GetEffectiveSeedingConfig(torrent, SelectTrackerConfig(rules, trackers));
        if (TimeApplies(trackerPolicy)) await TrackerObservation.RefreshPropertiesAsync(client, torrent, ct, readSeedingTime: true);
        return await PersistedTorrentTimers.RetryAsync(_dbContext, torrent,
            () => RemovalLimitsMet(torrent, trackerPolicy, requiresTrackerEvidence ? trackers : null), ct, _logger, _issues);
    }

    internal static bool HasVerifiedNoPeerTransfers(TorrentInfo torrent) =>
        MaintenanceRecovery.CanRetireRejectedEntry(torrent) && !torrent.IsAutomationExcluded();

    private static bool RegistrationLossPrecludesSeeding(TorrentInfo torrent, IReadOnlyList<TorrentTracker>? trackers) =>
        HasVerifiedNoPeerTransfers(torrent) && TrackerRecovery.AllRegistrationsLost(trackers);

    private void FenceRegistrationLossObservation(TorrentInfo torrent, long observedAt)
    {
        _stalledUploads.Evict(torrent.ClientInstanceId, torrent.Hash);
        PersistedTorrentTimers.Forget(_dbContext, torrent, observedAt,
            PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload);
    }

    private static bool TimeApplies(CategorySeedingConfig policy) => policy.RemoveTorrent is 2 or 3 or 4 && policy.MaxSeedingTime > 0;

    private bool RemovalLimitsMet(TorrentInfo torrent, CategorySeedingConfig policy, IReadOnlyList<TorrentTracker>? trackers,
        string? stateOverride = null)
    {
        if (!double.IsFinite(policy.MaxUploadRatio)) return false;
        // A definitive loss of every registration with no peers cannot earn more tracker credit.
        if (RegistrationLossPrecludesSeeding(torrent, trackers))
        {
            FenceRegistrationLossObservation(torrent, torrent.ObservedAtUnixSeconds > 0 ? torrent.ObservedAtUnixSeconds : _stalledUploads.UtcNow.ToUnixTimeSeconds());
            return policy.RemoveTorrent is >= 1 and <= 4;
        }
        var ratioMet = policy.MaxUploadRatio > 0 && torrent.Ratio >= policy.MaxUploadRatio;
        var state = stateOverride ?? torrent.State;
        var timeApplies = TimeApplies(policy);
        var timeMet = timeApplies && torrent.SeedingTime >= policy.MaxSeedingTime;
        if (timeApplies && !timeMet && torrent.SeedingTime >= 0)
        {
            var disconnected = DisconnectedUploadElapsed(torrent, trackers, policy.MaxSeedingTime, stateOverride);
            var legacyEligible = CanObserveLegacyUpload(torrent, state);
            if (!legacyEligible && StalledUploadTracker.DefinitelyInterruptsUpload(torrent, state, legacy: true))
                PersistedTorrentTimers.Forget(_dbContext, torrent, torrent.ObservedAtUnixSeconds, PersistedTorrentTimers.LegacyUpload);
            var legacyStall = legacyEligible && (_dbContext.Database.IsSqlite()
                ? ObserveUploadDeadline(torrent, policy.MaxSeedingTime, legacy: true, stateOverride) is { } deadline
                    && deadline <= _stalledUploads.UtcNow.ToUnixTimeSeconds()
                : _stalledUploads.IdleMeets(torrent.ClientInstanceId, torrent.Hash, policy.MaxSeedingTime));
            timeMet = disconnected == true || legacyStall;
        }
        else
        {
            // Native seeding time is sufficient; don't make it depend on writing a synthetic clock.
            FenceObservedUploadInterruptions(torrent, state, trackers);
        }
        var met = policy.RemoveTorrent switch
        {
            1 => ratioMet,
            2 => timeMet,
            3 => ratioMet || timeMet,
            4 => ratioMet && timeMet,
            _ => false
        };
        _logger.LogDebug("Seeding limit decision for {Hash}: mode={Mode}; ratio={Ratio:F4}/{RequiredRatio}; ratioMet={RatioMet}; seed={SeedTime}s/{RequiredTime}s; timeMet={TimeMet}; state={State}; removalLimitsMet={Met}",
            torrent.Hash, policy.RemoveTorrent, torrent.Ratio, policy.MaxUploadRatio, ratioMet, torrent.SeedingTime, policy.MaxSeedingTime, timeMet, state, met);
        return met;
    }

    private void FenceObservedUploadInterruptions(TorrentInfo torrent, string state, IReadOnlyList<TorrentTracker>? trackers)
    {
        var upload = trackers != null && MaintenanceRecovery.HealthyTracker(trackers)
            || StalledUploadTracker.DefinitelyInterruptsUpload(torrent, state);
        var legacy = StalledUploadTracker.DefinitelyInterruptsUpload(torrent, state, legacy: true);
        if (!upload && !legacy) return;
        if (!_dbContext.Database.IsSqlite()) { _stalledUploads.Evict(torrent.ClientInstanceId, torrent.Hash); return; }
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("seeding timer interruption");
            PersistedTorrentTimers.Forget(_dbContext, torrent, torrent.ObservedAtUnixSeconds,
                upload && legacy ? [PersistedTorrentTimers.Upload, PersistedTorrentTimers.LegacyUpload]
                    : upload ? [PersistedTorrentTimers.Upload] : [PersistedTorrentTimers.LegacyUpload]);
        }
        catch (Exception ex) when (SqliteWriteRetry.FindSqlite(ex) is { SqliteErrorCode: 5 or 6 })
        {
            // The exact receipt fences future idle observations; the independent native seeding counter remains valid.
            _logger.LogDebug("SQLite timer interruption deferred for the next recovery pass; native seeding evidence remains independent.");
        }
    }

    private bool? DisconnectedUploadElapsed(TorrentInfo torrent, IReadOnlyList<TorrentTracker>? trackers, int duration,
        string? stateOverride)
    {
        if (!_dbContext.Database.IsSqlite())
            return LegacyDisconnectedElapsed(torrent, trackers, stateOverride) is { } elapsed
                ? elapsed.TotalSeconds >= duration : null;

        var now = _stalledUploads.UtcNow.ToUnixTimeSeconds();
        var deadline = ReadDisconnectedDeadline(torrent, trackers, duration, stateOverride);
        return trackers != null && !MaintenanceRecovery.HealthyTracker(trackers)
            && StalledUploadTracker.CanObserveDisconnected(torrent, stateOverride ?? torrent.State)
            ? deadline.HasValue && deadline <= now : null;
    }

    private TimeSpan? LegacyDisconnectedElapsed(TorrentInfo torrent, IReadOnlyList<TorrentTracker>? trackers, string? stateOverride)
    {
        var maximumGap = TimeSpan.FromSeconds(2L * (_config.GetTorrentClient(torrent.ClientInstanceId)?.TorrentScanIntervalSeconds ?? 30));
        return _stalledUploads.ObserveDisconnected(torrent, trackers, maximumGap, stateOverride);
    }

    private long? ReadDisconnectedDeadline(TorrentInfo torrent, IReadOnlyList<TorrentTracker>? trackers, int duration,
        string? stateOverride)
    {
        var state = stateOverride ?? torrent.State;
        if (trackers != null && MaintenanceRecovery.HealthyTracker(trackers) || StalledUploadTracker.DefinitelyInterruptsUpload(torrent, state))
        {
            PersistedTorrentTimers.Forget(_dbContext, torrent, torrent.ObservedAtUnixSeconds, PersistedTorrentTimers.Upload);
            return null;
        }
        if (trackers == null || !StalledUploadTracker.CanObserveDisconnected(torrent, state)) return null;
        return ObserveUploadDeadline(torrent, duration, legacy: false, stateOverride);
    }

    internal static bool CanObserveLegacyUpload(TorrentInfo torrent, string state)
        => IsStalledUploadState(state) && StalledUploadTracker.HasVerifiedIdlePayload(torrent) && torrent.AddedOn > 0
            && !torrent.SuperSeeding && !torrent.IsAutomationExcluded()
            && (torrent.ObservedConnectedSeeds == null || torrent.ObservedConnectedLeechers == null)
            && torrent.ObservedConnectedSeeds is null or 0 && torrent.ObservedConnectedLeechers is null or 0
            && (torrent.ObservedUploaded is >= 0 || torrent.LastActivity > 0);

    private long? ObserveUploadDeadline(TorrentInfo torrent, int duration, bool legacy, string? stateOverride)
    {
        if (stateOverride == null && FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent))
        {
            var interruptedAt = torrent.ObservedAtUnixSeconds > 0 ? torrent.ObservedAtUnixSeconds : _stalledUploads.UtcNow.ToUnixTimeSeconds();
            PersistedTorrentTimers.Forget(_dbContext, torrent, interruptedAt,
                legacy ? PersistedTorrentTimers.LegacyUpload : PersistedTorrentTimers.Upload);
            _stalledUploads.Evict(torrent.ClientInstanceId, torrent.Hash);
            return null;
        }
        if (duration <= 0 || !StalledUploadTracker.HasVerifiedIdlePayload(torrent) || torrent.SuperSeeding
            || torrent.IsAutomationExcluded()
            || legacy && torrent.ObservedUploaded is not >= 0 && torrent.LastActivity <= 0) return null;
        var client = _config.GetTorrentClient(torrent.ClientInstanceId);
        var now = _stalledUploads.UtcNow.ToUnixTimeSeconds();
        if (!PersistedTorrentTimers.IsFresh(torrent, now, client?.TorrentScanIntervalSeconds ?? 30)) return null;
        var seen = torrent.ObservedAtUnixSeconds;
        var lastActivity = torrent.LastActivity > 0 && torrent.LastActivity <= seen ? torrent.LastActivity : 0;
        var completion = torrent.CompletionOn > 0 && torrent.CompletionOn <= seen ? torrent.CompletionOn : 0;
        return PersistedTorrentTimers.Observe(_dbContext, torrent,
            legacy ? PersistedTorrentTimers.LegacyUpload : PersistedTorrentTimers.Upload,
            PersistedTorrentTimers.Evidence(client, torrent, (torrent.CompletionOn, completion > 0),
                (torrent.ObservedUploaded, torrent.ObservedUploaded is >= 0), (torrent.LastActivity, lastActivity > 0)),
            seen, seen, duration, Math.Max(lastActivity, completion))?.ExpiresAtUtc;
    }

    internal DateTimeOffset? IdleSeedingLimitAt(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers, DateTimeOffset now)
    {
        if (RegistrationLossPrecludesSeeding(torrent, trackers))
        {
            FenceRegistrationLossObservation(torrent, torrent.ObservedAtUnixSeconds > 0 ? torrent.ObservedAtUnixSeconds : now.ToUnixTimeSeconds());
            return null;
        }
        var policy = GetEffectiveSeedingConfig(torrent, SelectTrackerConfig(GetTrackerList(torrent), trackers));
        if (!TimeApplies(policy) || torrent.SeedingTime < 0 || torrent.SeedingTime >= policy.MaxSeedingTime)
        {
            FenceObservedUploadInterruptions(torrent, torrent.State, trackers);
            return null;
        }
        if (_dbContext.Database.IsSqlite())
            return ReadDisconnectedDeadline(torrent, trackers, policy.MaxSeedingTime, stateOverride: null) is { } deadline
                ? DateTimeOffset.FromUnixTimeSeconds(deadline) : null;
        var elapsed = LegacyDisconnectedElapsed(torrent, trackers, stateOverride: null);
        return elapsed is { } idle ? now.AddSeconds(policy.MaxSeedingTime - idle.TotalSeconds) : null;
    }

    /// <summary>
    /// Check if a torrent state indicates uploading/seeding.
    /// Matches qBitrr's is_uploading check.
    /// </summary>
    public static bool IsUploadingState(string state)
    {
        if (string.IsNullOrEmpty(state)) return false;
        var s = state.ToLowerInvariant();
        return s is "stalledup" or "pausedup" or "stoppedup" or "queuedup" or "forcedup" ||
               s.Contains("uploading") ||
               s.Contains("stalledupload") ||
               s.Contains("queuedupload") ||
               s.Contains("pausedupload") ||
               s.Contains("forcedupload");
    }

    /// <summary>
    /// qBittorrent stalled upload only (<c>stalledUP</c>). Queued/paused/forced/active seed reset the clock.
    /// </summary>
    public static bool IsStalledUploadState(string state)
    {
        if (string.IsNullOrEmpty(state)) return false;
        var s = state.ToLowerInvariant();
        return s.Contains("stalledupload") || s == "stalledup";
    }

    /// <summary>
    /// Check if a torrent state indicates downloading.
    /// Matches qBitrr's is_downloading check.
    /// </summary>
    public static bool IsDownloadingState(string state)
    {
        if (string.IsNullOrEmpty(state)) return false;
        var s = state.ToLowerInvariant();
        return s.Contains("downloading") ||
               s.Contains("stalleddownload") ||
               s.Contains("queueddownload") ||
               s.Contains("pauseddownload") ||
               s.Contains("forceddownload") ||
               s.Contains("metadata");
    }

    /// <summary>
    /// Check if a torrent state indicates stopped (not paused).
    /// </summary>
    public static bool IsStoppedState(string state)
    {
        if (string.IsNullOrEmpty(state)) return false;
        var s = state.ToLowerInvariant();
        return s.Contains("stopped");
    }

    private CategorySeedingConfig GetEffectiveSeedingConfig(TorrentInfo torrent, TrackerConfig? tracker)
    {
        var category = GetSeedingConfig(torrent);
        var arr = _config.ArrInstances.Values
            .FirstOrDefault(a => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, a, torrent));
        var effective = SeedingLimitMerge.Merge(category, arr?.Torrent.SeedingMode, tracker);
        _logger.LogTrace("Seeding policy for {Hash}: precedence=category -> positive Arr override -> positive tracker override; category={Category}; tracker={Tracker}; " +
            "categoryRatio={CategoryRatio}; categoryTime={CategoryTime}s; ArrRatio={ArrRatio}; ArrTime={ArrTime}s; trackerRatio={TrackerRatio}; trackerTime={TrackerTime}s; " +
            "effectiveRatio={EffectiveRatio}; effectiveTime={EffectiveTime}s; removalMode={Mode}; " +
            "clientRatioLimit={ClientRatio}; clientSeedLimit={ClientTime}min; clientInactiveLimit={InactiveTime}min",
            torrent.Hash, torrent.Category, tracker == null ? "category fallback" : TrackerLogHost(tracker.Uri),
            category.MaxUploadRatio, category.MaxSeedingTime, arr?.Torrent.SeedingMode?.MaxUploadRatio, arr?.Torrent.SeedingMode?.MaxSeedingTime,
            tracker?.MaxUploadRatio, tracker?.MaxSeedingTime, effective.MaxUploadRatio, effective.MaxSeedingTime, effective.RemoveTorrent,
             torrent.RatioLimit, torrent.SeedingTimeLimit, torrent.InactiveSeedingTimeLimit);
        return effective;
    }

    // Presentation only: policy matching keeps its existing normalization.
    private static string TrackerLogHost(string? url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)) return uri.Host;
        return Uri.TryCreate("https://" + url, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host)
            ? uri.Host : "unknown tracker";
    }

    /// <summary>
    /// Extract the host from a tracker URL for matching.
    /// Matches qBitrr's _extract_tracker_host() function.
    /// </summary>
    public static string ExtractTrackerHost(string url) => TrackerRules.Host(url);

    private bool ClientOwnsCategory(string category, string clientId)
        => category.Length > 0 && _config.GetTorrentClient(clientId) is { Disabled: false }
            && CategoryRoutingHelper.ResolveProcessingCategory(_config, category, clientId) == category;

    private bool OwnsTorrentForCategory(TorrentInfo torrent, string category, string clientId)
        => ClientOwnsCategory(category, clientId)
            && CategoryRoutingHelper.ResolveProcessingCategory(_config, torrent.Category, clientId) == category;

    private bool CanAutomateManagedTorrent(TorrentInfo torrent)
        => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && _config.GetTorrentClient(torrent.ClientInstanceId) is { Disabled: false }
            && CategoryRoutingHelper.ResolveProcessingCategory(_config, torrent.Category, torrent.ClientInstanceId) != null;

    private List<KeyValuePair<string, ITorrentClient>> ConnectedOwners(string category, IReadOnlySet<string>? clientIds)
        => _qbitManager.GetAllClients().Where(pair => (clientIds == null || clientIds.Contains(pair.Key))
            && ClientOwnsCategory(category, pair.Key)).ToList();

    private bool HasConfiguredOwner(string category, IReadOnlySet<string>? clientIds)
        => _config.GetAllTorrentClients().Any(pair => (clientIds == null || clientIds.Contains(pair.Key))
            && ClientOwnsCategory(category, pair.Key));

    private async Task<List<TorrentInfo>> ReadOwnerInventoryAsync(string instanceName, ITorrentClient client, string owner, CancellationToken ct)
    {
        if (!ClientOwnsCategory(owner, instanceName)) return [];
        // Native category filtering varies across qBit versions: fetch all when our own prefix policy allows descendants,
        // and always resolve every returned native category to its actual per-client owner.
        var includeSubcategories = CategoryRoutingHelper.PrefixMatchAllowedForRoute(_config, owner, instanceName);
        var torrents = await ReadInventoryAsync(instanceName, client, includeSubcategories ? null : owner, ct);
        return torrents.Where(t => OwnsTorrentForCategory(t, owner, instanceName)).ToList();
    }

    private void RequireCurrentMaintenanceClient(string id, ITorrentClient client)
    {
        if (client is not RegisteredTorrentClient registered) return;
        registered.RequireCurrentInventory();
        if (!ReferenceEquals(_qbitManager.GetClient(id), registered)) throw new RetiredTorrentClientException();
    }

    public Task<RemovalResult> RemoveCompletedTorrentsAsync(string category, CancellationToken cancellationToken = default)
        => RemoveCompletedTorrentsAsync(category, null, cancellationToken);

    public async Task<RemovalResult> RemoveCompletedTorrentsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default)
    {
        var result = new RemovalResult();
        category = CategoryPathHelper.NormalizeCategory(category);
        var allClients = ConnectedOwners(category, clientIds);
        if (allClients.Count == 0)
        {
            if (HasConfiguredOwner(category, clientIds)) result.Errors.Add("No qBittorrent category owners available");
            return result;
        }

        // Gather completed torrents from all qBit instances for this category
        var arrSection = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        var arr = arrSection == null ? null : _config.ArrInstances[arrSection];
        var allowUnconfirmedImport = arr is { Managed: true, SearchOnly: false, Torrent.RequireImportConfirmationBeforeRemoval: false };
        var completedByInstance = new List<(string instanceName, ITorrentClient client, TorrentInfo torrent)>();
        foreach (var (instanceName, client) in allClients)
        {
            List<TorrentInfo> torrents;
            try
            {
                torrents = await ReadOwnerInventoryAsync(instanceName, client, category, cancellationToken);
                RequireCurrentMaintenanceClient(instanceName, client);
            }
            catch (RetiredTorrentClientException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.DeferredClients.Add(instanceName);
                continue;
            }
            catch (SqliteWriteBusyException)
            {
                result.BusyClients.Add(instanceName);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                _logger.LogWarning(ex, "Unable to read torrent client {Instance}", instanceName);
                result.Errors.Add($"{instanceName}: torrent enumeration failed.");
                continue;
            }
            foreach (var t in torrents)
            {
                if (t.State.Contains("up", StringComparison.OrdinalIgnoreCase) ||
                    (t.State.Contains("paused", StringComparison.OrdinalIgnoreCase) && t.Progress >= 1.0))
                {
                    t.QBitInstanceName = instanceName;
                    completedByInstance.Add((instanceName, client, t));
                }
            }
        }

        result.TorrentsChecked = completedByInstance.Count;
        _logger.LogInformation("H&R Check: Processing {Count} completed torrents in category {Category}", completedByInstance.Count, category);

        foreach (var (instanceName, client, torrent) in completedByInstance)
        {
            if (result.DeferredClients.Contains(instanceName) || torrent.IsAutomationExcluded() || !OwnsTorrentForCategory(torrent, category, instanceName)
                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            {
                result.TorrentsProtected++;
                continue;
            }
            using var logScope = _logger.BeginScope(new Dictionary<string, object>
            {
                ["ClientInstance"] = instanceName,
                ["TorrentCategory"] = torrent.Category,
                ["TorrentHash"] = torrent.Hash
            });
            try
            {
                RequireCurrentMaintenanceClient(instanceName, client);
                _logger.LogDebug("H&R Check: [{Name}] | Ratio[{Ratio:F2}] | SeedingTime[{SeedingTime}s] | State[{State}] | Hash[{Hash}]",
                    torrent.Name, torrent.Ratio, torrent.SeedingTime, torrent.State, torrent.Hash);

                var shouldRemove = await ShouldRemoveTorrentAsync(torrent, cancellationToken);
                RequireCurrentMaintenanceClient(instanceName, client);
                if (!shouldRemove)
                {
                    _logger.LogDebug("H&R: Keeping torrent [{Name}] - does not meet removal criteria | Ratio[{Ratio:F2}] | SeedingTime[{SeedingTime}s]",
                        torrent.Name, torrent.Ratio, torrent.SeedingTime);
                    result.TorrentsProtected++;
                    continue;
                }

                var entry = await TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking()
                    .SingleOrDefaultAsync(cancellationToken);
                var intent = RetirementGuard.Intent(_config, torrent);
                if (entry?.Imported != true && entry?.AutoDeletePendingAddedOn == null
                    && allowUnconfirmedImport && arr != null
                    && OwnsTorrentForCategory(torrent, category, instanceName)
                    && CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)
                    && torrent.Progress == 1 && torrent.ObservedAmountLeft == 0
                    && torrent.CompletionOn > 0 && torrent.ObservedAtUnixSeconds - torrent.CompletionOn >= 60
                    && _safeDeletion != null)
                {
                    var removal = await _safeDeletion.RemoveUnimportedTorrentAsync(torrent, intent, cancellationToken);
                    if (removal.Success) RecordRemoval(instanceName, torrent);
                    else
                    {
                        if (removal.NativeDeletionFailed || removal.ExecutionFailed)
                            throw new IOException(removal.Error ?? "Torrent removal execution did not complete.");
                        TorrentStateCommands.RequireRemovalInspection(torrent, removal.RemovalDecision);
                        if (removal.VerificationIncomplete)
                            throw new TorrentProcessingDeferredException(
                                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { instanceName }, new HashSet<string>());
                        TorrentStateCommands.RequireKnownRoutineOutcome(_dbContext, torrent, includeAwaiting: true);
                        _logger.LogInformation("Keeping unimported torrent [{Name}] on {Client}: {Reason} | Hash[{Hash}]",
                            torrent.Name, instanceName, removal.Error, torrent.Hash);
                        result.TorrentsProtected++;
                    }
                    continue;
                }

                var imported = entry?.Imported == true && entry.AutoDeletePendingAddedOn == null
                    && torrent.AddedOn > 0 && entry.TorrentAddedOn == torrent.AddedOn;
                var current = (await ReadInventoryAsync(instanceName, client, null, cancellationToken, authoritative: false))
                    .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
                if (current != null) current.ClientInstanceId = instanceName;
                var sameCandidate = imported && torrent.Progress == 1 && torrent.ObservedAmountLeft == 0
                    && current != null && current.ObservedAmountLeft == 0
                    && OwnsTorrentForCategory(current, category, instanceName)
                    && !current.IsAutomationExcluded() && SameRemovalCandidate(torrent, current);
                RemovalDecision? preflight = null;
                if (sameCandidate && await TorrentLibraryIdentity.BoundRows(_dbContext, current!, _config).AsNoTracking()
                        .AnyAsync(row => row.Imported && row.AutoDeletePendingAddedOn == null, cancellationToken))
                {
                    preflight = await EvaluateRemovalAsync(current!, intent, cancellationToken);
                    TorrentStateCommands.RequireRemovalInspection(current!, preflight);
                    RequireCurrentMaintenanceClient(instanceName, client);
                }
                if (preflight?.Allowed == true
                    && !FailedTorrentReceipt.BlocksRemoval(_dbContext, current!)
                    && !ImportRescueReceipt.BlocksRemoval(_dbContext, current!, intent))
                {
                    _logger.LogInformation("Seeding removal requested for {Hash}: deleteFiles=false; imported=true; freshCandidate=true", torrent.Hash);
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) continue;
                    var deleted = await TorrentStateCommands.DeleteRecordAsync(_dbContext, client,
                        _config, current!, TorrentStateCommands.Delete, intent, this, cancellationToken, _qbitManager, _sharedFilters);
                    _logger.LogInformation("Seeding removal result for {Hash}: accepted={Accepted}", torrent.Hash, deleted);
                    if (deleted) RecordRemoval(instanceName, torrent);
                    else
                    {
                        TorrentStateCommands.RequireKnownRoutineOutcome(_dbContext, current!, includeAwaiting: true);
                        result.TorrentsProtected++;
                    }
                }
                else
                {
                    var reason = !imported ? "import or post-import cleanup is pending" : current == null ? "torrent absent from fresh inventory"
                        : !sameCandidate ? "torrent metadata changed since evaluation" : "final protection clearance denied";
                    _logger.LogDebug("H&R: Keeping torrent [{Name}] - {Reason} | Hash[{Hash}]", torrent.Name, reason, torrent.Hash);
                    result.TorrentsProtected++;
                }
            }
            catch (NativeTorrentAbsentException) { _stalledUploads.Evict(instanceName, torrent.Hash); }
            catch (RetiredTorrentClientException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.DeferredClients.Add(instanceName);
                result.TorrentsProtected++;
            }
            catch (SqliteWriteBusyException)
            {
                result.BusyClients.Add(instanceName);
                result.TorrentsProtected++;
            }
            catch (TorrentProcessingDeferredException ex)
            {
                result.DeferredClients.UnionWith(ex.RetiredClientIds);
                result.BusyClients.UnionWith(ex.ClientIds.Except(ex.RetiredClientIds, StringComparer.OrdinalIgnoreCase));
                result.TorrentsProtected++;
                // A long full-reference scan was deferred; retry remaining clients in a fresh worker cycle.
                if (!ConfigMutationGuard.HasCycleBudget(TimeSpan.FromMinutes(11)))
                {
                    result.BusyClients.UnionWith(completedByInstance.Select(item => item.instanceName));
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                if (QBittorrentClient.IsRepeatTrackerReadTimeout(instanceName, ex)) continue;
                _logger.LogError(ex, "[{Instance}] Error processing torrent {Hash} for removal", instanceName, torrent.Hash);
                result.Errors.Add($"{torrent.Name}: {ex.Message}");
            }
        }

        return result;

        void RecordRemoval(string instanceName, TorrentInfo torrent)
        {
            _stalledUploads.Evict(instanceName, torrent.Hash);
            result.TorrentsRemoved++;
            result.RemovedHashes.Add(torrent.Hash);
            _logger.LogInformation("H&R Remove: [{Name}] | Reason[Removal criteria met] | Ratio[{Ratio:F2}] | SeedingTime[{SeedingTime}s] | Hash[{Hash}]",
                torrent.Name, torrent.Ratio, torrent.SeedingTime, torrent.Hash);
        }
    }

    public Task UpdateSeedingTagsAsync(string category, CancellationToken cancellationToken = default)
        => UpdateSeedingTagsAsync(category, null, cancellationToken);

    public Task UpdateSeedingTagsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default)
        => UpdateSeedingTagsAsync(category, clientIds, cancellationToken, null);

    internal async Task UpdateSeedingTagsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken,
        IReadOnlySet<TrackerActionScope>? failedActions)
    {
        var failures = new List<Exception>();
        var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        category = CategoryPathHelper.NormalizeCategory(category);
        var clients = ConnectedOwners(category, clientIds);
        if (clients.Count == 0 && HasConfiguredOwner(category, clientIds))
            failures.Add(new IOException("No qBittorrent category owners available"));
        foreach (var (instanceName, client) in clients)
        {
            try
            {
                var torrents = await ReadOwnerInventoryAsync(instanceName, client, category, cancellationToken);
                RequireCurrentMaintenanceClient(instanceName, client);
                if (torrents.Count > 0 && !_config.Settings.Tagless)
                    try { await EnsureTagsExistAsync(client, instanceName, category, cancellationToken); }
                    catch (RetiredTorrentClientException) { throw; }
                    catch (SqliteWriteBusyException) { busy.Add(instanceName); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { failures.Add(ex); }
                var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                async Task RecordFailureAsync(TorrentInfo torrent, string operation, Exception error)
                {
                    if (error is SqliteWriteBusyException) { busy.Add(instanceName); return; }
                    if (error is NativeTorrentAbsentException)
                    {
                        skip.Add(torrent.Hash);
                        _stalledUploads.Evict(instanceName, torrent.Hash);
                        return;
                    }
                    if (error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
                    {
                        skip.Add(torrent.Hash);
                        try
                        {
                            var current = await ReadInventoryAsync(instanceName, client, null, cancellationToken, authoritative: false);
                            if (!current.Any(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)))
                            {
                                _stalledUploads.Evict(instanceName, torrent.Hash);
                                _logger.LogInformation("Torrent {Hash} disappeared from {Instance}; skipping stale seeding inventory", torrent.Hash, instanceName);
                                return;
                            }
                        }
                        catch (RetiredTorrentClientException)
                        {
                            failures.Add(error); // The earlier failure still lacks a verified disposition.
                            throw;
                        }
                        catch (SqliteWriteBusyException)
                        {
                            busy.Add(instanceName); // Retain the original unresolved 404 below.
                        }
                        catch (Exception refreshError) when (refreshError is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(refreshError))
                        {
                            error = new AggregateException("Unable to verify torrent disappearance against fresh inventory.", error, refreshError);
                        }
                    }
                    if (QBittorrentClient.IsRepeatTrackerReadTimeout(instanceName, error)) return;
                    failures.Add(error);
                    _logger.LogError(error, "Error in {Operation} for torrent {Hash} on {Instance}", operation, torrent.Hash, instanceName);
                }

                foreach (var torrent in torrents) torrent.QBitInstanceName = instanceName;
                var completedTorrents = torrents.Where(t =>
                    t.Progress >= 1.0 &&
                    !t.IsAutomationExcluded() &&
                    !HasTag(t, FreeSpacePausedTag)
                ).ToList();

                foreach (var torrent in completedTorrents)
                {
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;
                    if (!OwnsTorrentForCategory(torrent, category, instanceName)) continue;
                    try
                    {
                        RequireCurrentMaintenanceClient(instanceName, client);
                        await UpdateSingleTorrentSeedingTagAsync(client, torrent, cancellationToken);
                    }
                    catch (RetiredTorrentClientException) { throw; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        await RecordFailureAsync(torrent, "seeding tag update", ex);
                    }
                }

                // §3.1 / §3.2: Tracker actions and message scanning for managed torrents.
                busy.UnionWith(await CollectTrackerObservationsAsync(CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) ?? "",
                    instanceName, async () =>
                {
                    foreach (var torrent in torrents.Where(t => !t.IsAutomationExcluded()))
                    {
                        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;
                        if (skip.Contains(torrent.Hash) || !OwnsTorrentForCategory(torrent, category, instanceName)
                            || failedActions?.Contains(TrackerActionScope.From(torrent)) == true) continue;
                        try
                        {
                            RequireCurrentMaintenanceClient(instanceName, client);
                            await ApplyTrackerActionsAsync(client, torrent, cancellationToken);
                        }
                        catch (RetiredTorrentClientException) { throw; }
                        catch (TorrentProcessingDeferredException ex)
                        {
                            deferred.UnionWith(ex.RetiredClientIds);
                            busy.UnionWith(ex.ClientIds.Except(ex.RetiredClientIds, StringComparer.OrdinalIgnoreCase));
                            continue;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && (ex is NativeTorrentAbsentException || !AutomationInventoryObservation.IsConfigurationDeferral(ex)))
                        {
                            await RecordFailureAsync(torrent, "tracker actions", ex);
                            continue; // An ambiguous tracker mutation must not be repeated in the message pass.
                        }
                        if (skip.Contains(torrent.Hash) || !OwnsTorrentForCategory(torrent, category, instanceName)) continue;
                        try
                        {
                            RequireCurrentMaintenanceClient(instanceName, client);
                            await ProcessTrackerMessagesAsync(client, torrent, cancellationToken);
                        }
                        catch (RetiredTorrentClientException) { throw; }
                        catch (Exception ex) when (ex is not OperationCanceledException && (ex is NativeTorrentAbsentException || !AutomationInventoryObservation.IsConfigurationDeferral(ex)))
                        {
                            await RecordFailureAsync(torrent, "tracker message processing", ex);
                        }
                    }
                }, cancellationToken));
                RequireCurrentMaintenanceClient(instanceName, client);
            }
            catch (RetiredTorrentClientException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                deferred.Add(instanceName);
            }
            catch (SqliteWriteBusyException) { busy.Add(instanceName); }
            catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                failures.Add(ex);
                _logger.LogError(ex, "Error updating seeding tags for instance '{Instance}' category {Category}", instanceName, category);
            }
        }
        if (deferred.Count > 0 || busy.Count > 0)
        {
            var retirement = new TorrentProcessingDeferredException(deferred.Concat(busy).ToHashSet(StringComparer.OrdinalIgnoreCase), deferred);
            if (failures.Count == 0) throw retirement;
            failures.Add(retirement);
        }
        if (failures.Count > 0) throw new AggregateException("Some seeding maintenance could not be completed.", failures);
    }

    private bool HasAmbiguousCategoryProtection(TorrentInfo torrent)
        => _config.GetTorrentClient(torrent.ClientInstanceId) is { } client
            && CategoryPathHelper.HasAmbiguousSeedingProtection(client.CategorySeeding, torrent.Category, client.MatchSubcategories);

    internal bool HasConfiguredProtection(TorrentInfo torrent) =>
        HasAmbiguousCategoryProtection(torrent) || TrackerRules.ForTorrent(_config, torrent)
            .Any(t => t.Protection?.Resolve().Enabled == true) || GetSeedingConfig(torrent).Protection?.Resolve().Enabled == true;

    internal Task ReconcileProtectionLimitsAsync(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers, CancellationToken ct) =>
        ReconcileProtectionLimitsFromDecisionsAsync(torrent, GetProtectionDecisions(torrent, trackers, observe: true), ct);

    private static bool ValidRatioLimit(double? value) => value.HasValue && double.IsFinite(value.Value)
        && (value.Value is -2 or -1 || value.Value >= 0);
    private static bool ValidTimeLimit(long? value) => value is >= -2;
    private static bool NativeLimitsKnown(TorrentInfo torrent) => ValidRatioLimit(torrent.ReportedRatioLimit)
        && ValidTimeLimit(torrent.ReportedSeedingTimeLimit)
        && (ValidTimeLimit(torrent.InactiveSeedingTimeLimit) || torrent.InactiveSeedingTimeLimit == null && torrent.HasVerifiedNoInactiveSeedingTimeLimit);
    private static bool NativeLimitsUnlimited(TorrentInfo torrent) => NativeLimitsKnown(torrent)
        && torrent.ReportedRatioLimit == -1 && torrent.ReportedSeedingTimeLimit == -1
        && torrent.InactiveSeedingTimeLimit is null or -1;

    internal async Task ReconcileProtectionLimitsFromDecisionsAsync(TorrentInfo torrent, IReadOnlyList<ProtectionDecision> decisions, CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var cycle = _config.BeginCycle(ct);
        ct = cycle.Token;
        if (torrent.IsAutomationExcluded() || torrent.AddedOn <= 0 || !NativeLimitsKnown(torrent)) return;
        var client = GetClient(torrent);
        if (client == null || !client.Capabilities.PerTorrentLimits || !_config.IsOperationCurrent()) return;
        await ReconcileNativePolicyAsync(client, torrent, ct);
        var key = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, torrent.EndpointBinding == null
            ? "native-limits" : "native-limits:" + torrent.EndpointBinding);
        var saved = _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data);
        var previous = await saved.SingleOrDefaultAsync(ct);
        var state = previous == null ? new ProtectionObservation()
            : Newtonsoft.Json.JsonConvert.DeserializeObject<ProtectionObservation>(previous)
                ?? throw new InvalidDataException("Invalid native-limit protection receipt.");
        if (state.AddedOn != torrent.AddedOn) state = new();
        bool HasPrior() => state.PreviousRatioLimit.HasValue || state.PreviousTimeLimit.HasValue
            || state.PreviousInactiveTimeLimit.HasValue;
        bool Blocked(TorrentInfo target, IReadOnlyList<ProtectionDecision> evidence)
            => (target.IsPrivate != false || HasConfiguredProtection(target))
                && (evidence.Count == 0 || evidence.Any(d => d.State != "eligible"));
        if (Blocked(torrent, decisions) ? NativeLimitsUnlimited(torrent) : !HasPrior()) return;

        // Only candidates that may need a mutation get additional fresh tracker and identity reads.
        var current = await ReadMutationTargetAsync(client, torrent, ct);
        if (current == null || !NativeLimitsKnown(current)) return;
        var trackers = await ReadTrackerEvidenceAsync(client, current, ct, readPrivacy: true);
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(GetClient(torrent), client)) return;
        var blocked = Blocked(current, GetProtectionDecisions(current, trackers));

        bool KnownOriginalRatio() => ValidRatioLimit(state.PreviousRatioLimit)
            && (state.NativeLimitsObserved || state.PreviousRatioLimit != 0);
        bool KnownOriginalTime() => ValidTimeLimit(state.PreviousTimeLimit)
            && (state.NativeLimitsObserved || state.PreviousTimeLimit != 0);
        bool SameOriginals() => current.ReportedRatioLimit == state.PreviousRatioLimit
            && current.ReportedSeedingTimeLimit == state.PreviousTimeLimit
            && (!current.InactiveSeedingTimeLimit.HasValue || state.PreviousInactiveTimeLimit == null
                || current.InactiveSeedingTimeLimit == state.PreviousInactiveTimeLimit);
        bool Current() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(GetClient(torrent), client);
        string? claim = null;
        async Task<bool> ClaimAsync()
        {
            state.NativeLimitAttempt = Guid.NewGuid().ToString("N");
            var value = Newtonsoft.Json.JsonConvert.SerializeObject(state);
            if (!Current() || await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {value})
                    ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data WHERE Data={previous ?? ""}
                    """, ct) != 1) return false;
            claim = value;
            return true;
        }

        // Snapshot value equality also protects against adapters reusing the same mutable torrent object.
        static object LimitScope(TorrentInfo target) => new
        {
            target.Hash,
            target.ClientInstanceId,
            target.EndpointBinding,
            target.AddedOn,
            target.Category,
            target.SavePath,
            target.ContentPath,
            target.Tags,
            target.SuperSeeding,
            target.AutoManaged,
            target.Tracker,
            target.HasObservedCategory,
            target.HasObservedTags,
            target.HasObservedSuperSeeding,
            target.ReportedHasMetadata,
            target.ReportedRatioLimit,
            target.ReportedSeedingTimeLimit,
            target.InactiveSeedingTimeLimit,
            target.HasVerifiedNoInactiveSeedingTimeLimit,
            target.ShareLimitAction,
            target.ShareLimitsMode,
            target.EffectiveRatioLimit,
            target.EffectiveSeedingTimeLimit,
            target.EffectiveInactiveSeedingTimeLimit
        };
        static object Payload(TorrentInfo target) => new { target.Progress, target.CompletionOn, target.ObservedAmountLeft, target.ObservedDownloaded };
        var expectedScope = LimitScope(current);
        var expectedPayload = Payload(current);
        List<TorrentTracker>? freshTrackers = null;
        (double Ratio, long SeedingTime, long? Uploaded, bool? IsPrivate)? authorized = null;
        bool ReceiptCurrent() => Current() && saved.SingleOrDefault() == (claim ?? previous);
        bool SameScope(TorrentInfo target) => !target.IsAutomationExcluded() && NativeLimitsKnown(target)
            && expectedScope.Equals(LimitScope(target)) && (blocked || expectedPayload.Equals(Payload(target)));
        async Task<bool> AuthorizeAsync(TorrentInfo candidate, CancellationToken token)
        {
            if (!SameScope(candidate) || !ReceiptCurrent()) return false;
            freshTrackers = await ReadTrackerEvidenceAsync(client, candidate, token, readPrivacy: true);
            if (!SameScope(candidate) || !ReceiptCurrent() || Blocked(candidate, GetProtectionDecisions(candidate, freshTrackers)) != blocked)
                return false;
            authorized = (candidate.Ratio, candidate.SeedingTime, candidate.ObservedUploaded, candidate.IsPrivate);
            return true;
        }
        bool FinalCheck(TorrentInfo latest)
        {
            if (authorized is not { } proof || freshTrackers == null || !SameScope(latest) || !ReceiptCurrent()
                || latest.IsPrivate.HasValue && latest.IsPrivate != proof.IsPrivate
                || proof.Ratio >= 0 && (!double.IsFinite(latest.Ratio) || latest.Ratio < proof.Ratio)
                || proof.Uploaded.HasValue && (!latest.ObservedUploaded.HasValue || latest.ObservedUploaded < proof.Uploaded))
                return false;
            latest.IsPrivate ??= proof.IsPrivate;
            if (latest.SeedingTime < 0 && latest.HasVerifiedNoInactiveSeedingTimeLimit && proof.SeedingTime >= 0)
                latest.SeedingTime = proof.SeedingTime;
            return (proof.SeedingTime < 0 || latest.SeedingTime >= proof.SeedingTime)
                && Blocked(latest, GetProtectionDecisions(latest, freshTrackers)) == blocked && ReceiptCurrent();
        }
        async Task ForgetAsync()
        {
            if (previous == null || !ReceiptCurrent()) return;
            var candidate = await ReadMutationTargetAsync(client, current, ct);
            if (candidate == null || !await AuthorizeAsync(candidate, ct)) return;
            var latest = await ReadMutationTargetAsync(client, current, ct);
            if (latest != null && FinalCheck(latest))
                await MaintenancePersistence.FinishClaimAsync(_dbContext, key, previous, null);
        }

        if (blocked)
        {
            if (NativeLimitsUnlimited(current)) return;
            // Keep the original value where our previous request already cleared that component.
            // Legacy zero values cannot be distinguished from absent evidence unless observed now.
            var hadPrior = HasPrior();
            if (hadPrior && (current.ReportedRatioLimit == -1 && !KnownOriginalRatio()
                || current.ReportedSeedingTimeLimit == -1 && !KnownOriginalTime()
                || state.PreviousInactiveTimeLimit.HasValue && !ValidTimeLimit(state.PreviousInactiveTimeLimit)))
                return;
            state.AddedOn = current.AddedOn;
            if (!hadPrior || current.ReportedRatioLimit != -1) state.PreviousRatioLimit = current.ReportedRatioLimit;
            if (!state.PreviousTimeLimit.HasValue || current.ReportedSeedingTimeLimit != -1) state.PreviousTimeLimit = current.ReportedSeedingTimeLimit;
            if (!state.PreviousInactiveTimeLimit.HasValue || current.InactiveSeedingTimeLimit is not null and not -1)
                state.PreviousInactiveTimeLimit = current.InactiveSeedingTimeLimit;
            state.NativeLimitsObserved = true;
            if (!await ClaimAsync() || !Current()) return;
            if (!await RegisteredTorrentClient.SetProtectedShareLimitsAsync(client, current, -1, -1,
                current.InactiveSeedingTimeLimit.HasValue ? -1 : null, AuthorizeAsync, FinalCheck, ct))
                _logger.LogWarning("Unable to clear conflicting native stop limits for {Hash}; protection remains active", torrent.Hash);
        }
        else if (HasPrior())
        {
            if (!KnownOriginalRatio() || !KnownOriginalTime()
                || state.PreviousInactiveTimeLimit.HasValue && !ValidTimeLimit(state.PreviousInactiveTimeLimit))
                return;
            // If a verified old client no longer supports an originally observed field, retain that receipt
            // until a compatible version can restore it; still restore the supported ratio/time.
            if (SameOriginals())
            {
                if (state.PreviousInactiveTimeLimit == null || current.InactiveSeedingTimeLimit.HasValue) await ForgetAsync();
                return;
            }
            // A partial clearing/restoration can be recovered, but any third value is a user edit.
            if ((current.ReportedRatioLimit != -1 && current.ReportedRatioLimit != state.PreviousRatioLimit)
                || (current.ReportedSeedingTimeLimit != -1 && current.ReportedSeedingTimeLimit != state.PreviousTimeLimit)
                || (state.PreviousInactiveTimeLimit.HasValue && current.InactiveSeedingTimeLimit.HasValue
                    && current.InactiveSeedingTimeLimit != -1 && current.InactiveSeedingTimeLimit != state.PreviousInactiveTimeLimit))
            { await ForgetAsync(); return; }
            if (!await ClaimAsync() || !Current()) return;
            var restoreInactive = current.InactiveSeedingTimeLimit.HasValue ? state.PreviousInactiveTimeLimit ?? current.InactiveSeedingTimeLimit : null;
            if (!await DispatchNativePolicyAsync(client, current, TorrentStateCommands.NativeShareLimit,
                new(Ratio: state.PreviousRatioLimit!.Value, SeedingMinutes: state.PreviousTimeLimit!.Value, InactiveMinutes: restoreInactive),
                () => RegisteredTorrentClient.SetProtectedShareLimitsAsync(client, current, state.PreviousRatioLimit!.Value,
                    state.PreviousTimeLimit!.Value, restoreInactive, AuthorizeAsync, FinalCheck, ct), ct))
                _logger.LogWarning("Unable to restore native stop limits for {Hash}; original limits remain pending", torrent.Hash);
        }
    }

    /// <summary>
    /// Apply rate limits to a torrent.
    /// Note: qBitrr removed set_share_limits from tracker processing - limits are set per-torrent.
    /// </summary>
    public async Task ApplySeedingLimitsAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        if (torrent.IsAutomationExcluded() || !CanAutomateManagedTorrent(torrent)) return;
        var client = GetClient(torrent);
        if (client == null || !client.Capabilities.PerTorrentLimits) return;

        var trackerConfigs = GetTrackerList(torrent);
        var trackerRateOverrides = trackerConfigs.Any(rule => rule.DownloadRateLimit > 0 || rule.UploadRateLimit > 0);
        IReadOnlyList<TorrentTracker> trackerEvidence = [];
        if (!torrent.IsPrivate.HasValue || torrent.SeedingTime < 0 && HasConfiguredProtection(torrent))
        {
            try
            {
                await TrackerObservation.RefreshPropertiesAsync(client, torrent, cancellationToken, readPrivacy: true, readSeedingTime: HasConfiguredProtection(torrent));
            }
            catch (NativeTorrentAbsentException) { throw; }
            catch (RetiredTorrentClientException) { throw; }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Error getting privacy evidence for torrent {Hash}", torrent.Hash);
            }
        }
        if (trackerConfigs.Count > 0 || torrent.IsPrivate != false || HasConfiguredProtection(torrent))
        {
            try
            {
                trackerEvidence = await ReadTrackerEvidenceAsync(client, torrent, cancellationToken);
            }
            catch (RetiredTorrentClientException) { throw; }
            catch (Exception ex) when (!trackerRateOverrides && ex is not OperationCanceledException
                && !AutomationInventoryObservation.IsConfigurationDeferral(ex) && !QBittorrentClient.IsTrackerReadTimeout(ex))
            {
                _logger.LogWarning(ex, "Error getting tracker evidence for torrent {Hash}", torrent.Hash);
            }
        }
        var trackerConfig = SelectTrackerConfig(trackerConfigs, trackerEvidence);
        var config = GetEffectiveSeedingConfig(torrent, trackerConfig);

        Exception? failure = null;
        async Task<bool> ApplyRateAsync(string direction, Func<CategorySeedingConfig, int> getLimit, bool mayOverride,
            Func<string, long, CancellationToken, Task<bool>> setLimit)
        {
            var limit = getLimit(config);
            if (limit < 0 && !mayOverride) return true;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = await ReadMutationTargetAsync(client, torrent, cancellationToken);
                if (current != null && mayOverride)
                {
                    var observedTracker = current.Tracker;
                    var evidence = await ReadTrackerEvidenceAsync(client, current, cancellationToken);
                    var latest = await ReadMutationTargetAsync(client, current, cancellationToken);
                    if (latest != null && latest.Tracker != observedTracker)
                        throw new ConfigurationBusyException("Tracker changed during rate policy inspection.", transient: true);
                    current = latest;
                    if (current != null)
                        limit = getLimit(GetEffectiveSeedingConfig(current, SelectTrackerConfig(GetTrackerList(current), evidence)));
                }
                if (current == null)
                {
                    if (failure != null && !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client))
                        throw new RetiredTorrentClientException();
                    if (failure != null && (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()))
                        throw new ConfigurationBusyException("Rate limit update deferred for configuration change.");
                    return false;
                }
                if (limit < 0) return true;
                using var observation = FailureObservation.Begin();
                var accepted = await setLimit(torrent.Hash, limit > 0 ? limit * 1024L : -1, cancellationToken);
                _logger.LogInformation("{Direction} limit requested for '{Name}': {Limit} KB/s, accepted={Accepted}", direction, torrent.Name, limit, accepted);
                if (!accepted)
                {
                    if (observation.Failure is { } diagnosis) throw new DependencyHttpException(diagnosis);
                    throw new IOException($"Torrent client did not confirm the configured {direction} rate limit.");
                }
                return true;
            }
            catch (Exception ex) when (ex is RetiredTorrentClientException or SqliteWriteBusyException || AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                if (failure == null) throw;
                cancellationToken.ThrowIfCancellationRequested();
                var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId };
                throw new AggregateException("Rate limit update failed before processing was deferred.", failure,
                    new TorrentProcessingDeferredException(deferred, ex is RetiredTorrentClientException ? deferred : new HashSet<string>()));
            }
            catch (MutationNotDispatchedException ex)
            {
                if (failure == null) throw;
                throw new AggregateException("Rate limit update failed before the next request could be dispatched.", failure, ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to set {Direction} limit for '{Name}'", direction, torrent.Name);
                if (failure != null)
                {
                    // A shared 404 still requires the caller's authoritative disappearance check.
                    if (failure is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound }
                        || ex is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound })
                        throw new AggregateException("Configured torrent rate limits could not be confirmed.", failure, ex);
                }
                else failure = ex;
                return true;
            }
        }

        if (await ApplyRateAsync("download", policy => policy.DownloadRateLimitPerTorrent,
            trackerConfigs.Any(rule => rule.DownloadRateLimit > 0), client.SetDownloadLimitAsync))
            await ApplyRateAsync("upload", policy => policy.UploadRateLimitPerTorrent,
                trackerConfigs.Any(rule => rule.UploadRateLimit > 0), client.SetUploadLimitAsync);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private async Task<(TorrentInfo Current, bool MeetsRequirements)?> ReadSeedingTagDecisionAsync(
        ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var current = await ReadMutationTargetAsync(client, torrent, ct);
        if (current == null || !CanAutomateManagedTorrent(current) || current.Progress < 1 || HasTag(current, FreeSpacePausedTag)) return null;
        await TrackerObservation.RefreshPropertiesAsync(client, current, ct, readSeedingTime: true);
        IReadOnlyList<TorrentTracker> announces = _config.Settings.TrackerRules is { Count: > 0 }
            ? await ReadTrackerEvidenceAsync(client, current, ct) : [];
        var observedSeedingTime = current.SeedingTime;
        current = await ReadMutationTargetAsync(client, current, ct);
        if (current == null || !CanAutomateManagedTorrent(current) || current.Progress < 1 || HasTag(current, FreeSpacePausedTag)) return null;
        if (current.SeedingTime < 0) current.SeedingTime = observedSeedingTime;
        var stats = GetSeedingStats(current, announces);
        return (current, stats.MeetsTimeRequirement && stats.MeetsRatioRequirement);
    }

    private async Task UpdateSingleTorrentSeedingTagAsync(
        ITorrentClient client, TorrentInfo torrent, CancellationToken cancellationToken)
    {
        var decision = await ReadSeedingTagDecisionAsync(client, torrent, cancellationToken);
        if (decision is not { } inspected) return;
        var (current, meetsRequirements) = inspected;
        if (meetsRequirements == HasTag(current, AllowedSeedingTag)) return;

        if (_config.Settings.Tagless || !client.Capabilities.Tags)
        {
            var changed = await TorrentLibraryIdentity.BoundRows(_dbContext, current, _config)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AllowedSeeding, meetsRequirements), cancellationToken);
            if (changed == 0) return;
        }
        else
        {
            var deferred = false;
            async Task<bool> CanDispatchAsync()
            {
                var latest = await ReadSeedingTagDecisionAsync(client, current, cancellationToken);
                deferred = latest is not { } verified || verified.MeetsRequirements != meetsRequirements
                    || HasTag(verified.Current, AllowedSeedingTag) == meetsRequirements;
                return !deferred;
            }
            List<string> tags = meetsRequirements ? [AllowedSeedingTag] : TorrentTags.ForRemoval(current.Tags, AllowedSeedingTag);
            var accepted = client is RegisteredTorrentClient registered
                ? await registered.UpdateVerifiedTagsAsync(current.Hash, tags, meetsRequirements, CanDispatchAsync, cancellationToken)
                : meetsRequirements ? await client.AddTagsAsync([current.Hash], tags, cancellationToken)
                    : await client.RemoveTagsAsync([current.Hash], tags, cancellationToken);
            if (deferred) return;
            if (!accepted) throw new IOException("Torrent client rejected the seeding tag update.");
        }
        _logger.LogInformation("AllowedSeeding updated for torrent {Name}: {Allowed} (Tagless={Tagless})",
            current.Name, meetsRequirements, _config.Settings.Tagless);
    }

    private bool HasTag(TorrentInfo torrent, string tag)
    {
        // §1.6 Tagless mode: map tag names to TorrentLibrary DB columns.
        // Tagless mode still honors the canonical and legacy manual-ignore tags.
        if (_config.Settings.Tagless || _qbitManager.GetClient(torrent.QBitInstanceName)?.Capabilities.Tags == false)
        {
            if (tag == IgnoredTag)
                return HasQbitTag(torrent, IgnoredTag);
            if (tag == FreeSpacePausedTag) return FreeSpacePauseGuard.IsTaglessMarked(_dbContext, torrent);
            var dbEntry = TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking().FirstOrDefault();
            if (dbEntry == null) return false;
            return tag switch
            {
                AllowedSeedingTag => dbEntry.AllowedSeeding,
                FreeSpacePausedTag => dbEntry.FreeSpacePaused,
                _ => false
            };
        }

        return HasQbitTag(torrent, tag);
    }

    private static bool HasQbitTag(TorrentInfo torrent, string tag) => TorrentTags.Has(torrent.Tags, tag);

    private async Task EnsureTagsExistAsync(ITorrentClient client, string instanceName, string owner, CancellationToken cancellationToken)
    {
        if (!client.Capabilities.Tags) return;
        try
        {
            var existingTags = await client.GetTagsAsync(cancellationToken);
            var tagsToCreate = new List<string>();

            if (!existingTags.Contains(AllowedSeedingTag, StringComparer.OrdinalIgnoreCase))
                tagsToCreate.Add(AllowedSeedingTag);

            if (tagsToCreate.Count > 0 && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                && ClientOwnsCategory(owner, instanceName) && ReferenceEquals(_qbitManager.GetClient(instanceName), client))
            {
                if (!await client.CreateTagsAsync(tagsToCreate, cancellationToken)) throw new IOException("Torrent client rejected tag creation.");
                _logger.LogInformation("Created tags: {Tags}", string.Join(", ", tagsToCreate));
            }
        }
        catch (RetiredTorrentClientException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to ensure tags exist");
            throw;
        }
    }

    /// <summary>Pre-create tracker tags on the clients where the rules apply.</summary>
    public async Task<bool> EnsureAllTrackerTagsExistAsync(CancellationToken cancellationToken = default)
    {
        var succeeded = true;
        foreach (var (id, client) in _qbitManager.GetAllClients())
        {
            if (!client.Capabilities.Tags) continue;
            var tags = TrackerRules.ForClient(_config, id).Concat(_config.ArrInstances
                    .Where(pair => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, pair.Value,
                        new TorrentInfo { ClientInstanceId = id, Category = pair.Value.Category }))
                    .SelectMany(pair => TrackerRules.ForIntegration(_config, pair.Key, pair.Value)))
                .SelectMany(rule => rule.AddTags).Where(tag => !string.IsNullOrWhiteSpace(tag))
                .SelectMany(tag => tag.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(tag => !TorrentInfo.IsReservedAutomationTag(tag)).Select(TorrentTags.Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (tags.Count == 0) continue;
            try
            {
                var existing = await client.GetTagsAsync(cancellationToken);
                var toCreate = tags.Where(t => !existing.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
                if (toCreate.Count > 0)
                {
                    if (await client.CreateTagsAsync(toCreate, cancellationToken))
                        _logger.LogInformation("Pre-created tracker tags on qBit: {Tags}", string.Join(", ", toCreate));
                    else
                        succeeded = false;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                succeeded = false;
                _logger.LogWarning(ex, "Failed to pre-create tracker tags");
            }
        }
        return succeeded;
    }

    /// <summary>
    /// Public entry point for tracker actions, callable from TorrentProcessor pre-step.
    /// In qBitrr this runs for EVERY torrent BEFORE the state machine.
    /// </summary>
    public async Task ApplyTrackerActionsForTorrentAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        if (torrent.IsAutomationExcluded() || !CanAutomateManagedTorrent(torrent)) return;
        var client = _qbitManager.GetClient(torrent.QBitInstanceName);
        if (client == null) return;

        var scan = _trackerScan.Value;
        async Task<bool> RunAsync(Func<Task> work)
        {
            try { await work(); return true; }
            catch (SqliteWriteBusyException) when (scan != null)
            {
                scan.BusyClients.Add(torrent.ClientInstanceId);
                scan.FailedActions?.Add(TrackerActionScope.From(torrent));
                if (scan.FailedActions != null) throw;
                return false;
            }
            catch (Exception ex) when (scan == null && QBittorrentClient.IsTrackerReadTimeout(ex)
                && !QBittorrentClient.IsTrackerReadTimeout(ex, duringPassOnly: true))
            {
                // A standalone inspection has no cycle outcome to fail; preserve its existing independent observation.
                _logger.LogError(ex, "Tracker inspection timed out for {Hash}", torrent.Hash);
                return true;
            }
            catch
            {
                scan?.FailedActions?.Add(TrackerActionScope.From(torrent));
                throw;
            }
        }
        if (await RunAsync(() => ApplyTrackerActionsAsync(client, torrent, cancellationToken)))
            await RunAsync(() => ProcessTrackerMessagesAsync(client, torrent, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<int> GetQueueSortAnnouncePriorityAsync(TorrentInfo torrent, CancellationToken cancellationToken = default)
    {
        try
        {
            var cfg = await GetTrackerConfigAsync(torrent, cancellationToken);
            return cfg?.Priority ?? -100;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Queue sort announce priority failed for {Hash}", torrent.Hash);
            return -100;
        }
    }

    /// <inheritdoc />
    public async Task<int> GetTorrentQueueSortPriorityAsync(
        TorrentInfo torrent,
        IReadOnlyDictionary<string, int> tagToPriorityMax,
        CancellationToken cancellationToken = default)
    {
        var announcePri = await GetQueueSortAnnouncePriorityAsync(torrent, cancellationToken);
        if (tagToPriorityMax == null || tagToPriorityMax.Count == 0)
            return announcePri;

        var present = TorrentTags.Split(torrent.Tags).Select(TorrentTags.Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tagPriority = tagToPriorityMax.Where(pair => present.Contains(TorrentTags.Canonical(pair.Key)))
            .Select(pair => pair.Value).DefaultIfEmpty(-100).Max();
        return tagPriority > -100 ? Math.Max(tagPriority, announcePri) : announcePri;
    }

    /// <summary>
    /// §3.1: Apply per-tracker-config actions (RemoveIfExists, AddTrackerIfMissing, AddTags).
    /// Iterates the merged tracker list and applies each action for the trackers that match/don't match.
    /// </summary>
    private async Task ApplyTrackerActionsAsync(
        ITorrentClient client,
        TorrentInfo torrent,
        CancellationToken ct)
    {
        await ReconcileNativePolicyAsync(client, torrent, ct);
        var trackers = GetTrackerList(torrent);
        static bool HasActions(TrackerConfig t) => t.RemoveIfExists || t.AddTrackerIfMissing || t.AddTags.Count > 0 || t.SuperSeedMode.HasValue;
        if (!trackers.Any(HasActions)) return;

        var torrentTrackers = await ReadTrackerEvidenceAsync(client, torrent, ct);
        var actionTrackers = SeedingLimitMerge.MatchingTrackers(trackers, rule => MatchesTracker(rule, torrentTrackers), includeUnmatched: true)
            .Where(HasActions).ToList();
        var applicableTrackers = TrackerRecovery.WithoutLostRegistrations(torrentTrackers);

        var existingTagSet = (torrent.Tags ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => TorrentTags.Canonical(t.Trim()))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tagsToAdd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removedTrackerOrigins = new HashSet<TrackerConfig>();
        static IEnumerable<string> ConfiguredTags(TrackerConfig rule) => rule.AddTags
            .SelectMany(value => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(TorrentTags.Canonical);
        bool? superSeedMode = null;

        foreach (var cfg in actionTrackers)
        {
            var cfgHost = ExtractTrackerHost(cfg.Uri ?? "");
            if (string.IsNullOrEmpty(cfgHost)) continue;

            // Removing a tracker targets the explicitly configured URI host, not equivalent alternate endpoints.
            var matchingTrackers = torrentTrackers.Where(t => t.Tier >= 0 &&
                TrackerHostMatches(ExtractTrackerHost(t.Url), cfgHost)).ToList();
            var isPresent = MatchesTracker(cfg, torrentTrackers);
            if (cfg.RemoveIfExists && matchingTrackers.Count > 0
                && await RemoveAnnounceUrlsAsync(client, torrent, matchingTrackers.Select(t => t.Url).ToList(), ct))
                removedTrackerOrigins.Add(cfg);

            // AddTrackerIfMissing: torrent lacks this tracker → inject it
            if (client.Capabilities.TrackerMutation && cfg.AddTrackerIfMissing && !cfg.RemoveIfExists && !isPresent && !string.IsNullOrEmpty(cfg.Uri))
            {
                var current = await ReadMutationTargetAsync(client, torrent, ct);
                if (current == null) return;
                _logger.LogInformation("AddTrackerIfMissing: adding tracker host {Host} to [{Name}]", TrackerLogHost(cfg.Uri), torrent.Name);
                await RequireTrackerMutationAsync(() => DispatchNativePolicyAsync(client, current, TorrentStateCommands.NativeTrackerAdd,
                    TrackerPolicyTarget([cfg.Uri]), () => client.AddTrackersAsync(current.Hash, [cfg.Uri], ct), ct), "addition");
                _logger.LogInformation("Client accepted tracker addition for {Hash} on {Client}", torrent.Hash, torrent.ClientInstanceId);
            }

            // AddTags: active tracker match → queue user-defined tags
            if (cfg.AddTags.Count > 0 && isPresent)
                tagsToAdd.UnionWith(ConfiguredTags(cfg));

            if (cfg.SuperSeedMode.HasValue && MatchesTracker(cfg, applicableTrackers)) superSeedMode ??= cfg.SuperSeedMode.Value;
        }
        if (client.Capabilities.SuperSeeding && superSeedMode.HasValue && torrent.SuperSeeding != superSeedMode.Value)
        {
            var current = await ReadMutationTargetAsync(client, torrent, ct);
            if (current == null) return;
            if (current.SuperSeeding != superSeedMode.Value)
                await RequireTrackerMutationAsync(() => DispatchNativePolicyAsync(client, current, TorrentStateCommands.NativeSuperSeed,
                    new(SuperSeeding: superSeedMode.Value), () => client.SetSuperSeedingAsync(current.Hash, superSeedMode.Value, ct), ct), "super-seeding update");
            torrent.SuperSeeding = superSeedMode.Value;
            _logger.LogInformation("Client accepted super-seeding update for {Hash} on {Client}: enabled={Enabled}", torrent.Hash, torrent.ClientInstanceId, superSeedMode.Value);
        }

        // Apply new tags (only add, never remove — qBitrr pattern)
        var newTags = tagsToAdd.Where(t => !existingTagSet.Contains(t) && !TorrentInfo.IsReservedAutomationTag(t)).ToList();
        if (client.Capabilities.Tags && newTags.Count > 0)
        {
            if (await ReadMutationTargetAsync(client, torrent, ct) == null) return;
            _logger.LogInformation("AddTags: adding {Tags} to [{Name}]", string.Join(", ", newTags), torrent.Name);
            var deferred = false;
            var checkedTarget = false;
            async Task<bool> CanDispatchAsync()
            {
                checkedTarget = true;
                var current = await ReadMutationTargetAsync(client, torrent, ct);
                if (current == null) { deferred = true; return false; }
                var freshTrackers = await ReadTrackerEvidenceAsync(client, current, ct);
                var applicableTags = SeedingLimitMerge.MatchingTrackers(trackers, rule => MatchesTracker(rule, freshTrackers))
                    .Where(HasActions).Concat(removedTrackerOrigins).SelectMany(ConfiguredTags).ToHashSet(StringComparer.OrdinalIgnoreCase);
                deferred = !newTags.All(applicableTags.Contains) || await ReadMutationTargetAsync(client, current, ct) == null;
                return !deferred;
            }
            using var observation = FailureObservation.Begin();
            var accepted = client is RegisteredTorrentClient registered
                ? await registered.UpdateVerifiedTagsAsync(torrent.Hash, newTags, true, CanDispatchAsync, ct)
                : await client.AddTagsAsync([torrent.Hash], newTags, ct);
            if (deferred) return;
            if (!accepted)
            {
                if (observation.Failure is { } diagnosis) throw new DependencyHttpException(diagnosis);
                if (client is RegisteredTorrentClient && (!checkedTarget || newTags.Any(tag => tag.StartsWith("torrentarr-", StringComparison.OrdinalIgnoreCase))))
                    throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
                throw new IOException("Torrent client did not confirm tracker tag update.");
            }
            _logger.LogInformation("Client accepted tracker tag update for {Hash} on {Client}", torrent.Hash, torrent.ClientInstanceId);
        }
    }

    /// <summary>
    /// §3.2: Check each tracker's status message against RemoveTrackerWithMessage list.
    /// If matched: remove the tracker only after protection clearance; RemoveDeadTrackers=true reports and preserves.
    /// Checks both Arr-level SeedingMode and TorrentConfig lists.
    /// </summary>
    internal async Task ObserveTrackerIssueAsync(TorrentInfo torrent, IReadOnlyList<TorrentTracker> trackers, CancellationToken ct,
        DateTimeOffset? observationStarted = null, List<TrackerIssueObservation>? batch = null)
    {
        if (torrent.IsAutomationExcluded()) return;
        var observedAt = observationStarted ?? _clock.GetUtcNow();
        var issueKey = MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "tracker-issue");
        async Task RecordAsync(TorrentAutomationIssue? issue)
        {
            var observation = new TrackerIssueObservation(issueKey, issue, observedAt);
            if (batch != null)
            {
                batch.Add(observation);
                return;
            }
            if (_trackerScan.Value is { } scan)
            {
                if (scan.Deferred)
                {
                    if (scan.BusyClients.Count > 0) scan.BusyClients.Add(torrent.ClientInstanceId);
                    return;
                }
                scan.PendingClients.Add(torrent.ClientInstanceId);
                scan.Observations.Add(observation);
                if (scan.Observations.Count == MaintenancePersistence.TrackerObservationBatchSize)
                    await FlushTrackerObservationsAsync(scan, ct);
                return;
            }
            var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, torrent.Category) ?? "";
            await MaintenancePersistence.UpdateTrackerIssuesAsync(_dbContext, [observation], ct, _logger, _issues,
                instance, torrent.ClientInstanceId);
        }

        var client = _config.GetTorrentClient(torrent.ClientInstanceId);
        var matchesCleanup = client != null && trackers.Any(t => MaintenanceRecovery.MatchesUnregistered(t, client.Maintenance.Unregistered));
        var rejected = matchesCleanup || trackers.Any(t => TrackerMessageIndicatesDead(t.Msg) || TrackerRecovery.IsRegistrationRejection(t));
        var healthy = MaintenanceRecovery.HealthyTracker(trackers);
        var parking = client != null && IsInAutomaticCleanupScope(torrent, client)
            && MaintenanceRecovery.ShouldParkIncomplete(torrent, client.Maintenance.Unregistered);
        if (parking && !healthy && TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State))
        {
            var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(s => s.Key == issueKey)
                .Select(s => s.Data).SingleOrDefaultAsync(ct);
            var lastRejection = previous == null ? null : Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentAutomationIssue>(previous);
            if (matchesCleanup || lastRejection is { Cleared: false } && lastRejection.AddedOn == torrent.AddedOn
                && trackers.Where(t => t.Tier >= 0).All(t => string.IsNullOrWhiteSpace(t.Msg)))
            {
                var detail = matchesCleanup ? "The tracker rejection is still present." : "Last confirmed tracker rejection retained. Waiting for fresh tracker evidence.";
                await RecordAsync(new TorrentAutomationIssue(torrent.ClientInstanceId,
                    torrent.Hash, torrent.Name, $"Parked incomplete torrent. {detail}", torrent.AddedOn)
                { RequiresAttention = false });
                return;
            }
        }
        if (rejected && !healthy)
        {
            var (requiresAttention, reason, heldByHnr) = DescribeTrackerRejection(torrent, client, trackers, matchesCleanup);
            await RecordAsync(new TorrentAutomationIssue(torrent.ClientInstanceId, torrent.Hash, torrent.Name,
                reason, torrent.AddedOn)
            { RequiresAttention = requiresAttention, HeldByHnr = heldByHnr });
        }
        else if (healthy) await RecordAsync(null);
    }

    private bool IsInAutomaticCleanupScope(TorrentInfo torrent, TorrentClientInstanceConfig client)
        => MaintenanceCoordinator.IsAutomatic(_config, client, MaintenanceOperation.UnregisteredCleanup)
            && MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, client, _config, MaintenanceOperation.UnregisteredCleanup)
            && MaintenanceCoordinator.IsOperationScope(torrent, client.Maintenance, MaintenanceOperation.UnregisteredCleanup)
            && torrent.AddedOn > 0 && torrent.AddedOn <= _clock.GetUtcNow().ToUnixTimeSeconds();

    internal (bool RequiresAttention, string Reason, bool HeldByHnr) DescribeTrackerRejection(
        TorrentInfo torrent, TorrentClientInstanceConfig? client, IReadOnlyList<TorrentTracker> trackers, bool matchesCleanup)
    {
        var now = _clock.GetUtcNow();
        if (!HnrAllowsDelete(torrent, trackers))
            return (false, "HnR obligations are unmet or unverified. Torrentarr is preserving the torrent and its files.", true);
        if (MaintenanceRecovery.HealthyTracker(trackers))
            return (false, "Another tracker still accepts this torrent. Torrentarr is keeping the entry.", false);
        if (torrent.Progress < 1 || torrent.AmountLeft != 0)
            return (TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(torrent.State),
                "The download is incomplete. Tracker cleanup leaves it to the configured download and stall rules.", false);
        if (!MaintenanceRecovery.CanRetireRejectedEntry(torrent))
            return (false, "Peers are active or fresh zero-transfer evidence is unavailable. Tracker cleanup leaves this torrent to the configured seeding rules.", false);
        if (client == null || !matchesCleanup || !IsInAutomaticCleanupScope(torrent, client))
            return (true, "Tracker rejected this torrent and no authorized automatic cleanup rule applies.", false);

        var maintenance = client.Maintenance;
        var limits = MaintenancePolicies.Get(maintenance, MaintenanceOperation.UnregisteredCleanup);
        if (maintenance.Unregistered.MaxPerTrackerPerRun <= 0 || limits?.MaxActionsPerRun == 0)
            return (true, "The automatic registration cleanup budget is zero.", false);
        if (MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, maintenance.ErrorRecovery))
            return (true, "A local file error or recovery incident blocks registration cleanup.", false);

        var grace = Math.Max(Math.Max(maintenance.MinimumTorrentAgeMinutes, maintenance.Unregistered.GraceMinutes) * 60L,
            _config.Settings.IgnoreTorrentsYoungerThan);
        if (now.ToUnixTimeSeconds() - torrent.AddedOn < grace)
            return (false, "Automatic cleanup is waiting for the configured torrent age or grace period.", false);
        if (MaintenanceRecovery.ReadRegistration(_dbContext, torrent) is not { } state)
            return (true, "Tracker registration evidence is unavailable. Torrentarr is preserving the torrent and its files.", false);
        if (!MaintenanceRecovery.RegistrationConfirmed(state, maintenance.ErrorRecovery, now))
            return (false, "Waiting for repeated tracker observations to confirm that the registration rejection persists.", false);
        return (false, "Waiting for the automatic cleanup schedule and final removal checks. The files will be kept.", false);
    }

    private bool PreservesPrivateAnnounceUrl(
        TorrentInfo torrent,
        TorrentTracker tracker,
        IReadOnlyCollection<string> remainingAnnounceUrls)
    {
        if (torrent.IsPrivate == false) return false;
        var host = ExtractTrackerHost(tracker.Url);
        if (TrackerRules.ForTorrent(_config, torrent).Any(c => TrackerRules.Matches(c, host)))
            return true;
        return remainingAnnounceUrls.Count <= 1;
    }

    internal async Task ProcessTrackerMessagesAsync(
        ITorrentClient client,
        TorrentInfo torrent,
        CancellationToken ct, List<TrackerIssueObservation>? batch = null)
    {
        if (torrent.IsAutomationExcluded()) return;
        var observedAt = _clock.GetUtcNow();
        var trackers = await ReadTrackerEvidenceAsync(client, torrent, ct);
        await ObserveTrackerIssueAsync(torrent, trackers, ct, observedAt, batch);
        // Determine effective RemoveTrackerWithMessage and RemoveDeadTrackers from Arr config
        var arrCfg = _config.ArrInstances.Values
            .FirstOrDefault(a => CategoryRoutingHelper.MatchesArrProcessingRoute(_config, a, torrent));

        List<string> keywords;
        bool removeDead;

        if (arrCfg != null)
        {
            // Prefer SeedingMode list (has defaults); fall back to Torrent-level list
            var seedingModeKws = arrCfg.Torrent.SeedingMode?.RemoveTrackerWithMessage;
            var torrentKws = arrCfg.Torrent.RemoveTrackerWithMessage;
            keywords = seedingModeKws ?? torrentKws ?? SeedingModeConfig.DefaultTrackerMessages.ToList();
            removeDead = arrCfg.Torrent.SeedingMode?.RemoveDeadTrackers ?? arrCfg.Torrent.RemoveDeadTrackers ?? false;
        }
        else
        {
            // No Arr config — nothing to do
            return;
        }

        if (keywords.Count == 0) return;

        foreach (var tracker in trackers)
        {
            var msg = tracker.Msg ?? "";
            if (string.IsNullOrEmpty(msg)) continue;

            var matched = keywords.FirstOrDefault(kw =>
                !string.IsNullOrWhiteSpace(kw) && msg.Contains(kw, StringComparison.OrdinalIgnoreCase));

            if (matched == null) continue;

            if (removeDead)
            {
                _logger.LogWarning("Tracker failure for {Hash}: preserving torrent; tracker rejection never authorizes automatic removal", torrent.Hash);
                continue;
            }
            if (_trackerScan.Value is { } scan)
            {
                await FlushTrackerObservationsAsync(scan, ct);
                if (scan.Deferred) return;
            }
            await RemoveAnnounceUrlsAsync(client, torrent, [tracker.Url], ct);
        }
    }
}
