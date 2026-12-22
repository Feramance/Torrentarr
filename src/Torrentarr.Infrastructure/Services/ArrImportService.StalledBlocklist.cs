using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    private const string MissingQueueOutputPath = "An Arr queue row for this hash has no verifiable full output path.";
    internal const string VerifiedQueueRoute = "The Arr queue row was matched to its reported download client and hash.";
    internal const string VerifiedQueueAbsence = "The Arr queue no longer contains this download.";
    private sealed record StalledQueueAction(string Arr, string Server, string Category, long AddedOn,
        string ClientEndpoint, string Client, string Hash, string TorrentCategory, int[] Rows, SearchCandidate[] Candidates, bool Replace, string Stage,
        string? ContentPath = null, bool RequireStall = true, int? InFlightRow = null, int[]? ConfirmedRows = null, Dictionary<int, string>? QueueEvidence = null, string? ActionId = null, bool UnregisteredDownload = false);

    private static string StalledQueueKey(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "stalled-queue");

    internal static bool CanDeferStalledQueueIssue(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var key = StalledQueueKey(torrent);
        var raw = db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefault();
        if (raw == null) return true;
        var action = JsonConvert.DeserializeObject<StalledQueueAction>(raw);
        return action is { InFlightRow: null } && (action.Stage == "done" || action.Stage == "prepared"
            && action.ContentPath != null && action.QueueEvidence != null && action.ConfirmedRows is not { Length: > 0 });
    }

    public Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: true, ct);

    public Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, TorrentRemovalIntent intent, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: true, ct, unregisteredDownload: intent == TorrentRemovalIntent.UnregisteredDownload);

    public Task PreparePostImportBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default) =>
        PrepareQueueBlocklistAsync(torrent, category, requireStall: false, ct);

    private async Task PrepareQueueBlocklistAsync(TorrentInfo torrent, string category, bool requireStall, CancellationToken ct, bool unregisteredDownload = false)
    {
        if (!_dbContext.Database.IsSqlite() || torrent.AddedOn <= 0) return;
        using var configuration = _config.BeginOperation();
        if (!_config.IsOperationCurrent()) return;
        var instance = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr) || requireStall && FailedTorrentRouting.Enabled(arr))
            return;

        try
        {
            var key = StalledQueueKey(torrent);
            var prior = await ReadParkingReceiptAsync(key, ct);
            var old = prior == null ? null : JsonConvert.DeserializeObject<StalledQueueAction>(prior);
            if (old?.AddedOn == torrent.AddedOn
                && (old.Stage != "prepared" || old.InFlightRow.HasValue || old.ConfirmedRows is { Length: > 0 })) return;

            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            var (rows, current, otherRows) = await ReadOwnedQueueAsync(queue, torrent, removed: false, ct);
            if (!VerifyQueueBlocklistState(torrent, arr, current!, requireStall && !unregisteredDownload)) return;
            if (unregisteredDownload && (_seedingService == null || (await _seedingService.EvaluateRemovalAsync(current!, TorrentRemovalIntent.UnregisteredDownload, ct))?.Allowed != true)) return;
            var endpoint = ParkingClientIdentity(_config.GetTorrentClient(torrent.ClientInstanceId)!);
            if (rows.Length == 0)
            {
                if (otherRows) throw new IOException("The Arr output path does not match the torrent's payload.");
                return;
            }
            var candidates = rows.SelectMany(row => row.Candidates).DistinctBy(candidate => (candidate.ArrId, candidate.SeriesId)).ToArray();
            if (rows.Any(row => row.Id <= 0 || arr.ReSearch && row.Candidates.Length == 0)
                || rows.Select(row => row.Id).Distinct().Count() != rows.Length
                || arr.ReSearch && candidates.Count(candidate => candidate.ArrId == 0) > 1)
                throw new IOException("The Arr queue does not provide complete row or replacement identity.");
            var action = new StalledQueueAction(instance, ArrActivityTracking.ServerKey(arr),
                category, torrent.AddedOn, endpoint, torrent.ClientInstanceId, torrent.Hash, torrent.Category, rows.Select(row => row.Id).Distinct().ToArray(),
                candidates, arr.ReSearch, "prepared", QueuePayloadPath(torrent.ContentPath), requireStall,
                QueueEvidence: rows.ToDictionary(row => row.Id, QueueRowEvidence),
                ActionId: (old?.AddedOn == torrent.AddedOn ? old.ActionId : null) ?? Guid.NewGuid().ToString("N"),
                UnregisteredDownload: unregisteredDownload);
            await WriteStalledQueueActionAsync(key, action, prior, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ReportStalledQueueHoldAsync(torrent, category, ex, ct);
        }
    }

    public async Task ProcessStalledBlocklistAsync(TorrentInfo torrent, string category, bool removed, CancellationToken ct = default)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        if (!removed && HasExplicitOrAvailableStall(torrent, category))
            await PrepareStalledBlocklistAsync(torrent, category, ct);
        var key = StalledQueueKey(torrent);
        try
        {
            using var configuration = _config.BeginOperation();
            using var processing = ConfigMutationGuard.EnterProcessing();
            if (!_config.IsOperationCurrent()) return;
            var raw = await ReadParkingReceiptAsync(key, ct);
            var action = raw == null ? null : JsonConvert.DeserializeObject<StalledQueueAction>(raw);
            if (action == null || action.AddedOn != torrent.AddedOn || action.Stage == "done") return;
            if (action.ContentPath == null || action.QueueEvidence == null || action.Stage is "attempted" or "removed-attempted")
                throw new IOException("The saved queue action predates verified payload paths or has an uncertain blocklist result.");
            if (!_config.ArrInstances.TryGetValue(action.Arr, out var arr) || action.Server != ArrActivityTracking.ServerKey(arr)
                || !CategoryPathHelper.CategoryEquals(action.Category, category) || !CategoryPathHelper.CategoryEquals(arr.Category, category))
                throw new IOException("The Arr instance or category changed after queue verification.");
            var settings = _config.GetTorrentClient(torrent.ClientInstanceId);
            if (settings == null || action.ClientEndpoint != ParkingClientIdentity(settings)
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
            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            while (true)
            {
                var (rows, current, _) = await ReadOwnedQueueAsync(queue, torrent, removed, ct);
                if (action.InFlightRow.HasValue)
                    throw new IOException("An earlier blocklist response is uncertain. Verify the Arr blocklist before retrying.");
                if (!removed && !VerifyQueueBlocklistState(torrent, arr, current!, action.RequireStall)) return;
                var confirmed = action.ConfirmedRows ?? [];
                if (rows.Any(row => !action.QueueEvidence.TryGetValue(row.Id, out var savedRow)
                        || !MatchesQueueRowEvidence(row, savedRow) || confirmed.Contains(row.Id))
                    || action.Rows.Except(confirmed).Except(rows.Select(row => row.Id)).Any())
                    throw new IOException("The verified Arr queue rows changed before blocklisting could be confirmed.");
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
                try
                {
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
                    await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw,
                        JsonConvert.SerializeObject(action with { InFlightRow = null }));
                    if (ex is MutationNotDispatchedException) return;
                    throw;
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
            await transaction.CommitAsync(ct);
            if (_issues != null) await _issues.ResolveAsync(StalledQueueIssue(torrent, category), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ReportStalledQueueHoldAsync(torrent, category, ex, ct);
        }
    }

    private async Task ReconcileRemovedStalledBlocklistsAsync(string category, CancellationToken ct)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        var instance = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (instance == null) return;
        var cursorKey = MaintenancePersistence.Key("", "", $"cursor:stalled-queue:{instance.ToUpperInvariant()}");
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key LIKE '%|stalled-queue'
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
                var action = JsonConvert.DeserializeObject<StalledQueueAction>(row.Data)!;
                await ProcessStalledBlocklistAsync(new TorrentInfo
                {
                    Hash = action.Hash,
                    ClientInstanceId = action.Client,
                    AddedOn = action.AddedOn,
                    Category = action.TorrentCategory,
                    ContentPath = action.ContentPath ?? ""
                }, category, removed: false, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (rows.Count > 0 && _config.Revision == _config.LatestRevision)
            MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
        if (!budget.IsCancellationRequested && _config.IsOperationCurrent())
            await RecheckStalledQueueIssuesAsync(instance, budget.Token);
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
            if (holds.Count == 0) return;
            using var queue = OpenParkingQueue(arr);
            var snapshot = await queue.Read(ct);
            var attributionScope = QueueAttributionScope(_config);
            var attribution = holds.Where(hold => (hold.Evidence?.AffectedArrCheckedAt == null
                    || hold.Evidence.AffectedArrScope != attributionScope
                    || hold.Evidence.AffectedArrCheckedAt <= started.AddMinutes(-5))
                    && (_config.ArrInstances.Count > 1 || snapshot.Any(row =>
                        HashMatches(row.Hash, hold.SubjectId) && QueuePayloadPath(row.OutputPath) != null)))
                .OrderBy(hold => hold.Evidence?.AffectedArrCheckedAt).ThenBy(hold => hold.Id).FirstOrDefault();
            if (attribution != null)
            {
                try { await RefreshAffectedQueueArrInstancesAsync(attribution, started, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug("Unable to record Arr queue attribution ({ErrorType})", ex.GetType().Name);
                }
            }
            var queued = snapshot.Select(row => row.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var named = snapshot.Where(row => !string.IsNullOrWhiteSpace(row.DownloadClient))
                .Select(row => row.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var hold in holds)
            {
                var stillQueued = queued.Contains(hold.SubjectId);
                if (stillQueued
                    ? !named.Contains(hold.SubjectId) || hold.Evidence?.Detail?.Contains(MissingQueueOutputPath, StringComparison.Ordinal) != true
                    : queued.Any(string.IsNullOrWhiteSpace)) continue;
                if (!_config.IsOperationCurrent() || ct.IsCancellationRequested) return;
                if (_config.GetTorrentClient(hold.ClientInstance)?.Disabled != false
                    || _qbitManager.GetClient(hold.ClientInstance) is not { } client)
                    continue;
                try
                {
                    var current = await client.GetTorrentAsync(hold.SubjectId, ct);
                    if (current != null)
                    {
                        current.ClientInstanceId = hold.ClientInstance;
                        if (!CategoryOwnershipHelper.ArrOwnsTorrent(_config, arr, current)) continue;
                    }
                    var subject = new TorrentInfo { ClientInstanceId = hold.ClientInstance, Hash = hold.SubjectId };
                    var raw = await ReadParkingReceiptAsync(StalledQueueKey(subject), ct);
                    if (raw != null)
                    {
                        var action = JsonConvert.DeserializeObject<StalledQueueAction>(raw);
                        if (action == null || action.InFlightRow.HasValue || action.Stage is not ("done" or "prepared")
                            || action.Stage == "prepared" && action.ConfirmedRows is { Length: > 0 }) continue;
                    }
                    if (stillQueued)
                    {
                        if (current == null) continue;
                        var (matches, _, otherRows) = await ReadOwnedQueueAsync(queue, current, removed: false, ct);
                        if (otherRows || !matches.Any(row => row.VerifiedClientId.HasValue)) continue;
                    }
                    if (!_config.IsOperationCurrent()) return;
                    await _issues.ResolveVerifiedAsync(StalledQueueIssue(subject, arr.Category), started,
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
        var owner = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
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
        if (string.IsNullOrEmpty(path)) return null;
        var key = path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal)
            ? path.TrimEnd('/') : ClientPathKey(path);
        if (key.Length == 0 || !key.StartsWith('/') && !(key.Length > 2 && char.IsAsciiLetter(key[0]) && key[1..3] == ":/")
            || key.Split('/').Any(part => part is "." or "..")) return null;
        return key;
    }

    // A successful Sonarr queue DELETE acknowledges one tracked download, not one episode row.
    private static int[] ConfirmBlocklistRows(ParkingQueue queue, ParkingQueueRow[] rows, int[] confirmed)
        => queue.Adapter is SonarrClient
            ? [.. confirmed, .. rows.Select(row => row.Id)]
            : [.. confirmed, rows[0].Id];

    private async Task<ParkingQueueRow[]> ReadOwnedQueueRowsAsync(ParkingQueue queue, TorrentInfo expected,
        bool removed, CancellationToken ct) => (await ReadOwnedQueueAsync(queue, expected, removed, ct, allowClientRoute: false)).Rows;

    private async Task<(ParkingQueueRow[] Rows, TorrentInfo? Current, bool OtherRows)> ReadOwnedQueueAsync(
        ParkingQueue queue, TorrentInfo expected, bool removed, CancellationToken ct, bool allowClientRoute = true)
    {
        var path = QueuePayloadPath(expected.ContentPath) ?? throw new IOException("The torrent has no verifiable full content path.");
        var queueRows = (await queue.Read(ct)).Where(row => HashMatches(row.Hash, expected.Hash)).ToArray();
        var needsMapping = allowClientRoute && queueRows.Any(row => string.IsNullOrWhiteSpace(row.DownloadClient)
            && QueuePayloadPath(row.OutputPath) is { } output && output != path);
        var routes = allowClientRoute && (needsMapping || queueRows.Any(row => !string.IsNullOrWhiteSpace(row.DownloadClient)))
            ? await ReadQueueClientRoutesAsync(queue.Adapter, ct) : new Dictionary<string, (string Instance, int Id)>();
        var mappedCopies = needsMapping && routes.Values.Any(route =>
            route.Instance.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase)) ? new List<QueueTorrentCopy>() : null;
        if (allowClientRoute && queueRows.Any(row => !string.IsNullOrWhiteSpace(row.DownloadClient)
            && !routes.ContainsKey(row.DownloadClient)))
            throw new IOException("An Arr queue row reports an unverified download client.");
        var relevant = queueRows.Where(row => !routes.TryGetValue(row.DownloadClient ?? "", out var route)
                || route.Instance.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase))
            .Select(row => routes.TryGetValue(row.DownloadClient ?? "", out var route) ? row with { VerifiedClientId = route.Id } : row).ToArray();
        if (relevant.Any(row => QueuePayloadPath(row.OutputPath) == null
            && !(row.VerifiedClientId.HasValue && string.IsNullOrWhiteSpace(row.OutputPath))))
            throw new IOException(MissingQueueOutputPath);
        var needsPathProof = relevant.Any(row => !row.VerifiedClientId.HasValue);

        TorrentInfo? current = null;
        var foundOwner = false;
        foreach (var (id, settings) in _config.GetAllTorrentClients())
        {
            var owner = id.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase);
            if (!owner && (!needsPathProof || string.IsNullOrWhiteSpace(settings.Host) || settings.Host == "CHANGE_ME")) continue;
            var client = settings.Disabled ? null : _qbitManager.GetClient(id);
            if (client == null) throw new IOException("A relevant torrent client inventory is unavailable.");
            var copy = await client.GetTorrentAsync(expected.Hash, ct);
            if (mappedCopies != null && (owner || copy != null))
            {
                var host = QueueClientHost(settings) ?? throw new IOException("A torrent client host could not be verified for Arr path mapping.");
                mappedCopies.Add(new(id, host, owner ? expected.ContentPath : copy!.ContentPath));
            }
            if (!owner)
            {
                if (copy != null && (QueuePayloadPath(copy.ContentPath) is not { } otherPath || otherPath == path))
                    throw new IOException("More than one torrent client can own the Arr queue row.");
                continue;
            }

            foundOwner = true;
            current = copy;
            if (removed ? copy != null : copy == null || copy.AddedOn != expected.AddedOn
                || QueuePayloadPath(copy.ContentPath) != path || !CategoryPathHelper.CategoryEquals(copy.Category, expected.Category)
                || copy.IsAutomationExcluded())
                throw new IOException("The original torrent incarnation could not be verified.");
            if (current != null) current.ClientInstanceId = id;
        }
        if (!foundOwner) throw new IOException("No configured client owns the torrent.");
        var mappings = mappedCopies == null ? null : await queue.Adapter.ReadActivityAsync("remotepathmapping", ct);
        var owned = relevant.Select(row =>
        {
            if (row.VerifiedClientId.HasValue)
                return QueuePayloadPath(row.OutputPath) == path || string.IsNullOrWhiteSpace(row.OutputPath) ? row : null;
            if (mappedCopies == null)
                return QueuePayloadPath(row.OutputPath) == path ? row : null;
            return AttributeQueuePath(row.OutputPath, mappedCopies, mappings!)?.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase) == true
                ? row with { CrossMounted = QueuePayloadPath(row.OutputPath) != path }
                : null;
        }).OfType<ParkingQueueRow>().ToArray();
        var otherRows = owned.Length != relevant.Length;
        // Sonarr may remove every episode row for a tracked download in one request.
        if (queue.Adapter is SonarrClient && owned.Length > 0 && owned.Length != queueRows.Length)
            throw new IOException("A Sonarr queue row for this download has a different output path.");
        return (owned, current, otherRows);
    }

    private async Task<Dictionary<string, (string Instance, int Id)>> ReadQueueClientRoutesAsync(IArrActivityClient adapter, CancellationToken ct)
    {
        var routes = new Dictionary<string, (string Instance, int Id)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var clients = await adapter.ReadActivityAsync("downloadclient", ct);
            foreach (var group in clients.OfType<JObject>().Where(entry => entry.Value<string>("name") is { Length: > 0 })
                .GroupBy(entry => entry.Value<string>("name")!, StringComparer.OrdinalIgnoreCase))
            {
                if (group.Count() != 1) continue;
                var entry = group.Single();
                if (!string.Equals(entry.Value<string>("implementation"), "QBittorrent", StringComparison.OrdinalIgnoreCase)
                    || entry.Value<int?>("id") is not > 0 || entry["fields"] is not JArray fields) continue;
                JToken? Field(string name) => fields.OfType<JObject>().SingleOrDefault(f => f.Value<string>("name") == name)?["value"];
                var host = Field("host")?.Value<string>();
                if (string.IsNullOrWhiteSpace(host) || Field("port")?.Value<int?>() is not (>= 1 and <= 65535)
                    || Field("useSsl")?.Type != JTokenType.Boolean) continue;
                var port = Field("port")!.Value<int>();
                var scheme = Field("useSsl")!.Value<bool>() ? "https" : "http";
                var urlBase = (Field("urlBase")?.Value<string>() ?? "").Trim('/');
                var matches = _config.GetAllTorrentClients().Where(pair =>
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
            _logger.LogDebug("Arr download-client mapping unavailable ({ErrorType}); named rows remain unverified", ex.GetType().Name);
            routes.Clear();
        }
        return routes;
    }

    private bool VerifyQueueBlocklistState(TorrentInfo expected, ArrInstanceConfig arr, TorrentInfo current, bool requireStall)
    {
        if (!CategoryOwnershipHelper.ArrOwnsTorrent(_config, arr, current))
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
        if (requireStall && !TorrentProcessor.HasExplicitStalledState(current) && !TorrentProcessor.AvailabilityIndicatesStall(current, arr))
            throw new IOException("The torrent recovered before blocklisting.");
        return true;
    }

    internal static async Task RecordStalledDeletionAsync(TorrentarrDbContext db, TorrentInfo torrent,
        TorrentClientInstanceConfig settings, bool requireStall, bool rejected, CancellationToken ct, bool unregisteredDownload = false)
    {
        if (!db.Database.IsSqlite() || QueuePayloadPath(torrent.ContentPath) is not { } path) return;
        var key = StalledQueueKey(torrent);
        var from = rejected ? "removing" : "prepared";
        var to = rejected ? "prepared" : "removing";
        var endpoint = ParkingClientIdentity(settings);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.Stage', {to})
            WHERE Key={key} AND json_valid(Data) AND json_extract(Data, '$.Stage')={from}
                AND json_extract(Data, '$.AddedOn')={torrent.AddedOn}
                AND json_extract(Data, '$.ClientEndpoint')={endpoint} AND json_extract(Data, '$.ContentPath')={path}
                AND json_extract(Data, '$.TorrentCategory')={torrent.Category}
                AND json_extract(Data, '$.RequireStall')={(requireStall ? 1 : 0)}
                AND COALESCE(json_extract(Data, '$.UnregisteredDownload'), 0)={(unregisteredDownload ? 1 : 0)}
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

    private OperationalIssueReport StalledQueueIssue(TorrentInfo torrent, string category) => new(
        "import.stalled-blocklist", "automation", "Stalled torrent blocklisting is held",
        "Torrentarr could not verify the Arr queue action.", "Check Arr queue ownership and torrent-client connectivity.",
        ArrInstance: CategoryOwnershipHelper.FindArrSectionForCategory(_config, category) ?? "",
        ClientInstance: torrent.ClientInstanceId, SubjectType: "torrent", SubjectId: torrent.Hash);

    private async Task ReportStalledQueueHoldAsync(TorrentInfo torrent, string category, Exception error, CancellationToken ct)
    {
        var reason = DiagnosticText.Error(error);
        _logger.LogWarning("Stalled blocklist held for {Client}/{Hash}: {Reason}", torrent.ClientInstanceId, torrent.Hash, reason);
        if (_issues != null) await _issues.ReportAsync(StalledQueueIssue(torrent, category).WithEvidence(reason), ct);
    }
}
