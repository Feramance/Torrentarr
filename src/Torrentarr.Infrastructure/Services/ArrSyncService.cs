using Newtonsoft.Json.Linq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Syncs media data from Radarr/Sonarr/Lidarr APIs into the local SQLite database.
/// Called once at worker startup and periodically during the worker loop.
///
/// SyncAsync updates catalog and search metadata; SyncQueueAsync updates downloads;
/// MarkRequestsAsync applies Ombi and Seerr request flags.
/// </summary>
public partial class ArrSyncService
{
    // Shared static HttpClient — reused across calls to avoid socket exhaustion from per-call instantiation
    private static readonly System.Net.Http.HttpClient _sharedHttpClient = TlsSkipHelper.CreateHttpClient(false);
    private static readonly System.Net.Http.HttpClient _skipTlsHttpClient = TlsSkipHelper.CreateHttpClient(true);

    private readonly ILogger<ArrSyncService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly TorrentarrDbContext _db;
    private readonly ITorrentClientRegistry? _torrents;
    private readonly ISafeDeletionService? _deletion;
    private readonly IOperationalIssueReporter? _issues;
    private readonly IArrImportService? _imports;
    private readonly LidarrProfileTransitions? _lidarrTransitions;
    private readonly QualityProfileSwitcherService? _profileSwitcher;

    public ArrSyncService(ILogger<ArrSyncService> logger, TorrentarrConfig config,
        TorrentarrDbContext db)
        : this(logger, config, db, null, null) { }

    public ArrSyncService(
        ILogger<ArrSyncService> logger,
        TorrentarrConfig config,
        TorrentarrDbContext db,
        ITorrentClientRegistry? torrents, ISafeDeletionService? deletion, IOperationalIssueReporter? issues = null, IArrImportService? imports = null,
        LidarrProfileTransitions? lidarrTransitions = null, QualityProfileSwitcherService? profileSwitcher = null)
    {
        _logger = logger;
        _config = config;
        _db = db;
        _torrents = torrents;
        _deletion = deletion;
        _issues = issues;
        _imports = imports;
        _lidarrTransitions = lidarrTransitions;
        _profileSwitcher = profileSwitcher;
    }

    public async Task<bool> SyncAsync(string instanceName, CancellationToken ct = default)
        => (await SyncWithEvidenceAsync(instanceName, ct)).Verified;

    public async Task<(bool Verified, bool CompleteSonarrInventory)> SyncWithEvidenceAsync(string instanceName, CancellationToken ct = default)
    {
        using var failureObservation = FailureObservation.Begin();
        using var logScope = _logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instanceName, ["Operation"] = "CatalogSync" });
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var history = WorkerHistory.ObserveCatalog();
        using var action = WorkerHistory.Active("Refreshing Arr catalog");
        _logger.LogInformation("[{Instance}] Starting sync for Arr instance {Name}", instanceName, instanceName);

        if (!_config.ArrInstances.TryGetValue(instanceName, out var arrConfig))
        {
            _logger.LogWarning("[{Instance}] ArrSyncService: no instance named {Name}", instanceName, instanceName);
            _logger.LogInformation("[{Instance}] Sync aborted - instance {Name} not found in config", instanceName, instanceName);
            return (false, false);
        }

        if (string.IsNullOrEmpty(arrConfig.URI) || arrConfig.URI == "CHANGE_ME")
        {
            _logger.LogInformation("[{Instance}] ArrSyncService: skipping unconfigured instance {Name}", instanceName, instanceName);
            return (false, false);
        }

        _logger.LogInformation("[{Instance}] ArrSyncService: syncing {Type} instance {Name}", instanceName, arrConfig.Type, instanceName);

        try
        {
            // Startup and revision-driven catalog sync invalidate obsolete evidence even
            // when the next search dispatch (and provider poll) is not due.
            await MarkRequestsAsync(instanceName, requestHttp: null, ct, poll: false);
            if (_imports != null) await _imports.ReconcilePreparedQueueAttributionAsync(instanceName, ct);
            if (!arrConfig.SearchOnly && _imports != null)
            {
                await _imports.ReconcileImportRescuesAsync(arrConfig.Category, ct);
                await _imports.ReconcileFailedTorrentMovesAsync(arrConfig.Category, ct);
            }
            var catalog = new SearchCatalogState(ArrActivityTracking.ServerKey(arrConfig), arrConfig.Category,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), false, Guid.NewGuid().ToString("N"));
            if (_db.Database.IsSqlite()) MaintenancePersistence.Write(_db, SearchCatalogState.ObservationKey(instanceName), catalog);
            var catalogRevision = _config.GetComponentRevision(instanceName);
            IReadOnlyList<QualityProfile>? verifiedProfiles;
            var completeSonarrInventory = false;
            switch (arrConfig.Type.ToLowerInvariant())
            {
                case "radarr":
                    _logger.LogTrace("[{Instance}] Routing to Radarr sync handler", instanceName);
                    verifiedProfiles = await SyncRadarrAsync(instanceName, arrConfig, ct);
                    break;
                case "sonarr":
                    _logger.LogTrace("[{Instance}] Routing to Sonarr sync handler", instanceName);
                    (verifiedProfiles, completeSonarrInventory) = await SyncSonarrAsync(instanceName, arrConfig, ct);
                    break;
                case "lidarr":
                    _logger.LogTrace("[{Instance}] Routing to Lidarr sync handler", instanceName);
                    verifiedProfiles = await SyncLidarrAsync(instanceName, arrConfig, catalog, ct);
                    break;
                case "readarr":
                    _logger.LogTrace("[{Instance}] Routing to Readarr sync handler", instanceName);
                    verifiedProfiles = await SyncReadarrAsync(instanceName, arrConfig, ct);
                    break;
                default:
                    _logger.LogWarning("[{Instance}] ArrSyncService: unknown type {Type} for {Name}", instanceName, arrConfig.Type, instanceName);
                    return (false, false);
            }

            if (_db.Database.IsSqlite())
            {
                var catalogKey = SearchCatalogState.ObservationKey(instanceName);
                var previous = Newtonsoft.Json.JsonConvert.SerializeObject(catalog);
                var next = Newtonsoft.Json.JsonConvert.SerializeObject(catalog with { Ready = true, At = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
                if (!_config.IsOperationCurrent() || _config.GetLatestComponentRevision(instanceName) != catalogRevision
                    || !await SqliteWriteRetry.RunAsync(_db, "publish Arr catalog generation", async token =>
                        await _db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={catalogKey} AND Data={previous}", token) == 1,
                        ct, _logger, _issues, instanceName, completedWrite: value => value))
                    return (false, false);
            }
            if (_issues != null)
            {
                if (failureObservation.Failure is { } failure)
                    await _issues.ReportAsync(SyncIssue(instanceName, "catalog").WithFailure(failure)
                        .WithEvidence("Sync finished with incomplete dependency observations; existing sync policy was applied.") with
                    { Impact = "Synchronization finished with incomplete dependency evidence; inspect the affected operation before treating the catalog as current." }, ct);
                else await _issues.ResolveAsync(SyncIssue(instanceName, "catalog"), ct);
            }
            if (_profileSwitcher != null && verifiedProfiles != null && failureObservation.Failure == null
                && _config.IsOperationCurrent() && _config.GetLatestComponentRevision(instanceName) == catalogRevision)
            {
                ct.ThrowIfCancellationRequested();
                await _profileSwitcher.RetryStuckProfilesAsync(instanceName, arrConfig, verifiedProfiles, ct);
            }
            _logger.LogInformation("[{Instance}] Sync completed for {Name}; elapsed={ElapsedMs:F1}ms", instanceName, instanceName, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            var verified = verifiedProfiles != null && failureObservation.Failure == null && _config.IsOperationCurrent();
            return (verified, verified && completeSonarrInventory);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (_issues != null) await _issues.ReportAsync(SyncIssue(instanceName, "catalog").WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "sync")), ct);
            _logger.LogError(ex, "[{Instance}] ArrSyncService: error syncing {Type} instance {Name}", instanceName, arrConfig.Type, instanceName);
            throw;
        }
    }

    /// <summary>
    /// Sync download queue data from Arr APIs into queue tables.
    /// Stores both Arr queue info and matches with qBittorrent torrent data.
    /// </summary>
    public async Task SyncQueueForTorrentCycleAsync(string instance, IReadOnlySet<string>? dueClients, CancellationToken ct)
    {
        if (!_config.ArrInstances.TryGetValue(instance, out var arr) || arr.SearchOnly || dueClients?.Count == 0
            || arr.ArrErrorCodesToBlocklist.Count == 0 && arr.Type.ToLowerInvariant() is not ("radarr" or "sonarr")) return;
        await SyncQueueAsync(instance, ct, dueClients);
    }

    private sealed record QueueScanItem(int Id, string? DownloadId, string Status, string? TrackedDownloadStatus,
        string? TrackedDownloadState, List<StatusMessage>? StatusMessages);

    public async Task SyncQueueAsync(string instanceName, CancellationToken ct = default, IReadOnlySet<string>? dueClients = null)
    {
        using var configuration = _config.BeginOperation();
        using var failureObservation = FailureObservation.Begin();
        using var logScope = _logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instanceName });
        if (!_config.ArrInstances.TryGetValue(instanceName, out var arrConfig))
        {
            _logger.LogInformation("Queue sync skipped for {Instance}: instance is not configured", instanceName);
            return;
        }

        if (!arrConfig.Managed || arrConfig.SearchOnly || string.IsNullOrEmpty(arrConfig.URI) || arrConfig.URI == "CHANGE_ME"
            || !_config.IsOperationCurrent())
        {
            _logger.LogInformation("Queue sync skipped for {Instance}: URI is not configured", instanceName);
            return;
        }

        _logger.LogInformation("ArrSyncService: syncing queue for {Name}", instanceName);

        try
        {
            QueueScanItem[] items;
            // Bound queue discovery, not the subsequent verified native actions. An SMB
            // reference check can take longer than the dependency read deadline.
            using (var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(15)))
            {
                try
                {
                    switch (arrConfig.Type.ToLowerInvariant())
                    {
                        case "radarr": items = await SyncRadarrQueueAsync(instanceName, arrConfig, budget.Token); break;
                        case "sonarr": items = await SyncSonarrQueueAsync(instanceName, arrConfig, budget.Token); break;
                        case "lidarr": items = await SyncLidarrQueueAsync(instanceName, arrConfig, budget.Token); break;
                        case "readarr": items = await SyncReadarrQueueAsync(instanceName, arrConfig, budget.Token); break;
                        default:
                            _logger.LogWarning("Queue sync skipped for {Instance}: unsupported type {Type}", instanceName, arrConfig.Type);
                            return;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug("Arr queue scan deferred for {Instance}; continuing the torrent cycle.", instanceName);
                    return;
                }
            }
            await ScanQueueForBlocklistAsync(items, arrConfig, dueClients, ct);
            _logger.LogInformation("Queue database sync completed for {Instance}", instanceName);
            if (_issues != null)
            {
                if (failureObservation.Failure is { } failure)
                    await _issues.ReportAsync(SyncIssue(instanceName, "queue").WithFailure(failure)
                        .WithEvidence("Sync finished with incomplete dependency observations; existing sync policy was applied.") with
                    { Impact = "Synchronization finished with incomplete dependency evidence; inspect the affected operation before treating the catalog as current." }, ct);
                else await _issues.ResolveAsync(SyncIssue(instanceName, "queue"), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (TorrentProcessingDeferredException) { throw; }
        catch (Exception ex)
        {
            if (_issues != null) await _issues.ReportAsync(SyncIssue(instanceName, "queue").WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "sync")), ct);
            _logger.LogError(ex, "ArrSyncService: error syncing queue for {Name}", instanceName);
        }
    }

    private static OperationalIssueReport SyncIssue(string instance, string kind) => new("arr.sync." + kind, "system", "Arr " + kind + " synchronization failed",
        "The last confirmed queue or catalog state is retained.", "Check Arr connectivity and application logs; incomplete queues are never used to prune records.", ArrInstance: instance);

    private async Task<bool> ObserveProfileMappingsAsync(string instance, ArrInstanceConfig config,
        ArrQualityProfileInventory inventory, DateTime observedAt, CancellationToken ct)
    {
        if (!inventory.Verified || !_config.IsOperationCurrent()
            || !ReferenceEquals(config, _config.ArrInstances.GetValueOrDefault(instance)))
            return false;

        ct.ThrowIfCancellationRequested();
        var mappings = config.Search.QualityProfileMappings;
        var names = inventory.Profiles.Select(profile => profile.Name).ToHashSet(mappings.Comparer);
        var temporaryNames = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missingMain = mappings.Keys.Where(name => !names.Contains(name)).ToArray();
        var missingTemp = mappings.Values.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(name => !temporaryNames.Contains(name)).ToArray();
        var ambiguousMain = mappings.Keys.Where(name => inventory.Profiles.Count(profile =>
            profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 1).ToArray();
        var ambiguousTemp = mappings.Values.Distinct(StringComparer.OrdinalIgnoreCase).Where(name => inventory.Profiles.Count(profile =>
            profile.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) > 1).ToArray();
        var valid = missingMain.Length == 0 && missingTemp.Length == 0 && ambiguousMain.Length == 0 && ambiguousTemp.Length == 0;
        if (_issues != null)
        {
            var issue = new OperationalIssueReport("arr.profile.configuration", "system",
                "Configured quality profiles are missing or ambiguous in Arr",
                "Temporary profile switching and recovery are held for the affected mappings.",
                "Update the Arr instance's Quality Profile Mappings to match unique profiles in Arr.",
                ArrInstance: instance, Target: "config");
            if (valid)
            {
                // Valid inventories should only resolve an actual outstanding report, not enqueue recovery on every healthy scan.
                if ((_issues.Pending?.Any(p => !p.Resolved && p.Report.Code == issue.Code
                        && string.Equals(p.Report.ArrInstance, instance, StringComparison.OrdinalIgnoreCase)) == true)
                    || await _db.OperationalIssues.AsNoTracking().AnyAsync(i => i.Code == issue.Code
                        && i.ArrInstance == instance && i.ResolvedAt == null, ct))
                    await _issues.ResolveVerifiedAsync(issue, observedAt,
                        "All configured names match the verified Arr quality profile inventory", ct);
            }
            else
                await _issues.ReportAsync(issue.WithEvidence(
                    $"Missing main profiles: {Describe(missingMain)}. Missing temporary profiles: {Describe(missingTemp)}. " +
                    $"Ambiguous main profiles: {Describe(ambiguousMain)}. Ambiguous temporary profiles: {Describe(ambiguousTemp)}."), ct);
        }

        return valid;

        static string Describe(string[] missing) => missing.Length == 0 ? "none"
            : string.Join(", ", missing.Select(name => $"'{DiagnosticText.Safe(name)}'"));
    }

    internal static List<string>? GetCustomFormatNames(IEnumerable<List<CustomFormat>?> fileFormats)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allKnown = true;
        var hasFiles = false;
        foreach (var formats in fileFormats)
        {
            hasFiles = true;
            if (formats is null)
            {
                allKnown = false;
                continue;
            }

            foreach (var format in formats)
            {
                if (string.IsNullOrWhiteSpace(format?.Name))
                    allKnown = false;
                else
                    names.Add(format.Name.Trim());
            }
        }

        return names.Count > 0 || (hasFiles && allKnown)
            ? names.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList()
            : null;
    }

    internal const string MovieFileMetadataUnavailable = "FileMetadataUnavailable";

    internal static int InstalledMovieFileId(RadarrMovie movie) => !movie.HasFile ? 0
        : movie.MovieFileId > 0 ? movie.MovieFileId : movie.MovieFile?.Id ?? 0;

    private static bool MatchesInstalledMovieFile(MovieFile? file, RadarrMovie movie, int fileId) =>
        file?.Id == fileId && (file.MovieId is null or 0 || file.MovieId == movie.Id);

    internal static MovieFile? ResolveInstalledMovieFile(RadarrMovie movie, int fileId, MovieFile? file)
    {
        if (!movie.HasFile || fileId <= 0) return null;
        if (MatchesInstalledMovieFile(file, movie, fileId)) return file;
        return MatchesInstalledMovieFile(movie.MovieFile, movie, fileId) ? movie.MovieFile : null;
    }

    // ── Radarr ──────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<QualityProfile>?> SyncRadarrAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new RadarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var searchConfig = cfg.Search;

        _logger.LogInformation("Started updating database for {Instance}", instanceName);

        var catalogStartedAt = DateTime.UtcNow;
        using var stage = new RadarrCatalogStage();
        await stage.LoadMoviesAsync(client, ct);
        try { await stage.LoadInstalledFilesAsync(client, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The private file transaction rolled back; the old embedded fallback remains usable.
            _logger.LogWarning(ex, "Unable to read installed movie file scores for {Instance}", instanceName);
        }

        var profileObservedAt = DateTime.UtcNow;
        var inventory = await client.ReadQualityProfileInventoryAsync(ct);
        var profileDict = inventory.RequireVerified().ToDictionary(p => p.Id);
        var mappingValid = await ObserveProfileMappingsAsync(instanceName, cfg, inventory, profileObservedAt, ct);

        var alreadyTracked = _db.ChangeTracker.Entries<MoviesFilesModel>().Where(entry => entry.State != EntityState.Added)
            .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
        await stage.SnapshotExistingAsync(_db.Movies.AsNoTracking().Where(m => m.ArrInstance == instanceName).AsAsyncEnumerable(), alreadyTracked, ct);
        var added = 0;
        var updated = 0;
        var unverifiedInstalledMovies = 0;
        var attach = new Dictionary<int, MoviesFilesModel>();
        var changes = new List<(MoviesFilesModel? Existing, MoviesFilesModel Desired, bool SameRecord)>();

        foreach (var (movie, installed, snapshot) in stage.Incoming(ct))
        {

            profileDict.TryGetValue(movie.QualityProfileId, out var profile);
            var minCfScore = profile?.MinCustomFormatScore;
            var fileId = InstalledMovieFileId(movie);
            var file = ResolveInstalledMovieFile(movie, fileId, installed);
            var cfScore = file?.CustomFormatScore;
            var formatNames = GetCustomFormatNames([file?.CustomFormats]);
            var embedded = fileId > 0 && MatchesInstalledMovieFile(movie.MovieFile, movie, fileId) ? movie.MovieFile : null;
            var cutoffNotMet = file?.QualityCutoffNotMet ?? embedded?.QualityCutoffNotMet;
            var metadataUnavailable = movie.HasFile && (!cutoffNotMet.HasValue || !cfScore.HasValue);
            if (metadataUnavailable) unverifiedInstalledMovies++;
            var qualityMet = !movie.HasFile || cutoffNotMet == false;
            var customFormatMet = !movie.HasFile || cfScore.HasValue && !(cfScore < minCfScore);
            var isAvailable = MinimumAvailabilityCheck(movie.MinimumAvailability, movie.InCinemas, movie.DigitalRelease, movie.PhysicalRelease, movie.Year, movie.Title, _logger);
            var reason = metadataUnavailable ? MovieFileMetadataUnavailable
                : DetermineReasonWithAvailability(movie.HasFile, qualityMet, customFormatMet, isAvailable, searchConfig);
            var searched = metadataUnavailable || DetermineSearched(movie.HasFile, qualityMet, customFormatMet, searchConfig);

            var desired = new MoviesFilesModel
            {
                ArrInstance = instanceName,
                TmdbId = movie.TmdbId,
                Title = movie.Title,
                Monitored = movie.Monitored,
                Year = movie.Year,
                MovieFileId = fileId,
                QualityProfileId = movie.QualityProfileId,
                QualityProfileName = profile?.Name,
                ArrId = movie.Id,
                HasFile = movie.HasFile,
                InCinemas = movie.InCinemas,
                DigitalRelease = movie.DigitalRelease,
                PhysicalRelease = movie.PhysicalRelease,
                MinimumAvailability = movie.MinimumAvailability,
                CustomFormatScore = cfScore,
                CustomFormatNames = formatNames,
                QualityMet = qualityMet,
                MinCustomFormatScore = minCfScore,
                CustomFormatMet = customFormatMet,
                Reason = reason,
                Searched = searched
            };
            if (snapshot == null)
            {
                changes.Add((null, desired, false)); added++; continue;
            }
            var wasTracked = alreadyTracked.TryGetValue(snapshot.EntryId, out var tracked);
            var existing = wasTracked ? tracked! : snapshot;
            var sameRecord = existing.ArrId == movie.Id;
            var unchanged = sameRecord && (existing.HasFile, existing.Monitored, existing.QualityProfileId, existing.QualityMet, existing.CustomFormatMet, existing.Reason)
                == (movie.HasFile, movie.Monitored, (int?)movie.QualityProfileId, qualityMet, customFormatMet, reason);
            (desired.Searched, desired.Upgrade) = SyncedSearchFlags(searched, unchanged, existing.Searched, existing.Upgrade);
            updated++;
            if (!wasTracked && sameRecord && MovieCatalogValues(existing) == MovieCatalogValues(desired)
                && (existing.CustomFormatNames == null ? desired.CustomFormatNames == null
                    : desired.CustomFormatNames != null && existing.CustomFormatNames.SequenceEqual(desired.CustomFormatNames))) continue;
            if (!wasTracked) attach.Add(existing.EntryId, existing);
            changes.Add((existing, desired, sameRecord));
        }

        var removalCount = stage.RemovalCount();
        var suspectCatalog = ShouldSkipDestructiveDelete(stage.Count, stage.ExistingCount, instanceName, "movies");
        var toDelete = new List<MoviesFilesModel>();
        if (!suspectCatalog)
            foreach (var snapshot in stage.Removed(ct))
            {
                var wasTracked = alreadyTracked.TryGetValue(snapshot.EntryId, out var tracked);
                var existing = wasTracked ? tracked! : snapshot;
                if (!wasTracked) attach.Add(existing.EntryId, existing);
                toDelete.Add(existing);
            }
        // Match the prior EF tracking order for catalog history; untouched rows stay on disk.
        foreach (var id in stage.ExistingEntryIds(ct))
            if (attach.TryGetValue(id, out var entity)) _db.Entry(entity).State = EntityState.Unchanged;
        foreach (var (existing, desired, sameRecord) in changes)
        {
            if (existing == null) { _db.Movies.Add(desired); continue; }
            if (!sameRecord && desired.ArrId > 0) ArchiveOrphanedProfile(existing, instanceName, "radarr");
            ApplyMovieCatalogValues(existing, desired);
        }
        if (toDelete.Count > 0)
        {
            ArchiveOrphanedProfiles(toDelete, instanceName, "radarr");
            _db.Movies.RemoveRange(toDelete);
        }

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        if (_issues != null && _config.IsOperationCurrent())
        {
            var issue = new OperationalIssueReport("arr.sync.movie-file-metadata", "system", "Radarr installed-file information unavailable",
                "Upgrades for movies with unverified installed-file information are held.",
                "Check Radarr's movie-file API/database errors. Torrentarr will recheck automatically.", ArrInstance: instanceName, Severity: "warning");
            if (unverifiedInstalledMovies > 0)
                await _issues.ReportAsync(issue.WithEvidence($"Installed movies awaiting verified file metadata: {unverifiedInstalledMovies}."), ct);
            else if (!suspectCatalog)
                await _issues.ResolveVerifiedAsync(issue, catalogStartedAt, "All current installed movie metadata verified.", ct);
        }
        if (!suspectCatalog && _issues != null)
            await ReconcileMissingMovieProfileIssuesAsync(instanceName, stage, catalogStartedAt, ct);
        _logger.LogInformation("[{Instance}] ArrSyncService: Radarr {Name} synced {Count} movies - Added: {Added}, Existing checked: {Updated}, Removal candidates: {Deleted}", instanceName, instanceName, stage.Count, added, updated, removalCount);
        _logger.LogInformation("[{Instance}] Finished updating database for Radarr instance {Name}", instanceName, instanceName);
        return mappingValid ? inventory.Profiles : null;
    }

    private static (string Title, bool Monitored, int Year, int MovieFileId, int? QualityProfileId, string? QualityProfileName,
        int ArrId, bool HasFile, DateTime? InCinemas, DateTime? DigitalRelease, DateTime? PhysicalRelease, string? MinimumAvailability,
        int? CustomFormatScore, bool QualityMet, int? MinCustomFormatScore, bool CustomFormatMet, string? Reason, bool Searched, bool Upgrade)
        MovieCatalogValues(MoviesFilesModel movie) => (movie.Title, movie.Monitored, movie.Year, movie.MovieFileId, movie.QualityProfileId,
            movie.QualityProfileName, movie.ArrId, movie.HasFile, movie.InCinemas, movie.DigitalRelease, movie.PhysicalRelease,
            movie.MinimumAvailability, movie.CustomFormatScore, movie.QualityMet, movie.MinCustomFormatScore, movie.CustomFormatMet,
            movie.Reason, movie.Searched, movie.Upgrade);

    private static void ApplyMovieCatalogValues(MoviesFilesModel existing, MoviesFilesModel desired)
    {
        (existing.Title, existing.Monitored, existing.Year, existing.MovieFileId, existing.QualityProfileId, existing.QualityProfileName,
            existing.ArrId, existing.HasFile, existing.InCinemas, existing.DigitalRelease, existing.PhysicalRelease, existing.MinimumAvailability,
            existing.CustomFormatScore, existing.QualityMet, existing.MinCustomFormatScore, existing.CustomFormatMet, existing.Reason,
            existing.Searched, existing.Upgrade) = MovieCatalogValues(desired);
        existing.CustomFormatNames = desired.CustomFormatNames;
    }

    private async Task ReconcileMissingMovieProfileIssuesAsync(string instance, RadarrCatalogStage stage,
        DateTime catalogStartedAt, CancellationToken ct)
    {
        var reports = await _db.OperationalIssues.AsNoTracking().Where(i => i.ArrInstance == instance
            && i.Code == "profile.prepare" && i.SubjectType == "profile" && i.ResolvedAt == null
            && i.LastObserved < catalogStartedAt).ToListAsync(ct);
        if (reports.Count == 0) return;

        foreach (var subject in reports.GroupBy(issue => issue.SubjectId))
        {
            if (!int.TryParse(subject.Key, out var id) || stage.ContainsNativeId(id)) continue;
            var operation = $"GET /api/v3/movie/{id}";
            foreach (var aliases in subject.GroupBy(issue => issue.ClientInstance, StringComparer.OrdinalIgnoreCase))
            {
                // The reporter can resolve older rows for the same logical client; every affected alias needs proof.
                if (!aliases.All(issue => issue.TryReadVerificationEvidence(out var evidence)
                    && evidence?.Failure is { Dependency: "Arr", HttpStatus: 404 } failure
                    && string.Equals(failure.Operation, operation, StringComparison.OrdinalIgnoreCase))) continue;
                foreach (var issue in aliases)
                {
                    var report = new OperationalIssueReport(issue.Code, issue.Category, issue.Title, issue.Impact,
                        issue.Remediation, issue.ArrInstance, issue.ClientInstance, issue.SubjectType, issue.SubjectId,
                        issue.Severity, issue.Target);
                    await _issues!.ResolveVerifiedAsync(report, catalogStartedAt,
                        "Movie absent from the verified Radarr catalog", ct);
                }
            }
        }
    }

    private async Task<QueueScanItem[]> SyncRadarrQueueAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new RadarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);

        var queueResponse = await client.GetAllQueueAsync(ct: ct);
        var queueItems = queueResponse;

        var dbQueue = await _db.MovieQueue
            .Where(q => q.ArrInstance == instanceName)
            .ToDictionaryAsync(q => q.QueueId ?? 0, ct);

        var apiQueueIds = new HashSet<int>();

        foreach (var item in queueItems)
        {
            if (item.Id <= 0) continue;
            apiQueueIds.Add(item.Id);

            if (dbQueue.TryGetValue(item.Id, out var existing))
            {
                UpdateMovieQueueFromApi(existing, item);

            }
            else
            {
                var newQueue = new MovieQueueModel
                {
                    ArrInstance = instanceName,
                    QueueId = item.Id
                };
                UpdateMovieQueueFromApi(newQueue, item);
                _db.MovieQueue.Add(newQueue);
            }
        }

        var toDelete = dbQueue.Values.Where(q => !apiQueueIds.Contains(q.QueueId ?? 0)).ToList();
        if (toDelete.Count > 0)
            _db.MovieQueue.RemoveRange(toDelete);

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        _logger.LogInformation("ArrSyncService: Radarr {Name} synced {Count} queue items", instanceName, queueItems.Count);

        // §1.7: Scan for ArrErrorCodesToBlocklist matches
        return queueItems.Select(i => new QueueScanItem(i.Id, i.DownloadId, i.Status, i.TrackedDownloadStatus, i.TrackedDownloadState, i.StatusMessages)).ToArray();
    }

    // ── Sonarr ──────────────────────────────────────────────────────────────

    private async Task<(IReadOnlyList<QualityProfile>? Profiles, bool CompleteInventory)> SyncSonarrAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new SonarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var searchConfig = cfg.Search;
        var metadataCheckStarted = DateTime.UtcNow;

        _logger.LogInformation("Started updating database for {Instance}", instanceName);

        var seriesList = await client.GetSeriesAsync(ct);

        var profileObservedAt = DateTime.UtcNow;
        var inventory = await client.ReadQualityProfileInventoryAsync(ct);
        var profileDict = inventory.RequireVerified().ToDictionary(p => p.Id);
        var mappingValid = await ObserveProfileMappingsAsync(instanceName, cfg, inventory, profileObservedAt, ct);
        var seriesProfileById = seriesList.ToDictionary(s => s.Id, s => s.QualityProfileId);

        var dbSeries = await _db.Series
            .Where(s => s.ArrInstance == instanceName)
            .ToDictionaryAsync(s => s.ArrId, ct);

        var apiIds = new HashSet<int>();
        var entityBySonarrId = new Dictionary<int, SeriesFilesModel>();
        var seriesAdded = 0;
        var seriesUpdated = 0;

        foreach (var series in seriesList)
        {
            ct.ThrowIfCancellationRequested();
            apiIds.Add(series.Id);

            profileDict.TryGetValue(series.QualityProfileId, out var seriesProfile);
            var seriesMinCfScore = seriesProfile?.MinCustomFormatScore;

            if (dbSeries.TryGetValue(series.Id, out var existing))
            {
                if (existing.TvdbId > 0 && series.TvdbId > 0 && existing.TvdbId != series.TvdbId)
                    ArchiveOrphanedProfile(existing, instanceName, "sonarr");
                if (!string.IsNullOrWhiteSpace(series.Title)) existing.Title = series.Title;
                existing.Monitored = series.Monitored;
                existing.TvdbId = series.TvdbId;
                existing.QualityProfileId = series.QualityProfileId;
                existing.QualityProfileName = seriesProfile?.Name;
                existing.ArrId = series.Id;
                existing.MinCustomFormatScore = seriesMinCfScore;

                entityBySonarrId[series.Id] = existing;
                seriesUpdated++;
            }
            else
            {
                var newSeries = new SeriesFilesModel
                {
                    ArrInstance = instanceName,
                    Title = series.Title,
                    TvdbId = series.TvdbId,
                    Monitored = series.Monitored,
                    QualityProfileId = series.QualityProfileId,
                    QualityProfileName = seriesProfile?.Name,
                    ArrId = series.Id,
                    MinCustomFormatScore = seriesMinCfScore
                };
                _db.Series.Add(newSeries);
                entityBySonarrId[series.Id] = newSeries;
                seriesAdded++;
            }
        }

        var seriesToDelete = dbSeries.Values
            .Where(s => !apiIds.Contains(s.ArrId))
            .ToList();
        var completeInventory = seriesToDelete.Count == 0
            || !ShouldSkipDestructiveDelete(seriesList.Count, dbSeries.Count, instanceName, "series");
        if (seriesToDelete.Count > 0 && completeInventory)
        {
            var deleteIds = seriesToDelete.Select(s => s.EntryId).ToList();
            var orphanedEps = await _db.Episodes
                .Where(e => e.ArrInstance == instanceName && deleteIds.Contains(e.SeriesId))
                .ToListAsync(ct);
            _db.Episodes.RemoveRange(orphanedEps);
            ArchiveOrphanedProfiles(seriesToDelete, instanceName, "sonarr");
            _db.Series.RemoveRange(seriesToDelete);
        }

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        var episodesAdded = 0;
        var episodesUpdated = 0;
        var episodesDeleted = 0;
        var episodesUnchanged = 0;
        var unverifiedInstalledEpisodes = 0;
        var attempted = 0;
        var failed = 0;
        Exception? lastFailure = null;
        var cursorKey = MaintenancePersistence.Key("", instanceName, "sonarr-file-metadata");
        var server = ArrActivityTracking.ServerKey(cfg);
        var previousCursor = _db.Database.IsSqlite()
            ? MaintenancePersistence.Read<SonarrEpisodeMetadataRecovery.Cursor>(_db, cursorKey) : new();
        var cursor = new SonarrEpisodeMetadataRecovery.Cursor { Server = server };
        if (previousCursor.Server == server)
        {
            cursor.Series = previousCursor.Series;
            cursor.Files = previousCursor.Files.Where(pair => !completeInventory || apiIds.Contains(pair.Key)).ToDictionary();
        }
        var legacyApp = (await client.GetApiInfoAsync(ct)).IsLegacyApp;
        var recovery = new SonarrEpisodeMetadataRecovery(client, cursor, _logger, instanceName, legacyApp);
        // Schedule the next series first after spending the previous cycle's bounded fallback budget.
        foreach (var (sonarrId, seriesEntity) in entityBySonarrId.OrderBy(pair => pair.Key <= previousCursor.Series && previousCursor.Server == server)
            .ThenBy(pair => pair.Key))
        {
            ct.ThrowIfCancellationRequested();
            attempted++;
            List<SonarrEpisode> episodes;
            try { episodes = await client.GetEpisodesAsync(sonarrId, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!ArrSeriesEpisodeFetch.ShouldSkipSeries(ex))
                    throw;
                _logger.LogWarning(ex,
                    "Skipping series {Id} ({Title}) during DB update: {Message}",
                    sonarrId, seriesEntity.Title, ex.Message);
                failed++;
                lastFailure = ex;
                continue;
            }

            // The context also serves later paced searches. Release only this series' own
            // saved entities; retain any state that the caller already tracked.
            var previouslyTracked = _db.ChangeTracker.Entries<EpisodeFilesModel>()
                .Select(entry => entry.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
            var existingEps = await _db.Episodes
                .Where(e => e.SeriesId == seriesEntity.EntryId)
                .ToListAsync(ct);
            void ReleaseSavedEpisodes()
            {
                foreach (var episode in existingEps)
                    if (!previouslyTracked.Contains(episode) && _db.Entry(episode).State == EntityState.Unchanged)
                        _db.Entry(episode).State = EntityState.Detached;
            }

            if (ShouldSkipDestructiveDelete(episodes.Count, existingEps.Count, instanceName, "episodes"))
            {
                completeInventory = false;
                ReleaseSavedEpisodes();
                continue;
            }

            if (episodes.Any(e => e.Id <= 0) || episodes.Select(e => e.Id).Distinct().Count() != episodes.Count)
                throw new IOException($"Invalid or duplicate episode IDs for {instanceName}/{sonarrId}; stored episodes preserved.");
            var previousEpisodes = existingEps.ToDictionary(e => e.ArrId);
            var episodeIds = episodes.Select(e => e.Id).ToHashSet();
            var removedEpisodes = existingEps.Where(e => !episodeIds.Contains(e.ArrId)).ToList();
            _db.Episodes.RemoveRange(removedEpisodes);
            episodesDeleted += removedEpisodes.Count;

            var seriesProfileId = seriesProfileById.GetValueOrDefault(sonarrId);
            profileDict.TryGetValue(seriesProfileId, out var seriesProfile);
            var minCfScore = legacyApp ? null : seriesProfile?.MinCustomFormatScore;
            var files = new Dictionary<int, EpisodeFile>();
            var installedIds = episodes.Where(ep => ep.HasFile && ep.EpisodeFileId > 0).Select(ep => ep.EpisodeFileId).ToHashSet();
            foreach (var ep in episodes.Where(ep => ep.HasFile))
                if (recovery.Verified(ep.EpisodeFile, sonarrId, ep.EpisodeFileId))
                    files.TryAdd(ep.EpisodeFileId, ep.EpisodeFile!);
            if (installedIds.Any(id => !files.ContainsKey(id)))
            {
                // Metadata degradation must not obscure the usable basic inventory or suspend missing searches.
                using var fileObservation = FailureObservation.Begin();
                var allowIsolation = true;
                try
                {
                    var supplemental = await client.GetEpisodeFilesAsync(sonarrId, ct, returnInternalServerError: true);
                    foreach (var file in supplemental)
                        if (installedIds.Contains(file.Id) && recovery.Verified(file, sonarrId, file.Id))
                            files.TryAdd(file.Id, file);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
                {
                    allowIsolation = ex is ArrApiException { StatusCode: System.Net.HttpStatusCode.InternalServerError }
                        or Newtonsoft.Json.JsonException;
                    _logger.LogDebug("Sonarr file metadata bulk read incomplete for {Instance}/{SeriesId}: {Reason}",
                        instanceName, sonarrId, DiagnosticText.Error(ex));
                }
                if (allowIsolation)
                    await recovery.FillAsync(sonarrId, installedIds.Where(id => !files.ContainsKey(id)), files, ct);
            }

            foreach (var ep in episodes)
            {
                var file = ep.HasFile ? files.GetValueOrDefault(ep.EpisodeFileId) : null;
                var previous = previousEpisodes.GetValueOrDefault(ep.Id);
                var metadataUnavailable = ep.HasFile && file == null;
                var sameFileAndProfile = previous != null && ep.EpisodeFileId > 0 && previous.EpisodeFileId == ep.EpisodeFileId
                    && previous.QualityProfileId == seriesProfileId;
                var cfScore = legacyApp ? null : file?.CustomFormatScore;
                var qualityMet = metadataUnavailable ? sameFileAndProfile && previous!.QualityMet
                    : !ep.HasFile || file!.QualityCutoffNotMet == false;
                var customFormatMet = legacyApp || (metadataUnavailable ? sameFileAndProfile && previous!.CustomFormatMet
                    : !ep.HasFile || !(cfScore < minCfScore));
                if (metadataUnavailable)
                {
                    unverifiedInstalledEpisodes++;
                    if (!legacyApp && sameFileAndProfile) cfScore = previous!.CustomFormatScore;
                }
                var isAvailable = CheckEpisodeAvailability(ep.AirDateUtc, ep.Title ?? "Unknown", _logger);
                var reason = metadataUnavailable ? SonarrSearchScope.FileMetadataUnavailable
                    : DetermineReasonWithAvailability(ep.HasFile, qualityMet, customFormatMet, isAvailable, searchConfig);
                var searched = metadataUnavailable || DetermineSearched(ep.HasFile, qualityMet, customFormatMet, searchConfig);
                var unchanged = previous is not null
                    && (previous.HasFile, previous.Monitored == true, previous.QualityProfileId, previous.QualityMet, previous.CustomFormatMet, previous.Reason)
                        == (ep.HasFile, ep.Monitored, (int?)seriesProfileId, qualityMet, customFormatMet, reason);
                var flags = SyncedSearchFlags(searched, unchanged, previous?.Searched ?? false, previous?.Upgrade ?? false);

                var entity = previous ?? new EpisodeFilesModel();
                if (previous == null)
                {
                    _db.Episodes.Add(entity);
                    existingEps.Add(entity);
                }
                entity.ArrInstance = instanceName;
                entity.SeriesId = seriesEntity.EntryId;
                entity.SeriesTitle = seriesEntity.Title;
                entity.Title = ep.Title;
                entity.EpisodeNumber = ep.EpisodeNumber;
                entity.SeasonNumber = ep.SeasonNumber;
                entity.EpisodeFileId = ep.EpisodeFileId > 0 ? ep.EpisodeFileId : null;
                entity.AirDateUtc = ep.AirDateUtc;
                entity.Monitored = ep.Monitored;
                entity.AbsoluteEpisodeNumber = ep.AbsoluteEpisodeNumber;
                entity.SceneAbsoluteEpisodeNumber = ep.SceneAbsoluteEpisodeNumber;
                entity.ArrId = ep.Id;
                entity.ArrSeriesId = sonarrId;
                entity.HasFile = ep.HasFile;
                entity.CustomFormatScore = cfScore;
                entity.CustomFormatNames = legacyApp ? null : GetCustomFormatNames([file?.CustomFormats])
                    ?? (metadataUnavailable && sameFileAndProfile ? previous!.CustomFormatNames : null);
                entity.QualityMet = qualityMet;
                entity.MinCustomFormatScore = minCfScore;
                entity.CustomFormatMet = customFormatMet;
                entity.Reason = reason;
                entity.QualityProfileId = seriesProfileId;
                entity.QualityProfileName = seriesProfile?.Name;
                entity.Searched = flags.Searched;
                entity.Upgrade = flags.Upgrade;
                if (previous == null) episodesAdded++;
                else if (_db.Entry(entity).State == EntityState.Modified) episodesUpdated++;
                else episodesUnchanged++;
            }

            await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            ReleaseSavedEpisodes();
        }

        ArrClientResponse.RaiseIfAllEpisodeFetchesFailed(attempted, failed, lastFailure);
        if (_config.IsOperationCurrent())
        {
            completeInventory &= failed == 0;
            if (_db.Database.IsSqlite())
            {
                if (unverifiedInstalledEpisodes == 0 && completeInventory)
                {
                    if (previousCursor.Server.Length > 0)
                        await MaintenancePersistence.DeleteAsync(_db, cursorKey, ct);
                }
                else if (cursor.Series > 0 && (cursor.Server != previousCursor.Server || cursor.Series != previousCursor.Series
                    || cursor.Files.Count != previousCursor.Files.Count
                    || cursor.Files.Any(pair => previousCursor.Files.GetValueOrDefault(pair.Key) != pair.Value)))
                    MaintenancePersistence.Write(_db, cursorKey, cursor);
            }
            if (_issues != null)
            {
                var unsupportedFormats = new OperationalIssueReport("arr.sonarr.custom-formats-unsupported", "system",
                    "Sonarr v3 does not support custom formats",
                    "This Sonarr version cannot supply custom-format evidence for searches or minimum-score enforcement.",
                    "Disable the custom-format settings for this instance or upgrade Sonarr. Quality and missing searches remain available.",
                    ArrInstance: instanceName, Severity: "warning");
                if (legacyApp && (searchConfig.CustomFormatUnmetSearch || searchConfig.ForceMinimumCustomFormat))
                    await _issues.ReportAsync(unsupportedFormats, ct);
                else
                    await _issues.ResolveVerifiedAsync(unsupportedFormats, metadataCheckStarted,
                        "The Sonarr version and current configuration do not require unavailable custom-format support.", ct);

                var issue = new OperationalIssueReport("arr.sync.episode-file-metadata", "system", "Sonarr installed-file information unavailable",
                    "Basic episode inventory is available; upgrades for episodes with unverified installed-file information are held.",
                    "Check Sonarr's episode-file API/database errors. Torrentarr will recheck automatically.", ArrInstance: instanceName, Severity: "warning");
                if (unverifiedInstalledEpisodes > 0)
                    await _issues.ReportAsync(issue.WithEvidence(
                        $"Installed episodes still awaiting verified file metadata after bounded recovery: {unverifiedInstalledEpisodes}."), ct);
                else if (completeInventory)
                    await _issues.ResolveVerifiedAsync(issue, metadataCheckStarted, "All current installed episode metadata verified.", ct);
            }
        }

        _logger.LogInformation("[{Instance}] ArrSyncService: Sonarr {Name} synced {SeriesCount} series - Series Added: {SeriesAdded}, Existing checked: {SeriesUpdated}, Removal candidates: {SeriesDeleted}, Episodes Added: {EpisodesAdded}, Updated: {EpisodesUpdated}, Deleted: {EpisodesDeleted}, Unchanged: {EpisodesUnchanged}",
            instanceName, instanceName, seriesList.Count, seriesAdded, seriesUpdated, seriesToDelete.Count, episodesAdded, episodesUpdated, episodesDeleted, episodesUnchanged);
        _logger.LogInformation("[{Instance}] Finished updating database for Sonarr instance {Name}", instanceName, instanceName);
        return (mappingValid ? inventory.Profiles : null, completeInventory && failed == 0 && _config.IsOperationCurrent());
    }

    private async Task<QueueScanItem[]> SyncSonarrQueueAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new SonarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);

        var queueResponse = await client.GetAllQueueAsync(ct: ct);
        var queueItems = queueResponse;

        var dbQueue = await _db.EpisodeQueue
            .Where(q => q.ArrInstance == instanceName)
            .ToDictionaryAsync(q => q.QueueId ?? 0, ct);

        var apiQueueIds = new HashSet<int>();

        foreach (var item in queueItems)
        {
            if (item.Id <= 0) continue;
            apiQueueIds.Add(item.Id);

            if (dbQueue.TryGetValue(item.Id, out var existing))
            {
                UpdateEpisodeQueueFromApi(existing, item);

            }
            else
            {
                var newQueue = new EpisodeQueueModel
                {
                    ArrInstance = instanceName,
                    QueueId = item.Id
                };
                UpdateEpisodeQueueFromApi(newQueue, item);
                _db.EpisodeQueue.Add(newQueue);
            }
        }

        var toDelete = dbQueue.Values.Where(q => !apiQueueIds.Contains(q.QueueId ?? 0)).ToList();
        if (toDelete.Count > 0)
            _db.EpisodeQueue.RemoveRange(toDelete);

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        _logger.LogInformation("ArrSyncService: Sonarr {Name} synced {Count} queue items", instanceName, queueItems.Count);

        // §1.7: Scan for ArrErrorCodesToBlocklist matches
        return queueItems.Select(i => new QueueScanItem(i.Id, i.DownloadId, i.Status, i.TrackedDownloadStatus, i.TrackedDownloadState, i.StatusMessages)).ToArray();
    }

    // ── Ombi / Overseerr request marking ────────────────────────────────────

    /// <summary>
    /// Fetches eligible requests from Ombi and Seerr (including legacy Overseerr) and marks matching DB entries as IsRequest=true.
    /// Lidarr is not supported by either service.
    /// </summary>
    public Task<bool> MarkRequestsAsync(string instanceName, CancellationToken ct = default) =>
        MarkRequestsAsync(instanceName, null, ct);

    internal async Task<bool> MarkRequestsAsync(string instanceName, HttpClient? requestHttp, CancellationToken ct, bool poll = true)
    {
        using var configuration = _config.BeginOperation();
        using var logScope = _logger.BeginScope(new Dictionary<string, object> { ["ProcessInstance"] = instanceName });
        if (!_config.ArrInstances.TryGetValue(instanceName, out var arr)) return false;
        var isMovie = arr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase);
        if (!isMovie && !arr.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)) return true;

        var (useOmbi, useSeerr) = ConfiguredRequestProviders(arr);
        if (!arr.Search.SearchMissing || !useOmbi && !useSeerr)
        {
            await ClearRequestFlagsAsync(instanceName, arr, ct);
            return _config.IsOperationCurrent();
        }

        var ombi = arr.Search.Ombi!;
        var seerr = arr.Search.Overseerr!;
        var ombiId = useOmbi ? RequestProviderEvidence.Identity(arr, "ombi", ombi.OmbiURI, ombi.OmbiAPIKey,
            ombi.ApprovedOnly, ombi.SkipTLSVerify) : null;
        var seerrId = useSeerr ? RequestProviderEvidence.Identity(arr, "seerr", seerr.OverseerrURI, seerr.OverseerrAPIKey,
            seerr.ApprovedOnly, seerr.SkipTLSVerify, seerr.Is4K) : null;

        async Task<RequestProviderEvidence.Source?> PollAsync(string provider, string? identity,
            Func<Task<HashSet<RequestProviderEvidence.Item>>> read)
        {
            if (!poll || identity == null) return null;
            try
            {
                var items = await read();
                if (items.Count > 100_000) throw new InvalidDataException("Request snapshot exceeds the supported size.");
                return new(identity, items);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Unable to verify {Provider} requests for {Instance}; keeping matching prior evidence", provider, instanceName);
                return null;
            }
        }

        var ombiNow = await PollAsync("Ombi", ombiId, () => FetchOmbiRequestsAsync(ombi, isMovie,
            requestHttp ?? (ombi.SkipTLSVerify ? _skipTlsHttpClient : _sharedHttpClient), ct));
        var seerrNow = await PollAsync("Seerr", seerrId, async () =>
        {
            var fetched = await new OverseerrRequestFetcher(_logger, requestHttp, _db).FetchAsync(seerr, isMovie ? "movie" : "tv", ct);
            return isMovie
                ? fetched.TmdbIds.Select(id => new RequestProviderEvidence.Item(id)).ToHashSet()
                : fetched.TvSeasons.Select(key => new RequestProviderEvidence.Item(key.TvdbId, key.Season)).ToHashSet();
        });

        ct.ThrowIfCancellationRequested();
        if (!_config.IsOperationCurrent()) return false;
        var row = await _db.MaintenanceState.FindAsync([RequestProviderEvidence.Key(instanceName)], ct);
        RequestProviderEvidence? previous = null;
        if (row != null)
        {
            try
            {
                previous = Newtonsoft.Json.JsonConvert.DeserializeObject<RequestProviderEvidence>(row.Data);
                if (previous is { Policy: null } || previous?.Ombi is { Items: null } || previous?.Seerr is { Items: null })
                    previous = null;
            }
            catch (Newtonsoft.Json.JsonException)
            {
                _logger.LogWarning("Saved request evidence is unreadable for {Instance}; treating previous flags as unqualified", instanceName);
            }
        }
        var policy = RequestProviderEvidence.PolicyKey(ombiId, seerrId);
        // An unchanged policy needs no write; a missing legacy snapshot is handled
        // by the first real poll. Do not fetch any provider just to invalidate it.
        if (!poll && (row == null || previous?.Policy == policy)) return false;
        var ombiVerified = ombiNow ?? (previous?.Ombi?.Identity == ombiId ? previous?.Ombi : null);
        var seerrVerified = seerrNow ?? (previous?.Seerr?.Identity == seerrId ? previous?.Seerr : null);
        // Old aggregate flags cannot be split. Hold them during an incomplete first
        // poll only while the observed policy stays unchanged; never attribute them.
        var legacyPending = (poll && previous == null || previous?.LegacyPending == true && previous.Policy == policy)
            && (useOmbi && ombiVerified == null || useSeerr && seerrVerified == null);
        var evidence = new RequestProviderEvidence(policy, legacyPending, ombiVerified, seerrVerified);
        var data = Newtonsoft.Json.JsonConvert.SerializeObject(evidence);
        if (row == null) _db.MaintenanceState.Add(new() { Key = RequestProviderEvidence.Key(instanceName), Data = data });
        else if (row.Data != data) row.Data = data;
        if (!legacyPending)
        {
            var items = ombiVerified?.Items.ToHashSet() ?? [];
            if (seerrVerified != null) items.UnionWith(seerrVerified.Items);
            await ProjectRequestFlagsAsync(instanceName, arr, items, ct);
        }
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        return poll && (!useOmbi || ombiNow != null) && (!useSeerr || seerrNow != null) && _config.IsOperationCurrent();
    }

    private static async Task<HashSet<RequestProviderEvidence.Item>> FetchOmbiRequestsAsync(OmbiConfig ombi,
        bool isMovie, HttpClient ombiHttp, CancellationToken ct)
    {
        var items = new HashSet<RequestProviderEvidence.Item>();
        var endpoint = isMovie ? "/api/v1/Request/movie" : "/api/v1/Request/tv";
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{ombi.OmbiURI.TrimEnd('/')}{endpoint}");
        req.Headers.Add("ApiKey", ombi.OmbiAPIKey);
        using var resp = await ombiHttp.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var requests = JArray.Parse(await resp.Content.ReadAsStringAsync(ct));
        foreach (var entry in requests)
        {
            if (entry is not JObject request)
                throw new Newtonsoft.Json.JsonException("Ombi response contains an invalid request.");
            var id = isMovie ? request["theMovieDbId"]?.ToObject<int?>() ?? 0 : OmbiIndex(request, "tvDbId");
            if (id <= 0) continue;
            if (isMovie)
            {
                if (IsEligibleOmbiRequest(request, ombi.ApprovedOnly))
                    items.Add(new(id));
                continue;
            }

            foreach (var child in OmbiItems(request, "childRequests").Where(child => IsEligibleOmbiRequest(child, ombi.ApprovedOnly)))
                foreach (var season in OmbiItems(child, "seasonRequests"))
                {
                    var seasonNumber = OmbiIndex(season, "seasonNumber");
                    foreach (var episode in OmbiItems(season, "episodes"))
                    {
                        var episodeNumber = OmbiIndex(episode, "episodeNumber");
                        // Ombi stores selected episodes even before the approval path sets their requested bit.
                        if (episode["available"]?.ToObject<bool?>() != true)
                            items.Add(new(id, seasonNumber, episodeNumber));
                    }
                }
        }
        return items;
    }

    private static (bool Ombi, bool Seerr) ConfiguredRequestProviders(ArrInstanceConfig config)
    {
        static bool Configured(string? value) => !string.IsNullOrWhiteSpace(value) && value != "CHANGE_ME";
        var ombi = config.Search.Ombi;
        var seerr = config.Search.Overseerr;
        return (ombi?.SearchOmbiRequests == true && Configured(ombi.OmbiURI) && Configured(ombi.OmbiAPIKey),
            seerr?.SearchOverseerrRequests == true && Configured(seerr.OverseerrURI) && Configured(seerr.OverseerrAPIKey));
    }

    private async Task ClearRequestFlagsAsync(string instance, ArrInstanceConfig config, CancellationToken ct)
    {
        if (!config.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
            && !config.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase)) return;
        var snapshot = await _db.MaintenanceState.FindAsync([RequestProviderEvidence.Key(instance)], ct);
        if (snapshot != null) _db.MaintenanceState.Remove(snapshot);
        await ProjectRequestFlagsAsync(instance, config, [], ct);
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
    }

    private async Task ProjectRequestFlagsAsync(string instance, ArrInstanceConfig config,
        HashSet<RequestProviderEvidence.Item> items, CancellationToken ct)
    {
        // The provider receipt and all changed flags still commit together in the caller's
        // SaveChanges. Do not retain the unchanged catalogue in its tracking context.
        var changes = new List<int>();
        if (config.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase))
        {
            var updates = new List<(MoviesFilesModel Item, bool Requested)>();
            var tracked = _db.ChangeTracker.Entries<MoviesFilesModel>().Where(entry => entry.State != EntityState.Added)
                .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
            await foreach (var row in _db.Movies.AsNoTracking().Where(item => item.ArrInstance == instance
                && (items.Count != 0 || item.IsRequest)).Select(item => new { item.EntryId, item.TmdbId, item.IsRequest })
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                if (tracked.TryGetValue(row.EntryId, out var item))
                {
                    var requested = items.Contains(new(item.TmdbId));
                    if (item.IsRequest != requested) updates.Add((item, requested));
                }
                else if (row.IsRequest != items.Contains(new(row.TmdbId))) changes.Add(row.EntryId);
            }
            foreach (var batch in changes.Chunk(256))
                foreach (var item in await _db.Movies.Where(item => item.ArrInstance == instance && batch.Contains(item.EntryId)).ToListAsync(ct))
                    updates.Add((item, items.Contains(new(item.TmdbId))));
            ct.ThrowIfCancellationRequested();
            foreach (var (item, requested) in updates) item.IsRequest = requested;
        }
        else
        {
            var series = new Dictionary<int, int>();
            if (items.Count != 0)
            {
                var trackedSeries = _db.ChangeTracker.Entries<SeriesFilesModel>().Where(entry => entry.State != EntityState.Added)
                    .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
                await foreach (var row in _db.Series.AsNoTracking().Where(item => item.ArrInstance == instance)
                    .Select(item => new { item.EntryId, item.TvdbId }).AsAsyncEnumerable().WithCancellation(ct))
                    series.Add(row.EntryId, trackedSeries.TryGetValue(row.EntryId, out var item) ? item.TvdbId : row.TvdbId);
            }
            bool Requested(int seriesId, int season, int episode) => series.TryGetValue(seriesId, out var id)
                && (items.Contains(new(id, season)) || items.Contains(new(id, season, episode)));
            var updates = new List<(EpisodeFilesModel Item, bool Requested)>();
            var tracked = _db.ChangeTracker.Entries<EpisodeFilesModel>().Where(entry => entry.State != EntityState.Added)
                .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
            await foreach (var row in _db.Episodes.AsNoTracking().Where(item => item.ArrInstance == instance
                && (items.Count != 0 || item.IsRequest)).Select(item => new { item.EntryId, item.SeriesId, item.SeasonNumber, item.EpisodeNumber, item.IsRequest })
                .AsAsyncEnumerable().WithCancellation(ct))
            {
                if (tracked.TryGetValue(row.EntryId, out var item))
                {
                    var requested = Requested(item.SeriesId, item.SeasonNumber, item.EpisodeNumber);
                    if (item.IsRequest != requested) updates.Add((item, requested));
                }
                else if (row.IsRequest != Requested(row.SeriesId, row.SeasonNumber, row.EpisodeNumber)) changes.Add(row.EntryId);
            }
            foreach (var batch in changes.Chunk(256))
                foreach (var item in await _db.Episodes.Where(item => item.ArrInstance == instance && batch.Contains(item.EntryId)).ToListAsync(ct))
                    updates.Add((item, Requested(item.SeriesId, item.SeasonNumber, item.EpisodeNumber)));
            ct.ThrowIfCancellationRequested();
            foreach (var (item, requested) in updates) item.IsRequest = requested;
        }
    }

    private static IEnumerable<JObject> OmbiItems(JObject parent, string name) =>
        parent[name] is JArray items && items.All(item => item is JObject)
            ? items.Cast<JObject>()
            : throw new Newtonsoft.Json.JsonException($"Ombi response has missing or invalid {name}.");

    private static int OmbiIndex(JObject parent, string name) =>
        parent[name] is { Type: JTokenType.Integer } index && index.Value<int>() is >= 0 and var value
            ? value
            : throw new Newtonsoft.Json.JsonException($"Ombi response has missing or invalid {name}.");

    private static bool IsEligibleOmbiRequest(JObject request, bool approvedOnly) =>
        request["denied"]?.ToObject<bool?>() != true
        && request["available"]?.ToObject<bool?>() != true
        && (!approvedOnly || request["approved"]?.ToObject<bool?>() == true);

    // ── Lidarr ──────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<QualityProfile>?> SyncLidarrAsync(string instanceName, ArrInstanceConfig cfg, SearchCatalogState catalog, CancellationToken ct)
    {
        using var client = new LidarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var searchConfig = cfg.Search;

        _logger.LogInformation("Started updating database for {Instance}", instanceName);

        // Fetch artists
        var artists = await client.GetArtistsAsync(ct);
        var metadataObservedAt = DateTime.UtcNow;
        var albums = await client.GetAlbumsAsync(ct: ct);
        var knownArtistIds = artists.Select(row => row.Id).ToHashSet();
        if (albums.Any(row => !knownArtistIds.Contains(row.ArtistId)))
            throw new IOException("Arr albums reference an unverified parent; preserving stored catalog.");

        var profileObservedAt = DateTime.UtcNow;
        var inventory = await client.ReadQualityProfileInventoryAsync(ct);
        var profileDict = inventory.RequireVerified().ToDictionary(p => p.Id);
        var mappingValid = await ObserveProfileMappingsAsync(instanceName, cfg, inventory, profileObservedAt, ct);

        var artistProfileById = artists.ToDictionary(a => a.Id, a => a.QualityProfileId);

        var dbArtistsList = await _db.Artists
            .Where(a => a.ArrInstance == instanceName)
            .ToListAsync(ct);
        if (dbArtistsList.Any(a => a.ArrId <= 0 && a.OriginalProfileId.HasValue))
            MigrateCatalogOwnerIds(dbArtistsList, cfg, artists.Select(a => (a.Id, a.ForeignArtistId)));
        var dbArtists = new Dictionary<int, ArtistFilesModel>();
        foreach (var existing in dbArtistsList)
        {
            if (existing.ArrId > 0)
                dbArtists.TryAdd(existing.ArrId, existing);
        }

        var apiArtistIds = new HashSet<int>();
        var artistsAdded = 0;
        var artistsUpdated = 0;

        foreach (var artist in artists)
        {
            ct.ThrowIfCancellationRequested();
            apiArtistIds.Add(artist.Id);
            if (dbArtists.TryGetValue(artist.Id, out var existing))
            {
                existing.Title = artist.ArtistName;
                existing.Monitored = artist.Monitored;
                existing.QualityProfileId = artist.QualityProfileId;
                existing.QualityProfileName = profileDict.GetValueOrDefault(artist.QualityProfileId)?.Name;
                existing.ArrId = artist.Id;

                artistsUpdated++;
                dbArtists[artist.Id] = existing;

            }
            else
            {
                _db.Artists.Add(new ArtistFilesModel
                {
                    ArrInstance = instanceName,
                    Title = artist.ArtistName,
                    Monitored = artist.Monitored,
                    QualityProfileId = artist.QualityProfileId,
                    QualityProfileName = profileDict.GetValueOrDefault(artist.QualityProfileId)?.Name,
                    ArrId = artist.Id
                });
                artistsAdded++;
            }
        }
        var artistsToDelete = dbArtistsList
            .Where(a => !apiArtistIds.Contains(a.ArrId))
            .ToList();
        if (artistsToDelete.Count > 0 && !ShouldSkipDestructiveDelete(artists.Count, dbArtistsList.Count, instanceName, "artists"))
        {
            ArchiveOrphanedProfiles(artistsToDelete, instanceName, "lidarr");
            _db.Artists.RemoveRange(artistsToDelete);
        }

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        var revision = _config.GetComponentRevision(instanceName);
        var receipts = _lidarrTransitions?.TakeForCatalog(_db, instanceName, revision, _logger);
        var observedProfiles = new Dictionary<int, (int Profile, bool Inherited)>();
        var trustedAlbumIdentities = albums.All(a => a.Id > 0 && !string.IsNullOrWhiteSpace(a.ForeignAlbumId))
            && albums.Select(a => a.Id).Distinct().Count() == albums.Count
            && albums.Select(a => a.ForeignAlbumId).Distinct(StringComparer.Ordinal).Count() == albums.Count;

        // Build artist name lookup from what we fetched
        var artistNameById = artists.ToDictionary(a => a.Id, a => a.ArtistName);

        // Upsert albums keyed by ForeignAlbumId
        var dbAlbums = await _db.Albums
            .Where(a => a.ArrInstance == instanceName)
            .ToDictionaryAsync(a => a.ForeignAlbumId, ct);
        var previousAlbums = dbAlbums.ToDictionary(pair => pair.Key, pair =>
            (Eligibility: (pair.Value.HasFile, pair.Value.Monitored, pair.Value.QualityProfileId, pair.Value.QualityMet, pair.Value.CustomFormatMet, pair.Value.Reason), pair.Value.Searched, pair.Value.Upgrade, pair.Value.ArrId, pair.Value.ArtistId));

        void MarkAlbumHeld(AlbumFilesModel album)
        {
            var sameAlbum = previousAlbums.TryGetValue(album.ForeignAlbumId, out var previous)
                && previous.ArrId == album.ArrId && previous.ArtistId == album.ArtistId;
            var profileId = observedProfiles.TryGetValue(album.ArrId, out var observation) ? observation.Profile : album.QualityProfileId;
            var sameProfile = sameAlbum && previous.Eligibility.QualityProfileId == profileId;
            album.HasFile = sameAlbum && previous.Eligibility.HasFile;
            album.QualityMet = sameProfile && previous.Eligibility.QualityMet;
            album.CustomFormatMet = sameProfile && previous.Eligibility.CustomFormatMet;
            album.Reason = SonarrSearchScope.FileMetadataUnavailable;
            album.Searched = true;
            album.Upgrade = false;
            album.CustomFormatScore = null;
            album.CustomFormatNames = null;
        }

        // A guarded empty album catalog cannot authorize any changes to its retained tracks.
        var suspectAlbumCatalog = ShouldSkipDestructiveDelete(albums.Count, dbAlbums.Count, instanceName, "albums");
        if (suspectAlbumCatalog)
        {
            foreach (var album in dbAlbums.Values)
                MarkAlbumHeld(album);
            await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            await ObserveInstalledFileInventoryAsync(instanceName, dbAlbums.Count, complete: false, metadataObservedAt, ct, MetadataIssueScope(catalog, []));
            return null;
        }

        var apiForeignIds = new HashSet<string>();
        // Track Lidarr album ID → EF entity for track sync
        var albumEntityByLidarrId = new Dictionary<int, AlbumFilesModel>();
        var albumStats = new Dictionary<int, AlbumStatistics?>();
        var albumsAdded = 0;
        var albumsUpdated = 0;

        foreach (var album in albums)
        {
            ct.ThrowIfCancellationRequested();
            apiForeignIds.Add(album.ForeignAlbumId);
            albumStats[album.Id] = album.Statistics;
            artistNameById.TryGetValue(album.ArtistId, out var artistName);
            var albumProfileId = album.QualityProfileId
                ?? (artistProfileById.TryGetValue(album.ArtistId, out var ap) ? ap : 0);

            observedProfiles[album.Id] = (albumProfileId, album.QualityProfileId == null && album.Artist?.Id == album.ArtistId
                && album.Artist.QualityProfileId == albumProfileId);
            if (dbAlbums.TryGetValue(album.ForeignAlbumId, out var existing))
            {
                existing.Title = album.Title;
                existing.Monitored = album.Monitored;
                existing.ReleaseDate = album.ReleaseDate;
                var identityChanged = existing.ArrId != album.Id || existing.ArtistId != album.ArtistId;
                existing.ArtistId = album.ArtistId;
                existing.ArrArtistId = album.ArtistId;
                existing.ArtistTitle = artistName;
                existing.ArrId = album.Id;
                if (identityChanged)
                    MarkAlbumHeld(existing);

                albumEntityByLidarrId[album.Id] = existing;
                albumsUpdated++;
            }
            else
            {
                var newAlbum = new AlbumFilesModel
                {
                    ArrInstance = instanceName,
                    Title = album.Title,
                    ForeignAlbumId = album.ForeignAlbumId,
                    Monitored = album.Monitored,
                    ReleaseDate = album.ReleaseDate,
                    ArtistId = album.ArtistId,
                    ArrArtistId = album.ArtistId,
                    ArtistTitle = artistName,
                    QualityProfileId = albumProfileId,
                    QualityProfileName = profileDict.GetValueOrDefault(albumProfileId)?.Name,
                    ArrId = album.Id
                };
                _db.Albums.Add(newAlbum);
                albumEntityByLidarrId[album.Id] = newAlbum;
                albumsAdded++;
            }
        }

        // All native album fields needed below now live in the entities, statistics or profile observations.
        albums.Clear();
        var albumsToDelete = dbAlbums.Values
            .Where(a => !apiForeignIds.Contains(a.ForeignAlbumId))
            .ToList();
        if (albumsToDelete.Count > 0)
        {
            var deleteIds = albumsToDelete.Select(a => a.EntryId).ToList();
            var orphanedTracks = await _db.Tracks
                .Where(t => t.ArrInstance == instanceName && deleteIds.Contains(t.AlbumId))
                .ToListAsync(ct);
            _db.Tracks.RemoveRange(orphanedTracks);
            _db.Albums.RemoveRange(albumsToDelete);
        }

        // Save so EF Core assigns EntryId to new album rows
        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        var unverifiedInstalledAlbums = 0;
        var fileIdentityHolds = 0;
        var fileLinkHolds = 0;
        var filePolicyHolds = 0;
        var fileReadHolds = 0;
        var carriedHolds = 0;
        var groupedTrackHolds = 0;
        var albumFileIds = new Dictionary<int, int[]>();
        var artistFiles = new Dictionary<int, ILookup<int, TrackFile>?>();
        using var stage = new LidarrTrackStage();
        var artistTracks = new Dictionary<int, bool>(); // one verified or failed early read per artist
        // Catalog order can interleave artists. Release metadata caches only after their actual final album.
        var lastAlbumByArtist = new Dictionary<int, int>();
        foreach (var (albumId, album) in albumEntityByLidarrId) lastAlbumByArtist[album.ArtistId] = albumId;
        async Task EnsureArtistTracksAsync(int artistId)
        {
            if (!artistTracks.TryGetValue(artistId, out var verified))
            {
                artistTracks[artistId] = false;
                var tracks = await client.GetTracksAsync(ct: ct, artistId: artistId);
                stage.CacheArtist(artistId, tracks, ct);
                artistTracks[artistId] = verified = true;
            }
            if (!verified) throw new IOException("Lidarr track inventory was unavailable for this artist.");
        }
        // Compute search metadata for each album using bulk track files (one API call per album)
        foreach (var (lidarrAlbumId, albumEntity) in albumEntityByLidarrId)
        {
            artistProfileById.TryGetValue(albumEntity.ArtistId, out var artistProfileId);
            profileDict.TryGetValue(observedProfiles[lidarrAlbumId].Profile, out var profile);
            var minCfScore = profile?.MinCustomFormatScore;
            albumEntity.MinCustomFormatScore = minCfScore;
            albumEntity.CustomFormatNames = null;

            var stats = albumStats[lidarrAlbumId];
            var installedFilesUnverified = false;
            var hasAllTracks = stats?.PercentOfTracks == 100;

            if (stats?.TrackFileCount != 0)
            {
                using var fileObservation = FailureObservation.Begin();
                try
                {
                    List<TrackFile>? trackFiles;
                    if (stats?.TrackFileCount == null)
                    {
                        if (!artistFiles.TryGetValue(albumEntity.ArtistId, out var files))
                        {
                            artistFiles[albumEntity.ArtistId] = null;
                            if (albumEntity.ArtistId <= 0) throw new IOException("Missing Lidarr artist identity.");
                            var artistInventory = await client.ReadTrackFilesByArtistAsync(albumEntity.ArtistId, ct);
                            if (artistInventory.Any(file => file == null || file.Id <= 0 || file.AlbumId <= 0
                                || file.ArtistId > 0 && file.ArtistId != albumEntity.ArtistId)
                                || artistInventory.Select(file => file.Id).Distinct().Count() != artistInventory.Count)
                                throw new IOException("Lidarr returned files outside the verified artist inventory.");
                            artistFiles[albumEntity.ArtistId] = files = artistInventory.ToLookup(file => file.AlbumId);
                        }
                        trackFiles = files?[lidarrAlbumId].ToList();
                    }
                    else trackFiles = await client.GetTrackFilesByAlbumAsync(lidarrAlbumId, ct);

                    installedFilesUnverified = trackFiles == null
                        || trackFiles.Any(file => file == null || file.Id <= 0
                            || file.AlbumId > 0 && file.AlbumId != lidarrAlbumId
                            || file.ArtistId > 0 && file.ArtistId != albumEntity.ArtistId)
                        || trackFiles.Select(file => file.Id).Distinct().Count() != trackFiles.Count
                        || stats?.TrackFileCount is < 0 || trackFiles.Count == 0 && stats?.TrackFileCount > 0;
                    if (installedFilesUnverified) fileIdentityHolds++;
                    var advertisedFileCount = stats?.TrackFileCount;
                    if (!installedFilesUnverified && (advertisedFileCount is > 0 && trackFiles!.Count != advertisedFileCount
                        || advertisedFileCount == null))
                    {
                        // Lidarr counts tracks with an attached file, not distinct files (e.g. one multi-track image).
                        await EnsureArtistTracksAsync(albumEntity.ArtistId);
                        // Without statistics, the native linked track IDs also prove the completeness of a nonempty file list.
                        installedFilesUnverified = !ArrCatalogInventory.LidarrFileLinksMatch(advertisedFileCount,
                            stage.CachedAlbumLinks(albumEntity.ArtistId, lidarrAlbumId, ct), trackFiles!.Select(file => file.Id));
                        if (installedFilesUnverified) fileLinkHolds++;
                    }
                    if (!installedFilesUnverified)
                        albumFileIds[lidarrAlbumId] = trackFiles!.Select(file => file.Id).ToArray();
                    if (!installedFilesUnverified && trackFiles!.Count > 0)
                    {
                        albumEntity.HasFile = true;
                        albumEntity.CustomFormatNames = GetCustomFormatNames(trackFiles.Select(file => file.CustomFormats));
                        albumEntity.CustomFormatScore = trackFiles.All(file => file.CustomFormatScore.HasValue)
                            ? (int)(trackFiles.Sum(file => (long)file.CustomFormatScore!.Value) / trackFiles.Count) : null;
                        var qualityMet = CalculateLidarrQualityMet(hasAllTracks, trackFiles);
                        installedFilesUnverified = stats?.PercentOfTracks is null or < 0 or > 100
                            || qualityMet == null || searchConfig.CustomFormatUnmetSearch && (!albumEntity.CustomFormatScore.HasValue || !minCfScore.HasValue);
                        if (installedFilesUnverified) filePolicyHolds++;
                        if (stats?.PercentOfTracks is >= 0 and <= 100 && qualityMet.HasValue)
                            albumEntity.QualityMet = qualityMet.Value;
                        albumEntity.CustomFormatMet = !searchConfig.CustomFormatUnmetSearch && !minCfScore.HasValue
                            || albumEntity.CustomFormatScore.HasValue && minCfScore.HasValue && albumEntity.CustomFormatScore >= minCfScore;
                    }
                    else if (!installedFilesUnverified) albumEntity.HasFile = false;
                    else albumEntity.CustomFormatScore = null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "ArrSyncService: failed to get track files for album {Id}", lidarrAlbumId);
                    if (!installedFilesUnverified) fileReadHolds++;
                    albumEntity.CustomFormatScore = null;
                    installedFilesUnverified = true;
                }
            }

            if (stats?.TrackFileCount == 0)
            {
                albumEntity.HasFile = false;
                albumFileIds[lidarrAlbumId] = [];
            }

            if (!installedFilesUnverified && !albumEntity.HasFile)
            {
                albumEntity.CustomFormatScore = null;
                albumEntity.QualityMet = hasAllTracks;
                albumEntity.CustomFormatMet = true;
            }

            var previouslyObserved = previousAlbums.TryGetValue(albumEntity.ForeignAlbumId, out var previous);
            // Do not lift an existing metadata hold until the full track inventory has committed
            // and the same exact album/file/link evidence used by periodic recovery is verified.
            if (previouslyObserved && previous.Eligibility.Reason == SonarrSearchScope.FileMetadataUnavailable)
            {
                if (!installedFilesUnverified) carriedHolds++;
                installedFilesUnverified = true;
            }
            var isAvailable = CheckAlbumAvailability(albumEntity.ReleaseDate, albumEntity.Title ?? "Unknown", _logger);
            if (installedFilesUnverified)
            {
                MarkAlbumHeld(albumEntity);
                unverifiedInstalledAlbums++;
            }
            else
                albumEntity.Reason = DetermineReasonWithAvailability(albumEntity.HasFile, albumEntity.QualityMet, albumEntity.CustomFormatMet, isAvailable, searchConfig);
            var observation = observedProfiles[lidarrAlbumId];
            var acknowledged = trustedAlbumIdentities && observation.Inherited
                && receipts?.GetValueOrDefault(albumEntity.ArtistId) is { } receipt
                && receipt.To == artistProfileId && receipt.To == observation.Profile
                && profileDict.ContainsKey(observation.Profile)
                && receipt.Children.Contains((lidarrAlbumId, albumEntity.ForeignAlbumId))
                && _config.GetLatestComponentRevision(instanceName) == revision;
            var unchanged = previouslyObserved
                && (previous.Eligibility.QualityProfileId == observation.Profile
                    || (acknowledged && previous.ArrId == lidarrAlbumId && previous.ArtistId == albumEntity.ArtistId
                        && previous.Eligibility.QualityProfileId == receipts![albumEntity.ArtistId].From))
                && (previous.Eligibility.HasFile, previous.Eligibility.Monitored, previous.Eligibility.QualityMet,
                    previous.Eligibility.CustomFormatMet, previous.Eligibility.Reason)
                == (albumEntity.HasFile, albumEntity.Monitored, albumEntity.QualityMet, albumEntity.CustomFormatMet, albumEntity.Reason);
            // Commit the observed profile together with search flags, not in the earlier insert save.
            albumEntity.QualityProfileId = observation.Profile;
            albumEntity.QualityProfileName = profileDict.GetValueOrDefault(observation.Profile)?.Name;
            if (!installedFilesUnverified)
                (albumEntity.Searched, albumEntity.Upgrade) = SyncedSearchFlags(
                    DetermineSearched(albumEntity.HasFile, albumEntity.QualityMet, albumEntity.CustomFormatMet, searchConfig),
                    unchanged, previous.Searched, previous.Upgrade);
            if (lastAlbumByArtist[albumEntity.ArtistId] == lidarrAlbumId)
            {
                artistFiles.Remove(albumEntity.ArtistId);
                lastAlbumByArtist.Remove(albumEntity.ArtistId);
            }
        }

        var heldForRecheck = albumEntityByLidarrId.Values.Where(album => album.Reason == SonarrSearchScope.FileMetadataUnavailable).ToList();
        // Track evidence cached during an earlier album mismatch may now be stale (or failed).
        // Refresh each affected artist once before committing the full track catalog.
        foreach (var artistId in heldForRecheck.Select(album => album.ArtistId).Distinct())
        {
            artistTracks.Remove(artistId);
            stage.DiscardCachedArtist(artistId);
        }

        void HoldForTrackProof(AlbumFilesModel album)
        {
            if (album.Reason == SonarrSearchScope.FileMetadataUnavailable) return;
            MarkAlbumHeld(album);
            heldForRecheck.Add(album);
            unverifiedInstalledAlbums++;
        }

        var trackInventoryCommitted = false;
        var trackWritesPrepared = false;
        LidarrMetadataRetrySnapshot? immediateRetry = null;
        AlbumFilesModel[] immediateAlbums = [];
        try
        {
            // A mostly unchanged library needs no EF original-value snapshots for every track.
            // Preserve any identity already tracked by this context, as a tracking query would.
            var trackedTracks = _db.ChangeTracker.Entries<TrackFilesModel>()
                .Where(entry => !entry.Property(track => track.EntryId).IsTemporary)
                .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
            await stage.SnapshotExistingAsync(_db.Tracks.AsNoTracking().Where(t => t.ArrInstance == instanceName).AsAsyncEnumerable(),
                trackedTracks, ct);
            var mappableTrackCount = 0;
            var mismatchedTrackArtist = false;
            // Finish and validate every read before changing stored tracks, including legacy rows.
            foreach (var artist in artists)
            {
                IEnumerable<LidarrTrackStage.Row> tracks;
                int trackCount;
                if (artistTracks.TryGetValue(artist.Id, out var verified))
                {
                    if (!verified) throw new IOException("Lidarr track inventory was unavailable for this artist.");
                    var cached = stage.ReadCachedArtist(artist.Id, ct).ToList();
                    trackCount = cached.Count; tracks = cached;
                }
                else
                {
                    var native = await client.GetTracksAsync(ct: ct, artistId: artist.Id);
                    trackCount = native.Count; tracks = native.Select(LidarrTrackStage.Project);
                }
                if (trackCount == 0)
                {
                    var artistAlbumIds = albumEntityByLidarrId.Values.Where(a => a.ArtistId == artist.Id).Select(a => a.EntryId).ToHashSet();
                    if (ShouldSkipDestructiveDelete(trackCount, stage.ExistingForAlbums(artistAlbumIds), instanceName, $"tracks for artist {artist.Id}"))
                        return null;
                }
                if (tracks.Any(t => t.ArtistId > 0 && t.ArtistId != artist.Id))
                    throw new IOException($"Track inventory for artist {artist.Id} contains another artist's tracks.");
                foreach (var track in tracks)
                    if (albumEntityByLidarrId.TryGetValue(track.AlbumId, out var album))
                    {
                        mappableTrackCount++;
                        mismatchedTrackArtist |= album.ArtistId != track.ArtistId;
                    }
                stage.AppendProjected(tracks, trackCount, ct);
                artistTracks.Remove(artist.Id);
                stage.DiscardCachedArtist(artist.Id);
            }
            if (ShouldSkipDestructiveTrackSync(stage.Count, stage.ExistingCount, mappableTrackCount, instanceName)
                || mappableTrackCount != stage.Count || mismatchedTrackArtist)
            {
                _logger.LogWarning("[{Instance}] Track sync withheld: inventory is empty or some tracks lack a matching album/artist; stored tracks preserved", instanceName);
                return null;
            }

            // Validate the final grouped track inventory even when the file count matched
            // the earlier album statistics. Equal counts do not prove equal file identities.
            foreach (var (albumId, fileIds) in albumFileIds)
            {
                var album = albumEntityByLidarrId[albumId];
                if (album.Reason == SonarrSearchScope.FileMetadataUnavailable) continue;
                var tracks = stage.Read(ct, albumId).ToList();
                var stats = albumStats[albumId];
                if (!(fileIds.Length == 0 && stats?.PercentOfTracks is > 0)
                    && tracks.All(track => track.ArtistId == album.ArtistId && track.HasVerifiedFileState)
                    && ArrCatalogInventory.LidarrFileLinksMatch(stats?.TrackFileCount,
                        tracks.Select(track => track.TrackFileId), fileIds)) continue;
                groupedTrackHolds++;
                HoldForTrackProof(album);
            }

            stage.PrepareJoins();
            if (heldForRecheck.Count > 0)
            {
                immediateRetry = await ReadLidarrMetadataRetryAsync(instanceName, cfg, ct);
                immediateAlbums = heldForRecheck.OrderBy(album => album.ArrId <= immediateRetry.Cursor).ThenBy(album => album.ArrId)
                    .Take(LidarrMetadataRetryBatch).ToArray();
            }
            // Only the selected retry cohort requires unchanged tracked snapshots for its CAS.
            var heldAlbumIds = immediateAlbums.Select(album => album.EntryId).ToHashSet();
            static (int AlbumId, string? Number, string? Title, int? Duration, bool HasFile, int? FileId, bool Monitored) TrackValues(TrackFilesModel track)
                => (track.AlbumId, track.TrackNumber, track.Title, track.Duration, track.HasFile, track.TrackFileId, track.Monitored);

            (int AlbumId, string? Number, string? Title, int? Duration, bool HasFile, int? FileId, bool Monitored) NextTrackValues(LidarrTrackStage.Row track, TrackFilesModel entity)
            {
                var album = albumEntityByLidarrId[track.AlbumId];
                var sameAlbum = entity.AlbumId == album.EntryId
                    && previousAlbums.TryGetValue(album.ForeignAlbumId, out var previous)
                    && previous.ArrId == album.ArrId && previous.ArtistId == album.ArtistId;
                var (hasFile, trackFileId) = (entity.HasFile, entity.TrackFileId);
                if (track.HasVerifiedFileState)
                    (hasFile, trackFileId) = (track.HasFile, track.TrackFileId);
                else if (!sameAlbum || trackFileId is < 0
                    || trackFileId.HasValue && hasFile != (trackFileId > 0))
                    (hasFile, trackFileId) = (false, null);
                return (album.EntryId, track.TrackNumber, track.Title, track.Duration / 1000, hasFile, trackFileId, album.Monitored);
            }

            var changedTracks = new Dictionary<int, TrackFilesModel>();
            var removedTracks = new List<TrackFilesModel>();
            // No production changes before the whole staged inventory is validated. Preserve the
            // original persisted tracking order and existing tracked instances for metadata CAS.
            trackWritesPrepared = true;
            foreach (var (snapshot, incoming) in stage.ReadExisting(ct))
            {
                var wasTracked = trackedTracks.TryGetValue(snapshot.EntryId, out var tracked);
                var entity = wasTracked ? tracked! : snapshot;
                if (incoming is { } track && !wasTracked
                    && !heldAlbumIds.Contains(albumEntityByLidarrId[track.AlbumId].EntryId)
                    && TrackValues(entity) == NextTrackValues(track, entity)) continue;
                if (!wasTracked) _db.Entry(entity).State = EntityState.Unchanged;
                if (incoming == null) removedTracks.Add(entity);
                else changedTracks.Add(entity.EntryId, entity);
            }
            _db.Tracks.RemoveRange(removedTracks);
            var tracksAdded = 0;
            var tracksUpdated = 0;
            var tracksUnchanged = 0;
            foreach (var (track, existingEntryId) in stage.ReadIncoming(ct))
            {
                var isNew = !existingEntryId.HasValue;
                TrackFilesModel? entity;
                if (isNew)
                {
                    entity = new TrackFilesModel { ArrInstance = instanceName, ArrId = track.Id };
                    _db.Tracks.Add(entity);
                }
                else if (!changedTracks.TryGetValue(existingEntryId!.Value, out entity))
                {
                    tracksUnchanged++;
                    continue;
                }
                (entity!.AlbumId, entity.TrackNumber, entity.Title, entity.Duration, entity.HasFile, entity.TrackFileId, entity.Monitored) = NextTrackValues(track, entity);
                if (isNew) tracksAdded++;
                else if (_db.Entry(entity).State == EntityState.Modified) tracksUpdated++;
                else tracksUnchanged++;
            }
            await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            trackInventoryCommitted = true;
            _logger.LogInformation("[{Instance}] ArrSyncService: Lidarr {Name} synced - Artists: Added: {ArtistsAdded}, Existing checked: {ArtistsUpdated}, Removal candidates: {ArtistsDeleted} | Albums: Added: {AlbumsAdded}, Existing checked: {AlbumsUpdated}, Removal candidates: {AlbumsDeleted} | Tracks Added: {TracksAdded}, Updated: {TracksUpdated}, Deleted: {TracksDeleted}, Unchanged: {TracksUnchanged}",
                instanceName, instanceName, artistsAdded, artistsUpdated, artistsToDelete.Count, albumsAdded, albumsUpdated, albumsToDelete.Count, tracksAdded, tracksUpdated, removedTracks.Count, tracksUnchanged);
        }
        finally
        {
            if (!trackInventoryCommitted && !ct.IsCancellationRequested)
            {
                if (!trackWritesPrepared)
                {
                    foreach (var albumId in albumFileIds.Keys)
                        HoldForTrackProof(albumEntityByLidarrId[albumId]);
                    await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
                }
                await ObserveInstalledFileInventoryAsync(instanceName, unverifiedInstalledAlbums, complete: false, metadataObservedAt, ct, MetadataIssueScope(catalog, []));
            }
        }

        LidarrMetadataBatchResult? metadataRecovery = null;
        if (immediateRetry != null)
        {
            // A new cursor or catalog generation must not borrow the selected cohort's tracked
            // snapshots. Leave that independent pass to periodic recovery rather than guessing.
            var retry = await ReadLidarrMetadataRetryAsync(instanceName, cfg, ct);
            if (retry == immediateRetry)
            {
                var recovery = await RecoverLidarrFileMetadataBatchAsync(instanceName, cfg, client, immediateAlbums, catalog, ct);
                await AdvanceLidarrMetadataRetryAsync(instanceName, cfg, retry, recovery.Cursor, ct);
                unverifiedInstalledAlbums -= recovery.Recovered;
                metadataRecovery = recovery;
            }
        }
        if (fileIdentityHolds + fileLinkHolds + filePolicyHolds + fileReadHolds + carriedHolds + groupedTrackHolds > 0)
            _logger.LogInformation("Lidarr installed metadata reconciliation: identity={Identity}; link={Link}; policy={Policy}; read={Read}; prior={Prior}; groupedTracks={GroupedTracks}; pending={Pending}",
                fileIdentityHolds, fileLinkHolds, filePolicyHolds, fileReadHolds, carriedHolds, groupedTrackHolds, unverifiedInstalledAlbums);
        if (!trustedAlbumIdentities)
            await ObserveInstalledFileInventoryAsync(instanceName, unverifiedInstalledAlbums, false, metadataObservedAt, ct, MetadataIssueScope(catalog, []));
        else if (metadataRecovery == null && unverifiedInstalledAlbums == 0)
            await ObserveInstalledFileInventoryAsync(instanceName, 0, true, metadataObservedAt, ct, MetadataIssueScope(catalog, []));
        else if (metadataRecovery != null)
            await ObserveLidarrMetadataRecoveryAsync(instanceName, metadataRecovery, unverifiedInstalledAlbums, metadataRecovery.Complete, metadataObservedAt, ct);
        _logger.LogInformation("Finished updating database for Lidarr instance {Name}", instanceName);
        return mappingValid ? inventory.Profiles : null;
    }

    private async Task<QueueScanItem[]> SyncLidarrQueueAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new LidarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);

        var queueResponse = await client.GetAllQueueAsync(ct: ct);
        var queueItems = queueResponse;

        var dbQueue = await _db.AlbumQueue
            .Where(q => q.ArrInstance == instanceName)
            .ToDictionaryAsync(q => q.QueueId ?? 0, ct);

        var apiQueueIds = new HashSet<int>();

        foreach (var item in queueItems)
        {
            if (item.Id <= 0) continue;
            apiQueueIds.Add(item.Id);

            if (dbQueue.TryGetValue(item.Id, out var existing))
            {
                UpdateAlbumQueueFromLidarrApi(existing, item);

            }
            else
            {
                var newQueue = new AlbumQueueModel
                {
                    ArrInstance = instanceName,
                    QueueId = item.Id
                };
                UpdateAlbumQueueFromLidarrApi(newQueue, item);
                _db.AlbumQueue.Add(newQueue);
            }
        }

        var toDelete = dbQueue.Values.Where(q => !apiQueueIds.Contains(q.QueueId ?? 0)).ToList();
        if (toDelete.Count > 0)
            _db.AlbumQueue.RemoveRange(toDelete);

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        _logger.LogInformation("ArrSyncService: Lidarr {Name} synced {Count} queue items", instanceName, queueItems.Count);

        // §1.7: Scan for ArrErrorCodesToBlocklist matches
        return queueItems.Select(i => new QueueScanItem(i.Id, i.DownloadId, i.Status, i.TrackedDownloadStatus, i.TrackedDownloadState, i.StatusMessages)).ToArray();
    }

    // ── Readarr ─────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<QualityProfile>?> SyncReadarrAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new ReadarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var searchConfig = cfg.Search;

        _logger.LogInformation("Started updating database for {Instance}", instanceName);

        var authors = await client.GetAuthorsAsync(ct);
        var metadataObservedAt = DateTime.UtcNow;
        using var stage = new ReadarrCatalogStage();
        await stage.LoadBooksAsync(client, authors.Select(row => row.Id).ToHashSet(), ct);

        var profileObservedAt = DateTime.UtcNow;
        var inventory = await client.ReadQualityProfileInventoryAsync(ct);
        var profileDict = inventory.RequireVerified().ToDictionary(p => p.Id);
        var mappingValid = await ObserveProfileMappingsAsync(instanceName, cfg, inventory, profileObservedAt, ct);

        var authorProfileById = authors.ToDictionary(a => a.Id, a => a.QualityProfileId);

        var dbAuthorsList = await _db.Authors
            .Where(a => a.ArrInstance == instanceName)
            .ToListAsync(ct);
        if (dbAuthorsList.Any(a => a.ArrId <= 0 && a.OriginalProfileId.HasValue))
            MigrateCatalogOwnerIds(dbAuthorsList, cfg, authors.Select(a => (a.Id, a.ForeignAuthorId)));
        var dbAuthors = new Dictionary<int, AuthorFilesModel>();
        foreach (var existingAuthor in dbAuthorsList)
        {
            if (existingAuthor.ArrId > 0)
                dbAuthors.TryAdd(existingAuthor.ArrId, existingAuthor);
        }

        var apiAuthorIds = new HashSet<int>();
        var authorsAdded = 0;
        var authorsUpdated = 0;

        foreach (var author in authors)
        {
            ct.ThrowIfCancellationRequested();
            apiAuthorIds.Add(author.Id);
            if (dbAuthors.TryGetValue(author.Id, out var existing))
            {
                existing.Title = author.AuthorName;
                existing.Monitored = author.Monitored;
                existing.QualityProfileId = author.QualityProfileId;
                existing.QualityProfileName = profileDict.GetValueOrDefault(author.QualityProfileId)?.Name;
                existing.ArrId = author.Id;
                existing.BookCount = author.Statistics?.BookCount ?? existing.BookCount;

                authorsUpdated++;
                dbAuthors[author.Id] = existing;
            }
            else
            {
                _db.Authors.Add(new AuthorFilesModel
                {
                    ArrInstance = instanceName,
                    Title = author.AuthorName,
                    Monitored = author.Monitored,
                    QualityProfileId = author.QualityProfileId,
                    QualityProfileName = profileDict.GetValueOrDefault(author.QualityProfileId)?.Name,
                    ArrId = author.Id,
                    BookCount = author.Statistics?.BookCount ?? 0
                });
                authorsAdded++;
            }
        }

        var authorsToDelete = dbAuthorsList
            .Where(a => !apiAuthorIds.Contains(a.ArrId))
            .ToList();
        if (authorsToDelete.Count > 0 && !ShouldSkipDestructiveDelete(authors.Count, dbAuthorsList.Count, instanceName, "authors"))
        {
            ArchiveOrphanedProfiles(authorsToDelete, instanceName, "readarr");
            _db.Authors.RemoveRange(authorsToDelete);
        }

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        var authorNameById = authors.ToDictionary(a => a.Id, a => a.AuthorName);
        var alreadyTracked = _db.ChangeTracker.Entries<BookFilesModel>().Where(entry => entry.State != EntityState.Added)
            .ToDictionary(entry => entry.Entity.EntryId, entry => entry.Entity);
        await stage.SnapshotExistingAsync(_db.Books.AsNoTracking().Where(book => book.ArrInstance == instanceName).AsAsyncEnumerable(), alreadyTracked, ct);

        var suspectBookCatalog = ShouldSkipDestructiveDelete(stage.Count, stage.ExistingCount, instanceName, "books");
        if (suspectBookCatalog)
        {
            foreach (var snapshot in stage.Removed(ct))
            {
                var wasTracked = alreadyTracked.TryGetValue(snapshot.EntryId, out var tracked);
                var existing = wasTracked ? tracked! : snapshot;
                if (!wasTracked) _db.Entry(existing).State = EntityState.Unchanged;
                MarkBookHeld(existing, existing);
            }
            await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
            await ObserveInstalledFileInventoryAsync(instanceName, stage.ExistingCount, complete: false, metadataObservedAt, ct);
            return null;
        }

        var observedAuthors = new HashSet<int>();
        var invalidAuthors = new HashSet<int>();
        // BookFileCount counts the monitored edition only. Complete all author observations
        // before any book writes, so a late cross-author collision holds both authors.
        foreach (var authorId in stage.AuthorIds(ct))
        {
            try
            {
                invalidAuthors.UnionWith(await stage.LoadAuthorFilesAsync(client, authorId, ct));
                observedAuthors.Add(authorId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not Microsoft.Data.Sqlite.SqliteException)
            {
                _logger.LogDebug(ex, "ArrSyncService: failed to get book files for author {Id}", authorId);
            }
        }

        var booksAdded = 0;
        var booksUpdated = 0;
        var unverifiedInstalledBooks = 0;
        var attach = new Dictionary<int, BookFilesModel>();
        var changes = new List<(BookFilesModel? Existing, BookFilesModel Desired)>();
        foreach (var (book, files, snapshot) in stage.Incoming(ct))
        {
            authorNameById.TryGetValue(book.AuthorId, out var authorName);
            var bookProfileId = book.QualityProfileId ?? authorProfileById.GetValueOrDefault(book.AuthorId);
            profileDict.TryGetValue(bookProfileId, out var profile);
            var minCfScore = profile?.MinCustomFormatScore;
            var desired = new BookFilesModel
            {
                ArrInstance = instanceName,
                ForeignBookId = book.ForeignBookId,
                Title = book.Title,
                Monitored = book.Monitored,
                ReleaseDate = book.ReleaseDate,
                AuthorId = book.AuthorId,
                ArrAuthorId = book.AuthorId,
                AuthorTitle = authorName,
                QualityProfileId = bookProfileId,
                QualityProfileName = profile?.Name,
                ArrId = book.Id,
                MinCustomFormatScore = minCfScore
            };
            var wasTracked = snapshot != null && alreadyTracked.TryGetValue(snapshot.EntryId, out _);
            var previous = snapshot == null ? null : alreadyTracked.GetValueOrDefault(snapshot.EntryId) ?? snapshot;
            var fileCount = book.Statistics?.BookFileCount;
            var hasVerifiedFiles = files.Count > 0;
            var installedFilesUnverified = invalidAuthors.Contains(book.AuthorId) || !observedAuthors.Contains(book.AuthorId)
                || fileCount.HasValue && fileCount.Value != files.Count
                || book.HasFile.HasValue && book.HasFile.Value != hasVerifiedFiles;
            if (hasVerifiedFiles && !installedFilesUnverified)
            {
                // qBitrr uses the first book file's customFormatScore, not an average.
                desired.HasFile = true; desired.CustomFormatScore = files.Score; desired.CustomFormatNames = files.Names;
                desired.BookFileId = files.FirstId;
                if (files.AnyCutoff) desired.QualityMet = false;
                else if (files.AllClear) desired.QualityMet = true;
                else installedFilesUnverified = true;
                if (searchConfig.CustomFormatUnmetSearch && (!desired.CustomFormatScore.HasValue || !minCfScore.HasValue))
                    installedFilesUnverified = true;
                desired.CustomFormatMet = !searchConfig.CustomFormatUnmetSearch && !minCfScore.HasValue
                    || desired.CustomFormatScore.HasValue && minCfScore.HasValue && desired.CustomFormatScore >= minCfScore;
            }
            else if (!installedFilesUnverified)
            {
                desired.HasFile = false; desired.BookFileId = 0; desired.QualityMet = true; desired.CustomFormatMet = true;
            }

            var isAvailable = CheckAlbumAvailability(desired.ReleaseDate, desired.Title ?? "Unknown", _logger);
            if (installedFilesUnverified)
            {
                MarkBookHeld(desired, previous);
                unverifiedInstalledBooks++;
            }
            else
            {
                desired.Reason = DetermineReasonWithAvailability(desired.HasFile, desired.QualityMet, desired.CustomFormatMet, isAvailable, searchConfig);
                var unchanged = previous != null && previous.ArrId == desired.ArrId && previous.ArrAuthorId == desired.ArrAuthorId
                    && (previous.HasFile, previous.Monitored, previous.QualityProfileId, previous.QualityMet, previous.CustomFormatMet, previous.Reason)
                        == (desired.HasFile, desired.Monitored, desired.QualityProfileId, desired.QualityMet, desired.CustomFormatMet, desired.Reason);
                (desired.Searched, desired.Upgrade) = SyncedSearchFlags(
                    DetermineSearched(desired.HasFile, desired.QualityMet, desired.CustomFormatMet, searchConfig),
                    unchanged, previous?.Searched ?? false, previous?.Upgrade ?? false);
            }
            if (previous == null) { changes.Add((null, desired)); booksAdded++; continue; }
            booksUpdated++;
            if (!wasTracked && BookCatalogValues(previous) == BookCatalogValues(desired)
                && (previous.CustomFormatNames == null ? desired.CustomFormatNames == null
                    : desired.CustomFormatNames != null && previous.CustomFormatNames.SequenceEqual(desired.CustomFormatNames))) continue;
            if (!wasTracked) attach.Add(previous.EntryId, previous);
            changes.Add((previous, desired));
        }
        var toDelete = new List<BookFilesModel>();
        foreach (var snapshot in stage.Removed(ct))
        {
            var wasTracked = alreadyTracked.TryGetValue(snapshot.EntryId, out var tracked);
            var existing = wasTracked ? tracked! : snapshot;
            if (!wasTracked) attach.Add(existing.EntryId, existing);
            toDelete.Add(existing);
        }
        foreach (var id in stage.ExistingEntryIds(ct))
            if (attach.TryGetValue(id, out var entity)) _db.Entry(entity).State = EntityState.Unchanged;
        foreach (var (existing, desired) in changes)
        {
            if (existing == null) _db.Books.Add(desired);
            else ApplyBookCatalogValues(existing, desired);
        }
        if (toDelete.Count > 0) _db.Books.RemoveRange(toDelete);
        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);
        await ObserveInstalledFileInventoryAsync(instanceName, unverifiedInstalledBooks,
            complete: true, metadataObservedAt, ct);
        _logger.LogInformation("[{Instance}] ArrSyncService: Readarr {Name} synced - Authors: Added: {AuthorsAdded}, Existing checked: {AuthorsUpdated}, Removal candidates: {AuthorsDeleted} | Books: Added: {BooksAdded}, Existing checked: {BooksUpdated}, Removal candidates: {BooksDeleted}",
            instanceName, instanceName, authorsAdded, authorsUpdated, authorsToDelete.Count, booksAdded, booksUpdated, toDelete.Count);
        return mappingValid ? inventory.Profiles : null;
    }

    private static void MarkBookHeld(BookFilesModel book, BookFilesModel? previous)
    {
        var sameBook = previous != null && previous.ArrId == book.ArrId && previous.ArrAuthorId == book.ArrAuthorId;
        // Historical held ID 1 may have been a synthesized presence marker, not a native file.
        var coherent = sameBook && (previous!.HasFile ? previous.BookFileId > 0 : previous.BookFileId == 0)
            && !(previous.BookFileId == 1 && previous.Reason == SonarrSearchScope.FileMetadataUnavailable);
        var sameProfile = coherent && previous!.QualityProfileId == book.QualityProfileId;
        var hasFile = coherent && previous!.HasFile;
        var fileId = hasFile ? previous!.BookFileId : 0;
        var qualityMet = sameProfile && previous!.QualityMet;
        var customMet = sameProfile && previous!.CustomFormatMet;
        book.HasFile = hasFile; book.BookFileId = fileId; book.QualityMet = qualityMet; book.CustomFormatMet = customMet;
        book.Reason = SonarrSearchScope.FileMetadataUnavailable; book.Searched = true; book.Upgrade = false;
        book.CustomFormatScore = null; book.CustomFormatNames = null;
    }

    private static (string Title, bool Monitored, DateTime? ReleaseDate, int AuthorId, int ArrAuthorId, string? AuthorTitle,
        int? QualityProfileId, string? QualityProfileName, int ArrId, int? MinCustomFormatScore, bool HasFile, int? CustomFormatScore,
        bool QualityMet, bool CustomFormatMet, int BookFileId, string? Reason, bool Searched, bool Upgrade)
        BookCatalogValues(BookFilesModel book) => (book.Title, book.Monitored, book.ReleaseDate, book.AuthorId, book.ArrAuthorId,
            book.AuthorTitle, book.QualityProfileId, book.QualityProfileName, book.ArrId, book.MinCustomFormatScore, book.HasFile,
            book.CustomFormatScore, book.QualityMet, book.CustomFormatMet, book.BookFileId, book.Reason, book.Searched, book.Upgrade);

    private static void ApplyBookCatalogValues(BookFilesModel existing, BookFilesModel desired)
    {
        (existing.Title, existing.Monitored, existing.ReleaseDate, existing.AuthorId, existing.ArrAuthorId, existing.AuthorTitle,
            existing.QualityProfileId, existing.QualityProfileName, existing.ArrId, existing.MinCustomFormatScore, existing.HasFile,
            existing.CustomFormatScore, existing.QualityMet, existing.CustomFormatMet, existing.BookFileId, existing.Reason,
            existing.Searched, existing.Upgrade) = BookCatalogValues(desired);
        existing.CustomFormatNames = desired.CustomFormatNames;
    }

    private async Task<QueueScanItem[]> SyncReadarrQueueAsync(string instanceName, ArrInstanceConfig cfg, CancellationToken ct)
    {
        using var client = new ReadarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);

        var queueResponse = await client.GetAllQueueAsync(ct: ct);
        var queueItems = queueResponse;

        var dbQueue = await _db.BookQueue
            .Where(q => q.ArrInstance == instanceName)
            .ToDictionaryAsync(q => q.QueueId ?? 0, ct);

        var apiQueueIds = new HashSet<int>();

        foreach (var item in queueItems)
        {
            if (item.Id <= 0) continue;
            apiQueueIds.Add(item.Id);

            if (dbQueue.TryGetValue(item.Id, out var existing))
            {
                UpdateBookQueueFromReadarrApi(existing, item);

            }
            else
            {
                var newQueue = new BookQueueModel
                {
                    ArrInstance = instanceName,
                    QueueId = item.Id
                };
                UpdateBookQueueFromReadarrApi(newQueue, item);
                _db.BookQueue.Add(newQueue);
            }
        }

        var toDelete = dbQueue.Values.Where(q => !apiQueueIds.Contains(q.QueueId ?? 0)).ToList();
        if (toDelete.Count > 0)
            _db.BookQueue.RemoveRange(toDelete);

        await _db.SaveChangesWithRetryAsync(_logger, cancellationToken: ct);

        return queueItems.Select(i => new QueueScanItem(i.Id, i.DownloadId, i.Status, i.TrackedDownloadStatus, i.TrackedDownloadState, i.StatusMessages)).ToArray();
    }

    private static void UpdateBookQueueFromReadarrApi(BookQueueModel queue, ReadarrQueueItem item)
    {
        queue.QueueId = item.Id;
        queue.BookId = item.BookId;
        queue.AuthorId = item.AuthorId;
        queue.DownloadId = item.DownloadId;
        queue.Title = item.Title;
        queue.Status = item.Status;
        queue.TrackedDownloadStatus = item.TrackedDownloadStatus;
        queue.TrackedDownloadState = item.TrackedDownloadState;
        queue.CustomFormatScore = item.CustomFormatScore;
    }

    // ── Helper Methods ────────────────────────────────────────────────────────

    private static OperationalIssueReport InstalledFileInventoryIssue(string instance) => new("arr.sync.installed-file-metadata", "system", "Arr installed-file information unavailable",
        "Arr did not provide consistent file or coverage evidence. Searches for affected items are held.",
        "Check the Arr installation's file inventory. Torrentarr will recheck automatically.", ArrInstance: instance, Severity: "warning");

    private async Task ObserveInstalledFileInventoryAsync(string instance, int unverified, bool complete, DateTime observedAt, CancellationToken ct, LidarrMetadataIssueScope? metadataScope = null)
    {
        if (_issues == null || !_config.IsOperationCurrent()) return;
        var issue = InstalledFileInventoryIssue(instance);
        if (unverified > 0)
        {
            var report = issue.WithEvidence(metadataScope is { Rows.Length: > 0 } failure
                ? $"Independently checked items with unavailable inventory: {failure.Rows.Length}; total items awaiting verification: {unverified}."
                : $"Catalog items awaiting verified inventory: {unverified}.");
            if (metadataScope != null && _issues is OperationalIssueReporter reporter)
                await reporter.ReportLidarrMetadataAsync(report, observedAt, metadataScope, ct);
            else await _issues.ReportAsync(report, ct);
        }
        else if (complete)
        {
            if (metadataScope != null && _issues is OperationalIssueReporter reporter)
                await reporter.ResolveLidarrMetadataVerifiedAsync(issue, observedAt, metadataScope, ct);
            else await _issues.ResolveVerifiedAsync(issue, observedAt, "Current installed-file inventory was verified.", ct);
        }
    }

    private static string DetermineReasonWithAvailability(bool hasFile, bool qualityMet, bool customFormatMet, bool isAvailable, SearchConfig searchConfig)
    {
        if (!isAvailable)
            return "NotAvailable";

        if (!hasFile)
            return "Missing";

        if (searchConfig.CustomFormatUnmetSearch && !customFormatMet)
            return "CustomFormat";

        if (searchConfig.QualityUnmetSearch && !qualityMet)
            return "Quality";

        if (searchConfig.DoUpgradeSearch)
            return "Upgrade";

        return "None";
    }

    private static bool MinimumAvailabilityCheck(string? minimumAvailability, DateTime? inCinemas, DateTime? digitalRelease, DateTime? physicalRelease, int year, string title, ILogger? logger = null)
    {
        var now = DateTime.UtcNow;

        // Case 1: Year > now.year or Year == 0 → Skip
        if (year > now.Year || year == 0)
        {
            logger?.LogDebug("Unavailable for search (availability rule 1): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
            return false;
        }

        // Case 2: Year < now.year - 1 → Grab (old movie over 1 year old)
        if (year < now.Year - 1)
        {
            logger?.LogDebug("Available for search (availability rule 2): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
            return true;
        }

        // Case 3: No dates + "released" → Grab
        if (inCinemas == null && digitalRelease == null && physicalRelease == null && minimumAvailability == "released")
        {
            logger?.LogDebug("Available for search (availability rule 3): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
            return true;
        }

        // Case 4: Both dates + "released" + any passed → Grab
        if (digitalRelease != null && physicalRelease != null && minimumAvailability == "released")
        {
            if (digitalRelease <= now || physicalRelease <= now)
            {
                logger?.LogDebug("Available for search (availability rule 4): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                    title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                return true;
            }
            else
            {
                logger?.LogDebug("Unavailable for search (availability rule 5): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                    title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                return false;
            }
        }

        // Case 6-7: Digital only + "released"
        if ((digitalRelease != null || physicalRelease != null) && minimumAvailability == "released")
        {
            if (digitalRelease != null)
            {
                if (digitalRelease <= now)
                {
                    logger?.LogDebug("Available for search (availability rule 6): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return true;
                }
                else
                {
                    logger?.LogDebug("Unavailable for search (availability rule 7): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return false;
                }
            }
            else if (physicalRelease != null)
            {
                if (physicalRelease <= now)
                {
                    logger?.LogDebug("Available for search (availability rule 8): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return true;
                }
                else
                {
                    logger?.LogDebug("Unavailable for search (availability rule 9): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return false;
                }
            }
        }

        // Case 10: No dates + "inCinemas" → Grab
        if (inCinemas == null && digitalRelease == null && physicalRelease == null && minimumAvailability == "inCinemas")
        {
            logger?.LogDebug("Available for search (availability rule 10): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
            return true;
        }

        // Case 11-12: inCinemas + "inCinemas"
        if (inCinemas != null && minimumAvailability == "inCinemas")
        {
            if (inCinemas <= now)
            {
                logger?.LogDebug("Available for search (availability rule 11): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                    title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                return true;
            }
            else
            {
                logger?.LogDebug("Unavailable for search (availability rule 12): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                    title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                return false;
            }
        }

        // Case 13-17: No inCinemas + "inCinemas" + other dates
        if (inCinemas == null && minimumAvailability == "inCinemas")
        {
            if (digitalRelease != null)
            {
                if (digitalRelease <= now)
                {
                    logger?.LogDebug("Available for search (availability rule 13): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return true;
                }
                else
                {
                    logger?.LogDebug("Unavailable for search (availability rule 14): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return false;
                }
            }
            else if (physicalRelease != null)
            {
                if (physicalRelease <= now)
                {
                    logger?.LogDebug("Available for search (availability rule 15): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return true;
                }
                else
                {
                    logger?.LogDebug("Unavailable for search (availability rule 16): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                        title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                    return false;
                }
            }
            else
            {
                // Case 17: No inCinemas + no dates + "inCinemas" → Skip
                logger?.LogDebug("Unavailable for search (availability rule 17): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                    title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
                return false;
            }
        }

        // Case 18: "announced" → Grab
        if (minimumAvailability == "announced")
        {
            logger?.LogDebug("Available for search (availability rule 18): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
                title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
            return true;
        }

        // Case 19: Default → Skip
        logger?.LogDebug("Unavailable for search (availability rule 19): {Title} - Minimum Availability: {MinAvail}, Dates Cinema:{Cinemas}, Digital:{Digital}, Physical:{Physical}",
            title, minimumAvailability, inCinemas, digitalRelease, physicalRelease);
        return false;
    }

    private bool CheckEpisodeAvailability(DateTime? airDateUtc, string episodeTitle, ILogger? logger = null)
    {
        var now = DateTime.UtcNow;

        if (airDateUtc == null)
        {
            logger?.LogDebug("Episode {Title} - No air date, waiting before automatic search", episodeTitle);
            return false;
        }

        if (airDateUtc > now)
        {
            logger?.LogDebug("Episode {Title} - Not aired yet (AirDate: {AirDate}), skipping", episodeTitle, airDateUtc);
            return false;
        }

        logger?.LogDebug("Episode {Title} - Available (aired on {AirDate})", episodeTitle, airDateUtc);
        return true;
    }

    private bool CheckAlbumAvailability(DateTime? releaseDate, string albumTitle, ILogger? logger = null)
    {
        var now = DateTime.UtcNow;

        if (releaseDate == null)
        {
            logger?.LogDebug("Album {Title} - No release date, available for search", albumTitle);
            return true;
        }

        if (releaseDate > now)
        {
            logger?.LogDebug("Album {Title} - Not released yet (ReleaseDate: {ReleaseDate}), skipping", albumTitle, releaseDate);
            return false;
        }

        logger?.LogDebug("Album {Title} - Available (released on {ReleaseDate})", albumTitle, releaseDate);
        return true;
    }

    // Sync updates eligibility; unchanged items keep progress until the worker starts another search loop.
    private static (bool Searched, bool Upgrade) SyncedSearchFlags(bool searched, bool unchanged, bool previousSearched, bool previousUpgrade)
        => (searched || (unchanged && previousSearched), unchanged && previousUpgrade);

    private static bool DetermineSearched(bool hasFile, bool qualityMet, bool customFormatMet, SearchConfig searchConfig)
    {
        // qBitrr should_mark_searched: content present and no active quality/CF search applies.
        // DoUpgradeSearch is intentionally ignored here; upgrade loops use the Upgrade flag.
        if (!hasFile)
            return false;
        if (searchConfig.QualityUnmetSearch && !qualityMet)
            return false;
        if (searchConfig.CustomFormatUnmetSearch && !customFormatMet)
            return false;
        return true;
    }

    internal static bool? CalculateLidarrQualityMet(bool hasAllTracks, IReadOnlyList<TrackFile>? trackFiles)
    {
        if (!hasAllTracks) return false;
        if (trackFiles == null) return null;
        // Quality IDs are not ranks. Arr's native cutoff flag uses the actual profile ordering.
        if (trackFiles.Any(file => file.QualityCutoffNotMet == true)) return false;
        return trackFiles.All(file => file.QualityCutoffNotMet == false) ? true : null;
    }

    private static void UpdateMovieQueueFromApi(MovieQueueModel queue, QueueItem item)
    {
        queue.QueueId = item.Id;
        queue.MovieId = item.MovieId;
        queue.DownloadId = item.DownloadId;
        queue.Title = item.Title;
        queue.Status = item.Status;
        queue.TrackedDownloadStatus = item.TrackedDownloadStatus;
        queue.TrackedDownloadState = item.TrackedDownloadState;
        queue.CustomFormatScore = item.CustomFormatScore;
        queue.Quality = item.Quality?.QualityDefinition?.Name;
        queue.Size = item.Size;
        queue.TimeLeft = item.TimeLeft;
        queue.EstimatedCompletionTime = item.EstimatedCompletionTime;
        queue.Added = item.Added;
    }

    private static void UpdateEpisodeQueueFromApi(EpisodeQueueModel queue, SonarrQueueItem item)
    {
        queue.QueueId = item.Id;
        queue.SeriesId = item.SeriesId;
        queue.EpisodeId = item.EpisodeId;
        queue.SeasonNumber = item.SeasonNumber;
        queue.EpisodeNumber = item.EpisodeNumber;
        queue.DownloadId = item.DownloadId;
        queue.Title = item.Title;
        queue.SeriesTitle = item.Title;
        queue.Status = item.Status;
        queue.TrackedDownloadStatus = item.TrackedDownloadStatus;
        queue.TrackedDownloadState = item.TrackedDownloadState;
        queue.CustomFormatScore = item.CustomFormatScore;
        queue.Quality = item.Quality?.QualityDefinition?.Name;
        queue.Size = item.Size;
        queue.TimeLeft = item.TimeLeft;
        queue.EstimatedCompletionTime = item.EstimatedCompletionTime;
        queue.Added = item.Added;
    }

    private static void UpdateAlbumQueueFromLidarrApi(AlbumQueueModel queue, LidarrQueueItem item)
    {
        queue.QueueId = item.Id;
        queue.AlbumId = item.AlbumId;
        queue.DownloadId = item.DownloadId;
        queue.Title = item.Title;
        queue.Status = item.Status;
        queue.TrackedDownloadStatus = item.TrackedDownloadStatus;
        queue.TrackedDownloadState = item.TrackedDownloadState;
        queue.CustomFormatScore = item.CustomFormatScore;
    }

    // The catalog is a rebuildable cache. Only a scoped, stable external identity may carry
    // an old recovery receipt to a native ID; names cannot identify artists or authors.
    private void MigrateCatalogOwnerIds<T>(IEnumerable<T> rows, ArrInstanceConfig config,
        IEnumerable<(int Id, string ForeignId)> observed) where T : class
    {
        var entries = rows.Select(row => _db.Entry(row)).ToArray();
        var pending = entries.Where(entry => entry.Property<int>("ArrId").CurrentValue <= 0
            && entry.Property<int?>("OriginalProfileId").CurrentValue.HasValue
            && !string.IsNullOrEmpty(entry.Property<string?>("ProfileRecoveryBinding").CurrentValue)).ToArray();
        if (pending.Length == 0) return;

        var prefix = QualityProfileSwitcherService.BindingPrefix(config);
        var identities = observed.Where(item => !string.IsNullOrWhiteSpace(item.ForeignId))
            .ToLookup(item => prefix + item.ForeignId, StringComparer.OrdinalIgnoreCase);
        var current = entries.Where(entry => entry.Property<int>("ArrId").CurrentValue > 0)
            .ToLookup(entry => entry.Property<int>("ArrId").CurrentValue);
        foreach (var group in pending.GroupBy(entry => entry.Property<string?>("ProfileRecoveryBinding").CurrentValue!, StringComparer.Ordinal))
        {
            if (group.Count() != 1 || identities[group.Key].ToArray() is not [var identity]
                || prefix + identity.ForeignId != group.Key) continue;
            var source = group.Single();
            var owners = current[identity.Id].ToArray();
            if (owners.Length == 0)
            {
                source.Property<int>("ArrId").CurrentValue = identity.Id;
            }
            else if (owners is [var owner] && owner.Property<int?>("OriginalProfileId").CurrentValue == null)
            {
                foreach (var name in new[] { "OriginalProfileId", "CurrentProfileId", "ProfileRecoveryBinding", "LastProfileSwitchTime" })
                {
                    owner.Property(name).CurrentValue = source.Property(name).CurrentValue;
                    source.Property(name).CurrentValue = null;
                }
            }
            // Unproven or conflicting receipts are archived by the same transaction that
            // removes the obsolete cache rows; no profile change is dispatched here.
        }
    }

    private void ArchiveOrphanedProfiles<T>(IEnumerable<T> rows, string instance, string type) where T : class
    {
        foreach (var row in rows) ArchiveOrphanedProfile(row, instance, type);
    }

    private void ArchiveOrphanedProfile<T>(T row, string instance, string type) where T : class
    {
        var entry = _db.Entry(row);
        var original = entry.Property<int?>("OriginalProfileId");
        if (!original.CurrentValue.HasValue) return;

        var current = entry.Property<int?>("CurrentProfileId");
        var binding = entry.Property<string?>("ProfileRecoveryBinding");
        var switchedAt = entry.Property<DateTime?>("LastProfileSwitchTime");
        var arrId = entry.Property<int>("ArrId").CurrentValue;
        // Archive in the same commit that removes or rebinds the catalog record.
        var evidence = new
        {
            Instance = instance,
            Type = type,
            ArrId = arrId,
            Title = entry.Property<string?>("Title").CurrentValue,
            CatalogMediaId = row switch { MoviesFilesModel movie => (int?)movie.TmdbId, SeriesFilesModel series => series.TvdbId, _ => null },
            OriginalProfileId = original.CurrentValue.Value,
            CurrentProfileId = current.CurrentValue,
            Binding = binding.CurrentValue,
            SwitchedAt = switchedAt.CurrentValue
        };
        _db.MaintenanceState.Add(new()
        {
            Key = MaintenancePersistence.Key(instance, Guid.NewGuid().ToString("N"), "profile-orphan"),
            Data = Newtonsoft.Json.JsonConvert.SerializeObject(evidence)
        });
        original.CurrentValue = current.CurrentValue = null;
        binding.CurrentValue = null;
        switchedAt.CurrentValue = null;
        _logger.LogWarning("Archiving saved temporary profile for replaced or removed {Instance}/{ArrId}; manual reconciliation required", instance, arrId);
    }

    /// <summary>
    /// Refuse delete-all / mass-delete when the Arr API returns an empty catalog but the local DB still has rows.
    /// Prevents wiping SQLite on transient API failures or misconfigured responses.
    /// </summary>
    private bool ShouldSkipDestructiveDelete(int apiCount, int existingCount, string instanceName, string entityName)
    {
        if (apiCount == 0 && existingCount > 0)
        {
            _logger.LogWarning(
                "[{Instance}] ArrSyncService: refusing destructive {Entity} sync — API returned no items but DB has {Count} rows",
                instanceName, entityName, existingCount);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Refuse Lidarr track wipe when API tracks cannot be mapped to any known album (e.g. albums API
    /// returned empty but tracks API did not — would delete all rows and re-insert none).
    /// </summary>
    private bool ShouldSkipDestructiveTrackSync(
        int apiTrackCount,
        int existingTrackCount,
        int mappableTrackCount,
        string instanceName)
    {
        if (ShouldSkipDestructiveDelete(apiTrackCount, existingTrackCount, instanceName, "tracks"))
            return true;

        if (existingTrackCount > 0 && apiTrackCount > 0 && mappableTrackCount == 0)
        {
            _logger.LogWarning(
                "[{Instance}] ArrSyncService: refusing destructive tracks sync — API returned {ApiCount} tracks but none map to known albums",
                instanceName, apiTrackCount);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Scan freshly-synced queue items against the configured rejection policy.
    /// The scanner only discovers work; the import service verifies and journals it.
    /// </summary>
    private async Task ScanQueueForBlocklistAsync(
        IEnumerable<QueueScanItem> items,
        ArrInstanceConfig cfg, IReadOnlySet<string>? dueClients, CancellationToken ct)
    {
        if (_imports is not ArrImportService imports || _deletion == null || !cfg.Managed || cfg.SearchOnly) return;
        await imports.ReconcileOrphanWarningsAsync(cfg, dueClients, ct);
        var configuredRejection = cfg.ArrErrorCodesToBlocklist.Count > 0 && !cfg.Torrent.RescueBlockedImports;
        var seen = new HashSet<(string Client, string Hash)>();
        var seenOrphans = new HashSet<(string Client, string Hash)>();
        foreach (var (id, hash, status, trackedStatus, state, messages) in items)
        {
            if (!_config.IsOperationCurrent()) return;
            if (string.IsNullOrWhiteSpace(hash) || !ArrImportService.IsFailedImportWarning(cfg.Type, status, trackedStatus, state)) continue;
            var orphanCandidate = ArrImportService.IsOrphanQueueWarning(cfg.Type, status, trackedStatus, state);
            var rejection = configuredRejection && ArrImportService.MatchesQueueRejection(cfg, messages);
            if (!orphanCandidate && !rejection) continue;
            try
            {
                if (orphanCandidate && await imports.ResolveOrphanedQueueTorrentAsync(cfg, id, hash, ct) is { } orphan
                    && (dueClients == null || dueClients.Contains(orphan.ClientInstanceId)))
                {
                    var identity = (orphan.ClientInstanceId.ToUpperInvariant(), orphan.Hash.ToUpperInvariant());
                    if (seen.Contains(identity)) continue;
                    if (seenOrphans.Add(identity) && await imports.TryRetireOrphanedQueueAsync(cfg, id, orphan, _deletion, ct))
                    {
                        seen.Add(identity);
                        continue;
                    }
                }
                if (!rejection) continue;
                var torrent = await imports.ResolveErrorBlocklistTorrentAsync(cfg, id, hash,
                    values => ArrImportService.MatchesQueueRejection(cfg, values), ct);
                if (torrent == null || dueClients != null && !dueClients.Contains(torrent.ClientInstanceId)
                    || !seen.Add((torrent.ClientInstanceId.ToUpperInvariant(), torrent.Hash.ToUpperInvariant()))) continue;
                await imports.HandleConfiguredQueueRejectionAsync(cfg, id, torrent, _deletion, ct);
            }
            catch (TorrentProcessingDeferredException) { throw; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation("Arr cleanup held for {Hash}: {Reason}", hash, DiagnosticText.Error(ex));
            }
        }
    }
}
