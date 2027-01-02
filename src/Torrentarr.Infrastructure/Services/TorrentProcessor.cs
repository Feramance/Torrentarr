using System.Text.RegularExpressions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Database.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Implements torrent processing logic matching qBitrr's _process_single_torrent state machine.
/// Handles tag-based filtering, seeding rules, special categories, and import triggering.
/// </summary>
public partial class TorrentProcessor : ITorrentProcessor
{
    private const string IgnoredTag = TorrentInfo.ManualIgnoreTag;
    private const string AllowedSeedingTag = TorrentTags.AllowedSeeding;
    private const string AllowedStalledTag = TorrentTags.AllowedStalled;
    private const string FreeSpacePausedTag = TorrentTags.FreeSpacePaused;
    private const string HnrActiveTag = TorrentTags.HnrActive;
    private static readonly TimeSpan AllowlistRetryCooldown = TimeSpan.FromMinutes(15);
    private static long _lastTagOutcomeWarning;

    private readonly ILogger<TorrentProcessor> _logger;
    private readonly TimeProvider _clock;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly TorrentarrDbContext _dbContext;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentCacheService _cache;
    private readonly IArrImportService? _importService;
    private readonly ISeedingService? _seedingService;
    private readonly IMediaValidationService? _mediaValidation;
    private readonly StalledUploadTracker? _stalledUploads;
    private readonly DownloadStallTracker? _downloadStalls;
    private readonly ISafeDeletionService? _safeDeletion;
    private readonly IOperationalIssueReporter? _issues;
    private readonly SharedFileFilterService? _sharedFilters;
    private SharedFileFilterService.View? _cycleSharedView;
    private int _filterScopeDepth;
    private bool _contentProbeUnavailableReported;

    private sealed class FilterViewLease : IDisposable
    {
        private readonly TorrentProcessor _owner;
        internal FilterViewLease(TorrentProcessor owner)
        {
            _owner = owner;
            if (owner._filterScopeDepth++ == 0) { owner._cycleSharedView = null; owner._contentProbeUnavailableReported = false; }
        }
        public void Dispose()
        {
            if (--_owner._filterScopeDepth == 0) _owner._cycleSharedView = null;
        }
    }
    private readonly HashSet<TorrentRemovalIntent> _activeRemovalBlocks = [];
    private bool _allowlistAccepted;
    private bool _allowlistInspectionVerified;
    private const string AllowlistInspectionIssueCode = "torrent.file-filter.inspection";
    private bool _customFormatAccepted;
    private bool _registrationTriggerCleared;
    private bool _torrentRemoved;

    public TorrentProcessor(
        ILogger<TorrentProcessor> logger,
        ITorrentClientRegistry qbitManager,
        TorrentarrDbContext dbContext,
        TorrentarrConfig config,
        ITorrentCacheService cache,
        IArrImportService? importService = null,
        ISeedingService? seedingService = null,
        IMediaValidationService? mediaValidation = null,
        StalledUploadTracker? stalledUploads = null,
        ISafeDeletionService? safeDeletion = null, IOperationalIssueReporter? issues = null,
        TimeProvider? clock = null, DownloadStallTracker? downloadStalls = null, SharedFileFilterService? sharedFilters = null)
    {
        _logger = logger;
        _qbitManager = qbitManager;
        _dbContext = dbContext;
        _config = config;
        _cache = cache;
        _clock = clock ?? TimeProvider.System;
        _importService = importService;
        _seedingService = seedingService;
        _mediaValidation = mediaValidation;
        _stalledUploads = stalledUploads;
        _downloadStalls = downloadStalls;
        _safeDeletion = safeDeletion;
        _issues = issues;
        _sharedFilters = sharedFilters;
    }

    private async Task<bool> MayPauseAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var current = (await ReadObservedInventoryAsync(torrent.ClientInstanceId, client, ct)).FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
        if (current == null)
        {
            _logger.LogInformation("Pause withheld for {Hash}: torrent is absent from fresh client inventory", torrent.Hash);
            return false;
        }
        current.ClientInstanceId = torrent.ClientInstanceId;
        if (!SeedingService.SameRemovalCandidate(torrent, current)) return false;
        return await HnrAllowsRoutineInterruptionAsync(current, ct);
    }

    private async Task<bool> HnrAllowsRoutineInterruptionAsync(TorrentInfo current, CancellationToken ct)
        => !current.SuperSeeding && !current.State.Equals("forcedUP", StringComparison.OrdinalIgnoreCase)
            && _seedingService != null && await _seedingService.HnrAllowsDeleteAsync(current, "routine pause", ct);

    private bool CanResumeAutomatically(TorrentInfo torrent) =>
        _config.GetTorrentClient(torrent.ClientInstanceId) is { Disabled: false, AutoResume: true } settings
        && torrent.AddedOn > 0 && TorrentStateCommands.IsPaused(torrent) && !torrent.SuperSeeding
        && !torrent.IsAutomationExcluded() && !HasTag(torrent, IgnoredTag)
        && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent)
        && !SharedStorageGuard.BlocksResume(_dbContext, torrent)
        && !settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
        && TorrentTags.MatchAny(torrent.Tags, settings.Maintenance.ExcludedTags) == null
        && FreeSpaceService.AllowsUnallocatedResume(_config, torrent, settings);

    private async Task<bool> ResumePausedDownloadAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        if (ParseTorrentState(torrent.State) != TorrentState.PausedDownloading || torrent.AmountLeft <= 0
            || !CanResumeAutomatically(torrent)) return false;
        var observedAt = DateTime.UtcNow.Ticks;
        var current = (await ReadObservedInventoryAsync(torrent.ClientInstanceId, client, ct))
            .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
        if (current == null || !SeedingService.SameRemovalCandidate(torrent, current) || current.AmountLeft != torrent.AmountLeft) return false;
        current.ClientInstanceId = torrent.ClientInstanceId;
        if (!CanResumeAutomatically(current)) return false;
        if (_seedingService != null)
        {
            var trackers = await TrackerObservation.ReadAsync(client, current, ct, readPrivacy: true);
            if (trackers == null || TrackerRecovery.ResumeCooldownActive(_dbContext, _config, current, trackers, _clock.GetUtcNow())
                || _seedingService.GetProtectionDecisions(current, trackers)?.Any(d => d.NativeStopLimitRisk) == true)
                return false;
        }
        return await ResumeWithCurrentTrackerProofAsync(client, current, observedAt, "resume", ct);
    }

    private Task<bool> ResumeWithCurrentTrackerProofAsync(ITorrentClient client, TorrentInfo torrent, long observedAt,
        string action, CancellationToken ct, bool requireProtected = false)
    {
        if (_seedingService == null) return SetRoutineRunningAsync(client, torrent, true, observedAt, action, ct);
        TrackerObservation.ResumeProof? proof = null;
        async Task<bool> PrepareAsync(CancellationToken token)
        {
            var current = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, torrent, token, exactRemovalCandidate: true);
            if (current == null || !CanResumeAutomatically(current)) return false;
            proof = await TrackerObservation.ReadResumeProofAsync(client, current, token);
            return true;
        }
        bool AuthorizeResume(TorrentInfo latest)
        {
            if (requireProtected)
            {
                var owner = MaintenancePersistence.Read<PauseAttribution>(_dbContext,
                    MaintenancePersistence.Key(latest.ClientInstanceId, latest.Hash, "routine-pause"));
                if (!owner.Owned || !owner.Matches(latest)
                    || _config.GetTorrentClient(latest.ClientInstanceId)?.TrackerRecoveryEnabled != true) return false;
            }
            return proof?.Allows(_dbContext, _config, latest, _seedingService, _clock.GetUtcNow(), requireProtected) == true;
        }
        return SetRoutineRunningAsync(client, torrent, true, observedAt, action, ct, PrepareAsync, AuthorizeResume);
    }

    private async Task PauseForSeedingLimitsAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        var observedAt = DateTime.UtcNow.Ticks;
        if (await MayPauseAsync(client, torrent, ct))
            await SetRoutineRunningAsync(client, torrent, false, observedAt, "pause", ct);
    }

    private async Task<bool> SetRoutineRunningAsync(ITorrentClient client, TorrentInfo torrent, bool run,
        long observedAt, string action, CancellationToken ct, Func<CancellationToken, Task<bool>>? prepareEligibility = null,
        Func<TorrentInfo, bool>? authorizeEligibility = null)
    {
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || run && !CanResumeAutomatically(torrent)) return false;
        return LogActionResult(torrent, action, await TorrentStateCommands.SetRunningAsync(
            _dbContext, _config, _qbitManager, client, torrent, run, observedAt, ct, ownRoutinePause: true,
            authorizeCurrent: run ? current => CanResumeAutomatically(current) && (authorizeEligibility == null || authorizeEligibility(current))
                : current => !current.SuperSeeding && !current.State.Equals("forcedUP", StringComparison.OrdinalIgnoreCase)
                    && (authorizeEligibility == null || authorizeEligibility(current)),
            authorizeProtection: run ? null : HnrAllowsRoutineInterruptionAsync,
            prepareEligibility: prepareEligibility, throwOnFailure: true));
    }

    private async Task<bool> HandleProtectedPauseAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct)
    {
        if (_seedingService == null || IsPausedUploadCandidate(torrent) || !(torrent.IsStopped || torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase)) || HasTag(torrent, IgnoredTag)
            || HasTag(torrent, FreeSpacePausedTag) || !_config.IsOperationCurrent()
            || _config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false, AutoResume: true } settings
            || ResolveOwner(torrent) == null) return false;
        var pause = MaintenancePersistence.Read<PauseAttribution>(_dbContext,
            MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "routine-pause"));
        if (!settings.TrackerRecoveryEnabled || !pause.Owned || !pause.Matches(torrent)
            || settings.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
            || TorrentTags.MatchAny(torrent.Tags, settings.Maintenance.ExcludedTags) != null) return false;
        // Download resumes with storage monitors belong to the coordinated allocator.
        if (!FreeSpaceService.AllowsUnallocatedResume(_config, torrent, settings)) return false;
        var observedAt = DateTime.UtcNow.Ticks;
        var current = (await ReadObservedInventoryAsync(torrent.ClientInstanceId, client, ct))
            .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
        if (current == null || !SeedingService.SameRemovalCandidate(torrent, current)) return false;
        current.ClientInstanceId = torrent.ClientInstanceId;
        if (HasTag(current, IgnoredTag) || HasTag(current, FreeSpacePausedTag) || !(current.IsStopped || current.State.Contains("paused", StringComparison.OrdinalIgnoreCase))) return false;
        var trackers = await TrackerObservation.ReadAsync(client, current, ct, readPrivacy: true);
        var decisions = _seedingService.GetProtectionDecisions(current, trackers);
        if (decisions?.Any(d => d.State != "eligible") != true) return false;
        if (decisions.Any(d => d.NativeStopLimitRisk))
        {
            _logger.LogInformation("HnR resume withheld for {Hash}: native stop limits must be cleared and verified first", current.Hash);
            return true;
        }
        if (TrackerRecovery.ResumeCooldownActive(_dbContext, _config, current, trackers, _clock.GetUtcNow()))
            return true;
        if (!_config.IsOperationCurrent()) return false;
        return await ResumeWithCurrentTrackerProofAsync(client, current, observedAt, "resume for HnR", ct, requireProtected: true);
    }

    private bool LogActionResult(TorrentInfo torrent, string action, bool accepted)
    {
        _logger.LogInformation("Torrent action {Action} for [{Name}] ({Hash}) on {Client}: accepted={Accepted}", action, torrent.Name, torrent.Hash, torrent.ClientInstanceId, accepted);
        return accepted;
    }

    private async Task<List<TorrentInfo>> ReadObservedInventoryAsync(string clientId, ITorrentClient client, CancellationToken ct, bool authoritative = false)
    {
        try { return await AutomationInventoryObservation.ReadAsync(_dbContext, _config, clientId, client, null, _clock, ct, _logger, _issues, authoritative); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            _downloadStalls?.InvalidateClient(clientId);
            _stalledUploads?.ForgetDisconnected(clientId);
            throw;
        }
    }

    private async Task<bool> FlushStallInterruptionAsync(string clientId, List<Exception> failures, HashSet<string> incompleteClients, CancellationToken ct)
    {
        try
        {
            if (await PendingAdditionalStallReset.FlushAsync(_dbContext, clientId, ct, _logger, _issues)) return true;
            incompleteClients.Add(clientId);
            return false;
        }
        catch (SqliteWriteBusyException)
        {
            incompleteClients.Add(clientId);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            failures.Add(ex);
            _logger.LogWarning(ex, "Additional stall evidence remains held for {Client}; other clients can continue", clientId);
            return false;
        }
    }

    private void RecordClientInterruption(string clientId)
    {
        _downloadStalls?.InvalidateClient(clientId);
        _stalledUploads?.ForgetDisconnected(clientId);
    }

    private async Task ResetObservedStallAsync(TorrentInfo torrent, long observedAt, bool includeBase, CancellationToken ct)
    {
        await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () =>
        {
            if (includeBase) DownloadStallTracker.Reset(_dbContext, torrent, observedAt);
            else DownloadStallTracker.ResetAdditional(_dbContext, torrent, observedAt);
            return true;
        }, ct, _logger, _issues);
    }

    private void DeferRetiredClient(string id, HashSet<string> observedClients, HashSet<string> deferredClients)
    {
        observedClients.Remove(id);
        if (!deferredClients.Add(id)) return;
        RecordClientInterruption(id);
        _logger.LogDebug("Torrent processing deferred for retired client {Instance}; fresh inventory is required", id);
    }

    private async Task<List<TorrentInfo>> ReadClientTorrentsAsync(string id, ITorrentClient client, string? category, List<Exception> failures,
        HashSet<string> observedClients, HashSet<string> deferredClients, HashSet<string> busyClients, CancellationToken ct)
    {
        if (deferredClients.Contains(id) || !await FlushStallInterruptionAsync(id, failures, busyClients, ct)) return [];
        try
        {
            var torrents = await AutomationInventoryObservation.ReadAsync(_dbContext, _config, id, client, category, _clock, ct, _logger, _issues);
            foreach (var torrent in torrents)
            {
                if (StalledUploadTracker.DefinitelyInterruptsUpload(torrent, torrent.State))
                    _stalledUploads?.ForgetDisconnected(id, torrent.Hash);
            }
            _downloadStalls?.ForgetMissing(id, category, torrents);
            observedClients.Add(id);
            return torrents;
        }
        catch (RetiredTorrentClientException)
        {
            ct.ThrowIfCancellationRequested();
            DeferRetiredClient(id, observedClients, deferredClients);
            return [];
        }
        catch (SqliteWriteBusyException)
        {
            busyClients.Add(id);
            return [];
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
        {
            RecordClientInterruption(id);
            _logger.LogWarning(ex, "Unable to read torrent client {Instance}", id);
            failures.Add(ex);
            return [];
        }
    }

    public Task ProcessTorrentsAsync(string category, CancellationToken cancellationToken = default)
        => ProcessTorrentsAsync(category, null, cancellationToken);

    public Task ProcessTorrentsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default)
        => ProcessTorrentsCoreAsync(category, clientIds, resolveCategoryIssue: true, reportUnavailable: true, cancellationToken);

    public Task ProcessDeferredTorrentsAsync(string category, IReadOnlySet<string> clientIds, CancellationToken cancellationToken = default)
        => ProcessTorrentsCoreAsync(category, clientIds, resolveCategoryIssue: false, reportUnavailable: false, cancellationToken);

    public Task ProcessRecoveryTorrentsAsync(string category, IReadOnlySet<string> clientIds, CancellationToken cancellationToken = default)
        => ProcessTorrentsCoreAsync(category, clientIds, resolveCategoryIssue: true, reportUnavailable: false, cancellationToken);

    private async Task ProcessTorrentsCoreAsync(string category, IReadOnlySet<string>? clientIds, bool resolveCategoryIssue, bool reportUnavailable, CancellationToken cancellationToken)
    {
        using var filterViewLease = new FilterViewLease(this);
        using var cachePass = (_cache as DbTorrentCacheService)?.BeginPass();
        _logger.LogInformation("Starting torrent processing for category {Category}", category);

        cancellationToken.ThrowIfCancellationRequested();
        // Skip special categories - they are handled globally by the Host orchestrator
        if (CategoryPathHelper.MatchesSpecialCategory(category, _config.Settings.FailedCategory)
            || CategoryPathHelper.MatchesSpecialCategory(category, _config.Settings.RecheckCategory))
        {
            _logger.LogInformation("Skipping special category {Category} - handled by Host orchestrator", category);
            return;
        }

        var failures = new List<Exception>();
        // A completed native tag command may still be awaiting its SQLite CAS.
        // Retry that evidence even when no further tag change happens to be due.
        // The sweep is process-wide; only exact-key tag work may fail this category.
        try { await TagAssignmentCommands.FlushPendingAsync(_dbContext, cancellationToken); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Contention is already retried and an exact-key action still observes the hold.
            // Surface other persistence faults independently, at most once per process per five minutes.
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            var last = Interlocked.Read(ref _lastTagOutcomeWarning);
            if (ex is not SqliteWriteBusyException
                && (last == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(last, now) >= TimeSpan.FromMinutes(5))
                && Interlocked.CompareExchange(ref _lastTagOutcomeWarning, now, last) == last)
                _logger.LogWarning(ex, "Completed tag command outcomes remain pending; retrying persistence on the next scan");
            else
                _logger.LogDebug(ex, "Completed tag command outcomes remain pending; retrying persistence on the next scan");
        }
        var allClients = _qbitManager.GetAllClients().Where(pair => clientIds == null || clientIds.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var missingClients = _config.GetAllTorrentClients().Where(p => !p.Value.Disabled
            && !string.IsNullOrWhiteSpace(p.Value.Host) && p.Value.Host != "CHANGE_ME"
            && (clientIds == null || clientIds.Contains(p.Key))
            && CategoryRoutingHelper.ResolveProcessingCategory(_config, category, p.Key) == category
            && !allClients.ContainsKey(p.Key)).Select(p => p.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in missingClients)
            RecordClientInterruption(id);
        if (allClients.Count == 0)
            throw new TorrentProcessingUnavailableException("No connected torrent client is available for the requested scan.", unavailableClientIds: missingClients);
        var deferredClients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var busyClients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> IncompleteClients() => deferredClients.Concat(busyClients).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var trackerReads = new QBittorrentClient.TrackerReadPass();
            var observedClients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Ensure tags exist on all clients (skip in Tagless mode — §1.6)
            if (!_config.Settings.Tagless)
            {
                foreach (var (id, c) in allClients)
                    try { await EnsureTagsExistAsync(c, cancellationToken); }
                    catch (RetiredTorrentClientException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (CategoryRoutingHelper.ResolveProcessingCategory(_config, category, id) == category)
                            DeferRetiredClient(id, observedClients, deferredClients);
                    }
            }

            void CheckRetiredSnapshots()
            {
                foreach (var id in observedClients.ToArray())
                    if (allClients[id] is RegisteredTorrentClient registered && !ReferenceEquals(_qbitManager.GetClient(id), registered))
                        DeferRetiredClient(id, observedClients, deferredClients);
            }
            Exception? RecordFailure(Exception error)
            {
                var incomplete = TorrentProcessingDeferredException.ClientIdsFrom(error);
                if (incomplete.Length == 0) { failures.Add(error); return error; }
                var retired = TorrentProcessingDeferredException.ClientIdsFrom(error, retiredOnly: true);
                foreach (var id in retired) DeferRetiredClient(id, observedClients, deferredClients);
                busyClients.UnionWith(incomplete.Except(retired, StringComparer.OrdinalIgnoreCase));
                var actual = (error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.AsEnumerable() : [error])
                    .Where(ex => ex is not TorrentProcessingDeferredException).ToArray();
                failures.AddRange(actual);
                return actual.Length switch
                {
                    0 => null,
                    1 => actual[0],
                    _ => new AggregateException("Some torrent work could not be completed.", actual)
                };
            }
            // Gather torrents (MatchSubcategories-aware — qBitrr _get_torrents_from_all_instances)
            var fetchAll = allClients.ToDictionary(
                kv => kv.Key,
                kv => (Func<CancellationToken, Task<List<TorrentInfo>>>)(ct =>
                    ReadClientTorrentsAsync(kv.Key, kv.Value, null, failures, observedClients, deferredClients, busyClients, ct)));
            var fetchByCategory = allClients.ToDictionary(
                kv => kv.Key,
                kv => (Func<string, CancellationToken, Task<List<TorrentInfo>>>)(async (cat, ct) =>
                    await ReadClientTorrentsAsync(kv.Key, kv.Value, cat, failures, observedClients, deferredClients, busyClients, ct)));

            var observedAt = DateTime.UtcNow.Ticks;
            var torrents = await CategoryRoutingHelper.GatherTorrentsForRouteAsync(
                _config, category, fetchAll, fetchByCategory, cancellationToken);
            _logger.LogInformation("Found {Count} torrents in category {Category}", torrents.Count, category);

            var stats = new TorrentProcessingStats
            {
                TotalTorrents = torrents.Count
            };

            using var customFormatScan = (_importService as ArrImportService)?.BeginCustomFormatScan(category, cancellationToken);
            async Task ProcessObservationsAsync()
            {
                // Reuse the already gathered native inventory and give low-progress downloads a
                // bounded early recognition window before slow Arr/import processing. No extra poll.
                if (_mediaValidation != null)
                {
                    using var earlyBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    earlyBudget.CancelAfter(TimeSpan.FromSeconds(12));
                    try
                    {
                        foreach (var candidate in TorrentContentScan.PrioritizeEarlyObservations(torrents))
                        {
                            earlyBudget.Token.ThrowIfCancellationRequested();
                            if (deferredClients.Contains(candidate.ClientInstanceId) || ResolveOwner(candidate) == null
                                || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) continue;
                            try { await TorrentContentScan.InspectEarlyAsync(_dbContext, _config, candidate, allClients[candidate.ClientInstanceId], _mediaValidation, _clock, earlyBudget.Token); }
                            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
                            { _logger.LogDebug("Preliminary media probe deferred for {Hash}: {ErrorType}", candidate.Hash, ex.GetType().Name); }
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && earlyBudget.IsCancellationRequested) { }
                }
                foreach (var torrent in torrents)
                {
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                        throw new ConfigurationBusyException("Torrent processing deferred for a configuration change.");
                    var id = torrent.ClientInstanceId;
                    if (deferredClients.Contains(id)) continue;
                    using var historySubject = WorkerHistory.ForSubject("torrent", torrent.Hash, torrent.Name);
                    try
                    {
                        await ProcessObservedTorrentAsync(torrent, category, stats, observedAt, cancellationToken, allClients[id]);
                    }
                    catch (RetiredTorrentClientException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        DeferRetiredClient(id, observedClients, deferredClients);
                    }
                    catch (SqliteWriteBusyException) { busyClients.Add(id); }
                    catch (TorrentProcessingDeferredException ex) { RecordFailure(ex); }
                    catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
                    {
                        if (QBittorrentClient.IsRepeatTrackerReadTimeout(torrent.ClientInstanceId, ex)) continue;
                        if (RecordFailure(ex) is { } actual)
                            _logger.LogError(actual, "Error processing torrent {Hash} ({Name})", torrent.Hash, torrent.Name);
                    }
                }
            }
            var failedTrackerActions = new HashSet<SeedingService.TrackerActionScope>();
            if (_seedingService is SeedingService trackedSeeding)
                busyClients.UnionWith(await trackedSeeding.CollectTrackerObservationsAsync(CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) ?? "",
                    "", ProcessObservationsAsync, cancellationToken, failedTrackerActions));
            else
                await ProcessObservationsAsync();

            CheckRetiredSnapshots();
            try { await ReconcileRemovedTorrentsAsync(category, torrents, observedClients, deferredClients, busyClients, failures, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex)) { failures.Add(ex); }

            // Independent maintenance still runs for healthy clients and torrents before failing the cycle.
            if (_seedingService != null)
            {
                IReadOnlySet<string>? MaintenanceClients()
                {
                    CheckRetiredSnapshots();
                    return deferredClients.Count == 0 && missingClients.Count == 0 ? clientIds
                        : allClients.Keys.Where(id => !deferredClients.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                try
                {
                    var maintenanceClients = MaintenanceClients();
                    if (maintenanceClients is not { Count: 0 })
                        await (_seedingService is SeedingService concrete
                            ? concrete.UpdateSeedingTagsAsync(category, maintenanceClients, cancellationToken, failedTrackerActions)
                            : maintenanceClients == null ? _seedingService.UpdateSeedingTagsAsync(category, cancellationToken) : _seedingService.UpdateSeedingTagsAsync(category, maintenanceClients, cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException && (ex is TorrentProcessingDeferredException || !AutomationInventoryObservation.IsConfigurationDeferral(ex))) { RecordFailure(ex); }
                try
                {
                    var maintenanceClients = MaintenanceClients();
                    if (maintenanceClients is not { Count: 0 })
                    {
                        var removal = await (maintenanceClients == null ? _seedingService.RemoveCompletedTorrentsAsync(category, cancellationToken) : _seedingService.RemoveCompletedTorrentsAsync(category, maintenanceClients, cancellationToken));
                        foreach (var id in removal.DeferredClients)
                            DeferRetiredClient(id, observedClients, deferredClients);
                        busyClients.UnionWith(removal.BusyClients);
                        failures.AddRange(removal.Errors.Select(error => new IOException(error)));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException && (ex is TorrentProcessingDeferredException || !AutomationInventoryObservation.IsConfigurationDeferral(ex))) { RecordFailure(ex); }
            }
            CheckRetiredSnapshots();
            var incomplete = IncompleteClients();
            if (failures.Count > 0)
            {
                if (incomplete.Count > 0) failures.Add(new TorrentProcessingDeferredException(incomplete, deferredClients));
                throw new AggregateException("Some torrent work could not be completed.", failures);
            }
            if (missingClients.Count > 0) throw new TorrentProcessingUnavailableException($"Torrent clients could not be inspected: {string.Join(", ", missingClients)}", incomplete, missingClients, deferredClients);
            if (incomplete.Count > 0) throw new TorrentProcessingDeferredException(incomplete, deferredClients);
            cancellationToken.ThrowIfCancellationRequested();
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                throw new ConfigurationBusyException("Torrent processing deferred for a configuration change.");

            if (_issues != null && resolveCategoryIssue) await _issues.ResolveAsync(ProcessingIssue(category), cancellationToken);
            _logger.LogInformation(
                "Processed {Total} torrents in {Category}: {Downloading} downloading, {Completed} completed, {Seeding} seeding, {Failed} failed, {Ignored} ignored",
                stats.TotalTorrents, category, stats.Downloading, stats.Completed, stats.Seeding, stats.Failed, stats.Ignored);
        }
        catch (TorrentProcessingUnavailableException ex)
        {
            if (_issues != null && reportUnavailable) await _issues.ReportAsync(ProcessingIssue(category).WithEvidence(ex.Message) with { Severity = "warning" }, cancellationToken);
            throw;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or RetiredTorrentClientException)
            && (!AutomationInventoryObservation.IsConfigurationDeferral(ex) || failures.Count > 0))
        {
            // A configuration deferral must not erase genuine failures already observed before it.
            var error = AutomationInventoryObservation.IsConfigurationDeferral(ex)
                ? new AggregateException("Some torrent work could not be completed.",
                    ex is TorrentProcessingDeferredException ? failures.Append(ex) : failures)
                : ex;
            var actual = TorrentProcessingDeferredException.ActualFailure(error);
            _logger.LogError(actual, "Error processing torrents for category {Category}", category);
            if (_issues != null) await _issues.ReportAsync(ProcessingIssue(category).WithEvidence(DiagnosticText.Error(actual)).WithFailure(DatabaseFailureDiagnostics.FromException(actual, "torrent processing", "process torrent")), cancellationToken);
            // Real failures before the normal terminal aggregation can follow a recorded retirement too.
            var missingDeferrals = IncompleteClients().Except(TorrentProcessingDeferredException.ClientIdsFrom(error), StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (missingDeferrals.Count > 0 || missingClients.Count > 0)
            {
                var errors = new List<Exception> { error };
                if (missingDeferrals.Count > 0) errors.Add(new TorrentProcessingDeferredException(missingDeferrals, deferredClients.Intersect(missingDeferrals, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase)));
                if (missingClients.Count > 0) throw new TorrentProcessingMixedException(missingClients, errors);
                throw new AggregateException("Some torrent work could not be completed.", errors);
            }
            if (!ReferenceEquals(error, ex)) throw error;
            throw;
        }
    }

    private async Task ReconcileRemovedTorrentsAsync(string category, IReadOnlyList<TorrentInfo> torrents, HashSet<string> observedClients,
        HashSet<string> deferredClients, HashSet<string> busyClients, List<Exception> failures, CancellationToken ct)
    {
        if (observedClients.Count == 0) return;
        var outstanding = _issues == null ? [] : (await _dbContext.OperationalIssues.AsNoTracking().Where(i => (i.Code == "torrent.processing" || i.Code == "import.ownership" || i.Code == AllowlistInspectionIssueCode || i.Code == TorrentContentScan.IssueCode || i.Code.StartsWith("torrent.removal."))
            && i.SubjectType == "torrent" && i.ResolvedAt == null).ToListAsync(ct)).Where(i => observedClients.Contains(i.ClientInstance)).ToList();
        var seen = torrents.ToLookup(t => t.ClientInstanceId, t => t.Hash, StringComparer.OrdinalIgnoreCase);
        var pending = (await _dbContext.TorrentLibrary.Where(t => t.Category == category
            && t.AutoDeletePendingAddedOn != null).ToListAsync(ct)).Where(t => observedClients.Contains(t.QbitInstance));
        var missing = pending.Where(t => !seen[t.QbitInstance].Contains(t.Hash, StringComparer.OrdinalIgnoreCase))
            .ToLookup(t => t.QbitInstance, StringComparer.OrdinalIgnoreCase);
        var issues = outstanding.ToLookup(i => i.ClientInstance, StringComparer.OrdinalIgnoreCase);
        foreach (var instance in observedClients.Where(id => missing.Contains(id) || issues.Contains(id)).ToArray())
        {
            try
            {
                var client = _qbitManager.GetClient(instance);
                if (client == null)
                {
                    DeferRetiredClient(instance, observedClients, deferredClients);
                    continue;
                }
                var observedAt = _clock.GetUtcNow().UtcDateTime;
                // Absence from a category is not proof of removal: the torrent may have moved to another owner.
                var hashes = (await ReadObservedInventoryAsync(instance, client, ct, authoritative: true)).Select(t => t.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in missing[instance].Where(t => t.ClientEndpointBinding is { Length: 64 } binding
                    && client is RegisteredTorrentClient registered && registered.EndpointBinding == binding
                    && ReferenceEquals(_qbitManager.GetClient(instance), client) && _config.IsOperationCurrent() && !hashes.Contains(t.Hash)))
                    entry.AutoDeletePendingAddedOn = null;
                if (_issues != null)
                    foreach (var issue in issues[instance].Where(i => i.LastObserved < observedAt
                        && !string.IsNullOrWhiteSpace(i.SubjectId) && !hashes.Contains(i.SubjectId)))
                    {
                        if (!ReferenceEquals(_qbitManager.GetClient(instance), client) || !_config.IsOperationCurrent()) break;
                        var report = new OperationalIssueReport(issue.Code, issue.Category, issue.Title, issue.Impact, issue.Remediation,
                            issue.ArrInstance, issue.ClientInstance, issue.SubjectType, issue.SubjectId, issue.Severity, issue.Target);
                        if (issue.Code == TorrentContentScan.IssueCode)
                        {
                            if (client is RegisteredTorrentClient { EndpointBinding: { } endpoint }
                                && TorrentContentScan.MatchesBoundIssueEndpoint(issue, endpoint))
                                await _issues.TryResolveExactVerifiedAsync(report,
                                    new(issue.Id, issue.ArrInstance, issue.LastObserved, issue.Occurrences, issue.EvidenceJson),
                                    observedAt, "Confirmed torrent absence from current complete native endpoint inventory", ct);
                            continue;
                        }
                        await _issues.ResolveVerifiedAsync(report, observedAt, "Confirmed torrent absence from current complete client inventory", ct);
                    }
            }
            catch (RetiredTorrentClientException)
            {
                ct.ThrowIfCancellationRequested();
                DeferRetiredClient(instance, observedClients, deferredClients);
            }
            catch (SqliteWriteBusyException) { busyClients.Add(instance); }
            catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                failures.Add(ex);
                _logger.LogWarning(ex, "Unable to reconcile removed torrents for client {Instance}", instance);
            }
        }
        await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
    }

    public async Task<bool> HasUnresolvedProcessingFailureAsync(string category, CancellationToken cancellationToken = default)
    {
        var scope = ProcessingIssue(category);
        bool Matches(string code, string arr, string client, string subjectType, string subject, string severity)
            => client.Length == 0 && arr.Equals(scope.ArrInstance, StringComparison.OrdinalIgnoreCase)
                && (severity is "error" or "warning" && code == scope.Code && subjectType == scope.SubjectType && subject == scope.SubjectId
                    || severity == "error" && arr.Length > 0 && code == "worker.torrent" && subjectType == "loop" && subject == "torrent");
        if (_issues?.Pending?.Any(p => !p.Resolved && Matches(p.Report.Code, p.Report.ArrInstance, p.Report.ClientInstance,
            p.Report.SubjectType, p.Report.SubjectId, p.Report.Severity)) == true) return true;
        var active = await _dbContext.OperationalIssues.AsNoTracking()
            .Where(i => i.ResolvedAt == null && i.ClientInstance == ""
                && ((i.Severity == "error" || i.Severity == "warning") && i.Code == scope.Code && i.SubjectType == scope.SubjectType && i.SubjectId == scope.SubjectId
                    || i.Severity == "error" && i.Code == "worker.torrent" && i.SubjectType == "loop" && i.SubjectId == "torrent"))
            .Select(i => new { i.Code, i.ArrInstance, i.ClientInstance, i.SubjectType, i.SubjectId, i.Severity })
            .ToListAsync(cancellationToken);
        return active.Any(i => Matches(i.Code, i.ArrInstance, i.ClientInstance, i.SubjectType, i.SubjectId, i.Severity));
    }

    private OperationalIssueReport ProcessingIssue(string category, string client = "", string hash = "") => new(
        "torrent.processing", "automation", "Torrent processing failed",
        "Some torrent work could not complete; this cycle is not treated as healthy.",
        "Check client connectivity, storage permissions and Logs. Successful processing closes this issue.",
        ArrInstance: CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) ?? "",
        ClientInstance: client, SubjectType: hash.Length > 0 ? "torrent" : "category", SubjectId: hash.Length > 0 ? hash : category);

    [Obsolete("Special categories are now handled by the Host orchestrator. This method is kept for backwards compatibility.")]
    public async Task ProcessSpecialCategoriesAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogTrace("ProcessSpecialCategoriesAsync called - this is now handled by Host orchestrator");
        await Task.CompletedTask;
    }

    public async Task ProcessTorrentAsync(string hash, CancellationToken cancellationToken = default)
    {
        using var filterViewLease = new FilterViewLease(this);
        using var configuration = _config.BeginOperation();
        using var cachePass = (_cache as DbTorrentCacheService)?.BeginPass();
        var observedAt = DateTime.UtcNow.Ticks;
        var revision = _config.Revision;
        var (torrent, source) = await TorrentClientLookup.FindObservedAsync(_qbitManager, hash, null, _logger, cancellationToken, deferRetired: true, clock: _clock);

        if (torrent != null && !ConfigValidationHelper.IsConflictingSpecialCategory(_config, torrent.Category))
        {
            try
            {
                var incompleteClients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!await FlushStallInterruptionAsync(torrent.ClientInstanceId, [], incompleteClients, cancellationToken))
                {
                    if (incompleteClients.Count > 0) throw new TorrentProcessingDeferredException(incompleteClients, new HashSet<string>());
                    return;
                }
                AutomationInventoryObservation.EnsureCurrent(_config, revision, source, cancellationToken);
                torrent.ObservedAtUnixSeconds = torrent.NativeObservationStartedAt?.ToUnixTimeSeconds() ?? 0;
                await ProcessObservedTorrentAsync(torrent, ResolveOwner(torrent) ?? torrent.Category, new TorrentProcessingStats(), observedAt, cancellationToken, source);
            }
            catch (RetiredTorrentClientException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                RecordClientInterruption(torrent.ClientInstanceId);
                throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId });
            }
            catch (SqliteWriteBusyException)
            {
                throw new TorrentProcessingDeferredException(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
            }
            catch (AggregateException ex)
            {
                foreach (var id in TorrentProcessingDeferredException.ClientIdsFrom(ex, retiredOnly: true)) RecordClientInterruption(id);
                throw;
            }
        }
    }

    public async Task<bool> IsReadyForImportAsync(string hash, string? qbitInstance = null, CancellationToken cancellationToken = default)
    {
        using var configuration = _config.BeginOperation();
        var (torrent, source) = await TorrentClientLookup.FindObservedAsync(_qbitManager, hash, qbitInstance, _logger, cancellationToken, deferRetired: true);
        var resolvedInstance = torrent?.ClientInstanceId;

        if (torrent == null)
        {
            _logger.LogInformation("Import deferred for {Hash} on {Client}: torrent not found", hash, qbitInstance);
            return false;
        }
        using var cacheObservation = (_cache as DbTorrentCacheService)?.BeginObservation(_dbContext, torrent);
        if (torrent.IsAutomationExcluded()) return false;
        if (_issues != null) await _issues.ResolveAsync(RetiredOwnershipIssue(torrent), cancellationToken);
        if (ResolveArrOwner(torrent) == null)
        {
            _logger.LogInformation("Import deferred for {Hash} on {Client}: Arr processing route is unresolved", hash, resolvedInstance);
            return false;
        }

        var importOwner = ResolveArrOwner(torrent);
        if (importOwner != null && _config.ArrInstances.TryGetValue(importOwner, out var importConfig)
            && !SharedFiltersAvailable(importConfig.Torrent)) return false;

        if (torrent.AddedOn <= 0)
        {
            _logger.LogInformation("Import deferred for {Hash} on {Client}: torrent addition time is unknown", hash, resolvedInstance);
            return false;
        }

        var isComplete = torrent.Progress == 1 && torrent.ObservedAmountLeft == 0 && !IsCheckingState(ParseTorrentState(torrent.State));
        if (torrent.IsAutomationExcluded()) return false;
        // §2.2: Grace period: completion_on=0 means qBit hasn't set it yet; wait until 60s after completion
        if (torrent.CompletionOn <= 0 ||
            DateTimeOffset.FromUnixTimeSeconds(torrent.CompletionOn).UtcDateTime > DateTime.UtcNow.AddSeconds(-60))
        {
            _logger.LogInformation("Import deferred for {Hash} on {Client}: completion grace period has not elapsed", hash, resolvedInstance);
            return false;
        }

        var libraryEntry = await EnsureTorrentInDatabaseAsync(torrent, ResolveOwner(torrent) ?? torrent.Category, cancellationToken, source);
        if (!TorrentLibraryIdentity.Matches(libraryEntry, torrent, _config)) return false;

        var isSeeding = ParseTorrentState(torrent.State) == TorrentState.PausedUploading
            ? IsFinishedPausedUpload(torrent) && libraryEntry?.TorrentAddedOn == torrent.AddedOn
                && _cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash)
            : TorrentPolicyHelper.IsQueueSeedingForSort(torrent.State);
        var notImported = libraryEntry?.Imported != true || libraryEntry.TorrentAddedOn != torrent.AddedOn;

        _logger.LogInformation("Import readiness for {Hash} on {Client}: complete={Complete}, seeding={Seeding}, notImported={NotImported}", hash, resolvedInstance, isComplete, isSeeding, notImported);
        return isComplete && isSeeding && notImported;
    }

    public async Task ImportTorrentAsync(string hash, string? qbitInstance = null, CancellationToken cancellationToken = default)
    {
        using var filterViewLease = new FilterViewLease(this);
        using var configuration = _config.BeginOperation();
        _logger.LogInformation("Importing torrent {Hash}", hash);

        var (torrent, source) = await TorrentClientLookup.FindObservedAsync(_qbitManager, hash, qbitInstance, _logger, cancellationToken, deferRetired: true);
        var torrentInstanceName = torrent?.ClientInstanceId;
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["ClientInstance"] = torrentInstanceName ?? qbitInstance ?? "unknown",
            ["TorrentCategory"] = torrent?.Category ?? "unknown",
            ["TorrentHash"] = hash
        });

        if (torrent == null)
        {
            _logger.LogWarning("Torrent {Hash} not found in qBittorrent", hash);
            return;
        }

        using var cacheObservation = (_cache as DbTorrentCacheService)?.BeginObservation(_dbContext, torrent);
        if (torrent.IsAutomationExcluded() || IsCheckingState(ParseTorrentState(torrent.State))
            || torrent.Progress != 1 || torrent.ObservedAmountLeft != 0) return;

        if (_issues != null) await _issues.ResolveAsync(RetiredOwnershipIssue(torrent), cancellationToken);
        var owner = ResolveArrOwner(torrent);
        if (owner == null) return;
        if (_config.ArrInstances.TryGetValue(owner, out var importConfig)
            && !SharedFiltersAvailable(importConfig.Torrent)) return;

        var client = _qbitManager.GetClient(torrentInstanceName!);
        if (client == null)
        {
            _logger.LogWarning("No qBittorrent client available for import");
            return;
        }

        var libraryEntry = await FindTorrentLibraryEntryAsync(hash, torrentInstanceName, cancellationToken);

        if (libraryEntry == null)
        {
            _logger.LogWarning("Torrent {Hash} not found in database", hash);
            return;
        }

        if (_importService == null)
        {
            _logger.LogWarning("Arr import service is unavailable for torrent {Hash}", hash);
            return;
        }

        libraryEntry = await EnsureTorrentInDatabaseAsync(torrent, ResolveOwner(torrent) ?? torrent.Category, cancellationToken, source);
        if (!TorrentLibraryIdentity.Matches(libraryEntry, torrent, _config))
        {
            // Legacy import claims may already have dispatched; never replay before proof.
            if (TorrentLibraryIdentity.UnverifiedImportClaim(libraryEntry, torrent) && TorrentLibraryIdentity.IsBound(torrent))
                await ReconcileUnboundImportAsync(torrent, libraryEntry, owner, cancellationToken);
            return;
        }
        if (IsFinishedPausedUpload(torrent) && !_cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash)) return;
        if (libraryEntry.Imported) return;

        var contentPath = torrent.ContentPath;
        string? localContentPath = null;
        if (!string.IsNullOrEmpty(contentPath))
        {
            if (ImportScanIdentity.SubmittedAt(libraryEntry).HasValue)
            {
                _logger.LogInformation("Skipping import — hash already sent to scan: {Hash}", hash);
                return;
            }
            localContentPath = LocalImportContentPath(torrent);
            if (localContentPath == null || !File.Exists(localContentPath) && !Directory.Exists(localContentPath))
            {
                _logger.LogWarning("Missing torrent file for import: {Path} ({Hash})", contentPath, hash);
                _cache.AddToIgnoreCache(torrent.QBitInstanceName, hash, TimeSpan.FromSeconds(_config.Settings.IgnoreTorrentsYoungerThan));
                return;
            }
            localContentPath = Path.GetFullPath(localContentPath);
            if (await HasActiveImportPathClaimAsync(client, torrent, localContentPath, cancellationToken))
            {
                _logger.LogInformation("Skipping import — path already sent to scan: {Path}", localContentPath);
                return;
            }
        }

        // A completed native payload is classified and probed once, before the Arr can move it.
        // Unavailable content evidence is not permission to delete or blocklist a torrent.
        var scanArr = CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner);
        if (scanArr != null && _config.ArrInstances.TryGetValue(scanArr, out var scanConfig) && _mediaValidation != null
            && TorrentContentScan.Complete(torrent))
        {
            var files = await client.GetTorrentFilesAsync(torrent.Hash, cancellationToken);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files)) return;
            var scan = await EnsureContentScanAsync(torrent, client, scanConfig.Torrent, cancellationToken, files, requireCurrentProbeRevision: true);
            if (scan != null && AllEligibleImportMediaRejected(scan, scanConfig.Type))
            {
                // Even when AutoDelete is disabled, invalidate stale negative evidence rather than
                // trapping a repaired native payload behind a historical rejected verdict.
                try
                {
                    if (!await TorrentContentScan.VerifyNegativeEvidenceAsync(_dbContext, torrent, client, scan,
                        name => ResolveReferencedLocalPath(torrent, name), cancellationToken)) return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return; }
                await RunPostImportAutoDeleteCleanupAsync(torrent, scanConfig, localContentPath ?? "", cancellationToken, beforeImport: true);
                return; // Definitive invalid content must never reach an Arr import request.
            }
            // Valid siblings may proceed while another file remains pending; the Arr service
            // checks each prepared row and repeats exact verification at its dispatch boundary.
            if (scan == null)
            {
                var shared = CaptureSharedFilters(scanConfig.Torrent);
                if (scanConfig.Torrent.SharedFileFilters.Count > 0 && shared?.Available != true) return;
                FileFilterMatcher matcher;
                try { matcher = new FileFilterMatcher(scanConfig.Torrent); }
                catch (FileFilterMatcher.PatternException ex) { await ReportPatternHoldAsync(torrent, ex.Message); return; }
                var policy = ContentScanPolicy(torrent, scanConfig.Torrent, shared);
                var settled = TorrentContentScan.ReadSettled(_dbContext, torrent, policy, files);
                if (!files.Any(file => file.Priority > 0 && ArrImportService.IsImportMedia(file.Name, scanConfig.Type.ToLowerInvariant())
                    && matcher.LocalReason(file.Name) == null && shared?.Match(file.Name) == null
                    && (!MediaValidationService.RequiresProbe(file.Name) || settled?.Files.Any(item => item.Index == file.Index && item.Verdict == "valid" && item.NativeVersion != null && item.ProbeRevision == TorrentContentScan.CurrentProbeRevision) == true)))
                    return;
            }
        }

        using var activityClient = ArrActivityTracking.ForClient(torrent.QBitInstanceName);
        var submittedAt = DateTimeOffset.UtcNow;
        var result = await _importService.TriggerImportAsync(
            torrent, owner, cancellationToken);

        if (result.Success)
        {
            if (!TorrentLibraryIdentity.Matches(libraryEntry, torrent, _config) || !await LibraryTargetCurrentAsync(client, torrent, cancellationToken)) return;
            libraryEntry.ImportSubmittedAt = submittedAt.ToUnixTimeSeconds();
            if (localContentPath != null)
            {
                libraryEntry.ImportScanPath = ImportScanIdentity.PathKey(localContentPath);
                libraryEntry.ImportScanAtTicks = submittedAt.UtcTicks;
            }
            await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
            _logger.LogInformation("Successfully triggered import for torrent {Hash}: {Message}",
                hash, result.Message);

            var arrCfg = _config.ArrInstances.Values.FirstOrDefault(i =>
                i.Category.Equals(libraryEntry.Category, StringComparison.OrdinalIgnoreCase));
            if (arrCfg?.Torrent.AutoDelete == true && localContentPath != null)
                await RunPostImportAutoDeleteCleanupAsync(torrent, arrCfg, localContentPath, cancellationToken);
        }
        else if (result.Deferred)
        {
            _logger.Log(result.RoutineDeferral ? LogLevel.Debug : LogLevel.Information,
                "Import deferred for torrent {Hash}: {Message}", hash, result.Message);
        }
        else
        {
            _logger.LogWarning("Failed to trigger import for torrent {Hash}: {Message}",
                hash, result.Message);
        }
    }

    private async Task<bool> HasActiveImportPathClaimAsync(ITorrentClient client, TorrentInfo torrent, string localPath, CancellationToken ct)
    {
        if (!TorrentLibraryIdentity.IsBound(torrent)) return true;
        try
        {
            // Recover independently verified stale claims in bounded batches. Two old
            // accepted aliases must not create a permanent hold after both disappear.
            for (var batch = 0; batch < 16; batch++)
            {
                var claims = await ImportScanIdentity.PathClaimsAsync(_dbContext, torrent, localPath, ct);
                if (claims.Length == 0) return false;
                foreach (var claim in claims)
                {
                    if (claim.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase) && claim.TorrentAddedOn == torrent.AddedOn) return true;
                    var previous = await client.GetTorrentAsync(claim.Hash, ct);
                    var retireHash = previous == null;
                    if (!_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client)) return true;
                    if (previous != null)
                    {
                        if (!TorrentLibraryIdentity.IsBound(previous) || !previous.Hash.Equals(claim.Hash, StringComparison.OrdinalIgnoreCase)
                            || previous.EndpointBinding != claim.ClientEndpointBinding) return true;
                        retireHash = previous.AddedOn != claim.TorrentAddedOn;
                        if (!retireHash)
                        {
                            previous.ClientInstanceId = torrent.ClientInstanceId;
                            var previousPath = LocalImportContentPath(previous);
                            if (string.IsNullOrWhiteSpace(previousPath) || ImportScanIdentity.PathKey(Path.GetFullPath(previousPath)) == ImportScanIdentity.PathKey(localPath)) return true;
                        }
                    }
                    // Confirmed native disappearance, replacement or path movement only retires the exact older scan.
                    if (!await ImportScanIdentity.ClearExactAsync(_dbContext, claim, retireHash, ct)) return true;
                }
            }
            return (await ImportScanIdentity.PathClaimsAsync(_dbContext, torrent, localPath, ct)).Length != 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Previous import path claim could not be verified for {Hash}; keeping duplicate protection", torrent.Hash);
            return true;
        }
    }

    /// <summary>
    /// After Downloaded*Scan, AutoDelete may act on a completed native content scan with no valid eligible files.
    /// Missing probe or storage evidence never establishes invalid content. No imported-library files are inspected.
    /// </summary>
    internal async Task RunPostImportAutoDeleteCleanupAsync(
        TorrentInfo torrent,
        ArrInstanceConfig arrCfg,
        string contentPath,
        CancellationToken ct, bool beforeImport = false)
    {
        if (!arrCfg.Torrent.AutoDelete || _mediaValidation == null || !TorrentContentScan.Complete(torrent)
            || MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent,
                _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig()))
            return;

        if (!beforeImport && ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, TorrentRemovalIntent.RejectedByAllowlist)) return;

        var inspected = new TorrentInfo
        {
            ClientInstanceId = torrent.ClientInstanceId,
            Hash = torrent.Hash,
            AddedOn = torrent.AddedOn,
            Category = torrent.Category,
            SavePath = torrent.SavePath,
            ContentPath = torrent.ContentPath,
            ReportedDownloadPath = torrent.ReportedDownloadPath,
            HasVerifiedNoContentPath = torrent.HasVerifiedNoContentPath,
            State = torrent.State,
            Progress = torrent.Progress,
            LastActivity = torrent.LastActivity,
            EndpointBinding = torrent.EndpointBinding
        };
        if (torrent.ObservedAmountLeft is { } remaining) inspected.AmountLeft = remaining;
        var client = _qbitManager.GetClient(torrent.ClientInstanceId);
        if (client == null) return;
        TorrentContentScan.Scan? scan;
        var sharedView = CaptureSharedFilters(arrCfg.Torrent);
        var policy = ContentScanPolicy(torrent, arrCfg.Torrent, sharedView);
        try
        {
            if (arrCfg.Torrent.SharedFileFilters.Count > 0 && sharedView?.Available != true) return;
            if (TorrentContentScan.ReadChecked(_dbContext, torrent, policy) is { } known && !AllEligibleImportMediaRejected(known, arrCfg.Type)) return;
            var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files)) return;
            scan = await EnsureContentScanAsync(torrent, client, arrCfg.Torrent, ct, files, sharedView);
            if (scan == null || !AllEligibleImportMediaRejected(scan, arrCfg.Type)) return;
        }
        catch (FileFilterMatcher.PatternException ex)
        {
            await ReportPatternHoldAsync(torrent, ex.Message);
            return;
        }
        // Only a completed scan with fresh native evidence establishes that no eligible media is valid.
        bool CurrentScanPolicy() => FilePriorityTargetCurrent(client, torrent)
            && (arrCfg.Torrent.SharedFileFilters.Count == 0 || sharedView?.Available == true && _sharedFilters?.IsCurrent(arrCfg.Torrent, sharedView) == true)
            && scan!.Policy == ContentScanPolicy(torrent, arrCfg.Torrent, sharedView);
        bool VerifyAllVersions() => CurrentScanPolicy() && TorrentContentScan.VerifyRejectedVersions(scan!, name => ResolveReferencedLocalPath(torrent, name));
        async Task<bool> VerifyImportInactive(CancellationToken token) => _importService != null && CurrentScanPolicy()
            && await _importService.VerifyInactiveForContentRejectionAsync(torrent, ResolveOwner(torrent) ?? torrent.Category, token)
            && !ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, TorrentRemovalIntent.RejectedByAllowlist, mediaRejection: true);
        async Task<bool> VerifyContent(CancellationToken token)
        {
            if (!CurrentScanPolicy()) return false;
            try
            {
                if (!await TorrentContentScan.VerifyNegativeEvidenceAsync(_dbContext, torrent, client, scan!,
                    name => ResolveReferencedLocalPath(torrent, name), token)) return false;
                if (beforeImport && !await VerifyImportInactive(token)) return false;
                var latest = await client.GetTorrentAsync(torrent.Hash, token);
                return latest != null && !latest.IsAutomationExcluded() && TorrentContentScan.Complete(latest) && TorrentInventoryService.MatchesPayloadObservation(torrent, latest)
                    && latest.Category == torrent.Category && latest.CompletionOn == torrent.CompletionOn && latest.Size == torrent.Size
                    && latest.ObservedTotalSize == torrent.ObservedTotalSize && VerifyAllVersions();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
        }
        if (_safeDeletion == null) return;
        if (beforeImport && _seedingService != null)
        {
            var decision = await _seedingService.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, ct);
            if (!(decision?.Allowed ?? await _seedingService.CanDeleteTorrentForIntentAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, "media rejection precheck", ct))) return;
        }
        if (!await VerifyContent(ct)) return;
        var owner = ResolveOwner(inspected);
        if (_importService != null && owner != null)
            await _importService.PreparePostImportBlocklistAsync(inspected, owner, ct);
        var removed = beforeImport
            ? await _safeDeletion.RemoveRejectedContentTorrentAsync(inspected, VerifyContent, path => CurrentScanPolicy() && TorrentContentScan.VerifySourceVersion(scan!, path), VerifyAllVersions, VerifyImportInactive, ct)
            : await _safeDeletion.RemovePostImportTorrentAsync(inspected, VerifyContent, path => CurrentScanPolicy() && TorrentContentScan.VerifySourceVersion(scan!, path), VerifyAllVersions, ct);
        await WorkerHistory.RecordAsync(new()
        {
            Type = "media-validation",
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            ClientInstance = torrent.ClientInstanceId,
            Summary = removed.Success ? "Verified media rejection removed a torrent with no valid eligible content" : "Verified media rejection retained a torrent with no valid eligible content",
            Outcome = removed.Success ? "completed" : "skipped"
        });
        if (!removed.Success)
        {
            _logger.LogInformation("Post-import cleanup blocked for {Hash}: {Reason}", torrent.Hash, removed.Error);
            return;
        }
        if (_importService != null && owner != null)
            await _importService.ProcessStalledBlocklistAsync(inspected, owner, removed: true, ct);
    }

    // ========================================================================================
    // CORE STATE MACHINE — matches qBitrr's _process_single_torrent (arss.py:6065-6253)
    // ========================================================================================

    private async Task ProcessObservedTorrentAsync(TorrentInfo torrent, string category, TorrentProcessingStats stats, long observedAt,
        CancellationToken ct, ITorrentClient? source)
    {
        RequireCurrentProcessingSource(torrent, source);
        if (torrent.IsAutomationExcluded() || ConfigValidationHelper.IsConflictingSpecialCategory(_config, torrent.Category))
        {
            stats.Ignored++;
            return;
        }

        using var cacheObservation = (_cache as DbTorrentCacheService)?.BeginObservation(_dbContext, torrent);
        using var failureObservation = FailureObservation.Begin();
        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["ClientInstance"] = torrent.ClientInstanceId,
            ["TorrentCategory"] = category,
            ["TorrentHash"] = torrent.Hash
        });
        var issue = ProcessingIssue(category, torrent.ClientInstanceId, torrent.Hash);
        try
        {
            TorrentStateCommands.Reconcile(_dbContext, torrent, observedAt, nonStorageOnly: true);
            var priorStateCommand = TorrentStateCommands.PendingCommand(_dbContext, torrent)?.Kind;
            if (_issues != null) await _issues.ResolveAsync(RetiredOwnershipIssue(torrent), ct);
            _activeRemovalBlocks.Clear();
            _allowlistAccepted = false;
            _allowlistInspectionVerified = false;
            _customFormatAccepted = false;
            _registrationTriggerCleared = false;
            _torrentRemoved = false;
            await ProcessSingleTorrentAsync(torrent, category, stats, ct, source);
            RequireCurrentProcessingSource(torrent, source);
            TorrentStateCommands.RequireKnownRoutineOutcome(_dbContext, torrent, priorStateCommand, observationStartedAt: observedAt);
            await ReconcileRemovalWarningsAsync(torrent, category, ct);
            // Native content evidence is independent of historical Arr import associations.
            // In particular, a retained unbound import claim must not prevent a harmless scan.
            // Import/filter paths can already have completed the scan; this is a durable lookup then.
            if (!_torrentRemoved && ResolveOwner(torrent) is { } route
                && _qbitManager.GetClient(torrent.ClientInstanceId) is { } scanClient)
            {
                if (TorrentContentScan.Complete(torrent))
                {
                    var scanConfig = CategoryRoutingHelper.FindArrForProcessingCategory(_config, route) is { } section
                        ? _config.ArrInstances[section].Torrent : null;
                    await EnsureContentScanAsync(torrent, scanClient, scanConfig, ct);
                }
                else if (_mediaValidation != null)
                {
                    try { await TorrentContentScan.InspectEarlyAsync(_dbContext, _config, torrent, scanClient, _mediaValidation, _clock, ct); }
                    catch (Exception ex) when (ex is IOException or System.Data.Common.DbException)
                    { _logger.LogDebug("Preliminary media probe deferred for {Hash}: {ErrorType}", torrent.Hash, ex.GetType().Name); }
                }
            }
            if (!_torrentRemoved && !_config.Settings.Tagless && !HasQbitTag(torrent, TorrentTags.Imported)
                && _importService is ArrImportService imports)
                await imports.VerifyConfirmedImportedTagAsync(torrent, ct);
            RequireCurrentProcessingSource(torrent, source);
            if (_issues != null)
                await _issues.ResolveAsync(issue, ct);
        }
        catch (NativeTorrentAbsentException)
        {
            _logger.LogInformation("Torrent {Hash} disappeared from {Instance}; skipping stale inventory", torrent.Hash, torrent.ClientInstanceId);
            _torrentRemoved = true;
            await ReconcileRemovalWarningsAsync(torrent, category, ct);
            RequireCurrentProcessingSource(torrent, source);
            if (_issues != null) await _issues.ResolveAsync(issue, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            List<TorrentInfo>? inventory = null;
            try
            {
                RequireCurrentProcessingSource(torrent, source);
                var client = _qbitManager.GetClient(torrent.ClientInstanceId);
                if (client != null) inventory = await ReadObservedInventoryAsync(torrent.ClientInstanceId, client, ct);
                RequireCurrentProcessingSource(torrent, source);
            }
            catch (RetiredTorrentClientException)
            {
                ct.ThrowIfCancellationRequested();
                // Retirement prevented verification of a real 404; retain the failure and defer the old inventory.
                if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "torrent processing", "process torrent")), ct);
                throw new AggregateException("Unable to verify torrent disappearance before client retirement.", ex,
                    new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }));
            }
            catch (SqliteWriteBusyException)
            {
                // A failed disappearance read is not proof that the original 404 recovered.
                if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "torrent processing", "process torrent")), ct);
                throw new AggregateException("Unable to verify torrent disappearance during database contention.", ex,
                    new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>()));
            }
            catch (ConfigurationBusyException refreshError) when (AutomationInventoryObservation.IsConfigurationDeferral(refreshError))
            {
                if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "torrent processing", "process torrent")), ct);
                throw new AggregateException("Unable to verify torrent disappearance before configuration changed.", ex,
                    new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>()));
            }
            catch (Exception refreshError) when (refreshError is not OperationCanceledException)
            {
                if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(refreshError)).WithFailure(DatabaseFailureDiagnostics.FromException(refreshError, "torrent client", "refresh inventory")), ct);
                throw;
            }
            if (inventory != null && !inventory.Any(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("Torrent {Hash} disappeared from {Instance}; skipping stale inventory", torrent.Hash, torrent.ClientInstanceId);
                _torrentRemoved = true;
                await ReconcileRemovalWarningsAsync(torrent, category, ct);
                RequireCurrentProcessingSource(torrent, source); // Absence is already verified; only remaining cleanup can be deferred.
                if (_issues != null) await _issues.ResolveAsync(issue, ct);
                return;
            }
            if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "torrent processing", "process torrent")), ct);
            throw;
        }
        catch (RetiredTorrentClientException) { throw; }
        catch (SqliteWriteBusyException)
        {
            // The grouped database issue is reported by the bounded retry. Keep existing claims and retry next scan.
            _logger.LogDebug("Torrent processing deferred for database contention on {Client}", torrent.ClientInstanceId);
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !AutomationInventoryObservation.IsConfigurationDeferral(ex))
        {
            if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "torrent processing", "process torrent")), ct);
            throw;
        }
    }

    private async Task ProcessSingleTorrentAsync(
        TorrentInfo torrent,
        string category,
        TorrentProcessingStats stats,
        CancellationToken ct, ITorrentClient? source = null)
    {
        _logger.LogTrace(
            "Torrent [{Name}]: State[{State}] | Progress[{Progress:P1}] | Ratio[{Ratio:F2}] | " +
            "AddedOn[{AddedOn}] | Availability[{Availability:P1}] | Size[{Size}] | Hash[{Hash}] | " +
            "ETA[{Eta}s] | LastActivity[{LastActivity}] | CompletionOn[{CompletionOn}] | SeedingTime[{SeedTime}s] | " +
            "NativeRatioLimit[{RatioLimit}] | NativeSeedLimit[{SeedLimit}min] | NativeInactiveLimit[{InactiveLimit}min]",
            torrent.Name, torrent.State, torrent.Progress, torrent.Ratio,
            torrent.AddedOn, torrent.Availability, torrent.Size, torrent.Hash,
            torrent.Eta, torrent.LastActivity, torrent.CompletionOn, torrent.SeedingTime,
            torrent.RatioLimit, torrent.SeedingTimeLimit, torrent.InactiveSeedingTimeLimit);

        // Invalidate stale hash-keyed cache before policy reads; persist positive timer interruptions before a library write can contend.
        var prior = await ReadLibraryIdentityAsync(torrent, ct);
        RequireCurrentProcessingSource(torrent, source);
        if (TorrentLibraryIdentity.IsBound(torrent) && (prior == null || !TorrentLibraryIdentity.Matches(prior, torrent, _config))
            || prior?.ClientEndpointBinding != null && !TorrentLibraryIdentity.Matches(prior, torrent, _config))
            InvalidateLibraryCaches(torrent);
        var state = ParseTorrentState(torrent.State);
        var arrCfg = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) is { } arrSection
            ? _config.ArrInstances[arrSection] : null;
        var stalledSettings = ResolveStalledSettings(_config, torrent, arrCfg);
        _logger.LogTrace("Torrent policy inputs for {Hash}: parsedState={ParsedState}; effectiveIgnoreYoungerThan={IgnoreAge}s; effectiveStalledDelay={StalledDelay}min; ArrConfigured={ArrConfigured}; importedTag={Imported}; ignoredTag={Ignored}; freeSpacePaused={FreeSpacePaused}",
            torrent.Hash, state, stalledSettings.IgnoreTorrentsYoungerThan, stalledSettings.StalledDelay, arrCfg != null,
            HasTag(torrent, TorrentTags.Imported), HasTag(torrent, IgnoredTag), HasTag(torrent, FreeSpacePausedTag));
        static string Timestamp(long value) => value is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(value).ToString("O") : $"unknown ({value})";
        _logger.LogTrace("Torrent timeline for {Hash}: added={AddedAt}; lastActive={LastActiveAt}; completed={CompletedAt}",
            torrent.Hash, Timestamp(torrent.AddedOn), Timestamp(torrent.LastActivity), Timestamp(torrent.CompletionOn));
        var ignoreYoungerThan = stalledSettings.IgnoreTorrentsYoungerThan;
        var timeNow = _clock.GetUtcNow().ToUnixTimeSeconds();
        var metadata = state is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL;
        var stallState = metadata || state == TorrentState.StalledDownloading || AvailabilityIndicatesStall(torrent, arrCfg);
        var pause = stallState || state == TorrentState.PausedDownloading
            ? FreeSpacePauseGuard.Read(_dbContext, torrent) : new PauseAttribution();
        if ((stallState || state == TorrentState.PausedDownloading)
            && FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent, pause))
        {
            _downloadStalls?.Observe(torrent, false, 0, 0, _config.Revision);
            await ResetObservedStallAsync(torrent, torrent.ObservedAtUnixSeconds, includeBase: true, ct);
            UpdateStats(state, stats);
            _logger.LogDebug("Torrent {Client}/{Hash} is protected by a free-space pause", torrent.ClientInstanceId, torrent.Hash);
            return;
        }
        var additionalGrace = DownloadStallTracker.AdditionalGraceSeconds(torrent, arrCfg, stalledSettings.StalledDelay);
        var continuousStall = additionalGrace > 0 && (metadata || state == TorrentState.StalledDownloading
            || AvailabilityIndicatesStall(torrent, arrCfg)
            && _cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash))
            && !HasTag(torrent, IgnoredTag) && !HasTag(torrent, FreeSpacePausedTag);
        var clientConfig = _config.GetTorrentClient(torrent.ClientInstanceId);
        var maxObservationGap = 2 * (clientConfig?.TorrentScanIntervalSeconds ?? 30);
        var observedAt = torrent.ObservedAtUnixSeconds;
        var fresh = PersistedTorrentTimers.IsFresh(torrent, timeNow, maxObservationGap / 2);
        if (!fresh && observedAt > 0 && stallState && stalledSettings.StalledDelay >= 0
            && !torrent.IsAutomationExcluded() && _qbitManager.GetClient(torrent.ClientInstanceId) is { } stalledClient)
        {
            // A long category scan must not starve late candidates or authorize them from stale counters.
            var nativeReadStarted = _clock.GetUtcNow();
            var readStarted = nativeReadStarted.ToUnixTimeSeconds();
            var revision = _config.Revision;
            var latest = await stalledClient.GetTorrentAsync(torrent.Hash, ct);
            AutomationInventoryObservation.EnsureCurrent(_config, revision, stalledClient, ct);
            var readCompleted = _clock.GetUtcNow().ToUnixTimeSeconds();
            if (readCompleted >= readStarted && readCompleted - readStarted <= maxObservationGap
                && latest != null && latest.HasObservedCategory && SeedingService.SameRemovalCandidate(torrent, latest)
                && (!torrent.ObservedDownloaded.HasValue || latest.ObservedDownloaded.HasValue)
                && latest.Downloaded == torrent.Downloaded && latest.ObservedAmountLeft == torrent.ObservedAmountLeft
                && latest.ReportedDownloadSpeed == torrent.ReportedDownloadSpeed
                && latest.ReportedAvailability == torrent.ReportedAvailability
                && (!torrent.HasObservedTags || latest.HasObservedTags) && latest.Tags == torrent.Tags
                && (!torrent.HasObservedSuperSeeding || latest.HasObservedSuperSeeding) && latest.SuperSeeding == torrent.SuperSeeding)
            {
                timeNow = readCompleted;
                observedAt = torrent.ObservedAtUnixSeconds = readStarted;
                torrent.NativeObservationStartedAt = nativeReadStarted;
                fresh = true;
            }
            else if (latest == null || latest.AddedOn > 0 && (latest.AddedOn != torrent.AddedOn
                || latest.HasObservedCategory && latest.Category != torrent.Category
                || DefinitelyInterruptsAdditionalStall(latest)
                || latest.ObservedDownloaded.HasValue && torrent.ObservedDownloaded.HasValue && latest.Downloaded != torrent.Downloaded
                || latest.AmountLeft > 0 && latest.AmountLeft != torrent.AmountLeft
                || latest.ReportedDownloadSpeed.HasValue && torrent.ReportedDownloadSpeed.HasValue && latest.ReportedDownloadSpeed != torrent.ReportedDownloadSpeed
                || latest.ReportedAvailability.HasValue && torrent.ReportedAvailability.HasValue && latest.ReportedAvailability != torrent.ReportedAvailability
                || latest.HasObservedTags && torrent.HasObservedTags && latest.Tags != torrent.Tags
                || latest.HasObservedSuperSeeding && torrent.HasObservedSuperSeeding && latest.SuperSeeding != torrent.SuperSeeding))
                await ResetObservedStallAsync(torrent, readStarted, includeBase: latest == null || latest.AddedOn != torrent.AddedOn, ct);
        }
        if (fresh && !stallState && DefinitelyInterruptsBaseStall(torrent, arrCfg))
            await ResetObservedStallAsync(torrent, observedAt, includeBase: true, ct);
        else if (fresh && !continuousStall && DefinitelyInterruptsAdditionalStall(torrent))
            await ResetObservedStallAsync(torrent, observedAt, includeBase: false, ct);
        var continuousStallHold = additionalGrace > 0 && AvailabilityStallUnknown(torrent, arrCfg) || continuousStall && (_dbContext.Database.IsSqlite()
            ? await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => DownloadStallTracker.ObserveDeadline(_dbContext, clientConfig, torrent, timeNow, pause.ResumedAt,
                additionalGrace, additional: true), ct, _logger, _issues) is not { } expiry || timeNow < expiry
            : (_downloadStalls?.Observe(torrent, fresh, observedAt, maxObservationGap, _config.Revision, pause.ResumedAt).Seconds ?? 0)
                < additionalGrace);
        if (!continuousStall && !_dbContext.Database.IsSqlite())
            _downloadStalls?.Observe(torrent, false, observedAt, maxObservationGap, _config.Revision);

        var libraryEntry = await EnsureTorrentInDatabaseAsync(torrent, category, ct, source);
        // Cache torrent metadata only after the current library identity is reconciled.
        _cache.SetCategory(torrent.QBitInstanceName, torrent.Hash, torrent.Category);
        _cache.SetName(torrent.QBitInstanceName, torrent.Hash, torrent.Name);

        // PRE-STEP 0: Tracker actions — runs for EVERY torrent BEFORE the state machine
        // (qBitrr: _process_single_torrent_trackers — arss.py:6070)
        // TorrentPolicyManager owns this when global SortTorrents is enabled (arss.py:6615-6628).
        if (_seedingService != null)
        {
            if (!(TorrentPolicyHelper.PolicyManagerOwnsTrackerSync(_config)
                  && TorrentPolicyHelper.IsMonitoredPolicyCategory(_config, torrent.Category, torrent.ClientInstanceId)))
                await _seedingService.ApplyTrackerActionsForTorrentAsync(torrent, ct);
            await _seedingService.ApplySeedingLimitsAsync(torrent, ct);
        }

        var protectionClient = _qbitManager.GetClient(torrent.ClientInstanceId);
        bool ConflictingManagedDownload(TorrentInfo current) => !current.IsAutomationExcluded()
            && TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(current.State)
            && !TorrentStateCommands.StorageDownloadCompleted(current) && ResolveOwner(current) != null
            && _config.GetTorrentClient(current.ClientInstanceId) is { Disabled: false } sharedSettings
            && !sharedSettings.Maintenance.ExcludedCategories.Contains(current.Category, StringComparer.OrdinalIgnoreCase)
            && TorrentTags.MatchAny(current.Tags, sharedSettings.Maintenance.ExcludedTags) == null
            && SharedStorageGuard.HasConfirmedWritableConflict(_dbContext, current);
        if (protectionClient != null && ConflictingManagedDownload(torrent))
        {
            if (await MayPauseAsync(protectionClient, torrent, ct))
                await SetRoutineRunningAsync(protectionClient, torrent, false, DateTime.UtcNow.Ticks, "shared-storage-pause", ct,
                    authorizeEligibility: ConflictingManagedDownload);
            return;
        }
        if (protectionClient != null && !HasTag(torrent, IgnoredTag)
            && SharedFileFilterPriorities.Read(_dbContext, torrent).Entries.Count > 0
            && (_seedingService == null || !await _seedingService.HnrAllowsDeleteAsync(torrent, "restore protected file priorities", ct)))
        {
            var files = await protectionClient.GetTorrentFilesAsync(torrent.Hash, ct);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !await SharedFileFilterPriorities.ReconcileAsync(
                _dbContext, protectionClient, torrent, files, [], () => FilePriorityTargetCurrent(protectionClient, torrent), null, ct,
                (current, proposed, projection, token) => SharedStorageGuard.VerifyNativeWriteAsync(_dbContext, _config, _qbitManager, protectionClient, current, token, proposedPriorities: proposed, projection: projection))) return;
            _cache.InvalidateTorrent(torrent.ClientInstanceId, torrent.Hash);
        }
        if (protectionClient != null && await HandleProtectedPauseAsync(protectionClient, torrent, ct)) return;

        if (!TorrentLibraryIdentity.Matches(libraryEntry, torrent, _config)
            && (TorrentLibraryIdentity.IsBound(torrent) || libraryEntry.ClientEndpointBinding != null || libraryEntry.Imported
                || libraryEntry.ImportSubmittedAt.HasValue || libraryEntry.AutoDeletePendingAddedOn.HasValue || libraryEntry.FreeSpacePaused))
        {
            if (TorrentLibraryIdentity.IsBound(torrent) && TorrentLibraryIdentity.UnverifiedImportClaim(libraryEntry, torrent))
            {
                var historical = await ReconcileUnboundImportAsync(torrent, libraryEntry, category, ct);
                // The claim is deliberately unbound: do not enter file cleanup, import replay or removal.
                if (historical && protectionClient != null && IsFinishedPausedUpload(torrent))
                    await ResumeFinishedUploadAsync(protectionClient, torrent, ignoreYoungerThan, removalDue: false, ct);
                var historicalRecovery = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig();
                if ((MaintenanceRecovery.IsErrorState(torrent, historicalRecovery)
                    || MaintenanceRecovery.Read(_dbContext, torrent, "ErrorRecovery").Stage != "new")
                    && !await MaintenanceRecovery.ObserveAsync(_dbContext, torrent, MaintenanceOperation.ErrorRecovery.ToString(),
                        MaintenanceRecovery.IsErrorState(torrent, historicalRecovery), historicalRecovery, torrent.NativeObservationStartedAt, ct,
                        _logger, _issues, TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent).Arr))
                    throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
            }
            UpdateStats(state, stats);
            return;
        }

        if (arrCfg != null && !SharedFiltersAvailable(arrCfg.Torrent))
        {
            await ReportFileFilterHoldAsync(torrent, "allowlist.shared-unavailable", "A configured shared file filter is unavailable.",
                "Restore the shared filter source and wait for its next refresh.");
            return;
        }

        // PRE-STEP 1: Resolve leave_alone / remove_torrent / maxEta (qBitrr: _should_leave_alone)
        var (leaveAlone, maxEta, removeTorrent) = await ResolveLeaveAloneAsync(torrent, state, arrCfg, ct);
        _logger.LogDebug("Torrent [{Name}]: LeaveAlone={LeaveAlone}, MaxETA={MaxEta}, RemoveTorrent={Remove}",
            torrent.Name, leaveAlone, maxEta, removeTorrent);

        // PRE-STEP 2: Stalled check for MetaDL / StalledDL / Downloading states
        // (qBitrr: _stalled_check — runs before the state machine)
        var stalledIgnore = false;
        var unregisteredDownload = false;
        if (fresh && IsUnregisteredCleanupScope(_config, torrent) && protectionClient != null
            && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, torrent))
        {
            _registrationTriggerCleared = torrent.Progress == 1 || torrent.ReportedDownloadSpeed > 1024;
            if (IsInactiveIncompleteDownload(torrent))
            {
                var trackers = await TrackerObservation.ReadAsync(protectionClient, torrent, ct);
                unregisteredDownload = TrackerRecovery.AllRegistrationsLost(trackers);
                _registrationTriggerCleared = trackers?.Any(t => t.Tier >= 0 && t.Status == 2 && string.IsNullOrWhiteSpace(t.Msg)) == true;
            }
        }
        if (!unregisteredDownload && state is (TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL
            or TorrentState.StalledDownloading or TorrentState.Downloading))
        {
            stalledIgnore = await StalledCheckAsync(
                torrent,
                state,
                arrCfg,
                stalledSettings.StalledDelay,
                stalledSettings.IgnoreTorrentsYoungerThan,
                continuousStallHold,
                timeNow,
                ct);
        }

        // Update statistics based on state
        UpdateStats(state, stats);

        if (IsCheckingState(state)) return;

        var client = _qbitManager.GetClient(torrent.QBitInstanceName);
        if (client == null)
        {
            _logger.LogInformation("Skipping torrent [{Name}]: client is unavailable", torrent.Name);
            return;
        }

        var pausedUpload = state == TorrentState.PausedUploading;
        var lastSubmittedAt = ImportScanIdentity.SubmittedAt(libraryEntry);
        var submittedAt = libraryEntry.ImportSubmittedAt is { } firstSubmission
            ? DateTimeOffset.FromUnixTimeSeconds(firstSubmission)
            : lastSubmittedAt;
        var addedAt = torrent.AddedOn is > 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn)
            : (DateTimeOffset?)null;
        var pendingImport = !libraryEntry.Imported && submittedAt.HasValue;
        if (pausedUpload && pendingImport && submittedAt is { } pausedSubmission
            && await TryFinalizeImportedTorrentAsync(torrent, libraryEntry, addedAt ?? pausedSubmission, cleanupComplete: false, ct))
            return;

        if (pausedUpload)
        {
            if (!IsFinishedPausedUpload(torrent) || await ReadPausedUploadAsync(client, torrent, ct) == null)
                return;
            if (arrCfg == null && !TorrentInventoryService.HasUsableFiles(torrent, await client.GetTorrentFilesAsync(torrent.Hash, ct))) return;
            if (arrCfg != null)
            {
                var filterResult = await ApplyFileFilterAsync(torrent, arrCfg, client, completed: true, ct);
                if (!filterResult.Ready || filterResult.Deleted)
                {
                    if (filterResult.ExcludedWithHnr)
                        await ResumeFinishedUploadAsync(client, torrent, ignoreYoungerThan, removalDue: true, ct);
                    return;
                }
                _cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
                if (filterResult.RetryCleanup) _cache.MarkAllowlistRetry(torrent.ClientInstanceId, torrent.Hash);
            }
        }

        var rescueConfirmed = false;
        var importedSourceHeld = false;
        bool NeedsImportedTag() => libraryEntry.Imported && !_config.Settings.Tagless && client.Capabilities.Tags
            && !HasQbitTag(torrent, TorrentTags.Imported) && _importService != null;
        var repairImportTag = NeedsImportedTag();
        if (arrCfg != null && _importService != null)
        {
            if (!libraryEntry.Imported && TorrentContentScan.Complete(torrent))
                await EnsureContentScanAsync(torrent, client, arrCfg.Torrent, ct, requireCurrentProbeRevision: true);
            var rescue = await _importService.TryRescueImportAsync(torrent, category, ct);
            if (repairImportTag && rescue is ImportRescueOutcome.Pending or ImportRescueOutcome.Unconfirmed)
                throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
            if (rescue == ImportRescueOutcome.Pending) return;
            if (rescue == ImportRescueOutcome.ConfirmedSourceHeld)
            {
                importedSourceHeld = true;
                if (await CompleteConfirmedImportAsync(torrent, libraryEntry, cleanupComplete: false, ct, sourceHeld: true) && pausedUpload)
                    await ResumeFinishedUploadAsync(client, torrent, ignoreYoungerThan, removalDue: false, ct);
            }
            if (rescue == ImportRescueOutcome.PayloadChanged)
            {
                if (libraryEntry.Imported || libraryEntry.ImportSubmittedAt.HasValue || libraryEntry.AutoDeletePendingAddedOn.HasValue)
                {
                    libraryEntry.Imported = false;
                    libraryEntry.ImportSubmittedAt = null;
                    libraryEntry.AutoDeletePendingAddedOn = null;
                    await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
                }
                TorrentLibraryIdentity.ClearScan(libraryEntry);
                await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
                if (await IsReadyForImportAsync(torrent.Hash, torrent.ClientInstanceId, ct))
                    await ImportTorrentAsync(torrent.Hash, torrent.ClientInstanceId, ct);
                return;
            }
            rescueConfirmed = rescue == ImportRescueOutcome.Confirmed;
            if (rescueConfirmed && !libraryEntry.Imported)
                await CompleteConfirmedImportAsync(torrent, libraryEntry, cleanupComplete: false, ct);
        }
        else if (arrCfg?.Torrent.RescueBlockedImports == true) return;

        if (!importedSourceHeld && repairImportTag && NeedsImportedTag()) await MarkConfirmedImportTagAsync(torrent, ct);

        var recovery = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig();
        if ((MaintenanceRecovery.IsErrorState(torrent, recovery) || MaintenanceRecovery.Read(_dbContext, torrent, "ErrorRecovery").Stage != "new")
            && !await MaintenanceRecovery.ObserveAsync(_dbContext, torrent, MaintenanceOperation.ErrorRecovery.ToString(),
                MaintenanceRecovery.IsErrorState(torrent, recovery), recovery, torrent.NativeObservationStartedAt, ct, _logger, _issues,
                CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) ?? ""))
            throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
        var recoveryBlocksRemoval = MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent, recovery);
        if (MaintenanceRecovery.IsErrorState(torrent, recovery))
        {
            _logger.LogInformation("Keeping {Hash}: recovery is pending, disabled, or unsuccessful", torrent.Hash);
            return;
        }

        // Historical import status never grants cleanup; independent native recovery must still run.
        if (importedSourceHeld) return;
        pendingImport = !libraryEntry.Imported && submittedAt.HasValue;
        var completedForImport = arrCfg != null && torrent.AddedOn > 0
            && torrent.CompletionOn > 0
            && torrent.ObservedAmountLeft == 0
            && IsCompleteState(state)
            && !string.IsNullOrEmpty(torrent.ContentPath)
            && torrent.CompletionOn < timeNow - 60;
        // Branch 1: A failed custom-format check may qualify for protected removal.
        var checkCustomFormat = (!completedForImport || pausedUpload && !libraryEntry.Imported) && !rescueConfirmed && !pendingImport && !recoveryBlocksRemoval && _importService != null
            && arrCfg != null
            && !HasTag(torrent, IgnoredTag) && !HasTag(torrent, FreeSpacePausedTag);
        var scoreService = _importService as ArrImportService;
        async Task<ArrImportService.FormatAssessment> AssessCustomFormatAsync()
        {
            if (!checkCustomFormat) return ArrImportService.FormatAssessment.Unavailable;
            if (scoreService != null)
                return await scoreService.AssessTorrentCustomFormatAsync(torrent, category, refresh: false, ct);
            return await _importService!.IsCustomFormatUnmetAsync(torrent, category, ct)
                ? ArrImportService.FormatAssessment.BelowCurrent : ArrImportService.FormatAssessment.Accepted;
        }
        var scoreAssessment = pausedUpload ? await AssessCustomFormatAsync() : ArrImportService.FormatAssessment.Unavailable;
        if (pausedUpload && !libraryEntry.AutoDeletePendingAddedOn.HasValue)
            await ResumeFinishedUploadAsync(client, torrent, ignoreYoungerThan, removalDue: ArrImportService.IsRejection(scoreAssessment), ct);

        if (pendingImport || libraryEntry.AutoDeletePendingAddedOn.HasValue)
        {
            var ownerConfig = _config.ArrInstances.GetValueOrDefault(libraryEntry.ArrInstance);
            var cleanupComplete = await CompleteExcludedFileCleanupAsync(client, torrent, ownerConfig, ct);
            if (libraryEntry.AutoDeletePendingAddedOn.HasValue)
            {
                if (await TryCompleteImportAutoDeleteAsync(client, torrent, libraryEntry, cleanupComplete, ct))
                    return;
                if (libraryEntry.AutoDeletePendingAddedOn.HasValue)
                {
                    if (pausedUpload)
                        await ResumeFinishedUploadAsync(client, torrent, ignoreYoungerThan, removalDue: true, ct);
                    else if (torrent.IsStopped && leaveAlone && !HasTag(torrent, FreeSpacePausedTag))
                        await ResumePausedDownloadAsync(client, torrent, ct);
                    return;
                }
            }
            if (pendingImport && submittedAt is { } confirmationStart)
            {
                if ((!pausedUpload && await TryFinalizeImportedTorrentAsync(torrent, libraryEntry, addedAt ?? confirmationStart, cleanupComplete, ct))
                    || DateTimeOffset.UtcNow - (lastSubmittedAt ?? confirmationStart) < TimeSpan.FromMinutes(15))
                    return;
                TorrentLibraryIdentity.ClearScan(libraryEntry);
                await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            }
        }

        if (pendingImport && !completedForImport) return;
        if (completedForImport && !pendingImport && !libraryEntry.Imported && addedAt is { } importHistoryStart
            && await TryFinalizeImportedTorrentAsync(torrent, libraryEntry, importHistoryStart,
                _cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash), ct))
            return;
        if (!pausedUpload && completedForImport && !pendingImport && (!_cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash) || arrCfg!.Torrent.SharedFileFilters.Count > 0)
            && !_cache.IsAllowlistRetryCoolingDown(torrent.ClientInstanceId, torrent.Hash, AllowlistRetryCooldown))
        {
            var filterResult = await ApplyFileFilterAsync(torrent, arrCfg!, client, completed: true, ct);
            if (filterResult.Deleted || !filterResult.Ready) return;
            if (filterResult.RetryCleanup) _cache.MarkAllowlistRetry(torrent.ClientInstanceId, torrent.Hash);
            else _cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
        }

        // ================================================================================
        // STATE MACHINE — if/elif chain matching qBitrr's _process_single_torrent ordering
        // ================================================================================

        if (unregisteredDownload)
        {
            if (!recoveryBlocksRemoval && !rescueConfirmed && !libraryEntry.Imported && !pendingImport
                && !libraryEntry.AutoDeletePendingAddedOn.HasValue && await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct,
                intent: TorrentRemovalIntent.UnregisteredDownload, requireObservation: true,
                triggerEvidence: "Every real tracker reports that this inactive download is unregistered."))
            {
                stats.Failed++;
                if (arrCfg != null && _importService != null)
                    await _importService.ProcessStalledBlocklistAsync(torrent, arrCfg.Category, removed: true, ct);
            }
            return;
        }

        if (!pausedUpload) scoreAssessment = await AssessCustomFormatAsync();
        _customFormatAccepted = completedForImport && !pausedUpload || scoreAssessment == ArrImportService.FormatAssessment.Accepted;
        if (ArrImportService.IsRejection(scoreAssessment))
        {
            var hnrAllows = _seedingService != null && await _seedingService.HnrAllowsDeleteAsync(torrent, "CF unmet deletion", ct);
            if (hnrAllows)
            {
                _logger.LogInformation("Removal candidate (custom format unmet): [{Name}] | Hash[{Hash}]",
                    torrent.Name, torrent.Hash);
                if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct,
                    stillApplies: current => _importService!.ConfirmCustomFormatUnmetAsync(current, ResolveOwner(current) ?? "", ct),
                    intent: TorrentRemovalIntent.RejectedByCustomFormat))
                    stats.Failed++;
                return;
            }
            var decision = _seedingService == null ? null : await _seedingService.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByCustomFormat, ct);
            await LogRemovalBlocked(torrent, TorrentRemovalIntent.RejectedByCustomFormat,
                decision?.Reason ?? "HnR evidence did not authorize custom-format removal.", "custom-format.hnr", decision);
            if (pausedUpload) return;
        }
        // Import allowed completed content before routine seeding cleanup; H&R only authorizes deletion.
        if (completedForImport && !libraryEntry.Imported)
        {
            stats.Completed++;
            if (await IsReadyForImportAsync(torrent.Hash, torrent.QBitInstanceName, ct))
            {
                _logger.LogInformation("Completed torrent ready for import: [{Name}] | Progress[{Progress:P1}] | Hash[{Hash}]",
                    torrent.Name, torrent.Progress, torrent.Hash);
                await ImportTorrentAsync(torrent.Hash, torrent.QBitInstanceName, ct);
            }
        }
        // Branch 2: Ratio/seed limit met AND not leave_alone AND fully downloaded → delete
        // (qBitrr line 6106-6109: remove_torrent and not leave_alone and amount_left==0)
        else if (!recoveryBlocksRemoval && removeTorrent && !leaveAlone && torrent.ObservedAmountLeft == 0
            && (arrCfg == null || libraryEntry.Imported))
        {
            _logger.LogInformation("Removal candidate (ratio/seed limit reached): [{Name}] | Ratio[{Ratio:F2}] | SeedingTime[{SeedTime}s] | Hash[{Hash}]",
                torrent.Name, torrent.Ratio, torrent.SeedingTime, torrent.Hash);
            if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct, intent: RetirementGuard.Intent(_config, torrent)))
                stats.Failed++;
        }
        // Branch 3: Failed category → delete (qBitrr line 6110-6112)
        // Failed-category requests still require clearance at the final removal boundary.
        else if (CategoryPathHelper.MatchesSpecialCategory(torrent.Category, _config.Settings.FailedCategory))
        {
            _logger.LogWarning("Removal requested for manually failed torrent: [{Name}] | Hash[{Hash}]", torrent.Name, torrent.Hash);
            if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct))
                stats.Failed++;
        }
        // Branch 4: Recheck category → recheck (qBitrr line 6113-6115)
        else if (CategoryPathHelper.MatchesSpecialCategory(torrent.Category, _config.Settings.RecheckCategory))
        {
            _logger.LogInformation("Re-checking manually set torrent: [{Name}] | Hash[{Hash}]", torrent.Name, torrent.Hash);
            if (client.Capabilities.Recheck && await MayPauseAsync(client, torrent, ct))
                LogActionResult(torrent, "recheck", await MaintenanceRecovery.RequestExplicitAsync(_dbContext, _config, _qbitManager, client, torrent, ct,
                    HnrAllowsRoutineInterruptionAsync));
        }
        // Branch 5: Missing files → delete from client, no blacklist (qBitrr line 6116-6118)
        else if (IsMissingFilesTorrent(torrent, state))
        {
            _logger.LogInformation("Removal requested for torrent with missing files: [{Name}] | State[{State}] | Hash[{Hash}]",
                torrent.Name, torrent.State, torrent.Hash);
            if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: false, ct))
                stats.Failed++;
        }
        // Branch 6: Ignored states → skip (qBitrr line 6119-6120: is_ignored_state)
        else if (IsIgnoredState(state))
        {
            _logger.LogInformation("Skipping torrent in ignored state: [{Name}] | State[{State}]", torrent.Name, state);
        }
        // Branch 7: Stopped + leave_alone → resume (qBitrr line 6121-6133)
        else if (state == TorrentState.PausedDownloading && TorrentStateCommands.IsPaused(torrent)
            && leaveAlone
            && !HasTag(torrent, FreeSpacePausedTag)
            && !HasTag(torrent, IgnoredTag))
        {
            _logger.LogInformation("Resuming stopped torrent (leave_alone): [{Name}] | State[{State}] | Hash[{Hash}]",
                torrent.Name, torrent.State, torrent.Hash);
            await ResumePausedDownloadAsync(client, torrent, ct);
        }
        // Branch 8: Stalled DL / MetaDL + not stalled_ignore → stalled processing (qBitrr line 6134-6140)
        else if ((state is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL
            or TorrentState.StalledDownloading)
            && !HasTag(torrent, IgnoredTag)
            && !HasTag(torrent, FreeSpacePausedTag)
            && StalledHandlingEnabled(stalledSettings.StalledDelay)
            && !stalledIgnore && !continuousStallHold)
        {
            await ProcessStalledTorrentAsync(
                torrent, "Stalled State", client, stats,
                stalledSettings.IgnoreTorrentsYoungerThan, timeNow, ct,
                arrCfg, metadataStall: metadata, requireObservation: continuousStall);
        }
        // Shared rules refresh every scan. Successful refreshes can continue through the remaining checks.
        else if (IsActiveDownloadingState(state) && state != TorrentState.MetadataDownloading
            && arrCfg?.Torrent.SharedFileFilters.Count > 0
            && await SharedFilterBlocksProcessingAsync(arrCfg))
        {
            return;
        }
        // Branch 9: Downloading + not yet file-filtered → file filter (qBitrr line 6141-6147)
        else if (IsActiveDownloadingState(state)
            && state != TorrentState.MetadataDownloading
            && !_cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash))
        {
            if (arrCfg != null)
            {
                var filterResult = await ApplyFileFilterAsync(torrent, arrCfg, client, completed: false, ct);
                if (filterResult.Deleted) return;
                if (filterResult.Ready)
                    _cache.MarkFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash);
            }
            else
            {
                _cache.MarkFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash);
                _cache.MarkFileFiltered(torrent.QBitInstanceName, torrent.Hash);
            }
        }
        // Branch 10: In timed ignore cache → resume if stopped, else skip (qBitrr line 6148-6163)
        else if (_cache.IsInIgnoreCache(torrent.QBitInstanceName, torrent.Hash))
        {
            if (state == TorrentState.PausedDownloading && torrent.IsStopped
                && !HasTag(torrent, FreeSpacePausedTag)
                && !HasTag(torrent, IgnoredTag))
            {
                _logger.LogInformation("Resuming stopped torrent (in ignore cache): [{Name}]", torrent.Name);
                await ResumePausedDownloadAsync(client, torrent, ct);
            }
            else
            {
                _logger.LogInformation("Skipping torrent in ignore cache: [{Name}]", torrent.Name);
            }
        }
        // Branch 11: Queued upload → pause if !leave_alone (qBitrr line 6164-6165)
        else if (state == TorrentState.QueuedUploading)
        {
            if (leaveAlone)
            {
                _logger.LogInformation("Queued upload, allowing seeding: [{Name}]", torrent.Name);
            }
            else
            {
                _logger.LogInformation("Pausing queued upload torrent: [{Name}]", torrent.Name);
                await PauseForSeedingLimitsAsync(client, torrent, ct);
            }
        }
        // Branch 12: Paused download with amount_left → resume (qBitrr line 6167-6173)
        else if (state == TorrentState.PausedDownloading
            && torrent.AmountLeft != 0
            && !HasTag(torrent, FreeSpacePausedTag)
            && !HasTag(torrent, IgnoredTag))
        {
            _logger.LogInformation("Resuming incomplete paused download: [{Name}] | Progress[{Progress:P1}] | Hash[{Hash}]",
                torrent.Name, torrent.Progress, torrent.Hash);
            if (await ResumePausedDownloadAsync(client, torrent, ct))
                _cache.AddToIgnoreCache(torrent.QBitInstanceName, torrent.Hash, TimeSpan.FromSeconds(ignoreYoungerThan));
        }
        // Branch 13: Percentage threshold — high progress, not complete, already filtered (qBitrr line 6174-6181)
        else if (torrent.Progress <= (arrCfg?.Torrent.MaximumDeletablePercentage ?? 0.99)
            && !IsCompleteState(state)
            && !HasTag(torrent, IgnoredTag)
            && !HasTag(torrent, FreeSpacePausedTag)
            && !continuousStallHold
            && (!stalledIgnore || (stalledSettings.StalledDelay == -1
                && timeNow > torrent.AddedOn + stalledSettings.IgnoreTorrentsYoungerThan
                && IsDownloadState(state)))
            && maxEta > 0
            && torrent.LastActivity < timeNow - maxEta
            && _cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash))
        {
            await ProcessPercentageThresholdAsync(torrent, maxEta, client, stats, ct, continuousStall);
        }
        // Branch 14: Already imported and filtered → skip
        else if (libraryEntry.Imported && _cache.IsFileFiltered(torrent.QBitInstanceName, torrent.Hash))
        {
            _logger.LogInformation("Skipping already-imported torrent: [{Name}]", torrent.Name);
        }
        // Branch 15: Error state → recheck (qBitrr line 6191-6192)
        else if (state == TorrentState.Error)
        {
            _logger.LogInformation("Re-checking errored torrent: [{Name}] | Hash[{Hash}]", torrent.Name, torrent.Hash);
            _logger.LogInformation("Keeping errored torrent {Hash}; recovery never authorizes removal", torrent.Hash);
        }
        // Branch 17: Uploading + seeding limits configured → pause if !leave_alone (qBitrr line 6207-6215)
        else if (IsUploadingState(state) && !pausedUpload
            && torrent.SeedingTime > 1
            && torrent.ObservedAmountLeft == 0
            && torrent.AddedOn > 0
            && !string.IsNullOrEmpty(torrent.ContentPath)
            && GetRemoveMode(torrent, arrCfg) != -1
            && (completedForImport || _cache.IsFileFiltered(torrent.QBitInstanceName, torrent.Hash)))
        {
            if (leaveAlone || state == TorrentState.ForcedUploading)
            {
                _logger.LogInformation("Uploading, allowing seeding: [{Name}]", torrent.Name);
            }
            else
            {
                _logger.LogInformation("Pausing uploading torrent (seeding limits configured): [{Name}] | Hash[{Hash}]",
                    torrent.Name, torrent.Hash);
                await PauseForSeedingLimitsAsync(client, torrent, ct);
            }
        }
        // Branch 18: Slow download — 0 < maxEta < torrent.Eta + DoNotRemoveSlow=false (qBitrr line 6217-6227)
        else if (state != TorrentState.PausedDownloading
            && IsActiveDownloadingState(state)
            && timeNow > torrent.AddedOn + ignoreYoungerThan
            && maxEta > 0 && torrent.Eta > 0 && maxEta < torrent.Eta
            && !(arrCfg?.Torrent.DoNotRemoveSlow ?? true)
            && !HasTag(torrent, IgnoredTag)
            && !HasTag(torrent, FreeSpacePausedTag)
            && !continuousStallHold
            && (!stalledIgnore || (stalledSettings.StalledDelay == -1 && IsDownloadState(state)))
            && (arrCfg?.Torrent.RespectAlternateSpeedLimits != true || await AllowsSlowCleanupAsync(client, torrent, _logger, ct)))
        {
            _logger.LogWarning("Deleting slow torrent (ETA {Eta}s > MaxETA {Max}s): [{Name}] ({Hash})",
                torrent.Eta, maxEta, torrent.Name, torrent.Hash);
            var hnrAllows = _seedingService != null && await _seedingService.HnrAllowsDeleteAsync(torrent, "slow torrent deletion", ct);
            if (hnrAllows)
            {
                if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct,
                    stillApplies: async current =>
                    {
                        var tracker = await _seedingService!.GetTrackerConfigAsync(current, ct);
                        var currentMaxEta = SeedingLimitMerge.MergeMaxEta(arrCfg?.Torrent.MaximumETA ?? -1, tracker?.MaxETA);
                        return currentMaxEta > 0 && current.Eta > Math.Max(maxEta, currentMaxEta)
                            && (arrCfg?.Torrent.RespectAlternateSpeedLimits != true || await AllowsSlowCleanupAsync(client, current, _logger, ct));
                    },
                    requireObservation: continuousStall, maxSlowEta: maxEta,
                    respectAlternateSpeedLimits: arrCfg?.Torrent.RespectAlternateSpeedLimits == true))
                    stats.Failed++;
            }
        }
        // Branch 19: Downloading — availability-based deletion or file processing (qBitrr line 6229-6249)
        else if (IsActiveDownloadingState(state) && (!metadata || additionalGrace <= 0))
        {
            if (timeNow > torrent.AddedOn + ignoreYoungerThan
                && AvailabilityIndicatesStall(torrent, arrCfg)
                && _cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash)
                && !HasTag(torrent, IgnoredTag)
                && !HasTag(torrent, FreeSpacePausedTag)
                && StalledHandlingEnabled(stalledSettings.StalledDelay)
                && !stalledIgnore && !continuousStallHold)
            {
                // Unavailable torrent past age gate → mark for deletion
                await ProcessStalledTorrentAsync(
                    torrent, "Unavailable", client, stats,
                    stalledSettings.IgnoreTorrentsYoungerThan, timeNow, ct,
                    arrCfg, requireObservation: continuousStall);
            }
            else if (_cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash))
            {
                // Already filtered, skip
                _logger.LogDebug("Already cleaned up: [{Name}]", torrent.Name);
            }
            else
            {
                // Not yet filtered — apply file filter
                if (arrCfg != null)
                {
                    var filterResult = await ApplyFileFilterAsync(torrent, arrCfg, client, completed: false, ct);
                    if (filterResult.Deleted) return;
                    if (filterResult.Ready)
                        _cache.MarkFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash);
                }
            }
        }
        // Branch 21: Default — unprocessed
        else
        {
            if (IsCompleteState(state) && (torrent.CompletionOn <= 0 || torrent.CompletionOn >= timeNow - 60))
                _logger.LogInformation("Import deferred for [{Name}]: completion grace period has not elapsed (completion={Completion})", torrent.Name, torrent.CompletionOn);
            _logger.LogDebug("Unprocessed torrent: [{Name}] | State[{State}] | Progress[{Progress:P1}]",
                torrent.Name, state, torrent.Progress);
        }

        async Task<bool> SharedFilterBlocksProcessingAsync(ArrInstanceConfig arr)
        {
            var result = await ApplyFileFilterAsync(torrent, arr, client, completed: false, ct);
            if (result.Ready)
                _cache.MarkFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash);
            return !result.Ready || result.Deleted;
        }
    }

    // ========================================================================================
    // PRE-STEP: leave_alone resolution (qBitrr: _should_leave_alone — arss.py:5804-5892)
    // ========================================================================================

    /// <summary>
    /// Resolves whether a torrent should be left alone (allowed to seed),
    /// the effective MaxETA, and whether removal conditions are met.
    /// Manages torrentarr-allowed_seeding and torrentarr-hnr_active tags.
    /// </summary>
    private async Task<(bool LeaveAlone, int MaxEta, bool RemoveTorrent)> ResolveLeaveAloneAsync(
        TorrentInfo torrent, TorrentState state, ArrInstanceConfig? arrCfg, CancellationToken ct)
    {
        var defaultMaxEta = arrCfg?.Torrent.MaximumETA ?? -1;

        if (_seedingService == null)
        {
            _logger.LogDebug("Leave-alone decision for {Hash}: protection service unavailable; keeping torrent", torrent.Hash);
            return (true, defaultMaxEta, false);
        }

        if (!_dbContext.Database.IsSqlite()) _stalledUploads?.Touch(torrent);

        // Super seeding or forced upload → always leave alone (qBitrr: lines 5809-5810)
        if (torrent.SuperSeeding || state == TorrentState.ForcedUploading)
        {
            _logger.LogDebug("Leave-alone decision for {Hash}: superSeeding={SuperSeeding}, state={State}; routine interruption withheld", torrent.Hash, torrent.SuperSeeding, state);
            return (true, -1, false);
        }

        var isUploading = IsUploadingState(state);

        // Get tracker config for MaxETA override (qBitrr: data_settings.get("max_eta"))
        var trackerCfg = await _seedingService.GetTrackerConfigAsync(torrent, ct);
        var maxEta = SeedingLimitMerge.MergeMaxEta(defaultMaxEta, trackerCfg?.MaxETA);
        _logger.LogTrace("ETA policy for {Hash}: ArrMaximumETA={ArrEta}s; trackerMaximumETA={TrackerEta}s; effectiveMaximumETA={EffectiveEta}s; actualETA={ActualEta}s",
            torrent.Hash, defaultMaxEta, trackerCfg?.MaxETA, maxEta, torrent.Eta);

        // Check if torrent should be removed (ratio/time limits met, including stalledUP idle, plus H&R clearance)
        var shouldRemove = await _seedingService.ShouldRemoveTorrentAsync(torrent, ct);

        // leave_alone = NOT (isUploading AND shouldRemove) — qBitrr line 5862-5864
        var leaveAlone = !(isUploading && shouldRemove);

        // Free space paused → leave alone — qBitrr line 5867-5868
        if (HasTag(torrent, FreeSpacePausedTag))
        {
            leaveAlone = true;
            _logger.LogDebug("Leave-alone decision for {Hash}: free-space pause marker takes precedence", torrent.Hash);
        }

        // Tag management: torrentarr-allowed_seeding (qBitrr lines 5869-5878)
        var client = _qbitManager.GetClient(torrent.QBitInstanceName);
        if (client != null)
        {
            var hasAllowedSeeding = HasTag(torrent, AllowedSeedingTag);
            var hasFreeSpacePaused = HasTag(torrent, FreeSpacePausedTag);

            async Task<bool> StillWantsSeedingTagAsync(TorrentInfo latest, bool adding)
            {
                var latestState = ParseTorrentState(latest.State);
                if (latest.SuperSeeding || latestState == TorrentState.ForcedUploading) return false;
                // Re-evaluate the ordinary seeding limit and HnR decision after tag receipt admission.
                var removal = await _seedingService.ShouldRemoveTorrentAsync(latest, ct);
                var freeSpacePaused = HasTag(latest, FreeSpacePausedTag);
                var allowed = HasTag(latest, AllowedSeedingTag);
                var keepSeeding = !(IsUploadingState(latestState) && removal) || freeSpacePaused;
                return adding ? keepSeeding && !allowed && !freeSpacePaused : !keepSeeding && allowed || freeSpacePaused;
            }

            if (leaveAlone && !hasAllowedSeeding && !hasFreeSpacePaused)
            {
                await UpdateRoutineTagAsync(torrent, client, AllowedSeedingTag, true, latest => StillWantsSeedingTagAsync(latest, true), ct);
            }
            else if (hasAllowedSeeding && (!leaveAlone || hasFreeSpacePaused))
            {
                await UpdateRoutineTagAsync(torrent, client, AllowedSeedingTag, false, latest => StillWantsSeedingTagAsync(latest, false), ct);
            }
        }

        return (leaveAlone, maxEta, shouldRemove);
    }

    private OperationalIssueReport RemovalIssue(TorrentInfo torrent, TorrentRemovalIntent intent) => new(
        "torrent.removal." + intent, "automation", $"Torrent removal blocked ({intent})", "",
        "Resolve the specific blocker below, then allow a fresh evaluation; do not bypass unmet tracker obligations.",
        ArrInstance: RemovalArrInstance(torrent), ClientInstance: torrent.ClientInstanceId,
        SubjectType: "torrent", SubjectId: torrent.Hash, Severity: "warning", Target: "maintenance");

    private string RemovalArrInstance(TorrentInfo torrent) => ResolveOwner(torrent) is { } owner
        ? CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner) ?? "" : "";

    // A verified policy deferral used to resolve the raw category key. Preserve that
    // recovery only when an older diagnostic proves the same native category; a category
    // that is also an Arr ID cannot safely be interpreted as a historical alias.
    private async Task ResolveLegacyRemovalDeferralAsync(TorrentInfo torrent, OperationalIssueReport report)
    {
        if (_issues == null || !_config.IsOperationCurrent() || torrent.ObservedAtUnixSeconds is <= 0 or > 253402300799
            || ResolveOwner(torrent) is not { Length: > 0 } owner
            || owner.Equals(report.ArrInstance, StringComparison.OrdinalIgnoreCase)
            || _config.ArrInstances.Keys.Contains(owner, StringComparer.OrdinalIgnoreCase)) return;

        var started = DateTimeOffset.FromUnixTimeSeconds(torrent.ObservedAtUnixSeconds).UtcDateTime;
        ClientIdentityQuery.Prepare(_dbContext);
        var previous = await _dbContext.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null
            && i.Code == report.Code && ClientIdentityQuery.Matches(i.ArrInstance, owner)
            && ClientIdentityQuery.Matches(i.ClientInstance, report.ClientInstance)
            && i.SubjectType == report.SubjectType && i.SubjectId == report.SubjectId
            && i.LastObserved < started).ToListAsync();
        if (previous.Count == 0 || !previous.All(MatchesNativeCategory) || !_config.IsOperationCurrent()) return;
        await _issues.ResolveVerifiedAsync(report with { ArrInstance = owner }, started,
            "Verified current policy deferral for the historical native category");

        bool MatchesNativeCategory(OperationalIssue issue)
        {
            try { return issue.ArrInstance == owner && issue.Evidence?.Removal?.Category == torrent.Category; }
            catch (System.Text.Json.JsonException) { return false; }
        }
    }

    private async Task ReconcileRemovalWarningsAsync(TorrentInfo torrent, string category, CancellationToken ct)
    {
        var arr = _config.ArrInstances.Values.FirstOrDefault(a => CategoryPathHelper.CategoryEquals(a.Category, category));
        var state = ParseTorrentState(torrent.State);
        var stalledDelay = ResolveStalledSettings(_config, torrent, arr).StalledDelay;
        // A skipped cleanup branch provides no evidence that its warning recovered.
        bool Recovered(TorrentRemovalIntent intent) => _torrentRemoved || !_activeRemovalBlocks.Contains(intent)
            && (HasTag(torrent, IgnoredTag) || (intent switch
            {
                TorrentRemovalIntent.UnregisteredDownload => _registrationTriggerCleared,
                TorrentRemovalIntent.RejectedByAllowlist => _allowlistAccepted || arr == null || !HasFileFilterRules(arr.Torrent),
                TorrentRemovalIntent.RejectedByCustomFormat => _customFormatAccepted || arr == null,
                TorrentRemovalIntent.OrphanedCompletedQueue => false, // Arr queue reconciliation owns this evidence.
                TorrentRemovalIntent.StalledDownload => !StalledHandlingEnabled(stalledDelay)
                    || (IsCompleteState(state) && torrent.Progress >= 1 && torrent.ObservedAmountLeft == 0)
                    || (state is TorrentState.Downloading or TorrentState.ForcedDownloading
                        && !AvailabilityIndicatesStall(torrent, arr)),
                _ => true
            }));

        var recovered = Enum.GetValues<TorrentRemovalIntent>().Where(Recovered).ToArray();
        var cleared = recovered.Where(intent => _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, "removal:" + intent, null)).ToArray();
        if (_issues == null) return;

        var codes = recovered.Select(intent => "torrent.removal." + intent).ToList();
        if (_torrentRemoved || _allowlistInspectionVerified || HasTag(torrent, IgnoredTag)
            || arr == null || !HasFileFilterRules(arr.Torrent))
        {
            _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, AllowlistInspectionIssueCode, null);
            codes.Add(AllowlistInspectionIssueCode);
        }
        if (codes.Count == 0) return;
        ClientIdentityQuery.Prepare(_dbContext);
        var outstanding = await _dbContext.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null
            && codes.Contains(i.Code) && ClientIdentityQuery.Matches(i.ClientInstance, torrent.ClientInstanceId)
            && i.SubjectType == "torrent" && i.SubjectId == torrent.Hash).ToListAsync(ct);
        foreach (var previous in outstanding)
        {
            var report = new OperationalIssueReport(previous.Code, previous.Category, previous.Title, previous.Impact,
                previous.Remediation, previous.ArrInstance, previous.ClientInstance, previous.SubjectType,
                previous.SubjectId, previous.Severity, previous.Target);
            // Alias recovery can affect other rows; require the actual observation start as its watermark.
            if (outstanding.Any(i => i.Code == previous.Code && ClientIdentityQuery.Matches(i.ArrInstance, previous.ArrInstance) && i.ClientInstance != torrent.ClientInstanceId))
            {
                if (torrent.ObservedAtUnixSeconds > 0)
                    await _issues.ResolveVerifiedAsync(report, DateTimeOffset.FromUnixTimeSeconds(torrent.ObservedAtUnixSeconds).UtcDateTime, "Verified recovery", ct);
            }
            else await _issues.ResolveAsync(report, ct);
        }
        // Clear pending-only warnings too, but do not bypass the watermark for persisted aliases.
        foreach (var intent in cleared)
        {
            var report = RemovalIssue(torrent, intent);
            if (!outstanding.Any(i => i.Code == report.Code && ClientIdentityQuery.Matches(i.ArrInstance, report.ArrInstance)))
                await _issues.ResolveAsync(report, ct);
        }
    }

    private async Task LogRemovalBlocked(TorrentInfo torrent, TorrentRemovalIntent intent, string reason,
        string? cause = null, RemovalDecision? decision = null)
    {
        if (string.IsNullOrWhiteSpace(reason))
            reason = string.IsNullOrWhiteSpace(decision?.Reason)
                ? "No removal decision was supplied. The torrent was retained; wait for fresh inspection."
                : decision.Reason;
        _activeRemovalBlocks.Add(intent);
        var expectedWait = decision?.IsExpectedPolicyDeferral() == true;
        var identity = decision == null ? cause ?? Regex.Replace(reason, @"\b\d+(?:[.,]\d+)*\b", "#")
            : string.Join(",", decision.Blockers.Select(b => b.Code).Distinct().Order());
        var changed = _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, "removal:" + intent,
            $"{_config.Revision}:{torrent.Category}:{identity}");
        _logger.Log(changed ? expectedWait ? LogLevel.Information : LogLevel.Warning : LogLevel.Debug,
            "Torrent removal deferred: [{Name}] | Hash[{Hash}] | Client[{Client}] | Arr[{Arr}] | Category[{Category}] | Intent[{Intent}] | Mode[{Mode}] | Reason[{Reason}]",
            torrent.Name, torrent.Hash, torrent.ClientInstanceId, RemovalArrInstance(torrent), torrent.Category, intent,
            _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.RecycleBin.Enabled == true ? "recycle" : "native client deletion",
            DiagnosticText.Safe(reason));
        TorrentStateCommands.RequireRemovalInspection(torrent, decision);
        if (_issues != null)
        {
            if (expectedWait)
            {
                var report = RemovalIssue(torrent, intent);
                await _issues.ResolveAsync(report);
                if (decision is { } observed && !observed.Blockers.Any(b => b.Code is "torrent.changed" or "retirement.changed" or "database.timer-contention"))
                    await ResolveLegacyRemovalDeferralAsync(torrent, report);
            }
            else
            {
                var blockerSummary = decision?.Reason;
                var context = !string.IsNullOrEmpty(blockerSummary) && reason.EndsWith(blockerSummary, StringComparison.Ordinal)
                    ? reason[..^blockerSummary.Length].TrimEnd().TrimEnd(':')
                    : reason;
                await _issues.ReportAsync(RemovalIssue(torrent, intent) with
                {
                    Impact = DiagnosticText.Safe($"Torrent={torrent.Name}; hash={torrent.Hash}; client={torrent.ClientInstanceId}; category={torrent.Category}; intent={intent}. {reason}"),
                    Evidence = new IssueEvidence(Removal: new(torrent.Name, torrent.Category, intent.ToString(),
                        string.IsNullOrWhiteSpace(context) ? null : context, decision?.Blockers ?? []))
                });
            }
        }
    }

    internal async Task<bool> DeleteTorrentFromClientAsync(
        ITorrentClient client, TorrentInfo torrent, bool deleteFiles, CancellationToken ct,
        Func<TorrentInfo, Task<bool>>? stillApplies = null,
        TorrentRemovalIntent intent = TorrentRemovalIntent.SeedingLimit, string? triggerEvidence = null, bool requireObservation = false, int? maxSlowEta = null,
        bool respectAlternateSpeedLimits = false, Func<CancellationToken, Task<bool?>>? verifyAllowlist = null)
    {
        using var cacheObservation = (_cache as DbTorrentCacheService)?.BeginObservation(_dbContext, torrent);
        Task Block(string reason, string? cause = null, RemovalDecision? decision = null) => LogRemovalBlocked(torrent, intent,
            triggerEvidence == null ? reason : $"{triggerEvidence} Cleanup deferred: {reason}", cause, decision);
        var ownerCategory = ResolveOwner(torrent);
        var stalledRemoval = intent is TorrentRemovalIntent.StalledDownload or TorrentRemovalIntent.UnregisteredDownload;
        var parking = intent is TorrentRemovalIntent.StalledDownload or TorrentRemovalIntent.UnregisteredDownload or TorrentRemovalIntent.RejectedByAllowlist
            or TorrentRemovalIntent.RejectedByCustomFormat
            && _config.ArrInstances.Values.Any(arr => CategoryPathHelper.CategoryEquals(arr.Category, ownerCategory)
                && FailedTorrentRouting.Enabled(arr));
        if (!parking && FailedTorrentReceipt.BlocksRemoval(_dbContext, torrent))
        {
            await Block("The failed-category receipt protects this retained torrent.", "torrent.failed-category");
            return false;
        }
        if (ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, intent))
        {
            await Block("Import rescue is pending or confirmed; this failed outcome is held.", "import.rescue");
            return false;
        }
        if (MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent,
                _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig()))
        {
            await Block($"State={torrent.State}; configured error states={string.Join(",", _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery.States ?? [])}; recovery incidents={string.Join("; ", new[] { "UnregisteredCleanup", "ErrorRecovery" }.Select(kind => { var incident = MaintenanceRecovery.Read(_dbContext, torrent, kind); return $"{kind}: stage={incident.Stage}, attempts={incident.Attempts}, failureSince={incident.FailureSince:O}, lastObserved={incident.LastObserved:O}"; }))}. Resolve the incident before automatic deletion.");
            return false;
        }

        var current = (await ReadObservedInventoryAsync(torrent.ClientInstanceId, client, ct))
            .FirstOrDefault(t => t.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));
        if (current == null)
        {
            await Block("Torrent disappeared before deletion.");
            return false;
        }
        if (!SeedingService.SameRemovalCandidate(torrent, current))
        {
            var change = new RemovalDecision([new("torrent.changed", SeedingService.DescribeRemovalChanges(torrent, current),
                "Retry with fresh torrent evidence.")]);
            await Block(change.Reason, decision: change);
            return false;
        }
        current.ClientInstanceId = torrent.ClientInstanceId;
        current.ObservedAtUnixSeconds = requireObservation ? torrent.ObservedAtUnixSeconds : 0;
        if (stalledRemoval)
        {
            var pause = FreeSpacePauseGuard.Read(_dbContext, current);
            var scanInterval = _config.GetTorrentClient(current.ClientInstanceId)?.TorrentScanIntervalSeconds ?? 30;
            var arr = _config.ArrInstances.Values.FirstOrDefault(a => CategoryPathHelper.CategoryEquals(a.Category, ownerCategory));
            var (stalledDelay, _) = ResolveStalledSettings(_config, current, arr);
            if (intent == TorrentRemovalIntent.UnregisteredDownload) stalledDelay = 0;
            if (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current, pause)
                || !FreeSpacePauseGuard.StallObservationIsCurrent(torrent, pause, scanInterval, stalledDelay))
            {
                var wait = new RemovalDecision([new("torrent.free-space-paused", FreeSpacePauseGuard.StallWaitReason,
                    "Wait for the free-space policy and a fresh stall observation.")]);
                await Block(wait.Reason, decision: wait);
                return false;
            }
        }
        if (requireObservation && (torrent.ObservedAtUnixSeconds <= 0 || torrent.Downloaded != current.Downloaded
            || torrent.AmountLeft != current.AmountLeft))
        {
            await Block("Download evidence changed or is missing. Wait for a fresh stall evaluation.");
            return false;
        }
        if (!SeedingService.HasConsistentRemovalProgress(torrent, intent) || !SeedingService.HasConsistentRemovalProgress(current, intent))
        {
            var invalid = new RemovalDecision([new("torrent.invalid-evidence",
                "Progress and remaining bytes do not establish a consistent complete or incomplete payload.", "Wait for a complete fresh client sample.")]);
            await Block(invalid.Reason, decision: invalid);
            return false;
        }
        if (_seedingService == null)
        {
            await Block("Seeding protection service is unavailable.");
            return false;
        }
        var decision = await _seedingService.EvaluateRemovalAsync(current, intent, ct);
        var cleared = decision?.Allowed ?? (intent == TorrentRemovalIntent.SeedingLimit
            ? await _seedingService.CanDeleteTorrentAsync(current, "final worker removal", ct)
            : await _seedingService.CanDeleteTorrentForIntentAsync(current, intent, "final worker removal", ct));
        if (!cleared)
        {
            await Block(decision?.Reason ?? "Protection service denied removal without supplying a diagnostic decision; inspect the protection implementation.",
                decision == null ? "protection.unknown" : string.Join(",", decision.Blockers.Select(b => b.Code)), decision);
            return false;
        }
        var verifiedAllowlist = verifyAllowlist == null ? true : await verifyAllowlist(ct);
        if (!verifiedAllowlist.HasValue)
        {
            await ReportFileFilterHoldAsync(torrent, "allowlist.files-unavailable", "Fresh file or filter evidence is unavailable.",
                "Wait for a complete file list and available filters.");
            return false;
        }
        if (stillApplies != null && !await stillApplies(current) || !verifiedAllowlist.Value)
        {
            await Block("Removal trigger no longer applies to refreshed torrent.");
            return false;
        }
        if (stalledRemoval)
            _logger.LogInformation("Removal candidate for stalled torrent ({Reason}): [{Name}] | Availability[{Avail:P1}] | Hash[{Hash}]",
                intent == TorrentRemovalIntent.UnregisteredDownload ? "Unregistered" : HasExplicitStalledState(current) ? "Stalled State" : "Unavailable", current.Name, current.Availability, current.Hash);
        var owningArr = _config.ArrInstances.Values.FirstOrDefault(a => CategoryPathHelper.CategoryEquals(a.Category, ownerCategory));
        if (parking)
        {
            var arr = owningArr!;
            var replace = stalledRemoval && arr.Torrent.ReSearchStalled && arr.ReSearch;
            var blocklist = stalledRemoval && arr.Torrent.ReSearchStalled;
            if (_importService != null && intent == TorrentRemovalIntent.UnregisteredDownload)
                await _importService.ParkFailedTorrentAsync(current, ownerCategory!, blocklist, replace, intent, ct);
            else if (_importService != null)
                await _importService.ParkFailedTorrentAsync(current, ownerCategory!, blocklist, replace, ct);
            else await Block("Failed torrent routing is unavailable; the torrent was retained.", "torrent.failed-category");
            return false;
        }
        if (deleteFiles && _safeDeletion == null)
        {
            await Block("Safe deletion service is unavailable.");
            return false;
        }
        bool deleted;
        if (deleteFiles)
        {
            if (intent == TorrentRemovalIntent.UnregisteredDownload && owningArr != null && _importService != null)
                await _importService.PrepareStalledBlocklistAsync(current, owningArr.Category, intent, ct);
            var result = verifyAllowlist != null
                ? await _safeDeletion!.RemoveRejectedAllowlistTorrentAsync(current, verifyAllowlist, ct)
                : maxSlowEta is { } slowEta
                ? await _safeDeletion!.RemoveSlowTorrentAsync(current, slowEta, ct, respectAlternateSpeedLimits)
                : await _safeDeletion!.RemoveObservedTorrentAsync(current, intent, ct);
            deleted = result.Success;
            if (!deleted && (result.NativeDeletionFailed || result.ExecutionFailed))
                throw new IOException(result.Error ?? "Torrent removal execution did not complete.");
            if (!deleted && result.VerificationIncomplete && result.RemovalDecision == null)
                throw new TorrentProcessingDeferredException(
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.ClientInstanceId }, new HashSet<string>());
            if (!deleted && result.RemovalDecision?.Blockers.Any(b => b.Code == "database.timer-contention") == true)
                await Block(result.RemovalDecision.Reason, decision: result.RemovalDecision);
            else if (!deleted && result.RemovalDecision?.Blockers.FirstOrDefault(b => b.Code == "allowlist.pattern-unavailable") is { } patternBlocker)
                await ReportPatternHoldAsync(torrent, patternBlocker.Reason);
            else if (!deleted && result.RemovalDecision?.Blockers.Any(b => b.Code == "allowlist.evidence-unavailable") == true)
                await ReportFileFilterHoldAsync(torrent, "allowlist.files-unavailable", "Fresh file or filter evidence is unavailable.",
                    "Wait for a complete file list and available filters.");
            else if (!deleted)
                await Block(!string.IsNullOrWhiteSpace(result.Error) ? result.Error
                    : !string.IsNullOrWhiteSpace(result.RemovalDecision?.Reason) ? result.RemovalDecision.Reason
                    : "Safe deletion did not authorize removal and supplied no reason. Wait for a fresh inspection.",
                    decision: result.RemovalDecision);
        }
        else
        {
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return false;
            deleted = await TorrentStateCommands.DeleteRecordAsync(_dbContext, client, _config,
                current, stalledRemoval ? TorrentStateCommands.Remove : TorrentStateCommands.Delete, intent, _seedingService, ct, _qbitManager, _sharedFilters);
            if (!deleted) await Block("Torrent record removal was deferred or rejected by the client.");
        }
        if (deleted)
        {
            _torrentRemoved = true;
            _stalledUploads?.Evict(torrent.QBitInstanceName, torrent.Hash);
            _cache.InvalidateTorrent(torrent.ClientInstanceId, torrent.Hash);
            if (_issues != null) await _issues.ResolveAsync(RemovalIssue(torrent, intent), ct);
            _logger.LogInformation("Removed torrent {Hash} from {Client} after {Intent} clearance", torrent.Hash, torrent.ClientInstanceId, intent);
        }
        return deleted;
    }

    // ========================================================================================
    // PRE-STEP: Stalled check (qBitrr: _stalled_check — arss.py:5973-6063)
    // ========================================================================================

    /// <summary>
    /// Checks if a torrent should be ignored during stalled processing.
    /// Returns true (stalled_ignore) if the torrent is too young or within the stalled delay window.
    /// </summary>
    private async Task<bool> StalledCheckAsync(
        TorrentInfo torrent,
        TorrentState state,
        ArrInstanceConfig? arrCfg,
        int stalledDelay,
        int ignoreYoungerThan,
        bool continuousStallHold,
        long timeNow,
        CancellationToken ct)
    {
        // -1 is infinite grace; 0 means immediate cleanup. Both are enabled
        // stalled modes under qBitrr's v5.14.6 contract.
        var stalledDelaySeconds = stalledDelay * 60L;

        // Too young → stalled_ignore = True (qBitrr line 5984)
        if (timeNow < torrent.AddedOn + ignoreYoungerThan)
        {
            _logger.LogInformation("Stalled check: torrent too young [{Name}]", torrent.Name);
            return true;
        }

        // Check stalled condition:
        // - MetaDL/StalledDL AND not ignored AND not free_space_paused
        // - OR: Downloading AND availability < 1 AND already file-filtered AND not ignored AND not free_space_paused
        var isIgnored = HasTag(torrent, IgnoredTag);
        var isFreeSpacePaused = HasTag(torrent, FreeSpacePausedTag);

        bool SameStallTagEvidence(TorrentInfo latest) => latest.State == torrent.State && latest.Progress == torrent.Progress
            && latest.LastActivity == torrent.LastActivity && latest.ObservedAmountLeft == torrent.ObservedAmountLeft
            && AvailabilityIndicatesStall(latest, arrCfg) == AvailabilityIndicatesStall(torrent, arrCfg)
            && AvailabilityStallUnknown(latest, arrCfg) == AvailabilityStallUnknown(torrent, arrCfg)
            && HasTag(latest, FreeSpacePausedTag) == isFreeSpacePaused;

        var isStalledState = (state is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL
            or TorrentState.StalledDownloading)
            && !isIgnored && !isFreeSpacePaused;
        var isUnavailableDownloading = AvailabilityIndicatesStall(torrent, arrCfg)
            && _cache.AreFilePrioritiesApplied(torrent.QBitInstanceName, torrent.Hash)
            && state == TorrentState.Downloading
            && !isIgnored && !isFreeSpacePaused;

        if (isStalledState || isUnavailableDownloading)
        {
            if (torrent.Progress >= 1 || !SeedingService.HasConsistentRemovalProgress(torrent, TorrentRemovalIntent.StalledDownload))
                return true;
            var pause = FreeSpacePauseGuard.Read(_dbContext, torrent);
            var scanInterval = _config.GetTorrentClient(torrent.ClientInstanceId)?.TorrentScanIntervalSeconds ?? 30;
            if (pause.Owned || !FreeSpacePauseGuard.StallObservationIsCurrent(torrent, pause, scanInterval, stalledDelay)) return true;
            if (stalledDelay == 0)
            {
                if (HasTag(torrent, AllowedStalledTag))
                {
                    var client = _qbitManager.GetClient(torrent.QBitInstanceName);
                    if (client != null)
                        await UpdateRoutineTagAsync(torrent, client, AllowedStalledTag, false,
                            latest => Task.FromResult(SameStallTagEvidence(latest)), ct);
                }
                return false;
            }

            // Stalled delay expired → stalled_ignore = False (let the state machine handle deletion)
            var stallReference = state is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL
                ? torrent.AddedOn
                : torrent.LastActivity;
            stallReference = Math.Max(stallReference, pause.ResumedAt);
            var deadline = !_dbContext.Database.IsSqlite()
                ? stallReference + stalledDelaySeconds
                : await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => DownloadStallTracker.ObserveDeadline(_dbContext, _config.GetTorrentClient(torrent.ClientInstanceId),
                    torrent, timeNow, pause.ResumedAt, stalledDelaySeconds, additional: false), ct, _logger, _issues);
            var graceMet = deadline is { } expiry && timeNow >= expiry;
            if (stalledDelay > 0 && graceMet)
            {
                _logger.LogInformation("Stalled delay expired for [{Name}]", torrent.Name);
                return false;
            }

            // Within delay: add allowed_stalled tag (qBitrr line 6029-6046)
            if (!HasTag(torrent, AllowedStalledTag))
            {
                var client = _qbitManager.GetClient(torrent.QBitInstanceName);
                if (client != null)
                    await UpdateRoutineTagAsync(torrent, client, AllowedStalledTag, true, latest => Task.FromResult(
                        SameStallTagEvidence(latest) && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, latest)
                        && (stalledDelay < 0 || !deadline.HasValue || _clock.GetUtcNow().ToUnixTimeSeconds() < deadline.Value)), ct);

            }
            if (!continuousStallHold && _importService != null && arrCfg?.Torrent.ReSearchStalled == true && !FailedTorrentRouting.Enabled(arrCfg)
                && _qbitManager.GetClient(torrent.ClientInstanceId) is { } owner)
            {
                var current = await owner.GetTorrentAsync(torrent.Hash, ct);
                if (current != null) current.ClientInstanceId = torrent.ClientInstanceId;
                if (current != null && SeedingService.SameRemovalCandidate(torrent, current)
                    && !current.IsAutomationExcluded() && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current)
                    && current.Progress < 1 && SeedingService.HasConsistentRemovalProgress(current, TorrentRemovalIntent.StalledDownload)
                    && current.ObservedAmountLeft == torrent.ObservedAmountLeft
                    && (HasExplicitStalledState(current) || AvailabilityIndicatesStall(current, arrCfg))
                    && _config.Revision == _config.LatestRevision)
                    await _importService.ProcessStalledBlocklistAsync(torrent, arrCfg.Category, removed: false, ct);
            }
            return true; // within delay, stalled_ignore = True
        }

        if (AvailabilityStallUnknown(torrent, arrCfg)) return true;

        // Not stalled: remove allowed_stalled tag if present (qBitrr line 6056-6059)
        if (HasTag(torrent, AllowedStalledTag))
        {
            var client = _qbitManager.GetClient(torrent.QBitInstanceName);
            if (client != null)
                await UpdateRoutineTagAsync(torrent, client, AllowedStalledTag, false,
                    latest => Task.FromResult(SameStallTagEvidence(latest)), ct);
            return false;
        }

        return false;
    }

    internal static bool HasExplicitStalledState(TorrentInfo torrent) =>
        ParseTorrentState(torrent.State) is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL
            or TorrentState.StalledDownloading;

    internal static bool IsUnregisteredCleanupScope(TorrentarrConfig config, TorrentInfo torrent)
    {
        var owner = CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, torrent.ClientInstanceId);
        var client = config.GetTorrentClient(torrent.ClientInstanceId);
        return owner != null && client is { Disabled: false } && !torrent.IsAutomationExcluded()
            && !CategoryPathHelper.MatchesSpecialCategory(owner, config.Settings.FailedCategory)
            && !CategoryPathHelper.MatchesSpecialCategory(owner, config.Settings.RecheckCategory)
            && !config.ArrInstances.Values.Any(a => CategoryPathHelper.CategoryEquals(a.Category, owner)
                && (!a.Managed || a.SearchOnly))
            && !client.Maintenance.ExcludedCategories.Contains(torrent.Category, StringComparer.Ordinal)
            && TorrentTags.MatchAny(torrent.Tags, client.Maintenance.ExcludedTags) == null;
    }

    internal static bool IsInactiveIncompleteDownload(TorrentInfo torrent) => torrent.Progress is >= 0 and < 1
        && SeedingService.HasConsistentRemovalProgress(torrent, TorrentRemovalIntent.UnregisteredDownload)
        && torrent.ReportedDownloadSpeed is >= 0 and <= 1024
        && ParseTorrentState(torrent.State) is (TorrentState.Downloading or TorrentState.StalledDownloading
            or TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL or TorrentState.ForcedDownloading
            or TorrentState.PausedDownloading or TorrentState.QueuedDownloading);

    internal static bool HasKnownNonMetadataState(TorrentInfo torrent) => !DownloadStallTracker.IsMetadata(torrent)
        && ParseTorrentState(torrent.State) != TorrentState.Unknown;

    // Inventory alone cannot decide availability-based eligibility, but it can prove explicit interruptions.
    internal static bool DefinitelyInterruptsAdditionalStall(TorrentInfo torrent)
    {
        if (torrent.IsAutomationExcluded() || TorrentTags.Has(torrent.Tags, FreeSpacePausedTag)) return true;
        if (DownloadStallTracker.IsMetadata(torrent)) return false;
        var state = ParseTorrentState(torrent.State ?? "");
        // Additional payload grace belongs to Arr-managed stalls; standalone forced downloads only use the base timer.
        return state is not (TorrentState.Unknown or TorrentState.StalledDownloading or TorrentState.Downloading)
            || state == TorrentState.Downloading && (torrent.Progress >= 1 || torrent.ReportedAvailability is >= 1);
    }

    private static bool DefinitelyInterruptsBaseStall(TorrentInfo torrent, ArrInstanceConfig? arr)
    {
        if (torrent.IsAutomationExcluded() || TorrentTags.Has(torrent.Tags, FreeSpacePausedTag)) return true;
        var state = ParseTorrentState(torrent.State);
        if (state == TorrentState.Unknown) return false;
        if (state is TorrentState.MetadataDownloading or TorrentState.ForcedMetaDL or TorrentState.StalledDownloading) return false;
        if (state != TorrentState.Downloading && !(arr == null && state == TorrentState.ForcedDownloading)) return true;
        return torrent.Progress >= 1 || torrent.ReportedAvailability is >= 1
            || arr?.Torrent.StallCheckAvailability == true && torrent.ReportedDownloadSpeed > arr.Torrent.StallMinimumDownloadSpeed;
    }

    private static bool AvailabilityStallUnknown(TorrentInfo torrent, ArrInstanceConfig? arr)
    {
        var state = ParseTorrentState(torrent.State);
        return (arr == null && state is TorrentState.Downloading or TorrentState.ForcedDownloading
                || arr?.Torrent.StallCheckAvailability == true && state == TorrentState.Downloading)
            && !DefinitelyInterruptsBaseStall(torrent, arr)
            && (torrent.ReportedAvailability is not >= 0 || arr != null && torrent.ReportedDownloadSpeed is not >= 0);
    }

    internal static bool AvailabilityIndicatesStall(TorrentInfo torrent, ArrInstanceConfig? arr)
    {
        if (arr == null)
            return ParseTorrentState(torrent.State) is (TorrentState.Downloading or TorrentState.ForcedDownloading)
                && torrent.ReportedAvailability is >= 0 and < 1;

        return arr.Torrent.StallCheckAvailability && ParseTorrentState(torrent.State) == TorrentState.Downloading
            && torrent.Progress is >= 0 and < 1 && torrent.ReportedAvailability is >= 0 and < 1
            && torrent.ReportedDownloadSpeed is >= 0 && torrent.ReportedDownloadSpeed <= arr.Torrent.StallMinimumDownloadSpeed;
    }

    // ========================================================================================
    // STATE MACHINE HELPER: Stalled torrent processing (qBitrr: _process_single_torrent_stalled_torrent)
    // ========================================================================================

    /// <summary>
    /// Process stalled or unavailable torrents: check age gate + last_activity + HnR before deletion.
    /// </summary>
    private async Task ProcessStalledTorrentAsync(
        TorrentInfo torrent, string reason,
        ITorrentClient client, TorrentProcessingStats stats,
        int ignoreYoungerThan, long timeNow, CancellationToken ct,
        ArrInstanceConfig? arrCfg, bool metadataStall = false, bool requireObservation = false)
    {
        var idleEligible = metadataStall || torrent.LastActivity > 0 && torrent.LastActivity <= timeNow
            && Math.Max(torrent.AddedOn, torrent.LastActivity) < timeNow - ignoreYoungerThan;
        if (!idleEligible && !metadataStall && (torrent.LastActivity <= 0 || torrent.LastActivity > timeNow)
            && _dbContext.Database.IsSqlite())
        {
            var pause = FreeSpacePauseGuard.Read(_dbContext, torrent);
            idleEligible = await PersistedTorrentTimers.RetryAsync(_dbContext, torrent, () => DownloadStallTracker.ObserveDeadline(_dbContext,
                _config.GetTorrentClient(torrent.ClientInstanceId), torrent, timeNow, pause.ResumedAt, ignoreYoungerThan, additional: false), ct, _logger, _issues)
                is { } deadline && timeNow >= deadline;
        }
        var ageEligible = torrent.AddedOn > 0 && torrent.AddedOn < timeNow - ignoreYoungerThan && idleEligible;
        if (ageEligible)
        {
            var hnrAllows = _seedingService != null && await _seedingService.HnrAllowsDeleteAsync(torrent, reason, ct);
            if (hnrAllows)
            {
                if (arrCfg != null && !FailedTorrentRouting.Enabled(arrCfg) && _importService != null)
                    await _importService.PrepareStalledBlocklistAsync(torrent, arrCfg.Category, ct);
                if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct,
                        stillApplies: reason == "Unavailable" ? current => Task.FromResult(AvailabilityIndicatesStall(current, arrCfg)) : null,
                        intent: TorrentRemovalIntent.StalledDownload, requireObservation: requireObservation))
                {
                    stats.Failed++;
                    if (arrCfg != null && _importService != null)
                        await _importService.ProcessStalledBlocklistAsync(torrent, arrCfg.Category, removed: true, ct);
                }
            }
        }
        else
        {
            _logger.LogInformation("Ignoring stale torrent ({Reason}): [{Name}] (too young or recently active)", reason, torrent.Name);
        }
    }

    internal static async Task<bool> AllowsSlowCleanupAsync(ITorrentClient client, TorrentInfo torrent, ILogger logger, CancellationToken ct)
    {
        bool? alternate;
        try { alternate = await client.GetAlternateSpeedLimitsStateAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug("Alternate speed limits lookup failed for {Client}: {ErrorType}", torrent.ClientInstanceId, ex.GetType().Name);
            alternate = null;
        }
        if (alternate != false)
            logger.LogInformation("Slow ETA cleanup held for {Hash}: alternate speed limits are {Status}",
                torrent.Hash, alternate == true ? "active" : "unavailable");
        return alternate == false;
    }

    // ========================================================================================
    // STATE MACHINE HELPER: Percentage threshold (qBitrr: _process_single_torrent_percentage_threshold)
    // ========================================================================================

    /// <summary>
    /// Process torrents at high progress that are stale: delete if last_activity exceeds MaxETA.
    /// If MaxETA not set or torrent is still active, skip.
    /// </summary>
    private async Task ProcessPercentageThresholdAsync(
        TorrentInfo torrent, int maxEta,
        ITorrentClient client, TorrentProcessingStats stats, CancellationToken ct, bool requireObservation)
    {
        // qBitrr line 5284: only delete if maxEta > 0 AND last_activity is stale
        if (maxEta > 0 && torrent.LastActivity < DateTimeOffset.UtcNow.ToUnixTimeSeconds() - maxEta)
        {
            var hnrAllows = _seedingService != null && await _seedingService.HnrAllowsDeleteAsync(torrent, "stale high-percentage deletion", ct);
            if (hnrAllows)
            {
                _logger.LogWarning("Deleting stale high-percentage torrent: [{Name}] | Progress[{Progress:P1}] | Hash[{Hash}]",
                    torrent.Name, torrent.Progress, torrent.Hash);
                if (await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct, requireObservation: requireObservation))
                    stats.Failed++;
            }
        }
        else
        {
            _logger.LogInformation("Skipping high-percentage torrent (still active): [{Name}] | Progress[{Progress:P1}]",
                torrent.Name, torrent.Progress);
        }
    }

    // ========================================================================================
    // STATE HELPERS
    // ========================================================================================

    /// <summary>
    /// Check for missing files state (qBitrr: _is_missing_files_torrent — arss.py:931-941).
    /// Returns true for MissingFiles state or Error state with "missing" in the raw state string.
    /// </summary>
    private static bool IsMissingFilesTorrent(TorrentInfo torrent, TorrentState state)
    {
        if (state == TorrentState.MissingFiles)
            return true;
        if (state == TorrentState.Error)
        {
            var raw = torrent.State;
            if (!string.IsNullOrEmpty(raw) &&
                (raw.Equals("missingFiles", StringComparison.OrdinalIgnoreCase) ||
                 raw.Contains("missing", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    private static bool IsCheckingState(TorrentState state) =>
        state is TorrentState.CheckingUploading or TorrentState.CheckingDownloading or TorrentState.CheckingResumeData;

    /// <summary>
    /// Check for ignored states (qBitrr: is_ignored_state — arss.py:918-928).
    /// These states are skipped entirely during torrent processing.
    /// </summary>
    private static bool IsIgnoredState(TorrentState state)
    {
        return IsCheckingState(state) || state is TorrentState.ForcedDownloading
            or TorrentState.ForcedUploading
            or TorrentState.Allocating
            or TorrentState.Moving
            or TorrentState.QueuedDownloading;
    }

    /// <summary>
    /// Returns true if the state is an active downloading state
    /// (Downloading, StalledDownloading, ForcedDownloading, MetadataDownloading).
    /// </summary>
    private static bool IsActiveDownloadingState(TorrentState state)
    {
        return state is TorrentState.Downloading
            or TorrentState.StalledDownloading
            or TorrentState.ForcedDownloading
            or TorrentState.MetadataDownloading;
    }

    private static bool IsDownloadState(TorrentState state) => state is
        TorrentState.Downloading or TorrentState.StalledDownloading or TorrentState.ForcedDownloading;

    /// <summary>
    /// Returns true if the state is an uploading/seeding state.
    /// </summary>
    private static bool IsUploadingState(TorrentState state)
    {
        return state is TorrentState.Uploading
            or TorrentState.StalledUploading
            or TorrentState.QueuedUploading
            or TorrentState.PausedUploading
            or TorrentState.ForcedUploading;
    }

    /// <summary>
    /// Returns true if the torrent is in a complete (upload/seeding) state.
    /// Matches qBitrr's is_complete_state: UPLOADING, STALLED_UPLOAD, PAUSED_UPLOAD, QUEUED_UPLOAD, FORCED_UPLOAD, CHECKING_UPLOAD.
    /// </summary>
    private static bool IsCompleteState(TorrentState state)
    {
        return state is TorrentState.Uploading
            or TorrentState.StalledUploading
            or TorrentState.PausedUploading
            or TorrentState.QueuedUploading
            or TorrentState.ForcedUploading
            or TorrentState.CheckingUploading;
    }

    /// <summary>
    /// Gets the removal mode for a torrent from its category seeding config.
    /// -1 = Never, 1 = Ratio, 2 = Time, 3 = OR, 4 = AND.
    /// </summary>
    private int GetRemoveMode(TorrentInfo torrent, ArrInstanceConfig? arrCfg)
    {
        // Check qBit instance's CategorySeeding config first
        var qbitCfg = _config.GetTorrentClient(torrent.QBitInstanceName);
        var category = SeedingService.ApplyCategoryOverride(
            qbitCfg?.CategorySeeding ?? new CategorySeedingConfig(), torrent.Category, qbitCfg?.MatchSubcategories ?? false);
        return SeedingLimitMerge.Merge(category, arrCfg?.Torrent.SeedingMode, null).RemoveTorrent ?? -1;
    }

    private async Task<bool> ReconcileUnboundImportAsync(TorrentInfo torrent, TorrentLibrary entry, string category, CancellationToken ct)
    {
        // Only a previously dispatched receipt may be reconciled here; a legacy boolean is not permission to send.
        var missingPayload = IsMissingFilesTorrent(torrent, ParseTorrentState(torrent.State));
        var issue = ArrImportService.LibraryBindingIssue(TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent).Arr, torrent, missingPayload);
        var recoveringPayload = ArrImportService.IsRecoveringImportedPayload(torrent);
        var changedPayloadCandidate = ArrImportService.IsCompleteImportedPayload(torrent);
        var represented = recoveringPayload || changedPayloadCandidate
            ? ArrImportService.LibraryBindingIssue(issue.ArrInstance, torrent, recoveringPayload: recoveringPayload, changedPayload: changedPayloadCandidate)
            : issue;
        var started = DateTime.UtcNow;
        var reconciler = entry.Imported ? _importService as ArrImportService : null;
        var historicalCheck = reconciler == null ? HistoricalImportDisposition.Unverified
            : await reconciler.TryReconcileHistoricalImportAsync(torrent, category, ct, cachedOnly: true);
        if (historicalCheck == HistoricalImportDisposition.Current) return false;
        if (historicalCheck == HistoricalImportDisposition.Pending)
        {
            // Revalidate prior positive observation before ordinary import reconciliation
            // can reopen the same issue. Pending/cached observations never authorize resume.
            historicalCheck = await reconciler!.TryReconcileHistoricalImportAsync(torrent, category, ct, libraryVerificationStarted: started);
            if (historicalCheck == HistoricalImportDisposition.Verified) return true;
            if (historicalCheck is HistoricalImportDisposition.Current or HistoricalImportDisposition.Pending) return false;
        }
        var result = _importService is ArrImportService actual
            ? await actual.ReconcileExistingImportAsync(torrent, category, ct) : ImportRescueOutcome.NotApplicable;
        var verified = result is ImportRescueOutcome.Confirmed or ImportRescueOutcome.ConfirmedSourceHeld
            && await CompleteConfirmedImportAsync(torrent, entry, cleanupComplete: false, ct,
                sourceHeld: result == ImportRescueOutcome.ConfirmedSourceHeld);
        if (!verified && torrent.Progress == 1 && torrent.ObservedAmountLeft == 0 && torrent.AddedOn is > 0 and <= 253402300799)
            verified = await TryFinalizeImportedTorrentAsync(torrent, entry, DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn), false, ct);
        if (!verified && reconciler != null)
            historicalCheck = await reconciler.TryReconcileHistoricalImportAsync(torrent, category, ct, libraryVerificationStarted: started);
        if (!verified && (historicalCheck is HistoricalImportDisposition.Current or HistoricalImportDisposition.Pending)) return false;
        var historical = !verified && historicalCheck == HistoricalImportDisposition.Verified;
        if (_issues != null && _config.IsOperationCurrent())
        {
            if (verified) await _issues.ResolveVerifiedAsync(issue, started, "Current torrent, Arr and import history verified.", ct);
            else if (!historical)
            {
                // The lower receipt reconciliation may already report the concrete source blocker.
                // Suppress this generic summary only on fresh proof for the same claim.
                var representedFresh = false;
                if ((missingPayload || recoveringPayload || changedPayloadCandidate) && _dbContext.Database.IsSqlite())
                {
                    var candidates = _dbContext.OperationalIssues.AsNoTracking().Where(row => row.Code == represented.Code
                        && row.ArrInstance == represented.ArrInstance && row.ClientInstance == represented.ClientInstance
                        && row.SubjectType == represented.SubjectType && row.SubjectId == represented.SubjectId && row.ResolvedAt == null
                        && (row.DismissedAt == null || row.Severity != "warning")
                        && row.LastObserved >= started && row.Impact == represented.Impact && row.Remediation == represented.Remediation);
                    if (!recoveringPayload && !changedPayloadCandidate) representedFresh = await candidates.AnyAsync(ct);
                    else if (ArrImportService.RecoveringImportScope(torrent,
                        MaintenancePersistence.ReadRaw(_dbContext, ImportReceiptScope.ResolveCurrentKey(_dbContext, _config, torrent, "import-plan")), _config.Revision) is { } scope)
                        representedFresh = (await candidates.ToListAsync(ct)).Any(row =>
                            row.TryReadVerificationEvidence(out var evidence)
                            && evidence?.Detail?.EndsWith($"; proof={scope}", StringComparison.Ordinal) == true)
                            && _config.IsOperationCurrent()
                            && scope == ArrImportService.RecoveringImportScope(torrent,
                                MaintenancePersistence.ReadRaw(_dbContext, ImportReceiptScope.ResolveCurrentKey(_dbContext, _config, torrent, "import-plan")), _config.Revision);
                }
                if (!representedFresh && _config.IsOperationCurrent()) await _issues.ReportAsync(issue, ct);
            }
        }
        return historical;
    }

    private async Task<bool> TryFinalizeImportedTorrentAsync(TorrentInfo torrent, TorrentLibrary entry,
        DateTimeOffset historySince, bool cleanupComplete, CancellationToken ct)
    {
        var owner = ResolveArrOwner(torrent);
        if (owner == null || _importService == null) return false;
        if (_importService is ArrImportService actual)
        {
            var status = await actual.ReadImportStatusAsync(torrent, owner, historySince, ct);
            return status.Imported && await CompleteConfirmedImportAsync(torrent, entry, cleanupComplete, ct, status.SourceHeld);
        }
        return await _importService.IsImportedAsync(torrent, owner, historySince, ct)
            && await CompleteConfirmedImportAsync(torrent, entry, cleanupComplete, ct);
    }

    private async Task<bool> CompleteConfirmedImportAsync(TorrentInfo torrent, TorrentLibrary entry, bool cleanupComplete, CancellationToken ct,
        bool sourceHeld = false)
    {
        if (!TorrentLibraryIdentity.IsBound(torrent) || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } target
            || !await LibraryTargetCurrentAsync(target, torrent, ct, requirePayloadEvidence: !sourceHeld)) return false;
        if (!TorrentLibraryIdentity.Matches(entry, torrent, _config))
        {
            if (!TorrentLibraryIdentity.UnverifiedImportClaim(entry, torrent)) return false;
            // Strict current imported history/rescue proof, not the legacy boolean, authorizes rebinding.
            entry.AllowedSeeding = false; entry.AllowedStalled = false;
            if (entry.FreeSpacePaused && !FreeSpacePauseGuard.Read(_dbContext, torrent).Owned) return false;
            TorrentLibraryIdentity.Bind(entry, torrent, _config);
        }
        entry.Imported = true;
        entry.ImportSubmittedAt = null;
        var ownerConfig = _config.ArrInstances.GetValueOrDefault(entry.ArrInstance);
        // Preserve configured cleanup intent, but do not execute any cleanup while source evidence is held.
        entry.AutoDeletePendingAddedOn = ownerConfig?.Torrent.AutoDelete == true ? torrent.AddedOn : null;
        await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        if (!sourceHeld) await MarkConfirmedImportTagAsync(torrent, ct);

        if (!sourceHeld && entry.AutoDeletePendingAddedOn.HasValue && _qbitManager.GetClient(torrent.ClientInstanceId) is { } client)
            await TryCompleteImportAutoDeleteAsync(client, torrent, entry, cleanupComplete, ct);
        return true;
    }


    private Task MarkConfirmedImportTagAsync(TorrentInfo torrent, CancellationToken ct)
        => _importService is ArrImportService actual ? actual.MarkConfirmedImportedAsync(torrent, ct)
            : _importService!.MarkAsImportedAsync(torrent, Array.Empty<string>(), ct);

    private async Task<bool> TryCompleteImportAutoDeleteAsync(ITorrentClient client, TorrentInfo torrent, TorrentLibrary entry,
        bool cleanupComplete, CancellationToken ct)
    {
        var deleted = false;
        if (!TorrentLibraryIdentity.Matches(entry, torrent, _config) || !await LibraryTargetCurrentAsync(client, torrent, ct)) return false;
        if (entry.Imported && entry.AutoDeletePendingAddedOn == torrent.AddedOn
            && _config.ArrInstances.GetValueOrDefault(entry.ArrInstance)?.Torrent.AutoDelete == true)
        {
            if (!cleanupComplete) return false;
            deleted = await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: false, ct);
            if (!deleted) return false;
        }

        entry.AutoDeletePendingAddedOn = null;
        await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        return deleted;
    }

    private async Task<bool> CompleteExcludedFileCleanupAsync(ITorrentClient client, TorrentInfo torrent,
        ArrInstanceConfig? arrCfg, CancellationToken ct)
    {
        if (arrCfg?.Torrent is not { AutoDelete: true } cfg
            || !HasFileFilterRules(cfg)
            || _cache.IsFileFiltered(torrent.ClientInstanceId, torrent.Hash)) return true;
        if (_cache.IsAllowlistRetryCoolingDown(torrent.ClientInstanceId, torrent.Hash, AllowlistRetryCooldown)) return false;

        _cache.MarkAllowlistRetry(torrent.ClientInstanceId, torrent.Hash);
        try
        {
            var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !FileFilterPathsKnown(torrent, files)) return false;
            if (TorrentContentScan.ReadChecked(_dbContext, torrent, ContentScanPolicy(torrent, cfg, CaptureSharedFilters(cfg)), files)?.FilterApplied == true)
            {
                _allowlistInspectionVerified = _allowlistAccepted = true;
                _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, "allowlist", null);
                _cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
                return true;
            }
            var matcher = new FileFilterMatcher(cfg);
            var meaningful = files.Where(file => !IsIgnoredAuxiliaryFile(file.Name)).ToList();
            var excluded = meaningful.Where(file => matcher.LocalReason(file.Name) != null).ToList();
            _allowlistInspectionVerified = true;
            _allowlistAccepted = excluded.Count < meaningful.Count;
            if (excluded.Count == 0)
            {
                _cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
                return true;
            }

            var clientConfig = _config.GetTorrentClient(torrent.ClientInstanceId);
            if (clientConfig == null || string.IsNullOrWhiteSpace(torrent.SavePath)) return false;
            var paths = new PathMappingService();
            foreach (var file in excluded)
            {
                if (!NativeClientPath.TryJoin(torrent.SavePath, file.Name, out var clientPath)) return false;
                var mapping = paths.Resolve(clientPath, clientConfig.Maintenance.PathMappings);
                if (mapping.LocalPath is not { } path || mapping.LocalRoot is not { } root
                    || paths.ValidateLocalPath(path, root) != null) return false;
                if (!TorrentOwnedFileExists(torrent, file.Name)) continue;
                if (_safeDeletion == null || !await _safeDeletion.DeleteVerifiedUnsharedFileAsync(torrent, file, path, ct))
                    return false;
            }
            _cache.MarkFileFiltered(torrent.ClientInstanceId, torrent.Hash);
            return true;
        }
        catch (FileFilterMatcher.PatternException ex)
        {
            await ReportPatternHoldAsync(torrent, ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to finish excluded-file cleanup for {Hash}", torrent.Hash);
            return false;
        }
    }

    private async Task<TorrentLibrary?> FindTorrentLibraryEntryAsync(
        string hash,
        string? qbitInstance,
        CancellationToken ct)
    {
        var hashKey = hash.ToUpperInvariant();
        var query = string.IsNullOrEmpty(qbitInstance)
            ? _dbContext.TorrentLibrary.Where(t => t.Hash.ToUpper() == hashKey)
            : TorrentLibraryIdentity.UniqueRows(_dbContext, hash, qbitInstance);

        var tracked = _dbContext.ChangeTracker.Entries<TorrentLibrary>().SingleOrDefault(e => e.Entity.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(qbitInstance) || e.Entity.QbitInstance.Equals(qbitInstance, StringComparison.OrdinalIgnoreCase)));
        if (tracked != null && tracked.State == EntityState.Unchanged)
        {
            await tracked.ReloadAsync(ct);
            if (tracked.State != EntityState.Detached) return tracked.Entity;
        }
        return await query.SingleOrDefaultAsync(ct);
    }

    private Task<TorrentLibrary?> ReadLibraryIdentityAsync(TorrentInfo torrent, CancellationToken ct)
        => TorrentLibraryIdentity.Rows(_dbContext, torrent.Hash, torrent.ClientInstanceId).AsNoTracking().SingleOrDefaultAsync(ct);

    /// <summary>
    /// Update statistics based on torrent state.
    /// </summary>
    private static void UpdateStats(TorrentState state, TorrentProcessingStats stats)
    {
        switch (state)
        {
            case TorrentState.Downloading:
            case TorrentState.StalledDownloading:
            case TorrentState.ForcedDownloading:
            case TorrentState.MetadataDownloading:
                stats.Downloading++;
                break;
            case TorrentState.Uploading:
            case TorrentState.ForcedUploading:
            case TorrentState.StalledUploading:
                stats.Seeding++;
                break;
            case TorrentState.Error:
            case TorrentState.MissingFiles:
                stats.Failed++;
                break;
            case TorrentState.PausedUploading:
            case TorrentState.PausedDownloading:
                stats.Paused++;
                break;
        }
    }

    // ========================================================================================
    // TAG HELPERS
    // ========================================================================================

    private async Task UpdateRoutineTagAsync(TorrentInfo torrent, ITorrentClient client, string tag, bool adding,
        Func<TorrentInfo, Task<bool>> stillApplies, CancellationToken ct)
    {
        if (!TorrentLibraryIdentity.IsBound(torrent) || !await LibraryTargetCurrentAsync(client, torrent, ct)) return;
        if (_config.Settings.Tagless || _qbitManager.GetClient(torrent.QBitInstanceName)?.Capabilities.Tags == false)
        {
            var entry = await TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).FirstOrDefaultAsync(ct);
            if (entry != null)
            {
                switch (tag)
                {
                    case AllowedSeedingTag: entry.AllowedSeeding = adding; break;
                    case AllowedStalledTag: entry.AllowedStalled = adding; break;
                    case FreeSpacePausedTag: entry.FreeSpacePaused = adding; break;
                }
                await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            }
        }
        else
        {
            var deferred = false;
            var owner = TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent);
            async Task<bool> CanDispatchAsync()
            {
                var observedAt = _clock.GetUtcNow().ToUnixTimeSeconds();
                var current = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, torrent, ct);
                if (current != null) current.ObservedAtUnixSeconds = observedAt;
                if (current == null || TorrentLibraryIdentity.ResolveProcessingScope(_config, current) != owner
                    || HasTag(current, tag) == adding || !await stillApplies(current))
                {
                    deferred = true;
                    return false;
                }
                // The HnR/policy read can await external evidence; fence that exact native snapshot again.
                var final = tag == AllowedSeedingTag && current.Progress == 1 && current.ObservedAmountLeft == 0
                    ? await SeedingService.ReadRemovalTargetAsync(_config, _qbitManager, client, current,
                        TorrentRemovalIntent.SeedingLimit, registrationLossRetirement: false, ct)
                    : await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, current, ct, exactRemovalCandidate: true);
                deferred = final == null || final.Tags != current.Tags || TorrentLibraryIdentity.ResolveProcessingScope(_config, final) != owner
                    || tag == AllowedStalledTag && !await stillApplies(final);
                return !deferred;
            }
            List<string> tags = adding ? [tag] : TorrentTags.ForRemoval(torrent.Tags, tag);
            var admissionDeferred = false;
            var accepted = client is RegisteredTorrentClient registered
                ? await registered.UpdateVerifiedTagsAsync(torrent.Hash, tags, adding, CanDispatchAsync, ct,
                    onAdmissionDeferred: () => admissionDeferred = true)
                : adding ? await client.AddTagsAsync([torrent.Hash], tags, ct) : await client.RemoveTagsAsync([torrent.Hash], tags, ct);
            if (deferred) return;
            if (!accepted && admissionDeferred)
                throw new TorrentProcessingDeferredException(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { torrent.ClientInstanceId }, new HashSet<string>());
            if (!accepted) throw new IOException("Torrent client did not apply the requested tag update.");
        }
    }

    // ========================================================================================
    // EXISTING HELPERS (preserved)
    // ========================================================================================

    private bool HasTag(TorrentInfo torrent, string tag)
    {
        // §1.6 Tagless mode: map tags to TorrentLibrary DB columns.
        // Tagless mode still honors the canonical and legacy manual-ignore tags.
        if (_config.Settings.Tagless || _qbitManager.GetClient(torrent.QBitInstanceName)?.Capabilities.Tags == false)
        {
            if (tag == IgnoredTag)
                return HasQbitTag(torrent, IgnoredTag);
            if (tag == FreeSpacePausedTag)
                return FreeSpacePauseGuard.IsTaglessMarked(_dbContext, torrent);
            var dbEntry = TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking().FirstOrDefault();
            if (dbEntry == null) return false;
            return tag switch
            {
                TorrentTags.Imported => dbEntry.Imported,
                AllowedSeedingTag => dbEntry.AllowedSeeding,
                AllowedStalledTag => dbEntry.AllowedStalled,
                _ => false
            };
        }

        return HasQbitTag(torrent, tag);
    }

    private static bool HasQbitTag(TorrentInfo torrent, string tag) => TorrentTags.Has(torrent.Tags, tag);

    private async Task EnsureTagsExistAsync(ITorrentClient client, CancellationToken cancellationToken)
    {
        if (!client.Capabilities.Tags) return;
        try
        {
            var existingTags = await client.GetTagsAsync(cancellationToken);
            var tagsToCreate = new List<string>();

            if (!existingTags.Contains(AllowedSeedingTag, StringComparer.OrdinalIgnoreCase))
                tagsToCreate.Add(AllowedSeedingTag);

            if (!existingTags.Contains(AllowedStalledTag, StringComparer.OrdinalIgnoreCase))
                tagsToCreate.Add(AllowedStalledTag);

            if (!existingTags.Contains(FreeSpacePausedTag, StringComparer.OrdinalIgnoreCase))
                tagsToCreate.Add(FreeSpacePausedTag);

            if (tagsToCreate.Count > 0)
            {
                var accepted = await client.CreateTagsAsync(tagsToCreate, cancellationToken);
                _logger.LogInformation("Tag creation requested: {Tags}, accepted={Accepted}", string.Join(", ", tagsToCreate), accepted);
            }
        }
        catch (RetiredTorrentClientException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to ensure tags exist");
        }
    }

    private void RequireCurrentProcessingSource(TorrentInfo torrent, ITorrentClient? source)
    {
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
            throw new ConfigurationBusyException("Configuration changed during torrent processing.");
        var current = _qbitManager.GetClient(torrent.ClientInstanceId);
        if (source is RegisteredTorrentClient observed)
        {
            observed.RequireCurrentInventory();
            if (!ReferenceEquals(current, observed)) throw new RetiredTorrentClientException();
        }
        if (current is RegisteredTorrentClient registered && registered.EndpointBinding != torrent.EndpointBinding)
        {
            if (QueueReceiptEndpointScope.Known(torrent.EndpointBinding)) throw new RetiredTorrentClientException();
            throw new ConfigurationBusyException("Torrent library endpoint binding is unverified.");
        }
    }

    private async Task<TorrentLibrary> EnsureTorrentInDatabaseAsync(
        TorrentInfo torrent,
        string category,
        CancellationToken cancellationToken, ITorrentClient? source = null)
    {
        var entry = await FindTorrentLibraryEntryAsync(torrent.Hash, torrent.ClientInstanceId, cancellationToken);
        RequireCurrentProcessingSource(torrent, source);
        if (TorrentLibraryIdentity.IsBound(torrent) && (entry == null || !TorrentLibraryIdentity.Matches(entry, torrent, _config)))
        {
            var target = _qbitManager.GetClient(torrent.ClientInstanceId);
            var valid = target != null && await LibraryTargetCurrentAsync(target, torrent, cancellationToken);
            RequireCurrentProcessingSource(torrent, source);
            if (!valid) return entry ?? new TorrentLibrary { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId };
        }
        if (entry == null)
        {
            entry = new TorrentLibrary { Hash = torrent.Hash, QbitInstance = torrent.ClientInstanceId };
            TorrentLibraryIdentity.Bind(entry, torrent, _config);
            _dbContext.TorrentLibrary.Add(entry);
            if (TorrentLibraryIdentity.IsBound(torrent)) InvalidateLibraryCaches(torrent);
        }
        else if (!TorrentLibraryIdentity.Matches(entry, torrent, _config))
        {
            if (TorrentLibraryIdentity.IsBound(torrent) || entry.ClientEndpointBinding != null) InvalidateLibraryCaches(torrent);
            var knownReplacement = entry.ClientEndpointBinding != null && TorrentLibraryIdentity.IsBound(torrent)
                && !TorrentLibraryIdentity.MatchesIncarnation(entry, torrent)
                || entry.TorrentAddedOn is > 0 && torrent.AddedOn > 0 && entry.TorrentAddedOn != torrent.AddedOn;
            var pause = FreeSpacePauseGuard.Read(_dbContext, torrent);
            if (!TorrentLibraryIdentity.IsBound(torrent)
                || !knownReplacement && TorrentLibraryIdentity.UnverifiedImportClaim(entry, torrent)
                || !knownReplacement && entry.ClientEndpointBinding == null && entry.FreeSpacePaused && !pause.Owned)
                return entry;
            TorrentLibraryIdentity.ClearImport(entry);
            entry.AllowedSeeding = false; entry.AllowedStalled = false;
            if (knownReplacement || entry.ClientEndpointBinding == null) entry.FreeSpacePaused = pause.Owned && pause.PauseObserved;
            TorrentLibraryIdentity.Bind(entry, torrent, _config);
        }
        await _dbContext.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
        RequireCurrentProcessingSource(torrent, source);
        return entry;
    }

    private void InvalidateLibraryCaches(TorrentInfo torrent)
    {
        _cache.InvalidateTorrent(torrent.ClientInstanceId, torrent.Hash);
    }

    private async Task<bool> LibraryTargetCurrentAsync(ITorrentClient client, TorrentInfo torrent, CancellationToken ct, bool requirePayloadEvidence = false)
    {
        var owner = TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent);
        var current = await client.GetTorrentAsync(torrent.Hash, ct);
        return current != null && !current.IsAutomationExcluded() && current.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
            && current.AddedOn == torrent.AddedOn && current.EndpointBinding == torrent.EndpointBinding
            && current.Category == torrent.Category && current.SavePath == torrent.SavePath && current.ContentPath == torrent.ContentPath
            && (!requirePayloadEvidence || current.Progress == torrent.Progress && current.ObservedAmountLeft == torrent.ObservedAmountLeft)
            && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(_qbitManager.GetClient(torrent.ClientInstanceId), client)
            && TorrentLibraryIdentity.ResolveProcessingScope(_config, torrent) == owner;
    }

    private static OperationalIssueReport RetiredOwnershipIssue(TorrentInfo torrent) => new(
        "import.ownership", "automation", "Import processing route is unresolved", "Import excluded or processing route verified.",
        "Check category routing and subcategory settings.", ClientInstance: torrent.ClientInstanceId,
        SubjectType: "torrent", SubjectId: torrent.Hash, Target: "config");

    private string? ResolveArrOwner(TorrentInfo torrent) => ResolveOwner(torrent) is { } owner
        && CategoryRoutingHelper.FindArrForProcessingCategory(_config, owner) != null ? owner : null;

    private string? ResolveOwner(TorrentInfo torrent) => CategoryRoutingHelper.ResolveProcessingCategory(_config, torrent.Category, torrent.ClientInstanceId);

    private static TorrentState ParseTorrentState(string stateString)
    {
        return (stateString?.ToLowerInvariant() ?? "") switch
        {
            var s when s.Contains("forcedmetadl") => TorrentState.ForcedMetaDL,
            var s when s == "metadl" || s.Contains("metadl") && !s.Contains("forced") => TorrentState.MetadataDownloading,
            var s when s.Contains("checkingresumedata") => TorrentState.CheckingResumeData,
            var s when s.Contains("allocating") => TorrentState.Allocating,
            var s when s.Contains("moving") => TorrentState.Moving,
            var s when s.Contains("stalleddownload") || s == "stalleddl" => TorrentState.StalledDownloading,
            var s when s.Contains("stalledupload") || s == "stalledup" => TorrentState.StalledUploading,
            var s when s.Contains("forceddownload") || s == "forceddl" => TorrentState.ForcedDownloading,
            var s when s.Contains("forcedup") || s == "forcedup" => TorrentState.ForcedUploading,
            var s when s.Contains("pauseddownload") || s == "pauseddl" || s.Contains("stoppeddownload") || s == "stoppeddl" => TorrentState.PausedDownloading,
            var s when s.Contains("pausedupload") || s == "pausedup" || s.Contains("stoppedupload") || s == "stoppedup" => TorrentState.PausedUploading,
            var s when s.Contains("queueddownload") || s == "queueddl" => TorrentState.QueuedDownloading,
            var s when s.Contains("queuedupload") || s == "queuedup" => TorrentState.QueuedUploading,
            var s when s.Contains("checkingupload") || s == "checkingup" => TorrentState.CheckingUploading,
            var s when s.Contains("checkingdownload") || s == "checkingdl" => TorrentState.CheckingDownloading,
            var s when s.Contains("downloading") => TorrentState.Downloading,
            var s when s.Contains("uploading") => TorrentState.Uploading,
            var s when s.Contains("error") => TorrentState.Error,
            var s when s.Contains("missingfiles") => TorrentState.MissingFiles,
            var s when s.Contains("checking") => TorrentState.CheckingUploading,
            _ => TorrentState.Unknown
        };
    }

    /// <summary>
    /// §2.1: Apply file filtering to a downloading torrent.
    /// Sets excluded files to priority 0; deletes torrent if all files are excluded.
    /// Completed torrents with allowed files can import while optional excluded-file cleanup retries.
    /// Only owned paths may be removed, with H&R clearance; invalid paths and rejected priority updates
    /// remain pending. Cleanup never gates an otherwise eligible import.
    /// </summary>
    private async Task<FileFilterResult> ApplyFileFilterAsync(
        TorrentInfo torrent,
        ArrInstanceConfig arrCfg,
        ITorrentClient client,
        bool completed,
        CancellationToken ct,
        IReadOnlyList<TorrentFileRecord>? inspectedFiles = null)
    {
        try { return await ApplyFileFilterCoreAsync(torrent, arrCfg, client, completed, ct, inspectedFiles); }
        catch (FileFilterMatcher.PatternException ex) { return await ReportPatternHoldAsync(torrent, ex.Message); }
    }

    private async Task<FileFilterResult> ApplyFileFilterCoreAsync(TorrentInfo torrent, ArrInstanceConfig arrCfg,
        ITorrentClient client, bool completed, CancellationToken ct, IReadOnlyList<TorrentFileRecord>? inspectedFiles)
    {
        var cfg = arrCfg.Torrent;
        var matcher = new FileFilterMatcher(cfg);
        var sharedView = CaptureSharedFilters(cfg);
        if (cfg.SharedFileFilters.Count > 0 && sharedView?.Available != true)
            return await ReportFileFilterHoldAsync(torrent, "allowlist.shared-unavailable", "A configured shared file filter is unavailable.",
                "Restore the shared filter source and wait for its next refresh.");
        var policy = completed ? ContentScanPolicy(torrent, cfg, sharedView) : null;
        async Task<FileFilterResult> Ready(bool retryCleanup = false, bool remember = true)
        {
            _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, "allowlist", null);
            if (policy != null && remember && !retryCleanup)
                await TorrentContentScan.MarkFilterAppliedAsync(_dbContext, torrent, policy, ct);
            return FileFilterResult.ReadyResult with { RetryCleanup = retryCleanup };
        }

        var inspectForAvailability = !completed && cfg.StallCheckAvailability
            && ParseTorrentState(torrent.State) == TorrentState.Downloading;

        if (!HasFileFilterRules(cfg) && SharedFileFilterPriorities.Read(_dbContext, torrent).Entries.Count == 0)
        {
            _logger.LogInformation("File filtering skipped for [{Name}]: no exclusion or allowlist rules configured", torrent.Name);
            if (inspectForAvailability && !TorrentInventoryService.HasUsableFiles(torrent, await client.GetTorrentFilesAsync(torrent.Hash, ct)))
                return FileFilterResult.PendingResult;
            if (completed) await EnsureContentScanAsync(torrent, client, cfg, ct, inspectedFiles, sharedView);
            return await Ready();
        }

        var files = inspectedFiles ?? await client.GetTorrentFilesAsync(torrent.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(torrent, files))
            return await ReportFileFilterHoldAsync(torrent, "allowlist.files-unavailable", "The torrent client did not supply a usable file list.",
                "Wait for a complete file list from the torrent client.");

        if (policy != null && TorrentContentScan.ReadChecked(_dbContext, torrent, policy, files)?.FilterApplied == true)
        {
            _allowlistInspectionVerified = _allowlistAccepted = true;
            return await Ready(remember: false);
        }
        if (!FileFilterPathsKnown(torrent, files))
            return await ReportFileFilterHoldAsync(torrent, "allowlist.unsafe-path", "A literal backslash in a file name cannot establish configured file exclusion.",
                "Verify the client file path syntax; leave the payload untouched until the file list is unambiguous.");

        var meaningfulFiles = files.Where(f => !IsIgnoredAuxiliaryFile(f.Name)).ToList();
        if (meaningfulFiles.Count == 0)
        {
            _allowlistInspectionVerified = true;
            return await ReportFileFilterHoldAsync(torrent, "allowlist.auxiliary-only", "The torrent only contains auxiliary files; no media is available.",
                "Wait for a changed file list or select another release.");
        }
        var legacyAliases = cfg.SharedFileFilters.Count > 0 && files.Any(file => file.Name.Contains(".unwanted/", StringComparison.Ordinal))
            ? await SharedFileFilterPriorities.ResolveLegacyAliasesAsync(client, torrent,
                SharedFileFilterPriorities.Read(_dbContext, torrent).Entries, files, ct)
            : new Dictionary<int, string?>();
        var scanned = completed ? await EnsureContentScanAsync(torrent, client, cfg, ct, files, sharedView) : null;
        var scannedFiles = scanned?.Files.ToDictionary(file => file.Index);
        var excludedFiles = new List<TorrentFileRecord>();
        var allowedFiles = new List<TorrentFileRecord>();
        var localExcluded = new HashSet<int>();
        var exclusionReasons = new Dictionary<int, string>();
        foreach (var file in meaningfulFiles)
        {
            var evidence = scannedFiles?.GetValueOrDefault(file.Index);
            var localReason = evidence != null ? evidence.LocalExclusion : matcher.LocalReason(file.Name);
            if (localReason != null) localExcluded.Add(file.Index);
            var reason = localReason ?? (evidence != null ? evidence.SharedExclusion : sharedView?.Match(file.Name))
                ?? (legacyAliases.TryGetValue(file.Index, out var original) && original != null ? sharedView?.Match(original) : null);
            if (reason != null) exclusionReasons.Add(file.Index, reason);
            var excluded = reason != null;
            _logger.LogTrace("File filter decision for {File} in [{Name}]: excluded={Excluded}; reason={Reason}; priority={Priority}; progress={Progress:P2}; size={Size} bytes; folderRules={FolderRules}; filenameRules={FilenameRules}; extensionRules={ExtensionRules}; caseSensitive={CaseSensitive}",
                file.Name, torrent.Name, excluded, reason ?? "allowed by configured rules", file.Priority, file.Progress, file.Size, string.Join("; ", cfg.FolderExclusionRegex), string.Join("; ", cfg.FileNameExclusionRegex), string.Join("; ", cfg.FileExtensionAllowlist), cfg.CaseSensitiveMatches);
            (excluded ? excludedFiles : allowedFiles).Add(file);
        }
        _allowlistInspectionVerified = true;
        bool FilterCurrent() => FilePriorityTargetCurrent(client, torrent)
            && (cfg.SharedFileFilters.Count == 0 || sharedView?.Available == true
                && _sharedFilters?.IsCurrent(cfg, sharedView) == true);
        var filteringAllowed = _seedingService != null &&
            await _seedingService.HnrAllowsDeleteAsync(torrent, "file filtering", ct);
        if (!filteringAllowed)
        {
            if (!await SharedFileFilterPriorities.ReconcileAsync(_dbContext, client, torrent, files, [], FilterCurrent, null, ct,
                (current, proposed, projection, token) => SharedStorageGuard.VerifyNativeWriteAsync(_dbContext, _config, _qbitManager, client, current, token, proposedPriorities: proposed, projection: projection)))
                return FileFilterResult.PendingResult;
            if (allowedFiles.Count == 0)
            {
                var decision = _seedingService == null ? null : await _seedingService.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, ct);
                var expectedWait = decision?.IsExpectedAllowlistDeferral() == true;
                WarnAllowlistBlocked(torrent, "no allowed files remain; HnR obligations take priority", excludedFiles, cfg, exclusionReasons,
                    expectedWait: expectedWait);
                await ReportFileFilterHoldAsync(torrent, "allowlist.hnr",
                    $"No allowed media remains; HnR obligations take priority. {AllowlistEvidence(excludedFiles, cfg, exclusionReasons)}",
                    "Wait for verified HnR clearance or a change to the files or filter policy.", decision);
                return FileFilterResult.PendingResult with { ExcludedWithHnr = true };
            }
        }

        if (filteringAllowed)
        {
            if (legacyAliases.Values.Any(name => name == null)) return FileFilterResult.PendingResult;
            if (!await SharedFileFilterPriorities.ReconcileAsync(_dbContext, client, torrent, files, excludedFiles,
                FilterCurrent, current => _seedingService!.HnrAllowsDeleteAsync(current, "file filtering", ct), ct,
                (current, proposed, projection, token) => SharedStorageGuard.VerifyNativeWriteAsync(_dbContext, _config, _qbitManager, client, current, token, proposedPriorities: proposed, projection: projection)))
            {
                _logger.LogDebug("File filtering deferred until native priorities and safety checks can be verified for [{Name}] ({Hash}); will retry", torrent.Name, torrent.Hash);
                return FileFilterResult.PendingResult;
            }
        }

        if (allowedFiles.Count == 0)
        {
            WarnAllowlistBlocked(torrent, "no allowed files remain", excludedFiles, cfg, exclusionReasons);
            if (localExcluded.Count != meaningfulFiles.Count)
                return await ReportFileFilterHoldAsync(torrent, "allowlist.shared-rejection",
                    $"No allowed media remains. A shared filter alone cannot authorize removal. {AllowlistEvidence(excludedFiles, cfg, exclusionReasons)}",
                    "Review the shared filter or select another release.");
            var hnrAllows = _seedingService != null &&
                await _seedingService.HnrAllowsDeleteAsync(torrent, "all files excluded by import allowlist", ct);
            if (!hnrAllows)
            {
                var decision = _seedingService == null ? null : await _seedingService.EvaluateRemovalAsync(torrent, TorrentRemovalIntent.RejectedByAllowlist, ct);
                await LogRemovalBlocked(torrent, TorrentRemovalIntent.RejectedByAllowlist, decision?.Reason ?? "HnR inspection could not authorize removal.", "allowlist.hnr", decision);
                return FileFilterResult.PendingResult;
            }

            _logger.LogInformation(
                "All {Total} files excluded in [{Name}] ({Hash}) — removal candidate",
                meaningfulFiles.Count, torrent.Name, torrent.Hash);
            var inspectedFileIdentity = files.Select(file => (file.Index, file.Name, file.Size)).ToHashSet();
            return await DeleteTorrentFromClientAsync(client, torrent, deleteFiles: true, ct,
                    verifyAllowlist: async token =>
                    {
                        var latest = await client.GetTorrentFilesAsync(torrent.Hash, token);
                        if (!_config.IsOperationCurrent() || !SharedFiltersAvailable(cfg) || !TorrentInventoryService.HasUsableFiles(torrent, latest)
                            || !FileFilterPathsKnown(torrent, latest))
                            return null;
                        var currentFiles = latest.Where(file => !IsIgnoredAuxiliaryFile(file.Name)).ToList();
                        return inspectedFileIdentity.SetEquals(latest.Select(file => (file.Index, file.Name, file.Size)))
                            && currentFiles.Count > 0 && currentFiles.All(file => matcher.LocalReason(file.Name) != null);
                    },
                    intent: TorrentRemovalIntent.RejectedByAllowlist,
                    triggerEvidence: $"Import rejected: all {meaningfulFiles.Count} meaningful files were excluded. {AllowlistEvidence(excludedFiles, cfg, exclusionReasons)}")
                ? FileFilterResult.DeletedResult : FileFilterResult.PendingResult;
        }

        _allowlistAccepted = true;
        if (excludedFiles.Count == 0)
            return await Ready();

        if (!completed)
            return await Ready();

        try
        {
            foreach (var file in meaningfulFiles) _ = ResolveReferencedLocalPath(torrent, file.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            WarnAllowlistBlocked(torrent, "unsafe or invalid content path", excludedFiles, cfg, exclusionReasons, allExcluded: false);
            return await ReportFileFilterHoldAsync(torrent, "allowlist.unsafe-path", "An import file could not be tied to the torrent's payload.",
                "Check the torrent's content path and configured storage mapping.");
        }

        if (!TorrentStorageAvailable(torrent, allowedFiles))
        {
            WarnAllowlistBlocked(torrent, "content storage is unavailable", excludedFiles, cfg, exclusionReasons, allExcluded: false);
            return await ReportFileFilterHoldAsync(torrent, "allowlist.storage-unavailable", "The eligible import files are not accessible.",
                "Restore the expected client/local mount and wait for the next inspection.");
        }

        var remaining = excludedFiles.Where(f => localExcluded.Contains(f.Index)
            && TorrentOwnedFileExists(torrent, f.Name)).ToList();
        if (filteringAllowed && cfg.AutoDelete && remaining.Count > 0)
        {
            var hnrAllows = _seedingService != null &&
                await _seedingService.HnrAllowsDeleteAsync(torrent, "excluded file cleanup by import allowlist", ct);
            if (hnrAllows)
                foreach (var file in remaining) await TryDeleteTorrentOwnedFileAsync(torrent, file, ct);
            else
                _logger.LogDebug("Excluded-file cleanup deferred for {Hash}; H&R does not block import", torrent.Hash);
        }
        return await Ready(retryCleanup: cfg.AutoDelete && remaining.Any(f => TorrentOwnedFileExists(torrent, f.Name)), remember: filteringAllowed);
    }

    private bool FilePriorityTargetCurrent(ITorrentClient client, TorrentInfo torrent) =>
        _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
        && (_qbitManager.GetClient(torrent.ClientInstanceId) is { } registered
            ? ReferenceEquals(registered, client) : client is not RegisteredTorrentClient);

    private static bool FileFilterPathsKnown(TorrentInfo torrent, IReadOnlyList<TorrentFileRecord> files)
        => NativeClientPath.IsWindows(torrent.SavePath) || files.All(file => !file.Name.Contains('\\'));

    private static bool HasFileFilterRules(TorrentConfig cfg) => cfg.SharedFileFilters.Count > 0 || cfg.FolderExclusionRegex.Count > 0
        || cfg.FileNameExclusionRegex.Count > 0 || cfg.FileExtensionAllowlist.Count > 0;

    private Task<FileFilterResult> ReportPatternHoldAsync(TorrentInfo torrent, string reason)
    {
        _allowlistInspectionVerified = false;
        _allowlistAccepted = false;
        _cache.InvalidateFileFiltering(torrent.ClientInstanceId, torrent.Hash);
        return ReportFileFilterHoldAsync(torrent, "allowlist.pattern-unavailable", reason,
            "Correct the indicated file filter and wait for a fresh evaluation.");
    }

    private async Task<FileFilterResult> ReportFileFilterHoldAsync(TorrentInfo torrent, string code, string reason,
        string remediation, RemovalDecision? protection = null)
    {
        var decision = new RemovalDecision([new(code, DiagnosticText.Safe(reason), remediation), .. protection?.Blockers ?? []])
        { InspectionError = protection?.InspectionError };
        if (code is "allowlist.files-unavailable" or "allowlist.shared-unavailable" or "allowlist.pattern-unavailable")
        {
            // An inconclusive read does not replace or clear the last verified removal blocker.
            var fingerprint = code == "allowlist.pattern-unavailable" ? $"{torrent.AddedOn}:{code}:{reason}" : $"{torrent.AddedOn}:{code}";
            if (_cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, AllowlistInspectionIssueCode, fingerprint))
            {
                _logger.LogWarning("File filter inspection deferred for {Hash}: {Reason}", torrent.Hash, reason);
                if (_issues != null)
                    await _issues.ReportAsync(RemovalIssue(torrent, TorrentRemovalIntent.RejectedByAllowlist) with
                    {
                        Code = AllowlistInspectionIssueCode,
                        Title = "File filter inspection deferred",
                        Impact = DiagnosticText.Safe(reason),
                        Remediation = remediation,
                        Evidence = new(Removal: new(torrent.Name, torrent.Category, "file-filter-inspection", null, decision.Blockers))
                    });
            }
        }
        else await LogRemovalBlocked(torrent, TorrentRemovalIntent.RejectedByAllowlist, decision.Reason, decision: decision);
        return FileFilterResult.PendingResult;
    }

    private string AllowlistEvidence(IReadOnlyList<TorrentFileRecord> files, TorrentConfig cfg, IReadOnlyDictionary<int, string> exclusionReasons,
        bool allExcluded = true)
    {
        var examples = files.Take(5).Select(f =>
            $"{(f.Name.Length > 200 ? f.Name[..200] + "…" : f.Name)} ({exclusionReasons.GetValueOrDefault(f.Index)})");
        var archives = files.Count(f => Regex.IsMatch(f.Name, @"\.(?:rar|r\d{2,3})$", RegexOptions.IgnoreCase));
        return $"Excluded files ({files.Count} total, {Math.Max(0, files.Count - 5)} more): {string.Join("; ", examples)}. "
            + (archives > 0 ? $"Rejected content is {(allExcluded && archives == files.Count ? "archive-only" : "mixed, including RAR archive files")}; archive contents cannot be imported through this allowlist workflow. " : "")
            + $"Effective extension allowlist={string.Join("; ", cfg.FileExtensionAllowlist.Distinct())}; filename exclusions={string.Join("; ", cfg.FileNameExclusionRegex.Distinct())}; folder exclusions={string.Join("; ", cfg.FolderExclusionRegex.Distinct())}.";
    }

    private void WarnAllowlistBlocked(TorrentInfo torrent, string reason, IReadOnlyList<TorrentFileRecord> excludedFiles, TorrentConfig cfg,
        IReadOnlyDictionary<int, string> exclusionReasons, bool allExcluded = true, bool expectedWait = false)
    {
        // File progress and seeding counters do not change the rejection itself.
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(
                excludedFiles.Select(f => new { f.Name, f.Size }).OrderBy(f => f.Name)))));
        var changed = _cache.DiagnosticChanged(torrent.ClientInstanceId, torrent.Hash, "allowlist",
            $"{_config.Revision}:{reason}:{expectedWait}:{fingerprint}");
        _logger.Log(changed ? expectedWait ? LogLevel.Information : LogLevel.Warning : LogLevel.Debug,
            "Import blocked by file allowlist for [{Name}] ({Hash}): {Reason}; {Evidence}",
            torrent.Name, torrent.Hash, reason, DiagnosticText.Safe(AllowlistEvidence(excludedFiles, cfg, exclusionReasons, allExcluded)));
    }

    internal static (int StalledDelay, int IgnoreTorrentsYoungerThan) ResolveStalledSettings(
        TorrentarrConfig config,
        TorrentInfo torrent,
        ArrInstanceConfig? arrConfig)
    {
        if (arrConfig != null)
        {
            return (
                arrConfig.Torrent.StalledDelay,
                arrConfig.Torrent.IgnoreTorrentsYoungerThan);
        }

        if (config.GetTorrentClient(torrent.QBitInstanceName) is { } qBitConfig)
        {
            var effective = SeedingService.ApplyCategoryOverride(
                qBitConfig.CategorySeeding,
                torrent.Category,
                qBitConfig.MatchSubcategories);
            return (effective.StalledDelay, effective.IgnoreTorrentsYoungerThan);
        }

        return (15, config.Settings.IgnoreTorrentsYoungerThan);
    }

    internal static bool StalledHandlingEnabled(int stalledDelay) => stalledDelay >= 0;

    private async Task TryDeleteTorrentOwnedFileAsync(TorrentInfo torrent, TorrentFileRecord file, CancellationToken ct)
    {
        if (MaintenanceRecovery.BlocksAutomaticRemoval(_dbContext, torrent,
            _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig())) return;
        try
        {
            var path = ResolveReferencedLocalPath(torrent, file.Name);
            if (TorrentOwnedFileExists(torrent, file.Name) && (_safeDeletion == null || !await _safeDeletion.DeleteVerifiedUnsharedFileAsync(torrent, file, path, ct)))
                _logger.LogWarning("Excluded-file cleanup was not authorized for {Hash}: {Path}; import is permitted after configured filtering", torrent.Hash, path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Unable to delete disallowed torrent file {Path} for {Hash}", file.Name, torrent.Hash);
        }
    }

    private bool TorrentOwnedFileExists(TorrentInfo torrent, string relativePath)
    {
        try
        {
            var path = ResolveReferencedLocalPath(torrent, relativePath);
            if (File.Exists(path)) return true;
            var clientConfig = _config.GetTorrentClient(torrent.ClientInstanceId);
            if (clientConfig?.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase) != true) return false;
            var candidates = NativeFileStoragePaths.Resolve(torrent.SavePath, new TorrentFileRecord { Name = relativePath }, null);
            if (candidates == null) return true;
            var paths = new PathMappingService();
            foreach (var name in candidates.Possible)
            {
                var mapped = clientConfig.Maintenance.PathMappings.Count > 0
                    ? paths.Resolve(name, clientConfig.Maintenance.PathMappings)
                    : new PathMappingResult(name, LocalRoot: torrent.SavePath);
                if (mapped.LocalPath is not { } possible || mapped.LocalRoot is not { } root
                    || paths.ValidateLocalPath(possible, root) != null) return true;
                if (NativeFileStoragePaths.ExistsFile(possible)) return true;
            }
            return false;
        }
        catch
        {
            // An unsafe or malformed path must remain blocked; it must never be treated as deleted.
            return true;
        }
    }

    private bool TorrentStorageAvailable(
        TorrentInfo torrent,
        IReadOnlyCollection<TorrentFileRecord> expectedFiles)
    {
        var localContent = LocalImportContentPath(torrent);
        var rootExists = !string.IsNullOrWhiteSpace(torrent.ContentPath)
            ? localContent != null && (File.Exists(localContent) || Directory.Exists(localContent))
            : !string.IsNullOrWhiteSpace(torrent.SavePath) && Directory.Exists(torrent.SavePath);
        if (!rootExists)
            return false;

        return expectedFiles.Any(file => TorrentOwnedFileAccessible(torrent, file.Name));
    }

    private bool TorrentOwnedFileAccessible(TorrentInfo torrent, string relativePath)
    {
        try
        {
            return File.Exists(ResolveReferencedLocalPath(torrent, relativePath));
        }
        catch
        {
            return false;
        }
    }

    private string? LocalImportContentPath(TorrentInfo torrent)
    {
        var mappings = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.PathMappings;
        return mappings is { Count: > 0 } ? new PathMappingService().Resolve(torrent.ContentPath, mappings).LocalPath : torrent.ContentPath;
    }

    private string ResolveReferencedLocalPath(TorrentInfo torrent, string relativePath, HashSet<string>? inspectedRoots = null)
    {
        if (!NativeClientPath.TryJoin(torrent.SavePath, relativePath, out var clientPath))
            throw new InvalidOperationException("Torrent file path is unsafe.");
        if (!NativeClientPath.MatchesPrefix(clientPath, torrent.ContentPath))
            throw new InvalidOperationException("Torrent file is outside its content path.");
        var paths = new PathMappingService();
        var mappings = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.PathMappings;
        if (mappings is { Count: > 0 })
        {
            var mapped = paths.Resolve(clientPath, mappings);
            if (mapped.LocalPath == null || mapped.LocalRoot == null)
                throw new InvalidOperationException("Torrent file cannot be mapped safely to local storage.");
            // A read-only content scan can share a verified root for its own file list.
            // Other callers, especially deletion, always perform the full root inspection.
            var error = inspectedRoots?.Contains(mapped.LocalRoot) == true
                ? paths.ValidateLocalPathAfterRootInspection(mapped.LocalPath, mapped.LocalRoot)
                : paths.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot);
            if (error != null) throw new InvalidOperationException("Torrent file cannot be mapped safely to local storage.");
            inspectedRoots?.Add(mapped.LocalRoot);
            return mapped.LocalPath;
        }

        // Without an explicit mapping, only the matching host-native syntax can establish local ownership.
        if (NativeClientPath.IsWindows(torrent.SavePath) != OperatingSystem.IsWindows()
            || !Path.IsPathFullyQualified(clientPath) || !Path.IsPathFullyQualified(torrent.SavePath))
            throw new InvalidOperationException("Torrent file requires an explicit local storage mapping.");
        var fullPath = Path.GetFullPath(clientPath);
        var root = Path.GetFullPath(torrent.SavePath);
        if (!string.IsNullOrEmpty(torrent.ContentPath))
        {
            if (!NativeClientPath.TryNormalize(torrent.ContentPath, out var content)
                || NativeClientPath.IsWindows(torrent.ContentPath) != OperatingSystem.IsWindows()
                || !Path.IsPathFullyQualified(content) || !paths.IsSafeDescendant(fullPath, content))
                throw new InvalidOperationException("Torrent file is outside its content path.");
        }
        if (paths.ValidateLocalPath(fullPath, root) != null)
            throw new InvalidOperationException("Torrent file path is unsafe or inaccessible.");
        return fullPath;
    }

    private static bool IsIgnoredAuxiliaryFile(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".parts", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".parts", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct FileFilterResult(bool Ready, bool Deleted, bool RetryCleanup = false, bool ExcludedWithHnr = false)
    {
        public static FileFilterResult ReadyResult => new(true, false);
        public static FileFilterResult PendingResult => new(false, false);
        public static FileFilterResult DeletedResult => new(false, true);
    }

    /// <summary>
    /// Returns true if a file should be excluded based on folder/filename regex and extension allowlist.
    /// </summary>
    private bool SharedFiltersAvailable(TorrentConfig cfg)
        => cfg.SharedFileFilters.Count == 0 || CaptureSharedFilters(cfg)?.Available == true;

    private SharedFileFilterService.View? CaptureSharedFilters(TorrentConfig cfg)
    {
        var view = _sharedFilters?.Capture(cfg, _filterScopeDepth > 0 ? _cycleSharedView : null);
        if (_filterScopeDepth > 0) _cycleSharedView = view;
        return view;
    }

}
