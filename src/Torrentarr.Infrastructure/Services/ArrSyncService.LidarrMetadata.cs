using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrSyncService
{
    internal const int LidarrMetadataRetryBatch = 128;
    private sealed record LidarrMetadataBatchResult(int Recovered, int Cursor, bool Complete, LidarrMetadataFailureRow[] Failures, int Deferred, SearchCatalogState? Catalog)
    {
        internal int Failed => Failures.Length;
    }
    private sealed record LidarrMetadataRecoveryReceipt(string Server, string Category, string CatalogVersion, DateTime CheckedAt);
    private sealed record LidarrTrackRepair(TrackFilesModel Row, bool PreviousHasFile, int? PreviousTrackFileId)
    {
        internal bool Matches(TrackFilesModel current) => current.EntryId == Row.EntryId && current.ArrInstance == Row.ArrInstance
            && current.ArrId == Row.ArrId && current.AlbumId == Row.AlbumId
            && current.HasFile == PreviousHasFile && current.TrackFileId == PreviousTrackFileId;
    }
    private static string LidarrMetadataRecoveryKey(string instance) => MaintenancePersistence.Key(instance, "", "lidarr-file-metadata-recovery");
    internal static string LidarrMetadataRetryKey(string instance) => MaintenancePersistence.Key(instance, "", "lidarr-metadata-retry-cursor");
    private sealed record LidarrMetadataRetryPosition(string Server, string Category, int Cursor);
    private sealed record LidarrMetadataRetrySnapshot(int Cursor, string? Original, string? Catalog, long Revision);

    private async Task<LidarrMetadataRetrySnapshot> ReadLidarrMetadataRetryAsync(string instance, ArrInstanceConfig cfg, CancellationToken ct)
    {
        var revision = _config.GetComponentRevision(instance);
        if (!_db.Database.IsSqlite()) return new(0, null, null, revision);
        var key = LidarrMetadataRetryKey(instance);
        var catalogKey = SearchCatalogState.ObservationKey(instance);
        var previousTimeout = _db.Database.GetCommandTimeout();
        _db.Database.SetCommandTimeout(1);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("Lidarr metadata retry position read");
            var rows = await _db.MaintenanceState.AsNoTracking().Where(row => row.Key == key || row.Key == catalogKey)
                .ToDictionaryAsync(row => row.Key, row => row.Data, ct);
            var original = rows.GetValueOrDefault(key);
            var catalogRaw = rows.GetValueOrDefault(catalogKey);
            SearchCatalogState? catalog;
            try { catalog = catalogRaw == null ? null : JsonConvert.DeserializeObject<SearchCatalogState>(catalogRaw); }
            catch (JsonException) { return new(0, original, null, revision); }
            var server = ArrActivityTracking.ServerKey(cfg);
            if (catalog == null || catalog.Server != server || catalog.Category != cfg.Category)
                return new(0, original, null, revision);
            LidarrMetadataRetryPosition? previous = null;
            try { if (original != null) previous = JsonConvert.DeserializeObject<LidarrMetadataRetryPosition>(original); }
            catch (JsonException) { } // Ordering is not authorization; recover an unreadable cursor by CAS.
            // Every catalog pass has a new version. Rotate across passes with the same binding;
            // the exact selected generation still fences the write below.
            return new(previous is { Cursor: > 0 } && previous.Server == server && previous.Category == cfg.Category
                ? previous.Cursor : 0, original, catalogRaw, revision);
        }
        catch (SqliteException ex)
        {
            _logger.LogDebug("Lidarr metadata retry position could not be read ({Code}); beginning a fresh bounded pass", ex.SqliteErrorCode);
            return new(0, null, null, revision);
        }
        finally { _db.Database.SetCommandTimeout(previousTimeout); }
    }

    private async Task AdvanceLidarrMetadataRetryAsync(string instance, ArrInstanceConfig cfg, LidarrMetadataRetrySnapshot snapshot,
        int cursor, CancellationToken ct)
    {
        if (cursor <= 0 || snapshot.Catalog == null || !_config.IsOperationCurrent()
            || _config.GetLatestComponentRevision(instance) != snapshot.Revision) return;
        var key = LidarrMetadataRetryKey(instance);
        var catalogKey = SearchCatalogState.ObservationKey(instance);
        var next = JsonConvert.SerializeObject(new LidarrMetadataRetryPosition(ArrActivityTracking.ServerKey(cfg), cfg.Category, cursor));
        var previousTimeout = _db.Database.GetCommandTimeout();
        _db.Database.SetCommandTimeout(1);
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("Lidarr metadata retry position update");
            // A cursor is only ordering, not authorization. Do not overwrite another pass's
            // progress, or save a retry position for a catalog that changed during verification.
            if (snapshot.Original == null)
                await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data)
                    SELECT {key}, {next} WHERE EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={catalogKey} AND Data={snapshot.Catalog})
                    ON CONFLICT(Key) DO NOTHING
                    """, ct);
            else
                await _db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={snapshot.Original}
                    AND EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={catalogKey} AND Data={snapshot.Catalog})
                    """, ct);
        }
        catch (SqliteException ex) { _logger.LogDebug("Lidarr metadata retry position could not be saved ({Code}); retrying from durable progress", ex.SqliteErrorCode); }
        finally { _db.Database.SetCommandTimeout(previousTimeout); }
    }

    // Retry affected items without refreshing the entire catalog (which may have thousands of albums).
    public async Task<int> RecoverLidarrFileMetadataAsync(string instance, CancellationToken ct)
        => (await RecoverLidarrFileMetadataWithEvidenceAsync(instance, ct)).Cursor;

    public async Task<(int Cursor, bool Verified, int Recovered, int Pending)> RecoverLidarrFileMetadataWithEvidenceAsync(string instance, CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var history = WorkerHistory.ObserveCatalog();
        if (!_config.ArrInstances.TryGetValue(instance, out var cfg)
            || !cfg.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(cfg.URI) || cfg.URI == "CHANGE_ME")
            return (0, false, 0, 0);
        var started = DateTime.UtcNow;
        var catalog = await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct);
        if (catalog is not { Ready: true } || catalog.Server != ArrActivityTracking.ServerKey(cfg) || catalog.Category != cfg.Category)
            return (0, false, 0, 0);
        var retry = await ReadLidarrMetadataRetryAsync(instance, cfg, ct);
        var held = _db.Albums.Where(album => album.ArrInstance == instance && album.Reason == SonarrSearchScope.FileMetadataUnavailable);
        var rows = await held.OrderBy(album => album.ArrId <= retry.Cursor).ThenBy(album => album.ArrId)
            .Take(LidarrMetadataRetryBatch).ToArrayAsync(ct);
        if (rows.Length == 0)
        {
            // Recover from a restart between saving verified metadata and closing its issue.
            var raw = await _db.MaintenanceState.AsNoTracking().Where(row => row.Key == LidarrMetadataRecoveryKey(instance))
                .Select(row => row.Data).SingleOrDefaultAsync(ct);
            LidarrMetadataRecoveryReceipt? receipt = null;
            try { if (raw != null) receipt = JsonConvert.DeserializeObject<LidarrMetadataRecoveryReceipt>(raw); }
            catch (JsonException) { }
            var verifiedCurrent = await VerifiedLidarrMetadataAsync(instance, catalog, ct);
            if (verifiedCurrent && _issues != null && receipt != null && receipt.Server == catalog.Server && receipt.Category == catalog.Category
                && receipt.CatalogVersion == catalog.Version && receipt.CheckedAt < started
                && await _db.OperationalIssues.AsNoTracking().AnyAsync(row => row.ArrInstance == instance
                    && row.Code == "arr.sync.installed-file-metadata" && row.ResolvedAt == null && row.LastObserved < receipt.CheckedAt, ct))
                await ObserveInstalledFileInventoryAsync(instance, 0, complete: true, receipt.CheckedAt, ct, MetadataIssueScope(catalog, []));
            return (0, verifiedCurrent, 0, 0);
        }
        using var client = new LidarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var result = await RecoverLidarrFileMetadataBatchAsync(instance, cfg, client, rows, catalog, ct);
        await AdvanceLidarrMetadataRetryAsync(instance, cfg, retry, result.Cursor, ct);
        var pending = await held.CountAsync(ct);
        var verified = result.Complete && await VerifiedLidarrMetadataAsync(instance, catalog, ct);
        await ObserveLidarrMetadataRecoveryAsync(instance, result, pending, verified, started, ct);
        return (result.Cursor, verified, result.Catalog == null ? 0 : result.Recovered, pending);
    }

    private async Task ObserveLidarrMetadataRecoveryAsync(string instance, LidarrMetadataBatchResult result, int pending, bool verified,
        DateTime observedAt, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent() || result.Catalog == null
            || await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct) != result.Catalog) return;
        _logger.LogDebug("Lidarr metadata recovery: verified={Recovered}, unavailable={Failed}, deferred={Deferred}, pending={Pending}",
            result.Recovered, result.Failed, result.Deferred, pending);
        if (result.Failed > 0)
            await ObserveInstalledFileInventoryAsync(instance, pending, complete: false, observedAt, ct,
                MetadataIssueScope(result.Catalog, result.Failures));
        else if (pending == 0 && verified)
            await ObserveInstalledFileInventoryAsync(instance, 0, complete: true, observedAt, ct, MetadataIssueScope(result.Catalog, []));
        else if (pending > 0 && result.Catalog.Ready && _issues is OperationalIssueReporter reporter)
            await reporter.ResolveLidarrMetadataVerifiedAsync(InstalledFileInventoryIssue(instance), observedAt,
                MetadataIssueScope(result.Catalog, []), ct);
    }

    // Full catalog reconciliation is equivalent only if the current exact catalog has no held items.
    public async Task<bool> HasVerifiedLidarrFileMetadataAsync(string instance, CancellationToken ct)
    {
        if (!_config.ArrInstances.TryGetValue(instance, out var cfg)
            || !cfg.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase)) return false;
        var catalog = await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct);
        return catalog is { Ready: true } && catalog.Server == ArrActivityTracking.ServerKey(cfg) && catalog.Category == cfg.Category
            && await VerifiedLidarrMetadataAsync(instance, catalog, ct);
    }

    private static LidarrMetadataIssueScope MetadataIssueScope(SearchCatalogState catalog, LidarrMetadataFailureRow[] rows)
        => new(catalog.Server, catalog.Category, catalog.At, catalog.Ready, catalog.Version, rows);

    internal static LidarrMetadataFailureRow MetadataFailureRow(AlbumFilesModel album)
        => new(album.EntryId, album.ArrId, album.ArtistId, album.ForeignAlbumId, album.QualityProfileId, album.Monitored, album.ReleaseDate);

    private async Task<bool> VerifiedLidarrMetadataAsync(string instance, SearchCatalogState catalog, CancellationToken ct)
        => !await _db.Albums.AsNoTracking().AnyAsync(album => album.ArrInstance == instance
                && album.Reason == SonarrSearchScope.FileMetadataUnavailable, ct)
            && await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct) == catalog
            && _config.IsOperationCurrent();

    private async Task<LidarrMetadataBatchResult> RecoverLidarrFileMetadataBatchAsync(string instance, ArrInstanceConfig cfg,
        LidarrClient client, IReadOnlyList<AlbumFilesModel> rows, SearchCatalogState? expectedCatalog, CancellationToken ct)
    {
        if (rows.Count == 0) return new(0, 0, false, [], 0, null);
        using var observation = FailureObservation.Begin();
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(60));
        var token = budget.Token;
        var started = DateTime.UtcNow;
        var revision = _config.GetComponentRevision(instance);
        if (expectedCatalog == null || expectedCatalog.Server != ArrActivityTracking.ServerKey(cfg) || expectedCatalog.Category != cfg.Category
            || await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct) != expectedCatalog)
            return new(0, 0, false, [], rows.Count, null);
        bool ConfigurationCurrent() => _config.IsOperationCurrent() && _config.GetLatestComponentRevision(instance) == revision;
        var albumEntryIds = rows.Select(row => row.EntryId).ToArray();
        // Both periodic and immediate recovery update only already-known tracks together with the album.
        var storedTracks = (await _db.Tracks.Where(track => track.ArrInstance == instance
            && albumEntryIds.Contains(track.AlbumId)).ToArrayAsync(ct)).ToLookup(track => track.AlbumId);
        var trackRepairs = new Dictionary<int, LidarrTrackRepair[]>();
        var recovered = 0;
        var cursor = 0;
        var failed = new HashSet<int>();
        // An observation that outlives its exact catalog/config cannot report a current failure.
        async Task<LidarrMetadataBatchResult> ResultAsync(int accepted, bool complete)
        {
            if (!ConfigurationCurrent() || await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct) != expectedCatalog)
                return new(accepted, cursor, false, [], rows.Count - accepted, null);
            LidarrMetadataFailureRow[] activeFailures = [];
            if (failed.Count > 0)
            {
                var current = await _db.Albums.AsNoTracking().Where(album => album.ArrInstance == instance
                    && album.Reason == SonarrSearchScope.FileMetadataUnavailable && failed.Contains(album.EntryId))
                    .ToDictionaryAsync(album => album.EntryId, ct);
                activeFailures = rows.Where(row => current.TryGetValue(row.EntryId, out var album) && MetadataFailureRow(row) == MetadataFailureRow(album))
                    .Select(MetadataFailureRow).ToArray();
            }
            return new(accepted, cursor, complete, activeFailures, rows.Count - accepted - activeFailures.Length, expectedCatalog);
        }
        try
        {
            var profiles = (await client.ReadQualityProfileInventoryAsync(token)).RequireVerified().ToDictionary(profile => profile.Id);
            var artists = new Dictionary<int, LidarrArtist?>();
            foreach (var row in rows)
            {
                if (token.IsCancellationRequested || !_config.IsOperationCurrent()) break;
                cursor = row.ArrId;
                // A started check is failed unless it verifies, is interrupted, or loses
                // its stored row/catalog identity before it can establish native evidence.
                failed.Add(row.EntryId);
                try
                {
                    if (row.ArrId <= 0 || row.ArtistId <= 0 || string.IsNullOrWhiteSpace(row.ForeignAlbumId)) continue;
                    var current = await client.ReadAlbumAsync(row.ArrId, token);
                    if (current.ArtistId != row.ArtistId || current.ForeignAlbumId != row.ForeignAlbumId) continue;
                    if (current.Monitored != row.Monitored || current.ReleaseDate != row.ReleaseDate)
                    {
                        failed.Remove(row.EntryId);
                        continue;
                    }
                    var artist = current.Artist;
                    if (artist == null)
                    {
                        if (!artists.TryGetValue(row.ArtistId, out artist))
                        {
                            artists[row.ArtistId] = null;
                            artists[row.ArtistId] = artist = await client.GetArtistAsync(row.ArtistId, token);
                        }
                    }
                    if (artist == null || artist.Id != row.ArtistId
                        || !profiles.TryGetValue(current.QualityProfileId ?? artist.QualityProfileId, out var profile)) continue;
                    if ((current.QualityProfileId ?? artist.QualityProfileId) != row.QualityProfileId)
                    {
                        failed.Remove(row.EntryId);
                        continue;
                    }

                    var files = await client.GetTrackFilesByAlbumAsync(row.ArrId, token);
                    if (files.Any(file => file.AlbumId != row.ArrId || file.ArtistId != row.ArtistId)) continue;
                    var stats = current.Statistics;
                    var advertised = stats?.TrackFileCount;
                    var localTracks = storedTracks[row.EntryId].ToArray();
                    var nativeTracks = await client.GetTracksAsync(row.ArrId, token, row.ArtistId, requireFileState: true);
                    if (localTracks.Any(track => _db.Entry(track).State != EntityState.Unchanged))
                    {
                        failed.Remove(row.EntryId);
                        continue;
                    }
                    if (!ArrCatalogInventory.LidarrFileLinksMatch(advertised, nativeTracks.Select(track => track.TrackFileId), files.Select(file => file.Id))) continue;
                    if (localTracks.Length != nativeTracks.Count || localTracks.Any(track => track.ArrId <= 0)
                        || !localTracks.Select(track => track.ArrId).ToHashSet().SetEquals(nativeTracks.Select(track => track.Id)))
                    {
                        failed.Remove(row.EntryId);
                        continue;
                    }
                    var observedTracks = nativeTracks.ToDictionary(track => track.Id, track => (track.HasFile, track.TrackFileId));

                    // The single album resource is cheap to verify again after its files/links.
                    // Do not turn another concurrent Lidarr refresh into a false recovery.
                    var final = await client.ReadAlbumAsync(row.ArrId, token);
                    var finalArtist = final.Artist ?? await client.GetArtistAsync(row.ArtistId, token);
                    if (final.ArtistId != current.ArtistId || final.ForeignAlbumId != current.ForeignAlbumId || finalArtist == null
                        || finalArtist.Id != artist.Id || final.Statistics?.TrackFileCount != advertised || final.Statistics?.PercentOfTracks != stats?.PercentOfTracks)
                        continue;
                    if (final.Monitored != current.Monitored || final.ReleaseDate != current.ReleaseDate
                        || final.QualityProfileId != current.QualityProfileId || finalArtist.QualityProfileId != artist.QualityProfileId)
                    {
                        failed.Remove(row.EntryId);
                        continue;
                    }
                    var finalTracks = await client.GetTracksAsync(row.ArrId, token, row.ArtistId, requireFileState: true);
                    if (finalTracks.Count != observedTracks.Count || finalTracks.Any(track => !observedTracks.TryGetValue(track.Id, out var link)
                        || link != (track.HasFile, track.TrackFileId))) continue;

                    var hasFile = files.Count > 0;
                    if (!hasFile && stats?.PercentOfTracks is > 0) continue;
                    var hasAllTracks = stats?.PercentOfTracks == 100;
                    var qualityMet = hasFile ? CalculateLidarrQualityMet(hasAllTracks, files) : hasAllTracks;
                    var score = hasFile && files.All(file => file.CustomFormatScore.HasValue)
                        ? (int?)(files.Sum(file => (long)file.CustomFormatScore!.Value) / files.Count) : null;
                    var minScore = profile.MinCustomFormatScore;
                    if (hasFile && (stats?.PercentOfTracks is null or < 0 or > 100 || qualityMet == null
                            || cfg.Search.CustomFormatUnmetSearch && (!score.HasValue || !minScore.HasValue))) continue;
                    var formatMet = !hasFile || !cfg.Search.CustomFormatUnmetSearch && !minScore.HasValue
                        || score.HasValue && minScore.HasValue && score >= minScore;
                    if (!ConfigurationCurrent()) { failed.Remove(row.EntryId); break; }
                    row.HasFile = hasFile;
                    row.QualityMet = qualityMet!.Value;
                    row.CustomFormatScore = score;
                    row.MinCustomFormatScore = minScore;
                    row.CustomFormatNames = hasFile ? GetCustomFormatNames(files.Select(file => file.CustomFormats)) : null;
                    row.CustomFormatMet = formatMet;
                    row.Reason = DetermineReasonWithAvailability(hasFile, row.QualityMet, formatMet,
                        CheckAlbumAvailability(row.ReleaseDate, row.Title, _logger), cfg.Search);
                    (row.Searched, row.Upgrade) = SyncedSearchFlags(
                        DetermineSearched(hasFile, row.QualityMet, formatMet, cfg.Search), false, row.Searched, row.Upgrade);
                    trackRepairs[row.EntryId] = localTracks.Select(track => new LidarrTrackRepair(track, track.HasFile, track.TrackFileId)).ToArray();
                    foreach (var track in localTracks)
                        (track.HasFile, track.TrackFileId) = observedTracks[track.ArrId];
                    recovered++;
                    failed.Remove(row.EntryId);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    failed.Remove(row.EntryId);
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (token.IsCancellationRequested || !ConfigurationCurrent()) failed.Remove(row.EntryId);
                    _logger.LogDebug("Lidarr installed metadata remains unavailable after recheck: {Reason}", DiagnosticText.Error(ex));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The profile inventory is an independently read prerequisite of every selected row.
            if (!token.IsCancellationRequested && ConfigurationCurrent() && cursor == 0)
                failed.UnionWith(rows.Select(row => row.EntryId));
            _logger.LogDebug("Lidarr installed metadata recheck deferred: {Reason}", DiagnosticText.Error(ex));
        }
        if (recovered == 0) return await ResultAsync(0, false);
        var candidates = rows.Where(row => row.Reason != SonarrSearchScope.FileMetadataUnavailable).ToArray();
        async Task DiscardAsync(AlbumFilesModel row, CancellationToken token)
        {
            if (_db.Entry(row).State == EntityState.Modified) await _db.Entry(row).ReloadAsync(token);
            if (trackRepairs.TryGetValue(row.EntryId, out var repairs))
                foreach (var repair in repairs.Where(repair => _db.Entry(repair.Row).State == EntityState.Modified))
                    await _db.Entry(repair.Row).ReloadAsync(token);
        }

        // Catalog sync and recovery can observe the same database independently. Authorize the
        // repair against current row identities and the same catalog generation inside the writer.
        var result = await SqliteWriteRetry.RunAsync(_db, "reconcile Lidarr installed metadata", async writeToken =>
        {
            await using var transaction = _db.Database.IsRelational() ? await _db.Database.BeginTransactionAsync(writeToken) : null;
            var catalog = await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), writeToken);
            if (!ConfigurationCurrent() || catalog != expectedCatalog)
                return (Count: 0, Complete: false, History: new List<WorkerHistoryEvent>());
            var ids = candidates.Select(row => row.EntryId).ToArray();
            var latest = await _db.Albums.AsNoTracking().Where(album => ids.Contains(album.EntryId))
                .ToDictionaryAsync(album => album.EntryId, writeToken);
            var latestTracks = (await _db.Tracks.AsNoTracking().Where(track => track.ArrInstance == instance
                && ids.Contains(track.AlbumId)).ToArrayAsync(writeToken)).ToLookup(track => track.AlbumId);
            var accepted = 0;
            foreach (var row in candidates)
            {
                if (_db.Entry(row).State != EntityState.Modified || row.Reason == SonarrSearchScope.FileMetadataUnavailable
                    || !latest.TryGetValue(row.EntryId, out var current) || current.ArrInstance != instance
                    || current.Reason != SonarrSearchScope.FileMetadataUnavailable || current.ArrId != row.ArrId
                    || current.ForeignAlbumId != row.ForeignAlbumId || current.ArtistId != row.ArtistId
                    || current.QualityProfileId != row.QualityProfileId || current.Monitored != row.Monitored || current.ReleaseDate != row.ReleaseDate)
                {
                    await DiscardAsync(row, writeToken);
                    continue;
                }
                var currentTracks = latestTracks[row.EntryId].ToDictionary(track => track.EntryId);
                if (!trackRepairs.TryGetValue(row.EntryId, out var repairs) || currentTracks.Count != repairs.Length
                    || repairs.Any(repair => !currentTracks.TryGetValue(repair.Row.EntryId, out var track) || !repair.Matches(track)))
                {
                    await DiscardAsync(row, writeToken);
                    continue;
                }
                accepted++;
            }
            if (accepted == 0 || !ConfigurationCurrent()) return (Count: 0, Complete: false, History: new List<WorkerHistoryEvent>());
            var complete = accepted == rows.Count && await _db.Albums.AsNoTracking().CountAsync(album => album.ArrInstance == instance
                && album.Reason == SonarrSearchScope.FileMetadataUnavailable, writeToken) == accepted;
            // Save the verification watermark in the same EF transaction as the repaired rows.
            if (_db.Database.IsSqlite() && complete)
            {
                var key = LidarrMetadataRecoveryKey(instance);
                var receipt = await _db.MaintenanceState.FindAsync([key], writeToken);
                if (receipt == null)
                {
                    receipt = new() { Key = key };
                    _db.MaintenanceState.Add(receipt);
                }
                receipt.Data = JsonConvert.SerializeObject(new LidarrMetadataRecoveryReceipt(catalog!.Server, catalog.Category, catalog.Version, started));
            }
            var history = WorkerHistory.CatalogChanges(_db);
            await _db.SaveChangesAsync(acceptAllChangesOnSuccess: false, writeToken);
            if (transaction != null) await transaction.CommitAsync(writeToken);
            _db.ChangeTracker.AcceptAllChanges();
            return (Count: accepted, Complete: complete, History: history);
        }, ct, _logger, _issues, instance, completedWrite: value => value.Count > 0);
        if (result.Count > 0)
        {
            await WorkerHistory.RecordBatchAsync(result.History);
        }
        else foreach (var row in candidates) await DiscardAsync(row, ct);
        return await ResultAsync(result.Count, result.Complete);
    }
}
