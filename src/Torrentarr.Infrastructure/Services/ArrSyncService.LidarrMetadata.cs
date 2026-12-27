using Microsoft.EntityFrameworkCore;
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
    private sealed record LidarrMetadataRecoveryReceipt(string Server, string Category, string CatalogVersion, DateTime CheckedAt);
    private sealed record LidarrTrackRepair(TrackFilesModel Row, bool PreviousHasFile, int? PreviousTrackFileId)
    {
        internal bool Matches(TrackFilesModel current) => current.EntryId == Row.EntryId && current.ArrInstance == Row.ArrInstance
            && current.ArrId == Row.ArrId && current.AlbumId == Row.AlbumId
            && current.HasFile == PreviousHasFile && current.TrackFileId == PreviousTrackFileId;
    }
    private static string LidarrMetadataRecoveryKey(string instance) => MaintenancePersistence.Key(instance, "", "lidarr-file-metadata-recovery");

    // Retry affected items without refreshing the entire catalog (which may have thousands of albums).
    public async Task<int> RecoverLidarrFileMetadataAsync(string instance, int cursor, CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var history = WorkerHistory.ObserveCatalog();
        if (!_config.ArrInstances.TryGetValue(instance, out var cfg)
            || !cfg.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(cfg.URI) || cfg.URI == "CHANGE_ME")
            return 0;
        var started = DateTime.UtcNow;
        var catalog = await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct);
        if (catalog is not { Ready: true } || catalog.Server != ArrActivityTracking.ServerKey(cfg) || catalog.Category != cfg.Category)
            return 0;
        var held = _db.Albums.Where(album => album.ArrInstance == instance && album.Reason == SonarrSearchScope.FileMetadataUnavailable);
        var rows = await held.OrderBy(album => album.ArrId <= cursor).ThenBy(album => album.ArrId)
            .Take(LidarrMetadataRetryBatch).ToArrayAsync(ct);
        if (rows.Length == 0)
        {
            // Recover from a restart between saving verified metadata and closing its issue.
            var raw = await _db.MaintenanceState.AsNoTracking().Where(row => row.Key == LidarrMetadataRecoveryKey(instance))
                .Select(row => row.Data).SingleOrDefaultAsync(ct);
            LidarrMetadataRecoveryReceipt? receipt = null;
            try { if (raw != null) receipt = JsonConvert.DeserializeObject<LidarrMetadataRecoveryReceipt>(raw); }
            catch (JsonException) { }
            if (_issues != null && receipt != null && receipt.Server == catalog.Server && receipt.Category == catalog.Category
                && receipt.CatalogVersion == catalog.Version && receipt.CheckedAt < started
                && await _db.OperationalIssues.AsNoTracking().AnyAsync(row => row.ArrInstance == instance
                    && row.Code == "arr.sync.installed-file-metadata" && row.ResolvedAt == null && row.LastObserved < receipt.CheckedAt, ct))
                await ObserveInstalledFileInventoryAsync(instance, 0, complete: true, receipt.CheckedAt, ct);
            return 0;
        }
        using var client = new LidarrClient(cfg.URI, cfg.APIKey, cfg.SkipTLSVerify);
        var result = await RecoverLidarrFileMetadataBatchAsync(instance, cfg, client, rows, ct, reconcileTracks: true);
        if (_config.IsOperationCurrent() && result.Recovered > 0)
            await ObserveInstalledFileInventoryAsync(instance, await held.CountAsync(ct), result.Complete, started, ct);
        return result.Cursor;
    }

    private async Task<(int Recovered, int Cursor, bool Complete)> RecoverLidarrFileMetadataBatchAsync(string instance, ArrInstanceConfig cfg,
        LidarrClient client, IReadOnlyList<AlbumFilesModel> rows, CancellationToken ct, bool reconcileTracks = false)
    {
        if (rows.Count == 0) return (0, 0, false);
        using var observation = FailureObservation.Begin();
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(60));
        var token = budget.Token;
        var started = DateTime.UtcNow;
        var revision = _config.GetComponentRevision(instance);
        var expectedCatalog = await SearchCatalogState.ReadAsync(_db, SearchCatalogState.ObservationKey(instance), ct);
        if (expectedCatalog == null || expectedCatalog.Server != ArrActivityTracking.ServerKey(cfg) || expectedCatalog.Category != cfg.Category)
            return (0, 0, false);
        bool ConfigurationCurrent() => _config.IsOperationCurrent() && _config.GetLatestComponentRevision(instance) == revision;
        var albumEntryIds = rows.Select(row => row.EntryId).ToArray();
        // Full sync reconciles its complete track catalog afterwards. Periodic recovery must update
        // only already-known tracks with the album or leave the change for that full sync.
        var storedTracks = reconcileTracks ? (await _db.Tracks.Where(track => track.ArrInstance == instance
            && albumEntryIds.Contains(track.AlbumId)).ToArrayAsync(ct)).ToLookup(track => track.AlbumId) : null;
        var trackRepairs = new Dictionary<int, LidarrTrackRepair[]>();
        var recovered = 0;
        var cursor = 0;
        try
        {
            var profiles = (await client.ReadQualityProfileInventoryAsync(token)).RequireVerified().ToDictionary(profile => profile.Id);
            var artists = new Dictionary<int, LidarrArtist?>();
            var tracks = new Dictionary<int, ILookup<int, int?>?>();
            foreach (var row in rows)
            {
                if (token.IsCancellationRequested || !_config.IsOperationCurrent()) break;
                cursor = row.ArrId;
                try
                {
                    if (row.ArrId <= 0 || row.ArtistId <= 0 || string.IsNullOrWhiteSpace(row.ForeignAlbumId)) continue;
                    var current = await client.ReadAlbumAsync(row.ArrId, token);
                    if (current.ArtistId != row.ArtistId || current.ForeignAlbumId != row.ForeignAlbumId
                        || current.Monitored != row.Monitored || current.ReleaseDate != row.ReleaseDate) continue;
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
                        || (current.QualityProfileId ?? artist.QualityProfileId) != row.QualityProfileId
                        || !profiles.TryGetValue(artist.QualityProfileId, out var profile)) continue;

                    var files = await client.GetTrackFilesByAlbumAsync(row.ArrId, token);
                    if (files.Any(file => file.AlbumId != row.ArrId || file.ArtistId != row.ArtistId)) continue;
                    var stats = current.Statistics;
                    var advertised = stats?.TrackFileCount;
                    Dictionary<int, (bool HasFile, int? TrackFileId)>? observedTracks = null;
                    var localTracks = storedTracks?[row.EntryId].ToArray();
                    if (reconcileTracks)
                    {
                        var nativeTracks = await client.GetTracksAsync(row.ArrId, token, row.ArtistId, requireFileState: true);
                        if (nativeTracks.Count == 0 || localTracks == null || localTracks.Length != nativeTracks.Count
                            || localTracks.Any(track => track.ArrId <= 0 || _db.Entry(track).State != EntityState.Unchanged)
                            || !localTracks.Select(track => track.ArrId).ToHashSet().SetEquals(nativeTracks.Select(track => track.Id))
                            || !ArrCatalogInventory.LidarrFileLinksMatch(advertised, nativeTracks.Select(track => track.TrackFileId), files.Select(file => file.Id))) continue;
                        observedTracks = nativeTracks.ToDictionary(track => track.Id, track => (track.HasFile, track.TrackFileId));
                    }
                    else if (advertised == null || advertised != files.Count || advertised == 0)
                    {
                        if (!tracks.TryGetValue(row.ArtistId, out var links))
                        {
                            tracks[row.ArtistId] = null;
                            var inventory = await client.GetTracksAsync(ct: token, artistId: row.ArtistId);
                            if (inventory.Any(track => track.ArtistId != row.ArtistId)) continue;
                            tracks[row.ArtistId] = links = inventory.ToLookup(track => track.AlbumId, track => track.TrackFileId);
                        }
                        if (links == null || !links[row.ArrId].Any()
                            || !ArrCatalogInventory.LidarrFileLinksMatch(advertised, links[row.ArrId], files.Select(file => file.Id))) continue;
                    }

                    // The single album resource is cheap to verify again after its files/links.
                    // Do not turn another concurrent Lidarr refresh into a false recovery.
                    var final = await client.ReadAlbumAsync(row.ArrId, token);
                    var finalArtist = final.Artist ?? await client.GetArtistAsync(row.ArtistId, token);
                    if (final.ArtistId != current.ArtistId || final.ForeignAlbumId != current.ForeignAlbumId
                        || final.Monitored != current.Monitored || final.ReleaseDate != current.ReleaseDate
                        || final.QualityProfileId != current.QualityProfileId
                        || finalArtist == null || finalArtist.Id != artist.Id || finalArtist.QualityProfileId != artist.QualityProfileId
                        || final.Statistics?.TrackFileCount != advertised || final.Statistics?.PercentOfTracks != stats?.PercentOfTracks)
                        continue;
                    if (observedTracks != null)
                    {
                        var finalTracks = await client.GetTracksAsync(row.ArrId, token, row.ArtistId, requireFileState: true);
                        if (finalTracks.Count != observedTracks.Count || finalTracks.Any(track => !observedTracks.TryGetValue(track.Id, out var link)
                            || link != (track.HasFile, track.TrackFileId))) continue;
                    }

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
                    if (!ConfigurationCurrent()) break;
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
                    if (observedTracks != null && localTracks != null)
                    {
                        trackRepairs[row.EntryId] = localTracks.Select(track => new LidarrTrackRepair(track, track.HasFile, track.TrackFileId)).ToArray();
                        foreach (var track in localTracks)
                            (track.HasFile, track.TrackFileId) = observedTracks[track.ArrId];
                    }
                    recovered++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Lidarr installed metadata remains unavailable after recheck: {Reason}", DiagnosticText.Error(ex));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Lidarr installed metadata recheck deferred: {Reason}", DiagnosticText.Error(ex));
        }
        if (recovered == 0) return (0, cursor, false);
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
            var latestTracks = reconcileTracks ? (await _db.Tracks.AsNoTracking().Where(track => track.ArrInstance == instance
                && ids.Contains(track.AlbumId)).ToArrayAsync(writeToken)).ToLookup(track => track.AlbumId) : null;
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
                if (reconcileTracks)
                {
                    var currentTracks = latestTracks![row.EntryId].ToDictionary(track => track.EntryId);
                    if (!trackRepairs.TryGetValue(row.EntryId, out var repairs) || currentTracks.Count != repairs.Length
                        || repairs.Any(repair => !currentTracks.TryGetValue(repair.Row.EntryId, out var track) || !repair.Matches(track)))
                    {
                        await DiscardAsync(row, writeToken);
                        continue;
                    }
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
            _restartCoordinator.RecordDatabaseSuccess();
            await WorkerHistory.RecordBatchAsync(result.History);
        }
        else foreach (var row in candidates) await DiscardAsync(row, ct);
        return (result.Count, cursor, result.Complete);
    }
}
