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
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    private const string MissingQueueOutputPath = "An Arr queue row for this hash has no verifiable full output path.";
    internal const string VerifiedQueueRoute = "The Arr queue row was matched to its reported download client and hash.";
    internal const string VerifiedQueueAbsence = "The Arr queue no longer contains this download.";
    private sealed record StalledQueueAction(string Arr, string Server, string Category, long AddedOn,
        string ClientEndpoint, string Client, string Hash, string TorrentCategory, int[] Rows, SearchCandidate[] Candidates, bool Replace, string Stage,
        string? ContentPath = null, bool RequireStall = true, int? InFlightRow = null, int[]? ConfirmedRows = null, Dictionary<int, string>? QueueEvidence = null, string? ActionId = null, bool UnregisteredDownload = false,
        bool RequireClientRoute = false, bool AttributionPending = false, string? ArrType = null, bool ConfiguredQueueRejection = false, string? NativeEndpointBinding = null);

    private static string StalledQueueKey(TorrentInfo torrent) => QueueReceiptEndpointScope.Key(torrent, "stalled-queue");

    private static string LegacyStalledQueueKey(TorrentInfo torrent) =>
        QueueReceiptEndpointScope.LegacyKey(torrent, "stalled-queue");

    private static string StalledQueueServerKey(TorrentInfo torrent, ArrInstanceConfig arr, bool legacy = false) =>
        (legacy ? LegacyStalledQueueKey(torrent) : StalledQueueKey(torrent)) + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(RadarrSearchReceipt.CanonicalEndpoint(arr.URI))));

    private static IQueryable<Database.Models.MaintenanceState> StalledQueueReceipts(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var key = LegacyStalledQueueKey(torrent);
        var scoped = QueueReceiptEndpointScope.ScopedPrefix(torrent);
        return db.MaintenanceState.AsNoTracking().Where(row => row.Key == key || row.Key.StartsWith(key + ":")
            || row.Key.StartsWith(scoped) && (row.Key.EndsWith("|stalled-queue") || row.Key.Contains("|stalled-queue:")));
    }

    private static StalledQueueAction? ReadStalledQueueReceipt(string key, string raw)
    {
        try
        {
            var action = JsonConvert.DeserializeObject<StalledQueueAction>(raw);
            return action != null && (action.NativeEndpointBinding == null || QueueReceiptEndpointScope.Known(action.NativeEndpointBinding))
                && QueueReceiptEndpointScope.KeyMatches(key, action.NativeEndpointBinding) ? action : null;
        }
        catch (JsonException) { return null; }
    }

    internal static string? CompletedQueueReceiptKey(string key, string raw)
    {
        var parts = key.Split('|');
        if (parts.Length != 3 || parts.Take(2).Any(part => string.IsNullOrWhiteSpace(part) || part != part.ToUpperInvariant())) return null;
        var kind = parts[2];
        string? binding;
        try
        {
            var json = JObject.Parse(raw, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (ArrQueuePaging.HasAmbiguousFields(json)) return null;
            if (kind == "failed-parking")
            {
                var receipt = FailedTorrentReceipt.Parse(raw, key);
                if (receipt.Stage != "done" || receipt.QueueEvidence == null
                    || (receipt.AttemptedQueueIds ?? []).Except(receipt.ConfirmedQueueIds ?? []).Any()
                    || receipt.Blocklist && receipt.QueueIds.Except(receipt.ConfirmedQueueIds ?? []).Any()) return null;
                binding = receipt.NativeEndpointBinding;
            }
            else if (kind == "stalled-queue" || kind.StartsWith("stalled-queue:", StringComparison.Ordinal)
                && QueueReceiptEndpointScope.Known(kind["stalled-queue:".Length..])
                && kind["stalled-queue:".Length..] == kind["stalled-queue:".Length..].ToUpperInvariant())
            {
                var receipt = ReadStalledQueueReceipt(key, raw);
                if (receipt == null || receipt.Stage != "done" || receipt.AddedOn <= 0 || receipt.InFlightRow.HasValue
                    || receipt.AttributionPending || receipt.QueueEvidence == null || receipt.Rows == null
                    || receipt.Rows.Except(receipt.ConfirmedRows ?? []).Any()
                    || !HashMatches(receipt.Client, parts[0]) || !HashMatches(receipt.Hash, parts[1])) return null;
                binding = receipt.NativeEndpointBinding;
            }
            else return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
        // Native endpoint keys are emitted as uppercase digests. Relocating malformed casing
        // without changing the saved evidence would produce a key the preparation scan cannot select.
        return QueueReceiptEndpointScope.Known(binding) && binding == binding?.ToUpperInvariant()
            ? $"{parts[0]}|{parts[1]}|endpoint:{binding}|{kind}" : null;
    }

    private async Task MigrateCompletedQueueReceiptAsync(string key, string data, CancellationToken ct)
    {
        if (CompletedQueueReceiptKey(key, data) is { } target)
            await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE OR IGNORE torrentarr_maintenance_state SET Key={target} WHERE Key={key} AND Data={data}", ct);
    }

    private static bool StalledQueueEndpointMatches(StalledQueueAction action, TorrentInfo torrent, TorrentClientInstanceConfig settings) =>
        HashMatches(action.Hash, torrent.Hash) && HashMatches(action.Client, torrent.ClientInstanceId)
        && (action.NativeEndpointBinding == null ? action.ClientEndpoint == ParkingClientIdentity(settings)
            : QueueReceiptEndpointScope.AppliesToCurrent(action.NativeEndpointBinding, torrent));

    private static bool StalledQueueApplies(StalledQueueAction? action, TorrentInfo torrent) =>
        action == null || !QueueReceiptEndpointScope.Different(action.NativeEndpointBinding, torrent);

    private bool OtherEndpointHasUnconfirmedQueueRows(TorrentInfo torrent, string server, IEnumerable<int> rows, string? ownClaimKey = null)
    {
        if (!QueueReceiptEndpointScope.Known(torrent.EndpointBinding)) return false;
        var ids = rows.ToHashSet();
        if (ids.Count == 0) return false;
        // A previous or unbound torrent endpoint cannot make an in-flight
        // external Arr mutation safe to repeat on the same server and row ID.
        if (FailedTorrentReceipt.Rows(_dbContext, torrent).AsEnumerable()
            .Select(row => FailedTorrentReceipt.Parse(row.Data, row.Key)).Any(receipt => receipt.Server == server
                && (receipt.NativeEndpointBinding == null || QueueReceiptEndpointScope.Different(receipt.NativeEndpointBinding, torrent))
                && (receipt is { Blocklist: false, Stage: "queue", AttemptedQueueIds: null }
                    ? receipt.QueueIds : receipt.AttemptedQueueIds ?? []).Except(receipt.ConfirmedQueueIds ?? []).Any(ids.Contains)))
            return true;
        return StalledQueueReceipts(_dbContext, torrent).Where(row => row.Key != ownClaimKey).AsEnumerable()
            .Select(row => ReadStalledQueueReceipt(row.Key, row.Data)).Any(action => action == null
                || action.Server == server && (action.NativeEndpointBinding == null || QueueReceiptEndpointScope.Different(action.NativeEndpointBinding, torrent))
                && (action.InFlightRow is > 0 ? new[] { action.InFlightRow.Value }
                    : action.Stage is "attempted" or "removed-attempted" ? action.Rows ?? [] : [])
                .Except(action.ConfirmedRows ?? []).Any(ids.Contains));
    }

    private static bool CanDeferStalledQueueAction(StalledQueueAction? action) =>
        action is { InFlightRow: null, AttributionPending: false }
        && (action.NativeEndpointBinding == null || QueueReceiptEndpointScope.Known(action.NativeEndpointBinding))
        && (action.Stage == "done" || action.Stage == "prepared"
            && action.ContentPath != null && action.QueueEvidence != null && action.ConfirmedRows is not { Length: > 0 });

    internal static bool CanDeferStalledQueueIssue(TorrentarrDbContext db, TorrentInfo torrent) =>
        StalledQueueReceipts(db, torrent).AsEnumerable()
            .Select(row => ReadStalledQueueReceipt(row.Key, row.Data))
            .Where(action => StalledQueueApplies(action, torrent)
                && (action == null || torrent.AddedOn <= 0 || action.AddedOn <= 0 || action.AddedOn == torrent.AddedOn))
            .All(action => CanDeferStalledQueueAction(action) && (!QueueReceiptEndpointScope.Known(torrent.EndpointBinding)
                || QueueReceiptEndpointScope.Known(action!.NativeEndpointBinding)));

    internal static bool HasPendingSecondaryQueueAttribution(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite()) return false;
        return StalledQueueReceipts(db, torrent).Where(row => row.Key.Contains("|stalled-queue:"))
            .AsEnumerable().Select(row => ReadStalledQueueReceipt(row.Key, row.Data))
            .Any(action => StalledQueueApplies(action, torrent) && (action == null
                || (torrent.AddedOn <= 0 || action.AddedOn <= 0 || action.AddedOn == torrent.AddedOn)
                    && (action.AttributionPending || action.InFlightRow.HasValue || action.Stage is "attempted" or "removed-attempted")));
    }

    public Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: true, ct);

    public Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, TorrentRemovalIntent intent, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: true, ct, unregisteredDownload: intent == TorrentRemovalIntent.UnregisteredDownload);

    public async Task<bool> VerifyInactiveForContentRejectionAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
    {
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)
            || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)) return false;
        if (!_dbContext.Database.IsSqlite() || !_config.IsOperationCurrent() || !TorrentLibraryIdentity.IsBound(torrent)
            || ImportReceiptScope.HasConflictingLegacyRows(_dbContext, torrent, "import-plan")) return false;
        var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
        var raw = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);
        var plan = raw == null ? null : ImportPlanReceipt.Parse(raw);
        if (plan?.AddedOn != torrent.AddedOn) plan = null;
        if (plan != null && (!HasImportReceiptScope(plan, torrent, instance, arr) || plan.ClientEndpointBinding != torrent.EndpointBinding
            || !plan.IsUndispatchedMediaRejectionPlan() || plan.LegacyPathRisk(torrent))) return false;
        // An old blocked decision is not a recorded dispatch. Reconcile only exact, independently
        // undispatched evidence after checking current Arr history and all associated import queues.
        if (await TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().AnyAsync(ct)
            || await TorrentLibraryIdentity.IncarnationRows(_dbContext, torrent).AsNoTracking().AnyAsync(row => row.Imported
                || row.ImportSubmittedAt != null || row.AutoDeletePendingAddedOn != null, ct)
            || await HasRecordedImportOperationAsync(torrent, ct)
            || !await IsImportInactiveAsync(_config, arr, torrent, ct, includeSecondary: true, registry: _qbitManager)
            ) return false;
        var paths = new string?[] { torrent.ContentPath }.Concat(plan?.Files.SelectMany(file => new[] { file.Path, file.OwnedPath }) ?? []).ToArray();
        foreach (var integration in RemovalImportIntegrations(_config, torrent))
            if (!await HasNoQueueRejectionImportHistoryAsync(integration, torrent, paths, ct)) return false;
        if (!await IsImportInactiveAsync(_config, arr, torrent, ct, includeSecondary: true, registry: _qbitManager)
            || !_config.IsOperationCurrent()) return false;
        using (ConfigMutationGuard.EnterActionAdmission(ct))
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            if (!_config.IsOperationCurrent() || await HasRecordedImportOperationAsync(torrent, ct)
                || await TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().AnyAsync(ct)
                || await TorrentLibraryIdentity.IncarnationRows(_dbContext, torrent).AsNoTracking().AnyAsync(row => row.Imported
                    || row.ImportSubmittedAt != null || row.AutoDeletePendingAddedOn != null, ct)) return false;
            if (await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct) != raw)
                return false;
            if (plan != null && !plan.MediaRejectionReconciled)
            {
                foreach (var file in plan.Files) file.RejectedMediaHistoryPending = false;
                plan.MediaRejectionReconciled = true;
                var reconciled = JsonConvert.SerializeObject(plan);
                if (await _dbContext.MaintenanceState.Where(row => row.Key == key && row.Data == raw)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Data, reconciled), ct) != 1) return false;
            }
            if (ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, TorrentRemovalIntent.RejectedByAllowlist, mediaRejection: true)) return false;
            await transaction.CommitAsync(ct);
        }
        return true;
    }

    public Task PreparePostImportBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: false, ct);

    private async Task PrepareQueueBlocklistAsync(TorrentInfo torrent, string category, bool requireStall, CancellationToken ct, bool unregisteredDownload = false, bool configuredQueueRejection = false)
    {
        if (!_dbContext.Database.IsSqlite() || torrent.AddedOn <= 0) return;
        using var configuration = _config.BeginOperation();
        if (!_config.IsOperationCurrent()) return;
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr) || requireStall && FailedTorrentRouting.Enabled(arr))
            return;

        var legacyKey = LegacyStalledQueueKey(torrent);
        var currentKey = StalledQueueKey(torrent);
        var applicable = (await StalledQueueReceipts(_dbContext, torrent).ToListAsync(ct))
            .Select(row => (row.Key, Action: ReadStalledQueueReceipt(row.Key, row.Data)))
            .Where(row => StalledQueueApplies(row.Action, torrent)
                && (row.Action == null || row.Action.Stage != "done" || row.Action.AddedOn == torrent.AddedOn)).ToArray();
        if (applicable.Any(row => row.Action == null))
        {
            await ReportStalledQueueHoldAsync(torrent, instance, new IOException("An earlier queue action has contradictory or missing endpoint evidence."), ct);
            return;
        }
        string? ExistingKey(ArrInstanceConfig target, params string[] candidates)
        {
            var existing = applicable.Where(row => candidates.Contains(row.Key)).ToArray();
            var server = ArrActivityTracking.ServerKey(target);
            var forServer = existing.Where(row => row.Action == null || row.Action.Server == server).ToArray();
            if (forServer.Length == 1) return forServer[0].Key;
            if (existing.Length == 1) return existing[0].Key;
            if (existing.Length > 1) return null;
            return candidates[0];
        }
        var primaryKey = ExistingKey(arr, currentKey, StalledQueueServerKey(torrent, arr), legacyKey, StalledQueueServerKey(torrent, arr, legacy: true));
        if (primaryKey == null)
        {
            await ReportStalledQueueHoldAsync(torrent, instance, new IOException("Multiple primary queue action receipts require verification."), ct);
            return;
        }
        var primaryPreviouslyPresent = applicable.Any(row => row.Key == primaryKey);
        await PrepareArrQueueBlocklistAsync(torrent, instance, arr, arr, requireStall, unregisteredDownload,
            primaryKey, requireClientRoute: false, ct, configuredQueueRejection, primaryPreviouslyPresent);
        var legacyJson = await ReadParkingReceiptAsync(primaryKey, ct);
        // A terminal receipt may have been relocated after this scan selected its key.
        // Start the next scan from the new key instead of preparing a second server claim.
        if (primaryPreviouslyPresent && legacyJson == null) return;
        var legacy = legacyJson == null ? null : ReadStalledQueueReceipt(primaryKey, legacyJson);
        // The synchronized queue is discovery only. Each matching server must prove
        // its own route with a live queue read before we record or mutate an action.
        var candidates = await QueueArrCandidatesAsync(torrent.Hash, ct);
        var existingServers = (await StalledQueueReceipts(_dbContext, torrent).ToListAsync(ct))
            .Select(row => ReadStalledQueueReceipt(row.Key, row.Data))
            .OfType<StalledQueueAction>()
            .Where(action => StalledQueueApplies(action, torrent) && action.AddedOn == torrent.AddedOn && action.RequireClientRoute && action.Stage == "prepared")
            .Select(action => action.Arr);
        var servers = new HashSet<string>(StringComparer.Ordinal) { RadarrSearchReceipt.CanonicalEndpoint(arr.URI) };
        foreach (var name in candidates.Concat(existingServers).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!_config.IsOperationCurrent()) return;
            if (!_config.ArrInstances.TryGetValue(name, out var other) || !other.Managed || other.SearchOnly
                || string.IsNullOrWhiteSpace(other.URI) || other.URI == "CHANGE_ME" || string.IsNullOrWhiteSpace(other.APIKey)
                || requireStall && FailedTorrentRouting.Enabled(other)
                || !servers.Add(RadarrSearchReceipt.CanonicalEndpoint(other.URI))) continue;
            // Do not create a second receipt if this server was previously the
            // primary integration for this same torrent incarnation.
            if (legacy?.AddedOn == torrent.AddedOn && StalledQueueApplies(legacy, torrent) && (legacy.Server == ArrActivityTracking.ServerKey(other)
                || _config.ArrInstances.TryGetValue(legacy.Arr, out var previously) && legacy.Server == ArrActivityTracking.ServerKey(previously)
                    && RadarrSearchReceipt.CanonicalEndpoint(previously.URI) == RadarrSearchReceipt.CanonicalEndpoint(other.URI)))
                continue;
            var otherKey = ExistingKey(other, StalledQueueServerKey(torrent, other), StalledQueueServerKey(torrent, other, legacy: true));
            if (otherKey == null)
            {
                await ReportStalledQueueHoldAsync(torrent, name, new IOException("Multiple secondary queue action receipts require verification."), ct);
                continue;
            }
            await PrepareArrQueueBlocklistAsync(torrent, name, other, arr, requireStall, unregisteredDownload,
                otherKey, requireClientRoute: true, ct, configuredQueueRejection, applicable.Any(row => row.Key == otherKey));
        }
    }

    private Task<List<string>> QueueArrCandidatesAsync(string downloadId, CancellationToken ct)
    {
        var hash = downloadId.ToUpperInvariant();
        return _dbContext.MovieQueue.Where(row => row.DownloadId != null && row.DownloadId.ToUpper() == hash)
            .Select(row => row.ArrInstance)
            .Union(_dbContext.EpisodeQueue.Where(row => row.DownloadId != null && row.DownloadId.ToUpper() == hash).Select(row => row.ArrInstance))
            .Union(_dbContext.AlbumQueue.Where(row => row.DownloadId != null && row.DownloadId.ToUpper() == hash).Select(row => row.ArrInstance))
            .Union(_dbContext.BookQueue.Where(row => row.DownloadId != null && row.DownloadId.ToUpper() == hash).Select(row => row.ArrInstance))
            .ToListAsync(ct);
    }

    private async Task PrepareArrQueueBlocklistAsync(TorrentInfo torrent, string instance, ArrInstanceConfig arr,
        ArrInstanceConfig lifecycle, bool requireStall, bool unregisteredDownload, string key, bool requireClientRoute,
        CancellationToken ct, bool configuredQueueRejection, bool expectsExisting)
    {
        string? prior = null;
        StalledQueueAction? old = null;
        var readReceipt = false;
        try
        {
            prior = await ReadParkingReceiptAsync(key, ct);
            if (prior == null && expectsExisting) return; // A stale key is not a new queue intent.
            old = prior == null ? null : ReadStalledQueueReceipt(key, prior);
            var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
            if (settings == null || prior != null && (old == null || !StalledQueueEndpointMatches(old, torrent, settings)))
                throw new IOException("An earlier queue action has unverified torrent-client endpoint evidence.");
            if (old != null && old.AddedOn != torrent.AddedOn && !CanDeferStalledQueueAction(old))
                throw new IOException("An earlier torrent incarnation has an uncertain Arr queue outcome.");
            readReceipt = true;
            if (old != null && prior != null && old.NativeEndpointBinding == null && QueueReceiptEndpointScope.Known(torrent.EndpointBinding))
            {
                var client = _qbitManager.GetClient(torrent.ClientInstanceId);
                if (client == null || await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, torrent, ct) == null)
                    throw new IOException("The legacy queue action could not be tied to the current native torrent endpoint.");
                old = old with { NativeEndpointBinding = torrent.EndpointBinding };
                if (!await WriteStalledQueueActionAsync(key, old, prior, ct)) return;
                prior = JsonConvert.SerializeObject(old);
            }
            if (old?.AddedOn == torrent.AddedOn
                && (old.Server != ArrActivityTracking.ServerKey(arr) || old.ArrType != null && !string.Equals(old.ArrType, arr.Type, StringComparison.OrdinalIgnoreCase)
                    || old.Stage != "prepared" || old.InFlightRow.HasValue
                    || old.ConfirmedRows is { Length: > 0 })) return;

            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            var (rows, current, otherRows) = await ReadAttributedQueueAsync(queue, torrent, removed: false, ct, requireClientRoute: requireClientRoute);
            if (!await VerifyQueueBlocklistStateAsync(torrent, lifecycle, current!, requireStall && !unregisteredDownload, ct)) return;
            if (unregisteredDownload && (_seedingService == null || (await _seedingService.EvaluateRemovalAsync(current!, TorrentRemovalIntent.UnregisteredDownload, ct))?.Allowed != true)) return;
            var endpoint = ParkingClientIdentity(settings);
            if (otherRows && (requireClientRoute || rows.Length == 0))
                throw new IOException("The Arr output path does not match the torrent's payload.");
            if (rows.Length == 0)
            {
                if (requireClientRoute && old?.AddedOn == torrent.AddedOn && old.Stage == "prepared"
                    && old.InFlightRow == null && old.ConfirmedRows is not { Length: > 0 } && prior != null)
                    await MaintenancePersistence.FinishClaimAsync(_dbContext, key, prior, next: null);
                return;
            }
            if (OtherEndpointHasUnconfirmedQueueRows(torrent, ArrActivityTracking.ServerKey(arr), rows.Select(row => row.Id)))
                throw new IOException("An earlier client endpoint has an uncertain Arr outcome for a matching queue row.");
            if (configuredQueueRejection && (arr.Torrent.RescueBlockedImports || rows.Any(row => !IsConfiguredQueueRejection(arr, row))))
                throw new IOException("An affected Arr queue row is not a configured rejection.");
            if ((requireClientRoute && !requireStall || configuredQueueRejection) && !await IsImportInactiveAsync(_config, arr, torrent, ct, registry: _qbitManager))
                throw new IOException("An affected Arr still has an active import; preserve its payload.");
            var candidates = rows.SelectMany(row => row.Candidates).DistinctBy(candidate => (candidate.ArrId, candidate.SeriesId)).ToArray();
            if (rows.Any(row => row.Id <= 0 || arr.ReSearch && row.Candidates.Length == 0)
                || rows.Select(row => row.Id).Distinct().Count() != rows.Length
                || arr.ReSearch && candidates.Count(candidate => candidate.ArrId == 0) > 1)
                throw new IOException("The Arr queue does not provide complete row or replacement identity.");
            var action = new StalledQueueAction(instance, ArrActivityTracking.ServerKey(arr),
                arr.Category, torrent.AddedOn, endpoint, torrent.ClientInstanceId, torrent.Hash, torrent.Category, rows.Select(row => row.Id).Distinct().ToArray(),
                candidates, arr.ReSearch, "prepared", QueuePayloadPath(torrent.ContentPath), requireStall,
                QueueEvidence: rows.ToDictionary(row => row.Id, QueueRowEvidence),
                ActionId: (old?.AddedOn == torrent.AddedOn ? old.ActionId : null) ?? Guid.NewGuid().ToString("N"),
                UnregisteredDownload: unregisteredDownload, RequireClientRoute: requireClientRoute, ArrType: arr.Type,
                ConfiguredQueueRejection: configuredQueueRejection,
                NativeEndpointBinding: QueueReceiptEndpointScope.Known(torrent.EndpointBinding) ? torrent.EndpointBinding : null);
            await WriteStalledQueueActionAsync(key, action, prior, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (requireClientRoute && readReceipt && _config.IsOperationCurrent()
                && _config.GetTorrentClient(torrent.ClientInstanceId) is { } settings)
            {
                var current = old?.AddedOn == torrent.AddedOn ? old : null;
                if (current == null || current.Stage == "prepared" && current.InFlightRow == null
                    && current.ConfirmedRows is not { Length: > 0 })
                {
                    var hold = current ?? new StalledQueueAction(instance, ArrActivityTracking.ServerKey(arr),
                        arr.Category, torrent.AddedOn, ParkingClientIdentity(settings), torrent.ClientInstanceId, torrent.Hash,
                        torrent.Category, [], [], arr.ReSearch, "prepared", QueuePayloadPath(torrent.ContentPath), requireStall,
                        UnregisteredDownload: unregisteredDownload, RequireClientRoute: true, ArrType: arr.Type,
                        ConfiguredQueueRejection: configuredQueueRejection,
                        NativeEndpointBinding: QueueReceiptEndpointScope.Known(torrent.EndpointBinding) ? torrent.EndpointBinding : null);
                    await WriteStalledQueueActionAsync(key, hold with { AttributionPending = true }, prior, ct);
                }
            }
            await ReportStalledQueueHoldAsync(torrent, instance, ex, ct);
        }
    }

    public async Task ProcessStalledBlocklistAsync(TorrentInfo torrent, string category, bool removed, CancellationToken ct = default)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        if (!removed && HasExplicitOrAvailableStall(torrent, category))
            await PrepareStalledBlocklistAsync(torrent, category, ct);
        foreach (var key in await StalledQueueReceipts(_dbContext, torrent).Select(row => row.Key).ToListAsync(ct))
            await ProcessArrQueueBlocklistAsync(key, torrent, removed, ct);
    }

    private async Task ProcessArrQueueBlocklistAsync(string key, TorrentInfo torrent, bool removed, CancellationToken ct)
    {
        string instance = "";
        try
        {
            using var configuration = _config.BeginOperation();
            using var processing = ConfigMutationGuard.EnterProcessing();
            if (!_config.IsOperationCurrent()) return;
            var raw = await ReadParkingReceiptAsync(key, ct);
            var action = raw == null ? null : ReadStalledQueueReceipt(key, raw);
            if (raw != null && action == null) throw new IOException("The saved queue action has unverified endpoint evidence.");
            if (action == null || !StalledQueueApplies(action, torrent) || action.AddedOn != torrent.AddedOn || action.Stage == "done") return;
            instance = action.Arr;
            if (action.AttributionPending || action.ConfiguredQueueRejection && action.Stage == "prepared") return;
            if (action.ContentPath == null || action.QueueEvidence == null || action.Stage is "attempted" or "removed-attempted")
                throw new IOException("The saved queue action predates verified payload paths or has an uncertain blocklist result.");
            if (!_config.ArrInstances.TryGetValue(action.Arr, out var arr) || action.Server != ArrActivityTracking.ServerKey(arr)
                || !CategoryPathHelper.CategoryEquals(arr.Category, action.Category)
                || !torrent.HasObservedCategory || torrent.Category != action.TorrentCategory
                || action.RequireClientRoute && (!arr.Managed || arr.SearchOnly))
                throw new IOException("The Arr instance or category changed after queue verification.");
            var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
            var ownerClient = _qbitManager.GetClient(torrent.ClientInstanceId);
            var registered = ownerClient as RegisteredTorrentClient;
            if (ownerClient == null || settings == null || !StalledQueueEndpointMatches(action, torrent, settings)
                || registered != null && registered.EndpointBinding != torrent.EndpointBinding
                || action.ContentPath != QueuePayloadPath(torrent.ContentPath))
                throw new IOException("The owning torrent client or payload changed after queue verification.");
            if (action.RequireStall && FailedTorrentRouting.Enabled(arr)) return;

            if (removed && action.Stage != "removed")
            {
                action = action with { Stage = "removed" };
                if (!await WriteStalledQueueActionAsync(key, action, raw, ct)) return;
                raw = JsonConvert.SerializeObject(action);
            }
            removed |= action.Stage is "removing" or "removed";
            if (!removed && (action.UnregisteredDownload || !action.RequireStall || !arr.Torrent.ReSearchStalled)) return;
            var lifecycle = arr;
            if (!removed && action.RequireClientRoute)
            {
                var ownerCategory = CategoryRoutingHelper.ResolveProcessingCategory(_config, torrent.Category, torrent.ClientInstanceId);
                var owner = ownerCategory == null ? null : CategoryRoutingHelper.FindArrForProcessingCategory(_config, ownerCategory);
                if (owner == null || !_config.ArrInstances.TryGetValue(owner, out lifecycle)) return;
            }
            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            while (true)
            {
                var (rows, current, _) = await ReadAttributedQueueAsync(queue, torrent, removed, ct, requireClientRoute: action.RequireClientRoute);
                if (action.InFlightRow.HasValue)
                    throw new IOException("An earlier blocklist response is uncertain. Verify the Arr blocklist before retrying.");
                if (!removed && !await VerifyQueueBlocklistStateAsync(torrent, lifecycle, current!, action.RequireStall, ct)) return;
                var confirmed = action.ConfirmedRows ?? [];
                void VerifyRows(ParkingQueueRow[] observed, string? ownClaimKey = null)
                {
                    if (OtherEndpointHasUnconfirmedQueueRows(torrent, action.Server, observed.Select(row => row.Id), ownClaimKey))
                        throw new IOException("An earlier client endpoint has an uncertain Arr outcome for a matching queue row.");
                    if (action.ConfiguredQueueRejection && (arr.Torrent.RescueBlockedImports || observed.Any(row => !IsConfiguredQueueRejection(arr, row))))
                        throw new IOException("The Arr queue is no longer a confirmed configured rejection; not sending a blocklist request.");
                    if (observed.Any(row => !action.QueueEvidence.TryGetValue(row.Id, out var savedRow)
                            || !MatchesQueueRowEvidence(row, savedRow) || confirmed.Contains(row.Id))
                        || action.Rows.Except(confirmed).Except(observed.Select(row => row.Id)).Any())
                        throw new IOException("The verified Arr queue rows changed before blocklisting could be confirmed.");
                }
                VerifyRows(rows);
                if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;

                if (removed && action.Stage != "removed")
                {
                    action = action with { Stage = "removed" };
                    if (!await WriteStalledQueueActionAsync(key, action, raw, ct)) return;
                    raw = JsonConvert.SerializeObject(action);
                }
                if (rows.Length == 0) break;

                var row = rows[0];
                // Commit the queue-only intent and recheck storage evidence in the
                // same short transaction. The Arr request never holds a database writer.
                // Its own InFlightRow receipt protects against duplicate blocklisting.
                await using (var rowTransaction = await _dbContext.Database.BeginTransactionAsync(ct))
                {
                    if (!removed && (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current!)
                        || TorrentStateCommands.PendingCommand(_dbContext, current!) != null)) return;
                    action = action with { InFlightRow = row.Id };
                    if (!await WriteStalledQueueActionAsync(key, action, raw, ct)) return;
                    raw = JsonConvert.SerializeObject(action);
                    await rowTransaction.CommitAsync(ct);
                }
                var dispatched = false;
                try
                {
                    // The claim can wait behind another database writer. Verify the same Arr rows
                    // and originating client after admission; a removed target must still be absent.
                    if (!ReferenceEquals(ownerClient, _qbitManager.GetClient(torrent.ClientInstanceId))) return;
                    var (freshRows, freshCurrent, _) = await ReadAttributedQueueAsync(queue, torrent, removed, ct,
                        requireClientRoute: action.RequireClientRoute);
                    VerifyRows(freshRows, ownClaimKey: key);
                    if (!freshRows.Any(candidate => candidate.Id == row.Id)) return;
                    if (!removed)
                    {
                        if (!await VerifyQueueBlocklistStateAsync(torrent, lifecycle, freshCurrent!, action.RequireStall, ct)) return;
                        var final = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, ownerClient, freshCurrent!, ct,
                            exactRemovalCandidate: true);
                        if (final == null || final.ObservedAmountLeft != freshCurrent!.ObservedAmountLeft
                            || FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, final) || TorrentStateCommands.PendingCommand(_dbContext, final) != null) return;
                    }
                    if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                        || !ReferenceEquals(ownerClient, _qbitManager.GetClient(torrent.ClientInstanceId))
                        || MaintenancePersistence.ReadRaw(_dbContext, key) != raw) return;
                    ct.ThrowIfCancellationRequested();
                    dispatched = true;
                    if (!await queue.Remove(row.Id, true, ct))
                        throw new IOException("Arr did not confirm the queue-only blocklist.");
                }
                catch (Exception ex) when (ex is MutationNotDispatchedException
                    || ex is ApiClients.Arr.ArrApiException
                    {
                        StatusCode: System.Net.HttpStatusCode.BadRequest
                        or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                    })
                {
                    dispatched = false;
                    if (ex is MutationNotDispatchedException) return;
                    throw;
                }
                finally
                {
                    if (!dispatched)
                        await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw,
                            JsonConvert.SerializeObject(action with { InFlightRow = null }));
                }
                action = action with
                {
                    InFlightRow = null,
                    ConfirmedRows = ConfirmBlocklistRows(queue, rows, confirmed)
                };
                var result = JsonConvert.SerializeObject(action);
                if (!await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, result)) return;
                raw = result;
            }

            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            action = action with { Stage = "done", ActionId = action.ActionId ?? Guid.NewGuid().ToString("N") };
            if (!await WriteStalledQueueActionAsync(key, action, raw, ct)) return;
            if (action.Replace && arr.ReSearch)
                await SonarrRetryQueue.EnqueueVerifiedAsync(_dbContext, action.Arr, torrent.Hash, action.ActionId,
                    action.Server, action.Category, action.Candidates, ct);
            await MigrateCompletedQueueReceiptAsync(key, JsonConvert.SerializeObject(action), ct);
            await transaction.CommitAsync(ct);
            if (_issues != null) await _issues.ResolveAsync(StalledQueueIssue(torrent, instance), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ReportStalledQueueHoldAsync(torrent, instance, ex, ct);
        }
    }

    private async Task ReconcileRemovedStalledBlocklistsAsync(string category, CancellationToken ct)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null) return;
        var cursorKey = MaintenancePersistence.Key("", "", $"cursor:stalled-queue:{instance.ToUpperInvariant()}");
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE (Key LIKE '%|stalled-queue' OR Key LIKE '%|stalled-queue:%')
              AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Arr') END = {instance}
              AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('removing', 'removed', 'removed-attempted')
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key LIMIT 25
            """).AsNoTracking().ToListAsync(ct);
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(15));
        try
        {
            foreach (var row in rows)
            {
                if (!_config.IsOperationCurrent()) return;
                cursor.Position = row.Key;
                var action = ReadStalledQueueReceipt(row.Key, row.Data);
                if (action == null || action.AttributionPending) continue;
                await ProcessArrQueueBlocklistAsync(row.Key, new TorrentInfo
                {
                    Hash = action.Hash,
                    ClientInstanceId = action.Client,
                    AddedOn = action.AddedOn,
                    EndpointBinding = action.NativeEndpointBinding,
                    Category = action.TorrentCategory,
                    ContentPath = action.ContentPath ?? ""
                }, removed: false, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (rows.Count > 0 && _config.Revision == _config.LatestRevision)
            MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
        if (!budget.IsCancellationRequested && _config.IsOperationCurrent())
            await RecheckStalledQueueIssuesAsync(instance, budget.Token);
    }

    // A prepared attribution claim is not a dispatched command. Only the original
    // Arr endpoint can clear it, even if its section/category/client binding changed.
    public async Task ReconcilePreparedQueueAttributionAsync(string instance, CancellationToken ct = default)
    {
        using var configuration = _config.BeginOperation();
        if (!_dbContext.Database.IsSqlite() || !_config.IsOperationCurrent()
            || !_config.ArrInstances.TryGetValue(instance, out var arr) || !arr.Managed
            || string.IsNullOrWhiteSpace(arr.URI) || arr.URI == "CHANGE_ME") return;
        var server = ArrActivityTracking.ServerKey(arr);
        var cursorKey = MaintenancePersistence.Key("", "", $"cursor:prepared-attribution:{server}");
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '%|stalled-queue:%' AND CASE WHEN json_valid(Data) THEN
                json_extract(Data, '$.Server') = {server} AND json_extract(Data, '$.Stage') = 'prepared'
                AND json_extract(Data, '$.AttributionPending') = 1 END
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key LIMIT 25
            """).AsNoTracking().ToListAsync(ct);
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(15));
        try
        {
            foreach (var row in rows)
            {
                if (!_config.IsOperationCurrent()) return;
                cursor.Position = row.Key;
                var action = ReadStalledQueueReceipt(row.Key, row.Data);
                if (action == null)
                {
                    _logger.LogWarning("A prepared Arr queue receipt is unreadable; preserving its hold.");
                    continue;
                }
                if (action is { RequireClientRoute: true, AttributionPending: true, Stage: "prepared", InFlightRow: null }
                    && action.ConfirmedRows is not { Length: > 0 } && action.Server == server
                    && !string.IsNullOrWhiteSpace(action.Hash)
                    && (action.ArrType != null ? string.Equals(action.ArrType, arr.Type, StringComparison.OrdinalIgnoreCase)
                        : action.Arr == instance && CategoryPathHelper.CategoryEquals(arr.Category, action.Category)
                            && _config.GetTorrentClient(action.Client) is { Disabled: false } settings
                            && action.ClientEndpoint == ParkingClientIdentity(settings)))
                    await ReconcilePendingSecondaryQueueAsync(row.Key, row.Data, action, arr, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (rows.Count > 0 && _config.IsOperationCurrent())
            MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
    }

    private async Task ReconcilePendingSecondaryQueueAsync(string key, string raw, StalledQueueAction action,
        ArrInstanceConfig arr, CancellationToken ct)
    {
        try
        {
            using var import = ArrImportClient.Create(arr);
            if (await HasUnfinishedImportCommandAsync(import, action.Hash, ct)) return;
            using var queue = OpenParkingQueue(arr);
            var snapshot = await queue.Read(ct);
            if (snapshot.Any(row => string.IsNullOrWhiteSpace(row.Hash) || HashMatches(row.Hash, action.Hash))
                || !_config.IsOperationCurrent()) return;
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!_config.IsOperationCurrent()) return;
            await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, next: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Related Arr queue is still unavailable for {Client}/{Hash} ({ErrorType})",
                action.Client, action.Hash, ex.GetType().Name);
        }
    }

    // A failed ownership check can leave an issue without ever creating an action receipt.
    private async Task RecheckStalledQueueIssuesAsync(string instance, CancellationToken ct)
    {
        if (_issues == null || !_config.ArrInstances.TryGetValue(instance, out var arr)) return;
        using var observation = FailureObservation.Begin();
        try
        {
            var started = DateTime.UtcNow;
            var holds = await _dbContext.OperationalIssues.AsNoTracking()
                .Where(i => i.ArrInstance == instance && i.Code == "import.stalled-blocklist"
                    && i.SubjectType == "torrent" && i.ResolvedAt == null && i.LastObserved < started)
                .ToListAsync(ct);
            // Verified recovery resolves all historical client aliases of a subject, not just one row.
            var readable = holds.Select(hold => (Hold: hold, Readable: hold.TryReadVerificationEvidence(out var evidence), Evidence: evidence))
                .GroupBy(item => item.Hold.SubjectId)
                .SelectMany(group => group.GroupBy(item => item.Hold.ClientInstance, StringComparer.OrdinalIgnoreCase))
                .Where(group => group.All(item => item.Readable)).ToArray();
            if (readable.Length == 0) return;
            using var queue = OpenParkingQueue(arr);
            var snapshot = await queue.Read(ct);
            var attributionScope = QueueAttributionScope(_config);
            var attribution = readable.SelectMany(group => group).Where(item => (item.Evidence?.AffectedArrCheckedAt == null
                    || item.Evidence.AffectedArrScope != attributionScope
                    || item.Evidence.AffectedArrCheckedAt <= started.AddMinutes(-5))
                    && (_config.ArrInstances.Count > 1 || snapshot.Any(row =>
                        HashMatches(row.Hash, item.Hold.SubjectId) && QueuePayloadPath(row.OutputPath) != null)))
                .OrderBy(item => item.Evidence?.AffectedArrCheckedAt).ThenBy(item => item.Hold.Id).FirstOrDefault();
            if (attribution.Hold != null)
            {
                try { await RefreshAffectedQueueArrInstancesAsync(attribution.Hold, attribution.Evidence ?? new(), started, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Unable to record Arr queue attribution ({ErrorType})", ex.GetType().Name);
                }
            }
            var queued = snapshot.Select(row => row.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var named = snapshot.Where(row => !string.IsNullOrWhiteSpace(row.DownloadClient))
                .Select(row => row.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var group in readable)
            {
                var hold = group.First().Hold;
                var stillQueued = queued.Contains(hold.SubjectId);
                if (stillQueued
                    ? !named.Contains(hold.SubjectId) || group.Any(item => item.Evidence?.Detail?.Contains(MissingQueueOutputPath, StringComparison.Ordinal) != true)
                    : queued.Any(string.IsNullOrWhiteSpace)) continue;
                if (!_config.IsOperationCurrent() || ct.IsCancellationRequested) return;
                if (_config.GetTorrentClient(hold.ClientInstance)?.Disabled != false
                    || _qbitManager.GetClient(hold.ClientInstance) is not { } client)
                    continue;
                try
                {
                    var current = await client.GetTorrentAsync(hold.SubjectId, ct);
                    if (current != null) current.ClientInstanceId = hold.ClientInstance;
                    var subject = new TorrentInfo
                    {
                        ClientInstanceId = hold.ClientInstance,
                        Hash = hold.SubjectId,
                        EndpointBinding = current?.EndpointBinding ?? (client as RegisteredTorrentClient)?.EndpointBinding
                    };
                    var actions = (await StalledQueueReceipts(_dbContext, subject).ToListAsync(ct))
                        .Select(row => ReadStalledQueueReceipt(row.Key, row.Data))
                        .Where(action => StalledQueueApplies(action, subject)
                            && (action == null || (current == null || action.AddedOn <= 0 || action.AddedOn == current.AddedOn)
                                && (string.IsNullOrEmpty(action.Server) || action.Server == ArrActivityTracking.ServerKey(arr))));
                    if (!actions.All(CanDeferStalledQueueAction)) continue;
                    if (stillQueued)
                    {
                        if (current == null) continue;
                        var requireClientRoute = !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current);
                        var (matches, _, otherRows) = await ReadAttributedQueueAsync(queue, current, removed: false, ct,
                            requireClientRoute: requireClientRoute);
                        if (otherRows || !matches.Any(row => row.VerifiedClientId.HasValue)) continue;
                    }
                    if (!_config.IsOperationCurrent()) return;
                    await _issues.ResolveVerifiedAsync(StalledQueueIssue(subject, instance), started,
                        stillQueued ? VerifiedQueueRoute : VerifiedQueueAbsence, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "Unable to verify stalled blocklist for {Client}/{Hash}", hold.ClientInstance, hold.SubjectId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to verify stalled blocklist recovery for {Instance}", instance);
        }
    }

    private bool HasExplicitOrAvailableStall(TorrentInfo torrent, string category)
    {
        var owner = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        return owner != null && _config.ArrInstances.TryGetValue(owner, out var arr)
            && (TorrentProcessor.HasExplicitStalledState(torrent) || TorrentProcessor.AvailabilityIndicatesStall(torrent, arr));
    }

    private static string QueueCandidateEvidence(ParkingQueueRow row) =>
        string.Join("|", row.Candidates.Select(candidate => $"{candidate.Type}:{candidate.ArrId}:{candidate.SeriesId}:{candidate.AuthorId}")
            .Distinct().Order(StringComparer.Ordinal));

    private static string QueueRowEvidence(ParkingQueueRow row) =>
        QueueCandidateEvidence(row) + (row.VerifiedClientId is { } id ? $"|download-client:{id}" : "")
            + (row.CrossMounted ? $"|mapped-output:{QueuePayloadPath(row.OutputPath)}" : "");

    // Older receipts carry candidate evidence only. They still need a separately verified exact path.
    private static bool MatchesQueueRowEvidence(ParkingQueueRow row, string saved) =>
        QueueRowEvidence(row) == saved || !row.CrossMounted && QueuePayloadPath(row.OutputPath) != null && QueueCandidateEvidence(row) == saved;

    private static string? QueuePayloadPath(string? path)
    {
        var key = ClientPathKey(path);
        return key.Length == 0 || !key.StartsWith('/') && !(key.Length > 2 && char.IsAsciiLetter(key[0]) && key[1..3] == ":/") ? null : key;
    }

    // A successful Sonarr queue DELETE acknowledges one tracked download, not one episode row.
    private static int[] ConfirmBlocklistRows(ParkingQueue queue, ParkingQueueRow[] rows, int[] confirmed)
        => queue.Adapter is SonarrClient
            ? [.. confirmed, .. rows.Select(row => row.Id)]
            : [.. confirmed, rows[0].Id];

    private async Task<ParkingQueueRow[]> ReadOwnedQueueRowsAsync(ParkingQueue queue, TorrentInfo expected,
        bool removed, CancellationToken ct) => (await ReadAttributedQueueAsync(queue, expected, removed, ct)).Rows;

    internal static bool IsFailedImportWarning(string? arrType, string? status, string? trackedStatus, string? state) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
        && string.Equals(trackedStatus, "warning", StringComparison.OrdinalIgnoreCase)
        // Readarr emits ImportFailed for a completed download with rejected import results.
        && (string.Equals(state, "importPending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "importBlocked", StringComparison.OrdinalIgnoreCase)
            || string.Equals(arrType, "readarr", StringComparison.OrdinalIgnoreCase)
                && string.Equals(state, "importFailed", StringComparison.OrdinalIgnoreCase));

    internal static bool MatchesQueueRejection(ArrInstanceConfig arr, IReadOnlyList<StatusMessage>? messages) =>
        messages?.Any(message => message.Messages?.Any(line => ArrBlocklistRules.Matches(arr.Type, arr.ArrErrorCodesToBlocklist, line)) == true
            || message.Messages is not { Count: > 0 } && ArrBlocklistRules.MatchesTitle(arr.Type, arr.ArrErrorCodesToBlocklist, message.Title)) == true;

    private static bool IsConfiguredQueueRejection(ArrInstanceConfig arr, ParkingQueueRow row) =>
        IsFailedImportWarning(arr.Type, row.Status, row.TrackedStatus, row.State) && MatchesQueueRejection(arr, row.Messages);

    private bool HasUnsettledQueueRejectionImport(TorrentInfo torrent) =>
        ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: true)
        || TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking()
            .Any(row => row.Imported || row.ImportSubmittedAt != null || row.AutoDeletePendingAddedOn != null)
        || TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().Any();

    // A fully rejected plan is not an import claim once its exact payload, queue and history are verified.
    // Reconcile that receipt atomically, retaining provenance for the final queue mutation check.
    private async Task<bool> ReconcileRejectedImportClaimAsync(ArrInstanceConfig arr, int queueId,
        TorrentInfo torrent, string category, CancellationToken ct)
    {
        if (!_dbContext.Database.IsSqlite() || !_config.IsOperationCurrent()
            || torrent.AddedOn is <= 0 or > 253402300799 || torrent.EndpointBinding is not { Length: 64 }
            || CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) is not { } section)
            return false;
        var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
        var saved = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (saved == null) return false;
        var plan = ImportPlanReceipt.Parse(saved);
        if (!HasImportReceiptScope(plan, torrent, section, arr) || plan.ClientEndpointBinding != torrent.EndpointBinding
            || !plan.IsUndispatchedBlockedPlan() || plan.QueueRejectionReconciled
            || plan.Files.Any(file => !IsTerminalFileRejection(arr, file)))
            return false;

        if (await TorrentLibraryIdentity.UnverifiedImportRows(_dbContext, torrent).AsNoTracking().AnyAsync(ct)) return false;
        var rows = TorrentLibraryIdentity.BoundRows(_dbContext, torrent, _config).AsNoTracking();
        var library = await rows.SingleOrDefaultAsync(ct);
        if (library != null && (library.Imported || library.AutoDeletePendingAddedOn != null
            || library.TorrentAddedOn != torrent.AddedOn || library.ArrInstance != section
            || library.ClientCategory != torrent.Category
            || library.ImportSubmittedAt is { } submitted && (submitted < torrent.AddedOn || submitted >= plan.CheckedAt)))
            return false;

        var currentRows = await ReadCurrentQueueRejectionRowsAsync(arr, queueId, torrent, values => MatchesQueueRejection(arr, values), ct);
        if (currentRows == null || !await IsImportInactiveAsync(_config, arr, torrent, ct, registry: _qbitManager) || !_config.IsOperationCurrent()) return false;
        if (!await HasNoQueueRejectionImportHistoryAsync(arr, torrent,
                currentRows.Select(row => row.OutputPath).Concat(plan.Files.SelectMany(file => new[] { file.Path, file.OwnedPath })), ct)
            || await ReadImportPayloadProofAsync(torrent, plan, ct) != ImportPayloadProof.Matches) return false;

        using (ConfigMutationGuard.EnterActionAdmission(ct))
        {
            if (!_config.IsOperationCurrent()) return false;
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            // A recorded dispatch or positive outcome elsewhere must not be erased by the current rejection.
            if (await HasRecordedImportOperationAsync(torrent, ct)) return false;
            plan.QueueRejectionReconciled = true;
            var reconciled = JsonConvert.SerializeObject(plan);
            if (await _dbContext.MaintenanceState.Where(row => row.Key == key && row.Data == saved)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Data, reconciled), ct) != 1)
                return false;
            if (ImportRescueReceipt.BlocksRemoval(_dbContext, torrent, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: true)) return false;
            if (library != null && library.ImportSubmittedAt != null)
            {
                if (await rows.Where(row => row.Id == library.Id && row.TorrentAddedOn == torrent.AddedOn
                        && row.ArrInstance == section && row.Category == library.Category && !row.Imported
                        && row.AutoDeletePendingAddedOn == null && row.ImportSubmittedAt == library.ImportSubmittedAt)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.ImportSubmittedAt, (long?)null), ct) != 1) return false;
            }
            if (!_config.IsOperationCurrent() || HasUnsettledQueueRejectionImport(torrent)) return false;
            await transaction.CommitAsync(ct);
        }
        await WorkerHistory.RecordAsync(new()
        {
            Type = "import",
            SubjectType = "torrent",
            SubjectId = torrent.Hash,
            ClientInstance = torrent.ClientInstanceId,
            Summary = "Reconciled rejected import claim · " + torrent.Name,
            Outcome = "completed",
            Details = "All planned files were rejected, the selected Arr rejection is current, and no import is active or confirmed."
        });
        return true;
    }

    private async Task<bool> ReconciledQueueRejectionHistoryStillClearAsync(ArrInstanceConfig arr, TorrentInfo torrent,
        IEnumerable<string?> outputPaths, CancellationToken ct)
    {
        var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
        var saved = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        var plan = saved == null ? null : ImportPlanReceipt.Parse(saved);
        if (plan == null || plan.AddedOn != torrent.AddedOn)
            return !arr.Type.Equals("readarr", StringComparison.OrdinalIgnoreCase)
                || await HasNoQueueRejectionImportHistoryAsync(arr, torrent, outputPaths, ct);
        return plan.IsReconciledQueueRejection(torrent)
            && _config.ArrInstances.TryGetValue(plan.Instance, out var owner)
            && !owner.Torrent.RescueBlockedImports && owner.ArrErrorCodesToBlocklist.Count > 0
            && HasImportReceiptScope(plan, torrent, plan.Instance, owner)
            && plan.Files.All(file => IsTerminalFileRejection(owner, file))
            && !await HasRecordedImportOperationAsync(torrent, ct)
            && await HasNoQueueRejectionImportHistoryAsync(arr, torrent,
                outputPaths.Concat(plan.Files.SelectMany(file => new[] { file.Path, file.OwnedPath })), ct)
            && !await HasRecordedImportOperationAsync(torrent, ct)
            && _config.IsOperationCurrent() && await ImportReceiptIsCurrentAsync(key, saved!, ct);
    }

    private Task<bool> HasRecordedImportOperationAsync(TorrentInfo torrent, CancellationToken ct)
        => HasRecordedImportOperationAsync(_dbContext, torrent, ct);

    private static Task<bool> HasRecordedImportOperationAsync(TorrentarrDbContext db, TorrentInfo torrent, CancellationToken ct)
    {
        ClientIdentityQuery.Prepare(db);
        return db.ArrActivityOperations.AsNoTracking().AnyAsync(operation => operation.Kind == "import"
            && operation.DownloadId.ToUpper() == torrent.Hash.ToUpperInvariant() && operation.SubmittedAt >= torrent.AddedOn
            && (operation.ClientInstance == "" || ClientIdentityQuery.Matches(operation.ClientInstance, torrent.ClientInstanceId))
            && (operation.TorrentAddedOn == null || operation.TorrentAddedOn == torrent.AddedOn)
            && (operation.ClientEndpointBinding == null || operation.ClientEndpointBinding == torrent.EndpointBinding)
            && operation.Outcome != "failed", ct);
    }

    internal static async Task<bool> VerifyDuplicateImportInactiveAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient native, TorrentInfo torrent, SharedFileFilterService? filters, CancellationToken ct)
    {
        var complete = TorrentStateCommands.StorageDownloadCompleted(torrent);
        var intent = complete ? TorrentRemovalIntent.OrdinaryRetirement : TorrentRemovalIntent.RedundantUnprotectedDownload;
        if (FailedTorrentReceipt.BlocksRemoval(db, torrent) || ImportRescueReceipt.BlocksRemoval(db, torrent, intent) || HasPendingSecondaryQueueAttribution(db, torrent)
            || await TorrentLibraryIdentity.UnverifiedImportRows(db, torrent).AsNoTracking().AnyAsync(ct)) return false;
        if (complete) return await ConfirmedImportStillAllowsRemovalAsync(db, native, config, torrent, ct, filters, registry,
            requireFreshImportClearance: true, allowNativeHistoryOnly: true);
        if (await TorrentLibraryIdentity.IncarnationRows(db, torrent).AsNoTracking().AnyAsync(row => row.Imported
                || row.ImportSubmittedAt != null || row.AutoDeletePendingAddedOn != null, ct) || await HasRecordedImportOperationAsync(db, torrent, ct)) return false;
        var integrations = RemovalImportIntegrations(config, torrent).ToArray();
        var primary = integrations.FirstOrDefault(arr => CategoryRoutingHelper.MatchesArrProcessingRoute(config, arr, torrent)) ?? integrations.FirstOrDefault();
        if (primary != null && !await IsImportInactiveAsync(config, primary, torrent, ct, includeSecondary: true, registry: registry)) return false;
        // Unlike physical-file retirement, another hash's history does not attribute an import
        // to this never-triggered duplicate. Exact positive or ambiguous hashless history does.
        var since = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).ToString("O");
        foreach (var arr in integrations)
        {
            var type = arr.Type.ToLowerInvariant();
            foreach (var eventType in type is "lidarr" or "readarr" ? new[] { 3, 8 } : new[] { 3 })
            {
                var history = await ArrActivityCollector.ReadAsync(arr, $"history/since?date={Uri.EscapeDataString(since)}&eventType={eventType}", ct,
                    row => row["downloadId"] is not Newtonsoft.Json.Linq.JValue { Value: string hash } || string.IsNullOrWhiteSpace(hash) || HashMatches(hash, torrent.Hash));
                if (history.Count != 0) return false;
            }
        }
        return config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending() && ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), native)
            && !await HasRecordedImportOperationAsync(db, torrent, ct)
            && !FailedTorrentReceipt.BlocksRemoval(db, torrent) && !ImportRescueReceipt.BlocksRemoval(db, torrent, intent) && !HasPendingSecondaryQueueAttribution(db, torrent);
    }

    private async Task<bool> ReconciledQueueRejectionStillApplicableAsync(ArrInstanceConfig arr, TorrentInfo torrent, string category, CancellationToken ct)
    {
        var key = ImportReceiptScope.ResolveKey(_dbContext, torrent, arr, "import-plan");
        var saved = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
            .Select(row => row.Data).SingleOrDefaultAsync(ct);
        if (saved == null) return true;
        var plan = ImportPlanReceipt.Parse(saved);
        if (!plan.QueueRejectionReconciled || plan.AddedOn != torrent.AddedOn) return true;
        // A changed file or selection must return to regular import preflight rather than keep using the old release.
        return plan.IsReconciledQueueRejection(torrent)
            && CategoryRoutingHelper.FindArrForProcessingCategory(_config, category) is { } section
            && HasImportReceiptScope(plan, torrent, section, arr)
            && plan.Files.All(file => IsTerminalFileRejection(arr, file))
            && await ReadImportPayloadProofAsync(torrent, plan, ct) == ImportPayloadProof.Matches;
    }

    private async Task<bool> HasNoQueueRejectionImportHistoryAsync(ArrInstanceConfig arr, TorrentInfo torrent,
        IEnumerable<string?> additionalPaths, CancellationToken ct)
    {
        if (torrent.AddedOn is <= 0 or > 253402300799 || _config.GetTorrentClient(torrent.ClientInstanceId) is not { } settings) return false;
        using var client = ArrImportClient.Create(arr);
        var since = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).ToString("O");
        // Lidarr and Readarr record per-file import before a download-level completion.
        var type = arr.Type.ToLowerInvariant();
        int[] eventTypes = type is "readarr" or "lidarr" ? [3, 8] : [3];
        // A hashless history row cannot exclude the current download across Arr path mappings.
        // Even partial import history for this hash or an overlapping source path retains the claim.
        var mapper = new PathMappingService();
        var paths = additionalPaths.Append(torrent.ContentPath).OfType<string>().Distinct(StringComparer.Ordinal)
            .SelectMany(path => new[] { QueuePayloadPath(path), QueuePayloadPath(mapper.Resolve(path, settings.Maintenance.PathMappings).LocalPath) })
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (paths.Count == 0) return false;
        foreach (var eventType in eventTypes)
        {
            var blocking = false;
            var latest = DateTimeOffset.MinValue;
            try
            {
                var evidence = await client.ReadImportAsync($"history/since?date={Uri.EscapeDataString(since)}&eventType={eventType}", ct, row =>
                {
                    // The parser still validates every raw row, but as with Any(), a
                    // definite blocker needs no further semantic evaluation.
                    if (blocking) return false;
                    if (row["downloadId"] is not JValue { Value: string hash }
                        || string.IsNullOrWhiteSpace(hash) || !ArrActivityCollector.PositiveImport(row, new ArrActivityOperation
                        { Type = type, DownloadId = hash, SubmittedAt = torrent.AddedOn }, DateTimeOffset.MaxValue, aggregateLidarr: eventType == 8)
                        || HashMatches(hash, torrent.Hash)
                        || row["data"] is { Type: not (JTokenType.Null or JTokenType.Object) }
                        || row["data"] is JObject data && data["droppedPath"] is { Type: not (JTokenType.Null or JTokenType.String) }
                        || row["data"] is JObject pathData && pathData["droppedPath"] is JValue { Value: string pathText }
                            && QueuePayloadPath(pathText) is { } dropped && paths.Any(path => path == dropped || path.StartsWith(dropped + "/", StringComparison.Ordinal)
                                || dropped.StartsWith(path + "/", StringComparison.Ordinal)))
                        blocking = true;
                    else if (ArrActivityCollector.ImportEvidenceTime(row["date"]) is { } at && at > latest)
                        latest = at;
                    return false;
                });
                if (evidence is not JArray || blocking || latest > _rescueClock.GetUtcNow()) return false;
            }
            catch (JsonException) { return false; }
        }
        return true;
    }

    private static bool IsTerminalFileRejection(ArrInstanceConfig arr, ImportPlanFile file)
    {
        if (file.Reason is "Incoming custom-format score is lower than an existing item."
            or "Incoming custom-format score is below the quality profile minimum.") return true;
        const string prefix = "Arr rejected this file: ";
        if (!file.Reason.StartsWith(prefix, StringComparison.Ordinal)) return false;
        if (file.RejectionMessages != null)
            return file.RejectionMessages.Any(message => ArrBlocklistRules.Matches(arr.Type, arr.ArrErrorCodesToBlocklist, message));
        return ArrBlocklistRules.Matches(arr.Type, arr.ArrErrorCodesToBlocklist, file.Reason[prefix.Length..]);
    }

    internal async Task<bool> DeferConfiguredQueueRejectionAsync(ArrInstanceConfig arr, int queueId, TorrentInfo torrent,
        string category, CancellationToken ct)
    {
        if (arr.Torrent.RescueBlockedImports || arr.ArrErrorCodesToBlocklist.Count == 0) return false;
        var started = DateTime.UtcNow;
        if (!await IsErrorBlocklistStillCurrentAsync(arr, queueId, torrent, values => MatchesQueueRejection(arr, values), ct)
            || !await IsImportInactiveAsync(_config, arr, torrent, ct, registry: _qbitManager) || !_config.IsOperationCurrent()) return false;
        if (HasUnsettledQueueRejectionImport(torrent))
        {
            if (!await ReconcileRejectedImportClaimAsync(arr, queueId, torrent, category, ct)) return false;
        }
        else if (!await ReconciledQueueRejectionStillApplicableAsync(arr, torrent, category, ct)) return false;
        if (HasUnsettledQueueRejectionImport(torrent)) return false;

        await ResolveImportIssueAsync(ImportIssue("preflight", category, torrent), torrent, started,
            "Superseded by current configured Arr rejection policy.", ct);
        return true;
    }

    internal async Task HandleConfiguredQueueRejectionAsync(ArrInstanceConfig arr, int queueId, TorrentInfo torrent,
        ISafeDeletionService deletion, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        if (!await DeferConfiguredQueueRejectionAsync(arr, queueId, torrent, arr.Category, ct)) return;
        async Task<bool> StillRejected(CancellationToken token)
        {
            if (HasUnsettledQueueRejectionImport(torrent)) return false;
            var rows = await ReadCurrentQueueRejectionRowsAsync(arr, queueId, torrent, values => MatchesQueueRejection(arr, values), token);
            return rows != null && await IsImportInactiveAsync(_config, arr, torrent, token, registry: _qbitManager)
                && _qbitManager.GetClient(torrent.ClientInstanceId) is { } torrentClient
                && await ConfirmedImportStillAllowsRemovalAsync(_dbContext, torrentClient, _config, torrent, token, _sharedFilters,
                    _qbitManager, configuredQueueRejection: true)
                && await ReconciledQueueRejectionHistoryStillClearAsync(arr, torrent, rows.Select(row => row.OutputPath), token);
        }
        var reportingArrs = await QueueArrCandidatesAsync(torrent.Hash, ct);
        if (reportingArrs.Any(name => !_config.ArrInstances.TryGetValue(name, out var item)
            || !item.Managed || item.SearchOnly || string.IsNullOrWhiteSpace(item.URI) || item.URI == "CHANGE_ME"))
        {
            var section = CategoryRoutingHelper.FindArrForProcessingCategory(_config, arr.Category) ?? "";
            await ReportStalledQueueHoldAsync(torrent, section, new IOException("An affected Arr queue is not currently configured for torrent processing."), ct);
            return;
        }
        if (FailedTorrentRouting.Enabled(arr))
        {
            var server = ArrActivityTracking.ServerKey(arr);
            if (reportingArrs.Any(name =>
                !_config.ArrInstances.TryGetValue(name, out var other) || ArrActivityTracking.ServerKey(other) != server))
            {
                var section = CategoryRoutingHelper.FindArrForProcessingCategory(_config, arr.Category) ?? "";
                await ReportStalledQueueHoldAsync(torrent, section, new IOException("An independent Arr also reports this download; parking cannot verify its queue outcome."), ct);
                return;
            }
            await ParkFailedTorrentWithProofAsync(torrent, arr.Category, blocklist: true, replace: arr.ReSearch,
                TorrentRemovalIntent.RejectedByAllowlist, ct, StillRejected);
            return;
        }
        var recycle = _config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.RecycleBin.Enabled == true;
        if (!recycle && !await HasUnambiguousImportSourceAsync(torrent, ct))
        {
            var section = CategoryRoutingHelper.FindArrForProcessingCategory(_config, arr.Category) ?? "";
            await ReportStalledQueueHoldAsync(torrent, section, new IOException("Native removal requires verified file references across all torrent clients."), ct);
            return;
        }
        await PrepareQueueBlocklistAsync(torrent, arr.Category, requireStall: false, ct, configuredQueueRejection: true);
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, arr.Category);
        async Task<bool> PreparedAndStillRejected(CancellationToken token, bool final = false)
        {
            if (HasUnsettledQueueRejectionImport(torrent)) return false;
            var applicableActions = (await StalledQueueReceipts(_dbContext, torrent).ToListAsync(token))
                .Select(row => ReadStalledQueueReceipt(row.Key, row.Data)).Where(action => StalledQueueApplies(action, torrent)).ToArray();
            if (applicableActions.Any(action => action == null || action.NativeEndpointBinding != null
                && !QueueReceiptEndpointScope.Known(action.NativeEndpointBinding))) return false;
            var actions = applicableActions.OfType<StalledQueueAction>().Where(action => action.AddedOn == torrent.AddedOn).ToArray();
            if (!actions.Any(action => action.Arr == instance && action.ConfiguredQueueRejection && action.Stage is "prepared" or "removing")
                || actions.Any(action => action.AttributionPending || action.InFlightRow.HasValue)) return false;
            foreach (var action in actions.Where(action => action.ConfiguredQueueRejection && action.Stage is "prepared" or "removing"))
            {
                if (_config.GetTorrentClient(torrent.ClientInstanceId) is not { } settings || !StalledQueueEndpointMatches(action, torrent, settings)
                    || !_config.ArrInstances.TryGetValue(action.Arr, out var affected) || !affected.Managed
                    || affected.SearchOnly || affected.Torrent.RescueBlockedImports || action.Server != ArrActivityTracking.ServerKey(affected)
                    || !CategoryPathHelper.CategoryEquals(action.Category, affected.Category)
                    || action.QueueEvidence == null) return false;
                using var queue = OpenParkingQueue(affected, allowSeriesFallback: true);
                var (rows, current, otherRows) = await ReadAttributedQueueAsync(queue, torrent, removed: false, token,
                    requireClientRoute: action.RequireClientRoute);
                if (otherRows || current == null || !SeedingService.SameRemovalCandidate(torrent, current)
                    || OtherEndpointHasUnconfirmedQueueRows(torrent, action.Server, rows.Select(row => row.Id))
                    || !action.Rows.ToHashSet().SetEquals(rows.Select(row => row.Id))
                    || rows.Any(row => !IsConfiguredQueueRejection(affected, row)
                        || !action.QueueEvidence.TryGetValue(row.Id, out var saved) || !MatchesQueueRowEvidence(row, saved))
                    || !await IsImportInactiveAsync(_config, affected, torrent, token, registry: _qbitManager)
                    || final && !await ReconciledQueueRejectionHistoryStillClearAsync(affected, torrent, rows.Select(row => row.OutputPath), token)) return false;
            }
            return _config.IsOperationCurrent() && !HasUnsettledQueueRejectionImport(torrent)
                && (recycle || await HasUnambiguousImportSourceAsync(torrent, token));
        }
        if (!await PreparedAndStillRejected(ct)) return;
        var result = await deletion.RemoveConfiguredQueueRejectionAsync(torrent, token => PreparedAndStillRejected(token, final: true), ct);
        if (result.Success) await ProcessStalledBlocklistAsync(torrent, arr.Category, removed: true, ct);
        else
        {
            // A verified, journaled rejection can still be waiting for normal HnR clearance.
            // Retire only older rejection/import classification or SQLite contention errors after verified preparation, never a dispatch or ownership failure.
            if (instance != null && _issues != null && _config.IsOperationCurrent()
                && result.RemovalDecision?.Blockers is { Count: > 0 } blockers
                && blockers.All(blocker => blocker.Code.StartsWith("hnr.", StringComparison.Ordinal))
                && CanDeferStalledQueueIssue(_dbContext, torrent))
            {
                ClientIdentityQuery.Prepare(_dbContext);
                var previous = await _dbContext.OperationalIssues.AsNoTracking().Where(i =>
                    i.Code == "import.stalled-blocklist" && i.ArrInstance == instance && ClientIdentityQuery.Matches(i.ClientInstance, torrent.ClientInstanceId)
                    && i.SubjectType == "torrent" && i.SubjectId == torrent.Hash && i.ResolvedAt == null && i.LastObserved < started).ToListAsync(ct);
                // Verified recovery updates all historical client aliases; do not close a different failure's evidence.
                if (previous.Count > 0 && previous.All(i => i.TryReadVerificationEvidence(out var evidence)
                    && evidence?.Detail is "IOException: An affected Arr queue row is not a configured rejection."
                        or "IOException: An affected Arr still has an active import; preserve its payload."
                        or "SqliteException: SQLite Error 5: 'database is locked'."
                        or "SqliteException: SQLite Error 6: 'database table is locked'."))
                    await _issues.ResolveVerifiedAsync(StalledQueueIssue(torrent, instance), started,
                        "Current Arr rejection is verified; normal protection remains in effect.", ct);
            }
            _logger.LogInformation("Arr cleanup held for {Hash}: {Reason}", torrent.Hash, result.Error);
        }
    }

    internal async Task<bool> IsErrorBlocklistStillCurrentAsync(ArrInstanceConfig arr, int queueId, TorrentInfo expected,
        Func<IReadOnlyList<StatusMessage>?, bool> matches, CancellationToken ct) =>
        await ReadCurrentQueueRejectionRowsAsync(arr, queueId, expected, matches, ct) != null;

    private async Task<ParkingQueueRow[]?> ReadCurrentQueueRejectionRowsAsync(ArrInstanceConfig arr, int queueId, TorrentInfo expected,
        Func<IReadOnlyList<StatusMessage>?, bool> matches, CancellationToken ct)
    {
        using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
        var (owned, current, otherRows) = await ReadAttributedQueueAsync(queue, expected, removed: false, ct);
        if (otherRows || current == null || !SeedingService.SameRemovalCandidate(expected, current)
            || !owned.Any(row => row.Id == queueId)
            || owned.Any(row => !IsFailedImportWarning(arr.Type, row.Status, row.TrackedStatus, row.State) || !matches(row.Messages))) return null;
        // ImportFailed can describe a partial Readarr import; do not turn an already imported book into a failed download.
        if (arr.Type.Equals("readarr", StringComparison.OrdinalIgnoreCase)
            && !await HasNoQueueRejectionImportHistoryAsync(arr, current, owned.Select(row => row.OutputPath), ct)) return null;
        return owned;
    }

    internal async Task<TorrentInfo?> ResolveErrorBlocklistTorrentAsync(ArrInstanceConfig arr, int queueId, string hash,
        Func<IReadOnlyList<StatusMessage>?, bool> matches, CancellationToken ct)
    {
        using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
        var rows = (await queue.Read(ct)).Where(row => HashMatches(row.Hash, hash)).ToArray();
        if (rows.SingleOrDefault(row => row.Id == queueId) is not { } target) return null;
        IEnumerable<string> clients;
        var named = !string.IsNullOrWhiteSpace(target.DownloadClient);
        if (named)
        {
            var routes = await ReadQueueClientRoutesAsync(queue.Adapter, ct);
            if (!routes.TryGetValue(target.DownloadClient!, out var route)) return null;
            clients = [route.Instance];
        }
        else
            clients = _config.GetAllTorrentClients().Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host)
                && pair.Value.Host != "CHANGE_ME").Select(pair => pair.Key);
        TorrentInfo? match = null;
        foreach (var instance in clients)
        {
            var settings = _config.GetTorrentClient(instance);
            if (settings?.Disabled != false || _qbitManager.GetClient(instance) is not { } client) return null;
            var torrent = await client.GetTorrentAsync(hash, ct);
            if (torrent == null) continue;
            torrent.ClientInstanceId = instance;
            if (torrent.AddedOn <= 0 || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, torrent)) continue;
            var (owned, current, otherRows) = await ReadAttributedQueueAsync(queue, torrent, removed: false, ct);
            if (otherRows || !owned.Any(row => row.Id == queueId && (!named || row.VerifiedClientId.HasValue))
                || owned.Any(row => !IsFailedImportWarning(arr.Type, row.Status, row.TrackedStatus, row.State) || !matches(row.Messages))) continue;
            if (match != null) return null;
            match = current;
        }
        return match;
    }

    private async Task<(ParkingQueueRow[] Rows, TorrentInfo? Current, bool OtherRows)> ReadAttributedQueueAsync(
        ParkingQueue queue, TorrentInfo expected, bool removed, CancellationToken ct, bool requireClientRoute = false)
        => await ReadOwnedQueueRowsAsync(await queue.Read(ct), expected, removed, ct, requireClientRoute,
            queue.Adapter is SonarrClient, () => ReadQueueClientRoutesAsync(queue.Adapter, ct),
            () => queue.Adapter.ReadActivityAsync("remotepathmapping", ct));

    private async Task<(ParkingQueueRow[] Rows, TorrentInfo? Current, bool OtherRows)> ReadOwnedQueueRowsAsync(
        ParkingQueueRow[] snapshot, TorrentInfo expected, bool removed, CancellationToken ct, bool requireClientRoute, bool sonarr,
        Func<Task<Dictionary<string, (string Instance, int Id)>>> readRoutes, Func<Task<JArray>> readMappings,
        bool scoreInspection = false)
    {
        var path = QueuePayloadPath(expected.ContentPath) ?? throw new IOException("The torrent has no verifiable full content path.");
        var queueRows = snapshot.Where(row => HashMatches(row.Hash, expected.Hash)).ToArray();
        if (requireClientRoute && queueRows.Length == 0 && snapshot.Any(row => string.IsNullOrWhiteSpace(row.Hash)))
            throw new IOException("The Arr queue does not provide complete download identity.");
        var needsMapping = queueRows.Any(row => string.IsNullOrWhiteSpace(row.DownloadClient)
            && QueuePayloadPath(row.OutputPath) is { } output && output != path);
        var routes = needsMapping || queueRows.Any(row => !string.IsNullOrWhiteSpace(row.DownloadClient))
            ? await readRoutes() : new Dictionary<string, (string Instance, int Id)>();
        var routedOwner = routes.Values.Any(route => route.Instance.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase));
        var mappedCopies = queueRows.Any(row => string.IsNullOrWhiteSpace(row.DownloadClient))
            ? new List<QueueTorrentCopy>() : null;
        if (queueRows.Any(row => !string.IsNullOrWhiteSpace(row.DownloadClient)
            && !routes.ContainsKey(row.DownloadClient)))
            throw new IOException("An Arr queue row reports an unverified download client.");
        var relevant = queueRows.Where(row => !routes.TryGetValue(row.DownloadClient ?? "", out var route)
                || route.Instance.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
            .Select(row => routes.TryGetValue(row.DownloadClient ?? "", out var route) ? row with { VerifiedClientId = route.Id } : row).ToArray();
        if (relevant.Any(row => QueuePayloadPath(row.OutputPath) == null
            && !(row.VerifiedClientId.HasValue && string.IsNullOrWhiteSpace(row.OutputPath))))
            throw new IOException(MissingQueueOutputPath);
        var needsPathProof = relevant.Any(row => !row.VerifiedClientId.HasValue);
        if (requireClientRoute && needsPathProof)
            throw new IOException("A queue row outside the torrent's Arr category needs a verified download-client route.");

        TorrentInfo? current = null;
        ITorrentClient? ownerClient = null;
        var observedClients = new Dictionary<string, ITorrentClient>(StringComparer.OrdinalIgnoreCase);
        var siblings = new Dictionary<string, QueueTorrentIdentity?>(StringComparer.OrdinalIgnoreCase);
        bool Original(TorrentInfo? copy) => copy != null && HashMatches(copy.Hash, expected.Hash)
            && expected.AddedOn > 0 && copy.AddedOn == expected.AddedOn && copy.EndpointBinding == expected.EndpointBinding
            && copy.ContentPath == expected.ContentPath && copy.SavePath == expected.SavePath
            && copy.Category == expected.Category && !copy.IsAutomationExcluded()
            && (copy.EndpointBinding == null || copy.HasObservedCategory
                && (ownerClient is { Capabilities.Tags: false } || copy.HasObservedTags));
        var foundOwner = false;
        foreach (var (id, settings) in _config.GetAllTorrentClients())
        {
            var owner = id.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase);
            if (!owner && (!needsPathProof || string.IsNullOrWhiteSpace(settings.Host) || settings.Host == "CHANGE_ME")) continue;
            var client = settings.Disabled ? null : _qbitManager.GetClient(id);
            if (client == null) throw new IOException("A relevant torrent client inventory is unavailable.");
            if (owner && client is RegisteredTorrentClient registered && registered.EndpointBinding != expected.EndpointBinding)
                throw new IOException("The originating download client endpoint changed.");
            var copy = await client.GetTorrentAsync(expected.Hash, ct);
            observedClients.Add(id, client);
            if (!ReferenceEquals(_qbitManager.GetClient(id), client) || copy != null && !HashMatches(copy.Hash, expected.Hash))
                throw new IOException("A torrent client or observed hash changed during queue attribution.");
            if (mappedCopies != null && (owner || copy != null))
            {
                var host = QueueClientHost(settings) ?? throw new IOException("A torrent client host could not be verified for Arr path mapping.");
                mappedCopies.Add(new(id, host, owner ? expected.ContentPath : copy!.ContentPath));
            }
            if (!owner)
            {
                siblings.Add(id, SnapshotQueueTorrent(copy));
                if (copy != null && (QueuePayloadPath(copy.ContentPath) is not { } otherPath || otherPath == path))
                    throw new IOException("More than one torrent client can own the Arr queue row.");
                continue;
            }

            foundOwner = true;
            ownerClient = client;
            current = copy;
            if (removed ? copy != null : !Original(copy))
                throw new IOException("The original torrent incarnation could not be verified.");
            if (current != null) current.ClientInstanceId = id;
        }
        if (!foundOwner) throw new IOException("No configured client owns the torrent.");
        var namedMappingNeeded = relevant.Any(row => row.VerifiedClientId.HasValue
            && QueuePayloadPath(row.OutputPath) is { } output && output != path);
        // An exact raw path is not unique if another same-hash copy has an Arr alias.
        var verifyMappedCopies = mappedCopies is { Count: > 1 } || mappedCopies != null && needsMapping;
        var mappings = verifyMappedCopies || namedMappingNeeded
            ? await readMappings() : null;
        IReadOnlyList<QueueTorrentCopy>? namedCopy = null;
        if (namedMappingNeeded && _config.GetTorrentClient(expected.ClientInstanceId) is { } configured
            && QueueClientHost(configured) is { } namedHost)
            namedCopy = [new(expected.ClientInstanceId, namedHost, expected.ContentPath)];
        var owned = relevant.Select(row =>
        {
            var output = QueuePayloadPath(row.OutputPath);
            if (row.VerifiedClientId.HasValue)
            {
                if (output == path || string.IsNullOrWhiteSpace(row.OutputPath)) return row;
                return namedCopy != null && AttributeQueuePath(row.OutputPath, namedCopy, mappings!) == expected.ClientInstanceId
                    ? row with { CrossMounted = true } : null;
            }
            if (!verifyMappedCopies)
                return output == path ? row : null;
            if (output != path && !routedOwner) return null;
            return AttributeQueuePath(row.OutputPath, mappedCopies!, mappings!)?.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase) == true
                ? row with { CrossMounted = output != path }
                : null;
        }).OfType<ParkingQueueRow>().ToArray();
        var ownedIds = owned.Select(row => row.Id).ToHashSet();
        var otherRows = relevant.Any(row => !ownedIds.Contains(row.Id) && !(scoreInspection
            && !row.VerifiedClientId.HasValue && verifyMappedCopies
            && AttributeQueuePath(row.OutputPath, mappedCopies!, mappings!) is { } foreign
            && !foreign.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase)));
        // Sonarr may remove every episode row for a tracked download in one request.
        if (sonarr && !scoreInspection && owned.Length > 0 && owned.Length != queueRows.Length)
            throw new IOException("A Sonarr queue row for this download has a different output path.");
        current = await ownerClient!.GetTorrentAsync(expected.Hash, ct);
        // Recheck even observed absence after the Arr mapping and owner reads; a sibling may now own the same path.
        foreach (var (id, identity) in siblings)
            if (SnapshotQueueTorrent(await observedClients[id].GetTorrentAsync(expected.Hash, ct)) != identity)
                throw new IOException("A sibling torrent changed during queue attribution.");
        if (siblings.Count != 0) current = await ownerClient.GetTorrentAsync(expected.Hash, ct);
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || observedClients.Any(pair => !ReferenceEquals(_qbitManager.GetClient(pair.Key), pair.Value))
            || (removed ? current != null : !Original(current)))
            throw new IOException("The original torrent or relevant client changed during queue attribution.");
        if (current != null) current.ClientInstanceId = expected.ClientInstanceId;
        return (owned, current, otherRows);
    }

    private Task<Dictionary<string, (string Instance, int Id)>> ReadQueueClientRoutesAsync(IArrActivityClient adapter, CancellationToken ct)
        => ReadQueueClientRoutesAsync(_config, adapter, ct, _logger);

    private static async Task<Dictionary<string, (string Instance, int Id)>> ReadQueueClientRoutesAsync(
        TorrentarrConfig config, IArrActivityClient adapter, CancellationToken ct, ILogger? logger = null)
    {
        var routes = new Dictionary<string, (string Instance, int Id)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var clients = await adapter.ReadActivityAsync("downloadclient", ct);
            if (clients.Any(row => row is not JObject entry || ArrQueuePaging.HasAmbiguousFields(entry)
                || entry["name"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(entry.Value<string>("name")))) return routes;
            foreach (var group in clients.Cast<JObject>()
                .GroupBy(entry => entry.Value<string>("name")!, StringComparer.OrdinalIgnoreCase))
            {
                if (group.Count() != 1) continue;
                var entry = group.Single();
                if (entry["implementation"]?.Type != JTokenType.String
                    || !string.Equals(entry.Value<string>("implementation"), "QBittorrent", StringComparison.OrdinalIgnoreCase)
                    || entry["id"]?.Type != JTokenType.Integer || entry.Value<int?>("id") is not > 0
                    || entry["fields"] is not JArray fields
                    || fields.Any(row => row is not JObject field || ArrQueuePaging.HasAmbiguousFields(field)
                        || field["name"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace(field.Value<string>("name")))
                    || fields.Select(row => row.Value<string>("name")).Distinct(StringComparer.OrdinalIgnoreCase).Count() != fields.Count)
                    continue;
                JToken? Field(string name) => fields.Cast<JObject>().SingleOrDefault(f => f.Value<string>("name") == name)?["value"];
                var host = Field("host")?.Value<string>();
                if (Field("host")?.Type != JTokenType.String || string.IsNullOrWhiteSpace(host)
                    || Field("port")?.Type != JTokenType.Integer || Field("port")?.Value<int?>() is not (>= 1 and <= 65535)
                    || Field("useSsl")?.Type != JTokenType.Boolean
                    || Field("urlBase") is { Type: not (JTokenType.String or JTokenType.Null) }) continue;
                var port = Field("port")!.Value<int>();
                var scheme = Field("useSsl")!.Value<bool>() ? "https" : "http";
                var urlBase = (Field("urlBase")?.Value<string>() ?? "").Trim('/');
                var matches = config.GetAllTorrentClients().Where(pair =>
                {
                    if (!pair.Value.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)) return false;
                    var configured = pair.Value.Host.Contains("://", StringComparison.Ordinal)
                        ? pair.Value.Host : $"http://{pair.Value.Host}";
                    return Uri.TryCreate($"{configured}:{pair.Value.Port}", UriKind.Absolute, out var uri)
                        && uri.Scheme == scheme && uri.Port == port && string.IsNullOrEmpty(uri.UserInfo)
                        && uri.IdnHost.Equals(host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase)
                        && uri.AbsolutePath.Trim('/') == urlBase && uri.Query.Length == 0 && uri.Fragment.Length == 0;
                }).Take(2).ToArray();
                if (matches.Length == 1) routes[group.Key] = (matches[0].Key, entry.Value<int>("id"));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogDebug("Arr download-client mapping unavailable ({ErrorType}); named rows remain unverified", ex.GetType().Name);
            routes.Clear();
        }
        return routes;
    }

    private async Task<bool> VerifyQueueBlocklistStateAsync(TorrentInfo expected, ArrInstanceConfig arr, TorrentInfo current,
        bool requireStall, CancellationToken ct)
    {
        if (!CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current))
            throw new IOException("The torrent moved outside the verified Arr category.");
        var pause = FreeSpacePauseGuard.Read(_dbContext, current);
        var scanInterval = _config.GetTorrentClient(expected.ClientInstanceId)?.TorrentScanIntervalSeconds ?? 30;
        var (stalledDelay, _) = TorrentProcessor.ResolveStalledSettings(_config, current, arr);
        if (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current, pause)
            || requireStall && !FreeSpacePauseGuard.StallObservationIsCurrent(expected, pause, scanInterval, stalledDelay))
        {
            _logger.LogDebug("Queue blocklisting deferred by free-space protection for {Client}/{Hash}", current.ClientInstanceId, current.Hash);
            return false;
        }
        if (requireStall && (expected.Progress >= 1 || current.Progress >= 1
                || !SeedingService.HasConsistentRemovalProgress(expected, TorrentRemovalIntent.StalledDownload)
                || !SeedingService.HasConsistentRemovalProgress(current, TorrentRemovalIntent.StalledDownload)
                || expected.ObservedAmountLeft != current.ObservedAmountLeft))
            return false;
        if (requireStall && SeedingService.IsMetadataWithoutPayload(current))
        {
            var client = _qbitManager.GetClient(current.ClientInstanceId);
            if (client == null || await SeedingService.ReadRemovalTargetAsync(_config, _qbitManager, client, current,
                    TorrentRemovalIntent.StalledDownload, false, ct) == null)
                return false;
        }
        if (requireStall && !TorrentProcessor.HasExplicitStalledState(current) && !TorrentProcessor.AvailabilityIndicatesStall(current, arr))
            throw new IOException("The torrent recovered before blocklisting.");
        return true;
    }

    internal static async Task<int> RecordStalledDeletionAsync(TorrentarrDbContext db, TorrentInfo torrent,
        TorrentClientInstanceConfig settings, bool requireStall, bool rejected, CancellationToken ct, bool unregisteredDownload = false, bool configuredQueueRejection = false)
    {
        if (!db.Database.IsSqlite() || QueuePayloadPath(torrent.ContentPath) is not { } path) return 0;
        var key = StalledQueueKey(torrent);
        var legacy = LegacyStalledQueueKey(torrent);
        var from = rejected ? "removing" : "prepared";
        var to = rejected ? "prepared" : "removing";
        var endpoint = ParkingClientIdentity(settings);
        var binding = QueueReceiptEndpointScope.Known(torrent.EndpointBinding) ? torrent.EndpointBinding : null;
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.Stage', {to}, '$.NativeEndpointBinding',
                COALESCE(json_extract(Data, '$.NativeEndpointBinding'), {binding}))
            WHERE (Key={key} OR substr(Key, 1, length({key}) + 1)={key + ":"}
                OR Key={legacy} OR substr(Key, 1, length({legacy}) + 1)={legacy + ":"})
                AND json_valid(Data) AND json_extract(Data, '$.Stage')={from}
                AND COALESCE(json_extract(Data, '$.AttributionPending'), 0)=0
                AND json_extract(Data, '$.AddedOn')={torrent.AddedOn}
                AND ((json_extract(Data, '$.NativeEndpointBinding') IS NULL AND json_extract(Data, '$.ClientEndpoint')={endpoint}
                        AND (Key={legacy} OR substr(Key, 1, length({legacy}) + 1)={legacy + ":"}))
                    OR json_extract(Data, '$.NativeEndpointBinding')={binding})
                AND json_extract(Data, '$.ContentPath')={path}
                AND json_extract(Data, '$.TorrentCategory')={torrent.Category}
                AND json_extract(Data, '$.RequireStall')={(requireStall ? 1 : 0)}
                AND COALESCE(json_extract(Data, '$.UnregisteredDownload'), 0)={(unregisteredDownload ? 1 : 0)}
                AND COALESCE(json_extract(Data, '$.ConfiguredQueueRejection'), 0)={(configuredQueueRejection ? 1 : 0)}
            """, ct);
    }

    private async Task<bool> WriteStalledQueueActionAsync(string key, StalledQueueAction action, string? prior, CancellationToken ct)
    {
        var data = JsonConvert.SerializeObject(action);
        return (prior == null
            ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO NOTHING
                """, ct)
            : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={prior}
                """, ct)) == 1;
    }

    private OperationalIssueReport StalledQueueIssue(TorrentInfo torrent, string instance) => new(
        "import.stalled-blocklist", "automation", "Stalled torrent blocklisting is held",
        "Torrentarr could not verify the Arr queue action.", "Check Arr queue association and torrent-client connectivity.",
        ArrInstance: instance,
        ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash);

    private async Task ReportStalledQueueHoldAsync(TorrentInfo torrent, string instance, Exception error, CancellationToken ct)
    {
        var reason = DiagnosticText.Error(error);
        _logger.LogWarning("Stalled blocklist held for {Client}/{Hash}: {Reason}", torrent.ClientInstanceId, torrent.Hash, reason);
        if (_issues != null) await _issues.ReportAsync(StalledQueueIssue(torrent, instance).WithEvidence(reason), ct);
    }
}
