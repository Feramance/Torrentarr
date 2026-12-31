using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// Original import history and payload stamps remain immutable. This optional
// proof describes the presently installed and hash-checked payload only.
internal sealed record CurrentImportContentProof(string SourceStamp, string DestinationStamp, string Destination,
    int MovieFileId, long Length, long CheckedAt, string CheckToken);

public partial class ArrImportService
{
    internal const string ImportPayloadRecoveryKind = "ImportPayload";
    private sealed record PayloadCheck(string ReceiptDigest, long ObservedAt, string Endpoint, long AddedOn,
        string NativeSource, string Destination, int MovieFileId, string SourceStamp, string DestinationStamp, long Length,
        long ComparedBytes = 0, bool Mismatch = false, long? CheckedAt = null, string? CheckToken = null, long NextAttemptAt = 0);
    private sealed record InstalledMovieFile(int Id, string Path, long Size);
    private sealed record PayloadDueCursor(long NextAttemptAt, long? ObservedAt, string Key);
    private sealed class PayloadDueRow
    {
        public string Key { get; set; } = "";
        public string Data { get; set; } = "";
        public long NextAttemptAt { get; set; }
        public long? ObservedAt { get; set; }
    }

    private static string PayloadCheckKey(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash,
        "endpoint:" + torrent.EndpointBinding + ":" + torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|import-payload-proof");
    private static string ReceiptDigest(string json) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json)));

    private static PayloadCheck? ReadPayloadCheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!TorrentLibraryIdentity.IsBound(torrent) || MaintenancePersistence.ReadRaw(db, PayloadCheckKey(torrent)) is not { } raw) return null;
        return ParsePayloadCheck(torrent, raw);
    }

    private static PayloadCheck? ParsePayloadCheck(TorrentInfo torrent, string raw)
    {
        if (!TorrentLibraryIdentity.IsBound(torrent)) return null;
        try
        {
            var state = JsonConvert.DeserializeObject<PayloadCheck>(raw);
            return state is { ObservedAt: > 0, MovieFileId: > 0, Length: > 0, ComparedBytes: >= 0 }
                && state.ObservedAt <= DateTime.UtcNow.Ticks && state.NextAttemptAt >= 0
                && state.NextAttemptAt <= DateTime.UtcNow.AddHours(1).Ticks && state.AddedOn == torrent.AddedOn && state.Endpoint == torrent.EndpointBinding
                && QueueReceiptEndpointScope.Known(state.ReceiptDigest) && QueueReceiptEndpointScope.Known(state.SourceStamp)
                && QueueReceiptEndpointScope.Known(state.DestinationStamp) && state.ComparedBytes <= state.Length
                && !string.IsNullOrEmpty(state.NativeSource) && !string.IsNullOrEmpty(state.Destination)
                && (state.CheckedAt == null && state.CheckToken == null && state.ComparedBytes == 0
                    || state.CheckedAt is { } checkedAt && checkedAt >= state.ObservedAt && checkedAt <= DateTime.UtcNow.Ticks
                    && Guid.TryParseExact(state.CheckToken, "N", out _))
                ? state : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool HasPendingCurrentProof(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || !config.IsOperationCurrent() || ReadPayloadCheck(db, torrent) is not { Mismatch: false } state
            || MaintenancePersistence.ReadRaw(db, ImportPlanReceipt.Key(torrent)) is not { } raw || ReceiptDigest(raw) != state.ReceiptDigest)
            return false;
        try
        {
            var receipt = ImportPlanReceipt.Parse(raw);
            return receipt.Type == "radarr" && receipt.State == "confirmed" && receipt.AddedOn == torrent.AddedOn
                && (receipt.ClientEndpointBinding == torrent.EndpointBinding || receipt.ClientEndpointBinding == null)
                && receipt.Client.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                && ImportPathEquals(receipt.SavePath, torrent.SavePath) && ImportPathEquals(receipt.ContentPath, torrent.ContentPath)
                && config.ArrInstances.TryGetValue(receipt.Instance, out var arr) && arr.Managed && !arr.SearchOnly
                && HasImportReceiptScope(receipt, torrent, receipt.Instance, arr) && CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, torrent);
        }
        catch (InvalidDataException) { return false; }
    }

    internal static async Task ObservePayloadChecksAsync(TorrentarrDbContext db, TorrentarrConfig config, string clientId,
        IReadOnlyList<TorrentInfo> torrents, DateTimeOffset observed, CancellationToken ct, Microsoft.Extensions.Logging.ILogger logger)
    {
        if (!db.Database.IsSqlite()) return;
        var prefix = clientId.ToUpperInvariant() + "|";
        var keys = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.EndsWith("|recovery:" + ImportPayloadRecoveryKind))
            .Select(row => row.Key).ToArrayAsync(ct);
        var hashes = keys.Select(key => key.Split('|')[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0 || config.GetTorrentClient(clientId) is not { } settings) return;
        foreach (var torrent in torrents.Where(torrent => hashes.Contains(torrent.Hash)))
        {
            torrent.ClientInstanceId = clientId;
            try
            {
                var incident = MaintenanceRecovery.Read(db, torrent, ImportPayloadRecoveryKind);
                if (incident.RequestedAt == null) continue;
                // Continue observing already dispatched native checks even if the
                // original import/configuration proof has since changed.
                await MaintenanceRecovery.ObserveAsync(db, torrent, ImportPayloadRecoveryKind, false, settings.Maintenance.ErrorRecovery,
                    observed, ct, logger);
                if (!HasPendingCurrentProof(db, config, torrent) || ReadPayloadCheck(db, torrent) is not { CheckedAt: null } state) continue;
                incident = MaintenanceRecovery.Read(db, torrent, ImportPayloadRecoveryKind);
                if (!IsCompleteImportedPayload(torrent) || ConfirmedNativeCheck(incident, state) is not { } checkedAt) continue;
                var key = PayloadCheckKey(torrent);
                var raw = MaintenancePersistence.ReadRaw(db, key);
                if (raw == null || ReadPayloadCheck(db, torrent) != state) continue;
                var next = JsonConvert.SerializeObject(state with { CheckedAt = checkedAt, CheckToken = incident.DispatchToken, NextAttemptAt = 0 });
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                if (!config.IsOperationCurrent() || !HasPendingCurrentProof(db, config, torrent)) continue;
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={raw}", ct);
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or JsonException)
            { Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(logger, "Import payload check observation deferred ({ErrorType}); evidence retained", ex.GetType().Name); }
        }
    }

    private static long? ConfirmedNativeCheck(RecoveryIncident incident, PayloadCheck state)
        => incident.RequestedAt is { } requested && requested.UtcTicks >= state.ObservedAt
            && incident.CompletedAt is { } completed && incident.DispatchConfirmed == true && incident.FullCheckObserved
            && MaintenanceRecovery.HasOrderedCheckEvidence(incident) && incident.Stage == "checked"
            && Guid.TryParseExact(incident.DispatchToken, "N", out _) ? completed.UtcTicks : null;

    private static async Task<InstalledMovieFile?> ReadInstalledMovieFileAsync(IArrImportClient client, int movieId, CancellationToken ct)
    {
        async Task<JToken> Read(string resource) => await client.ReadImportAsync(resource, ct);
        var movie = await ReadFormatResourceAsync(Read, "movie", movieId);
        if (await ReadMovieFileIdAsync(Read, movie, movieId) is not (> 0 and var fileId)
            || await Read($"moviefile/{fileId}") is not JObject file || !ExactFileOwner(file, fileId, "movieId", movieId)
            || file["size"]?.Type != JTokenType.Integer || file.Value<long>("size") <= 0) return null;
        var path = file.Value<string>("path");
        if (!NativeClientPath.TryNormalize(path, out var resolved)
            && (!NativeClientPath.TryNormalize(movie.Value<string>("path"), out var moviePath)
                || !NativeClientPath.TryJoin(moviePath, file.Value<string>("relativePath") ?? "", out resolved))) return null;
        return new(fileId, resolved, file.Value<long>("size"));
    }

    private static string? VerifiedLocalImportPath(TorrentClientInstanceConfig settings, string native, bool library)
    {
        var mapper = new PathMappingService();
        var mapped = mapper.Resolve(native, settings.Maintenance.PathMappings);
        if (mapped.LocalPath != null && mapped.LocalRoot != null
            && mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot, true) == null)
            return Path.GetFullPath(mapped.LocalPath);
        if (!library || !Path.IsPathFullyQualified(native)) return null;
        var direct = Path.GetFullPath(native);
        foreach (var root in settings.Maintenance.Hardlinks.LibraryRoots)
            if (mapper.ValidateLocalPath(direct, root, true) == null) return direct;
        return null;
    }

    internal static string? CurrentFileStamp(string path, long expectedSize, Microsoft.Win32.SafeHandles.SafeFileHandle? opened = null)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != expectedSize || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
            // Do not assume identity support on a remote or changing filesystem.
            var identity = RecycleFileIdentity.ReadVersionedIndependentFile(path, opened);
            var length = opened == null ? info.Length : RandomAccess.GetLength(opened);
            var modified = opened == null ? info.LastWriteTimeUtc : File.GetLastWriteTimeUtc(opened);
            return identity == null || length != expectedSize ? null : ImportFingerprint(Path.GetFullPath(path), length, modified.Ticks, identity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static async Task<bool> VerifyCurrentImportProofAsync(TorrentarrConfig config, ImportPlanReceipt receipt,
        ImportPlanFile file, string localSource, long length, CancellationToken ct)
    {
        if (file.CurrentContentProof is not { } proof || receipt.Type != "radarr" || file.State != "confirmed"
            || file.MediaIds.Length != 1 || proof.Length != length || proof.MovieFileId <= 0 || !config.IsOperationCurrent()
            || CurrentFileStamp(localSource, length) != proof.SourceStamp
            || config.GetTorrentClient(receipt.Client) is not { } settings || config.ArrInstances.GetValueOrDefault(receipt.Instance) is not { } arr
            || ArrActivityTracking.ServerKey(arr) != receipt.Server) return false;
        using var api = ArrImportClient.Create(arr);
        var installed = await ReadInstalledMovieFileAsync(api, file.MediaIds[0], ct);
        return installed is { } current && current.Id == proof.MovieFileId && current.Size == length
            && current.Path == proof.Destination && VerifiedLocalImportPath(settings, current.Path, library: true) is { } localDestination
            && CurrentFileStamp(localDestination, length) == proof.DestinationStamp
            && CurrentFileStamp(localSource, length) == proof.SourceStamp && config.IsOperationCurrent();
    }

    private async Task<bool> TryRecoverChangedRadarrPayloadAsync(string key, string original, ImportPlanReceipt receipt,
        TorrentInfo torrent, ArrInstanceConfig arr, IArrImportClient api, JArray history, DateTimeOffset observedHistory,
        long historySince, CancellationToken ct, bool backgroundReproof = false)
    {
        if (receipt.Type != "radarr" || receipt.Files is not [var file] || file.MediaIds.Length != 1
            || string.IsNullOrWhiteSpace(file.NativeOwnedPath) || torrent.EndpointBinding == null
            || _seedingService == null || _qbitManager.GetClient(torrent.ClientInstanceId) is not { } client
            || SharedStorageGuard.IsShared(_dbContext, torrent)
            || await ReadInstalledMovieFileAsync(api, file.MediaIds[0], ct) is not { } installed
            || _config.GetTorrentClient(torrent.ClientInstanceId) is not { } settings) return false;
        var operation = new ArrActivityOperation
        {
            Type = receipt.Type,
            DownloadId = torrent.Hash,
            SubmittedAt = Math.Max(historySince, Math.Max(file.SubmittedAt, file.HistoryNotBefore))
        };
        var destinations = history.OfType<JObject>().Where(item => ArrActivityCollector.PositiveImport(item, operation, observedHistory)
            && MatchesImportMedia(item, receipt.Type, file, file.MediaIds[0])
            && item["data"]?["droppedPath"]?.Value<string>() is { } dropped
            && (ExternalImportSourceMatches(file, dropped) || file.MappedHistorySource is { } mapped && QueuePayloadPath(dropped) == mapped.DroppedPath))
            .Select(item => item["data"]?["importedPath"]?.Value<string>())
            .Select(path => NativeClientPath.TryNormalize(path, out var exact) ? exact : null).Distinct(StringComparer.Ordinal).ToArray();
        if (destinations is not [var destination] || destination != installed.Path
            || VerifiedLocalImportPath(settings, file.NativeOwnedPath, library: false) is not { } source
            || VerifiedLocalImportPath(settings, installed.Path, library: true) is not { } localDestination
            || SafeDeletionService.OrphanReferenceComparer.Equals(source, localDestination)
            || CurrentFileStamp(source, installed.Size) is not { } sourceStamp
            || CurrentFileStamp(localDestination, installed.Size) is not { } destinationStamp) return false;
        var nativeFiles = await client.GetTorrentFilesAsync(torrent.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(torrent, nativeFiles) || !nativeFiles.Any(native => native.Priority > 0
                && native.Progress == 1 && native.Size == installed.Size && TryImportFilePath(torrent, native.Name, out _, out var path)
                && NativeClientPath.TryNormalize(path, out var actual) && NativeClientPath.TryNormalize(file.NativeOwnedPath, out var expected) && actual == expected))
            return false;

        var checkKey = PayloadCheckKey(torrent);
        var before = MaintenancePersistence.ReadRaw(_dbContext, checkKey);
        var state = ReadPayloadCheck(_dbContext, torrent);
        var digest = ReceiptDigest(original);
        if (state == null || state.ReceiptDigest != digest || state.NativeSource != file.NativeOwnedPath || state.Destination != installed.Path
            || state.MovieFileId != installed.Id || state.SourceStamp != sourceStamp || state.DestinationStamp != destinationStamp || state.Length != installed.Size)
        {
            state = new(digest, DateTime.UtcNow.Ticks, torrent.EndpointBinding, torrent.AddedOn, file.NativeOwnedPath,
                installed.Path, installed.Id, sourceStamp, destinationStamp, installed.Size);
            if (!await SavePayloadCheckAsync(state, before)) return false;
            before = JsonConvert.SerializeObject(state);
        }
        if (state.Mismatch) return false;
        if (!state.CheckedAt.HasValue)
        {
            var incident = MaintenanceRecovery.Read(_dbContext, torrent, ImportPayloadRecoveryKind);
            if (ConfirmedNativeCheck(incident, state) is { } checkedAt)
            {
                state = state with { CheckedAt = checkedAt, CheckToken = incident.DispatchToken };
                if (!await SavePayloadCheckAsync(state, before)) return false;
                before = JsonConvert.SerializeObject(state);
            }
            else
            {
                if (!backgroundReproof || incident.Stage is "requested" or "checking" or "unconfirmed") return false;
                if (!await _seedingService.HnrAllowsDeleteAsync(torrent, "verify changed imported payload", ct)) return false;
                await MaintenanceRecovery.RequestWithResultAsync(_dbContext, _config, _qbitManager, client, torrent, ImportPayloadRecoveryKind,
                    settings.Maintenance.ErrorRecovery, ct,
                    async (current, token) => HasPendingCurrentProof(_dbContext, _config, current)
                        && await _seedingService.HnrAllowsDeleteAsync(current, "verify changed imported payload", token));
                return false;
            }
        }
        if (!backgroundReproof) return false;
        // Keep only a bounded amount of data in memory and make byte comparison resumable.
        var comparison = await ComparePayloadChunkAsync(source, localDestination, state.Length, state.ComparedBytes,
            state.SourceStamp, state.DestinationStamp, ct);
        if (comparison is not { } compared) return false;
        if (CurrentFileStamp(source, installed.Size) != sourceStamp || CurrentFileStamp(localDestination, installed.Size) != destinationStamp
            || !await HasUnambiguousImportSourceAsync(torrent, ct, current => IsCompleteImportedPayload(current)
                && ImportSourceMatches(torrent, current, requireComplete: true) && SameNativeSpelling(torrent, current))) return false;
        var next = state with
        {
            ComparedBytes = compared < 0 ? state.ComparedBytes : compared,
            Mismatch = compared < 0,
            NextAttemptAt = DateTime.UtcNow.AddSeconds(15).Ticks
        };
        if (next != state && !await SavePayloadCheckAsync(next, before)) return false;
        if (next.Mismatch || next.ComparedBytes != next.Length) return false;
        file.CurrentContentProof = new(sourceStamp, destinationStamp, installed.Path, installed.Id, installed.Size,
            next.CheckedAt!.Value, next.CheckToken!);
        return await VerifyCurrentImportProofAsync(_config, receipt, file, source, installed.Size, ct);

        async Task<bool> SavePayloadCheckAsync(PayloadCheck candidate, string? expected)
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!_config.IsOperationCurrent() || MaintenancePersistence.ReadRaw(_dbContext, key) != original) return false;
            var data = JsonConvert.SerializeObject(candidate);
            return (expected == null
                ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({checkKey}, {data})", ct)
                : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={checkKey} AND Data={expected}", ct)) == 1;
        }
    }

    // Full global ownership verification can take minutes on large installations.
    // The normal Arr worker only records the evidence; this dedicated recovery
    // loop processes one due exact checkpoint without delaying torrent cycles.
    internal async Task RunPendingPayloadCheckAsync(CancellationToken ct)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        var clients = _config.GetAllTorrentClients().Keys.ToDictionary(id => id.ToUpperInvariant(), StringComparer.Ordinal);
        var reachable = JsonConvert.SerializeObject(clients.Select(pair => (pair.Key, Client: _qbitManager.GetClient(pair.Value)))
            .Where(pair => pair.Client is RegisteredTorrentClient { EndpointBinding: not null })
            .Select(pair => new { Client = pair.Key, Endpoint = ((RegisteredTorrentClient)pair.Client!).EndpointBinding }));
        var now = DateTime.UtcNow.Ticks;
        const string cursorKey = "monitor:import-payload-check-cursor:v1";
        var cursor = SharedStorageGuard.ReadRecoveryCursor(_dbContext, cursorKey, out var originalCursor);
        Task<MaintenanceState[]> Page(string after) => _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state WHERE substr(Key,-21)='|import-payload-proof' AND Key>{after}
            ORDER BY Key LIMIT 8
            """).AsNoTracking().ToArrayAsync(ct);
        var history = await Page(cursor);
        if (history.Length == 0 && cursor.Length > 0) history = await Page("");
        async Task<bool> ProcessAsync(string checkpointKey, string checkpointRaw, bool historical)
        {
            var parts = checkpointKey.Split('|');
            if (parts.Length != 4 || !clients.TryGetValue(parts[0], out var id)
                || !parts[2].StartsWith("endpoint:", StringComparison.Ordinal)) return false;
            var endpointParts = parts[2]["endpoint:".Length..].Split(':');
            if (endpointParts.Length != 2 || !QueueReceiptEndpointScope.Known(endpointParts[0])
                || !long.TryParse(endpointParts[1], out var added) || added <= 0) return false;
            var target = new TorrentInfo { ClientInstanceId = id, Hash = parts[1], EndpointBinding = endpointParts[0], AddedOn = added };
            if (checkpointKey != PayloadCheckKey(target) || ParsePayloadCheck(target, checkpointRaw) is not { } state) return false;
            var savedReceipt = MaintenancePersistence.ReadRaw(_dbContext, ImportPlanReceipt.Key(target));
            if (savedReceipt == null || ReceiptDigest(savedReceipt) != state.ReceiptDigest)
            {
                await _dbContext.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={checkpointKey} AND Data={checkpointRaw}", ct);
                return false; // The dispatched-check and original import receipts remain untouched.
            }
            if (historical != state.Mismatch || state.NextAttemptAt > now) return false;
            ct.ThrowIfCancellationRequested();
            if (_qbitManager.GetClient(target.ClientInstanceId) is not RegisteredTorrentClient { EndpointBinding: { } binding } client
                || binding != target.EndpointBinding) return false;
            var next = JsonConvert.SerializeObject(state with { NextAttemptAt = DateTime.UtcNow.AddMinutes(10).Ticks });
            using (ConfigMutationGuard.EnterActionAdmission(ct))
            {
                if (!_config.IsOperationCurrent()) return true;
                if (await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={checkpointKey} AND Data={checkpointRaw}", ct) != 1)
                    return false;
            }
            try
            {
                var current = await client.GetTorrentAsync(target.Hash, ct);
                if (!_config.IsOperationCurrent() || !ReferenceEquals(_qbitManager.GetClient(target.ClientInstanceId), client)) return false;
                if (current == null || current.EndpointBinding == target.EndpointBinding && HashMatches(current.Hash, target.Hash)
                    && current.AddedOn > 0 && current.AddedOn != target.AddedOn)
                {
                    // Verified absence or a positively different incarnation on
                    // the same endpoint retires only this auxiliary checkpoint.
                    // The original import and independently dispatched check remain durable.
                    using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                    if (_config.IsOperationCurrent() && ReferenceEquals(_qbitManager.GetClient(target.ClientInstanceId), client))
                        await _dbContext.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={checkpointKey} AND Data={next}", ct);
                    return false;
                }
                if (state.Mismatch || current.AddedOn != target.AddedOn || current.EndpointBinding != target.EndpointBinding || !HashMatches(current.Hash, target.Hash)) return false;
                current.ClientInstanceId = target.ClientInstanceId;
                if (!HasPendingCurrentProof(_dbContext, _config, current)
                    || SharedStorageGuard.IsShared(_dbContext, current)
                    || MaintenanceRecovery.Read(_dbContext, current, ImportPayloadRecoveryKind).Stage is "requested" or "checking" or "unconfirmed") return false;
                var key = ImportPlanReceipt.Key(current);
                if (MaintenancePersistence.ReadRaw(_dbContext, key) is not { } raw) return false;
                var receipt = ImportPlanReceipt.Parse(raw);
                if (!_config.ArrInstances.TryGetValue(receipt.Instance, out var arr)) return false;
                await TryBindLegacyConfirmedImportAsync(key, raw, receipt, current, arr, DateTimeOffset.UnixEpoch, ct,
                    allowCurrentReproof: true, backgroundReproof: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or System.Data.Common.DbException or JsonException or UnauthorizedAccessException)
            { _logger.LogDebug("Scoped import content proof deferred ({ErrorType}); the next independent checkpoint remains eligible", ex.GetType().Name); }
            return false;
        }
        foreach (var row in history)
        {
            if (!MaintenancePersistence.TryCommitInspectionCursor(_dbContext, cursorKey, originalCursor, row.Key)) break;
            if (cursor != row.Key)
            {
                originalCursor = MaintenancePersistence.ReadRaw(_dbContext, cursorKey);
                cursor = row.Key;
            }
            if (await ProcessAsync(row.Key, row.Data, historical: true)) return;
        }

        // Match the exact due sort in the cursor; advance only through rows actually
        // attempted. Malformed evidence is retained but cannot starve the next row.
        const string dueCursorKey = "monitor:import-payload-due-cursor:v1";
        var duePosition = SharedStorageGuard.ReadRecoveryCursor(_dbContext, dueCursorKey, out var dueOriginal);
        PayloadDueCursor? after = null;
        try { if (duePosition.Length > 0) after = JsonConvert.DeserializeObject<PayloadDueCursor>(duePosition); }
        catch (JsonException) { } // The old key-only cursor carries no protection authority.
        if (after is not { NextAttemptAt: >= 0, Key.Length: > 0 } || after.ObservedAt is < 0) after = null;
        Task<PayloadDueRow[]> DuePage(PayloadDueCursor? position) => _dbContext.Database.SqlQuery<PayloadDueRow>($"""
            SELECT candidate.Key, candidate.Data, candidate.NextAttemptAt, candidate.ObservedAt FROM (
                SELECT candidate.Key, candidate.Data,
                    CASE WHEN json_valid(Data) THEN COALESCE(json_extract(Data,'$.NextAttemptAt'),0) END AS NextAttemptAt,
                    CASE WHEN json_valid(Data) THEN json_extract(Data,'$.ObservedAt') END AS ObservedAt
                FROM torrentarr_maintenance_state candidate
                WHERE substr(candidate.Key,-21)='|import-payload-proof'
                    AND CASE WHEN json_valid(Data) THEN COALESCE(json_extract(Data,'$.Mismatch'),0) ELSE 1 END=0
                    AND CASE WHEN json_valid(Data) THEN COALESCE(json_type(Data,'$.NextAttemptAt'),'null') IN ('integer','null')
                        AND COALESCE(json_type(Data,'$.ObservedAt'),'null') IN ('integer','null') END
                    AND EXISTS (SELECT 1 FROM json_each({reachable}) scope
                        WHERE json_extract(scope.value,'$.Client')=substr(candidate.Key,1,instr(candidate.Key,'|')-1)
                        AND CASE WHEN json_valid(candidate.Data) THEN json_extract(candidate.Data,'$.Endpoint') END=json_extract(scope.value,'$.Endpoint'))
            ) candidate
            WHERE candidate.NextAttemptAt BETWEEN 0 AND {now} AND COALESCE(candidate.ObservedAt,0)>=0
                AND ({position == null} OR candidate.NextAttemptAt>{(position == null ? 0 : position.NextAttemptAt)}
                    OR candidate.NextAttemptAt={(position == null ? 0 : position.NextAttemptAt)} AND
                        (COALESCE(candidate.ObservedAt,-1)>{position?.ObservedAt ?? -1}
                         OR COALESCE(candidate.ObservedAt,-1)={position?.ObservedAt ?? -1} AND candidate.Key>{position?.Key ?? ""}))
            ORDER BY candidate.NextAttemptAt, candidate.ObservedAt, candidate.Key LIMIT 8
            """).ToArrayAsync(ct);
        var due = await DuePage(after);
        if (due.Length == 0 && after != null) due = await DuePage(null);
        foreach (var row in due)
        {
            var position = JsonConvert.SerializeObject(new PayloadDueCursor(row.NextAttemptAt, row.ObservedAt, row.Key));
            if (!MaintenancePersistence.TryCommitInspectionCursor(_dbContext, dueCursorKey, dueOriginal, position)) break;
            if (position != duePosition)
            {
                dueOriginal = MaintenancePersistence.ReadRaw(_dbContext, dueCursorKey);
                duePosition = position;
            }
            if (await ProcessAsync(row.Key, row.Data, historical: false)) return;
        }
    }

    internal static async Task<long?> ComparePayloadChunkAsync(string source, string destination, long length, long comparedBytes,
        string sourceStamp, string destinationStamp, CancellationToken ct)
    {
        if (length <= 0 || comparedBytes < 0 || comparedBytes > length) return null;
        await using var a = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var b = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        bool SameVersions() => CurrentFileStamp(source, length, a.SafeFileHandle) == sourceStamp
            && CurrentFileStamp(destination, length, b.SafeFileHandle) == destinationStamp;
        if (!SameVersions()) return null;
        var sourceIdentity = RecycleFileIdentity.ReadVersionedIndependentFile(source, a.SafeFileHandle);
        var destinationIdentity = RecycleFileIdentity.ReadVersionedIndependentFile(destination, b.SafeFileHandle);
        if (sourceIdentity != null && sourceIdentity == destinationIdentity)
            return SameVersions() ? length : null;
        a.Position = b.Position = comparedBytes;
        var left = new byte[1 << 20];
        var right = new byte[1 << 20];
        var remaining = Math.Min(64L << 20, length - comparedBytes);
        var position = comparedBytes;
        while (remaining > 0)
        {
            var count = (int)Math.Min(remaining, left.Length);
            await a.ReadExactlyAsync(left.AsMemory(0, count), ct);
            await b.ReadExactlyAsync(right.AsMemory(0, count), ct);
            if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count))) return SameVersions() ? -1 : null;
            position += count; remaining -= count;
        }
        return SameVersions() ? position : null;
    }
}
