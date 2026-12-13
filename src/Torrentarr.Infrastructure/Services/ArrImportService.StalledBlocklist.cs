using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    private sealed record StalledQueueAction(string Arr, string Server, string Category, long AddedOn,
        string ClientEndpoint, string Client, string Hash, string TorrentCategory, int[] Rows, SearchCandidate[] Candidates, bool Replace, string Stage);

    private static string StalledQueueKey(TorrentInfo torrent) =>
        MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, "stalled-queue");

    public async Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
    {
        if (!_dbContext.Database.IsSqlite() || torrent.AddedOn <= 0) return;
        using var configuration = _config.BeginOperation();
        if (_config.Revision != _config.LatestRevision) return;
        var instance = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr) || FailedTorrentRouting.Enabled(arr))
            return;

        try
        {
            var key = StalledQueueKey(torrent);
            var prior = await ReadParkingReceiptAsync(key, ct);
            if (prior != null)
            {
                var old = JsonConvert.DeserializeObject<StalledQueueAction>(prior);
                if (old?.AddedOn == torrent.AddedOn) return;
            }

            var endpoint = await VerifyStalledQueueOwnerAsync(torrent, arr, removed: false, ct);
            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            var rows = (await queue.Read(ct)).Where(row => HashMatches(row.Hash, torrent.Hash)).ToArray();
            if (rows.Length == 0) return;
            var candidates = rows.SelectMany(row => row.Candidates).DistinctBy(candidate => (candidate.ArrId, candidate.SeriesId)).ToArray();
            if (rows.Any(row => row.Id <= 0 || arr.ReSearch && row.Candidates.Length == 0))
                throw new IOException("The Arr queue does not provide complete row or replacement identity.");
            var action = new StalledQueueAction(instance, ArrActivityTracking.ServerKey(arr),
                category, torrent.AddedOn, endpoint, torrent.ClientInstanceId, torrent.Hash, torrent.Category, rows.Select(row => row.Id).Distinct().ToArray(),
                candidates, arr.ReSearch, "prepared");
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
        if (!removed) await PrepareStalledBlocklistAsync(torrent, category, ct);
        var key = StalledQueueKey(torrent);
        try
        {
            using var configuration = _config.BeginOperation();
            using var processing = ConfigMutationGuard.EnterProcessing();
            if (_config.Revision != _config.LatestRevision) return;
            var raw = await ReadParkingReceiptAsync(key, ct);
            var action = raw == null ? null : JsonConvert.DeserializeObject<StalledQueueAction>(raw);
            if (action == null || action.AddedOn != torrent.AddedOn || action.Stage == "done") return;
            if (removed && action.Stage is "prepared" or "attempted")
            {
                action = action with { Stage = action.Stage == "attempted" ? "removed-attempted" : "removed" };
                if (!await WriteStalledQueueActionAsync(key, action, raw, ct)) return;
                raw = JsonConvert.SerializeObject(action);
            }
            if (!_config.ArrInstances.TryGetValue(action.Arr, out var arr) || action.Server != ArrActivityTracking.ServerKey(arr)
                || !CategoryPathHelper.CategoryEquals(action.Category, category) || !CategoryPathHelper.CategoryEquals(arr.Category, category))
                throw new IOException("The Arr instance or category changed after queue verification.");
            removed |= action.Stage is "removed" or "removed-attempted";
            if (FailedTorrentRouting.Enabled(arr) || (!removed && !arr.Torrent.ReSearchStalled)) return;
            var endpoint = await VerifyStalledQueueOwnerAsync(torrent, arr, removed, ct);
            if (action.ClientEndpoint != endpoint)
                throw new IOException("The owning torrent client endpoint changed after queue verification.");

            using var queue = OpenParkingQueue(arr, allowSeriesFallback: true);
            var rows = (await queue.Read(ct)).Where(row => HashMatches(row.Hash, torrent.Hash)).ToArray();
            if (rows.Any(row => !action.Rows.Contains(row.Id)))
                throw new IOException("An unverified Arr queue row now uses this hash.");
            if (rows.Length == 0 && action.Stage is "prepared" or "removed")
                throw new IOException("The verified queue disappeared before a blocklist attempt.");
            if (_config.Revision != _config.LatestRevision || ConfigMutationGuard.IsRenamePending()) return;

            var attempted = action with { Stage = removed ? "removed-attempted" : "attempted" };
            if (!await WriteStalledQueueActionAsync(key, attempted, raw, ct)) return;
            raw = JsonConvert.SerializeObject(attempted);
            foreach (var row in rows)
            {
                if (!await queue.Remove(row.Id, true, ct))
                    throw new IOException("Arr did not confirm the queue-only blocklist.");
            }
            if ((await queue.Read(ct)).Any(row => HashMatches(row.Hash, torrent.Hash)))
                throw new IOException("Arr still reports a queue row for this download.");

            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            if (!await WriteStalledQueueActionAsync(key, action with { Stage = "done" }, raw, ct)) return;
            if (action.Replace && arr.ReSearch)
            {
                var candidates = System.Text.Json.JsonSerializer.Serialize(action.Candidates);
                await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_sonarr_search_retries (ArrInstance, DownloadId, CandidatesJson, BlocklistPending, ConsecutiveFailures)
                    VALUES ({action.Arr}, {torrent.Hash.ToUpperInvariant()}, {candidates}, 0, 0)
                    ON CONFLICT(ArrInstance, DownloadId) DO NOTHING
                    """, ct);
            }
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
              AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('removed', 'removed-attempted')
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key LIMIT 25
            """).AsNoTracking().ToListAsync(ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            foreach (var row in rows)
            {
                if (_config.Revision != _config.LatestRevision) return;
                cursor.Position = row.Key;
                var action = JsonConvert.DeserializeObject<StalledQueueAction>(row.Data)!;
                await ProcessStalledBlocklistAsync(new TorrentInfo
                {
                    Hash = action.Hash,
                    ClientInstanceId = action.Client,
                    AddedOn = action.AddedOn,
                    Category = action.TorrentCategory
                }, category, removed: true, budget.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        if (rows.Count > 0 && _config.Revision == _config.LatestRevision)
            MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
    }

    private async Task<string> VerifyStalledQueueOwnerAsync(TorrentInfo expected, ArrInstanceConfig arr, bool removed, CancellationToken ct)
    {
        string? endpoint = null;
        foreach (var (id, settings) in _config.GetAllTorrentClients())
        {
            var owner = id.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase);
            if (!owner && (string.IsNullOrWhiteSpace(settings.Host) || settings.Host == "CHANGE_ME")) continue;
            var client = settings.Disabled ? null : _qbitManager.GetClient(id);
            if (client == null) throw new IOException("A relevant torrent client inventory is unavailable.");
            var current = await client.GetTorrentAsync(expected.Hash, ct);
            if (!owner)
            {
                if (current != null) throw new IOException("More than one torrent client can own the Arr queue row.");
                continue;
            }

            endpoint = ParkingClientIdentity(settings);
            if (removed ? current != null : current == null || current.AddedOn != expected.AddedOn
                || !CategoryPathHelper.CategoryEquals(current.Category, expected.Category) || current.IsAutomationExcluded())
                throw new IOException("The original torrent incarnation could not be verified.");
            if (!removed && current != null)
            {
                current.ClientInstanceId = id;
                if (!CategoryOwnershipHelper.ArrOwnsTorrent(_config, arr, current))
                    throw new IOException("The torrent moved outside the verified Arr category.");
                if ((!TorrentProcessor.HasExplicitStalledState(current) && !TorrentProcessor.AvailabilityIndicatesStall(current, arr))
                    || TorrentTags.Has(current.Tags, TorrentTags.FreeSpacePaused)
                    || await _dbContext.TorrentLibrary.AsNoTracking().AnyAsync(row =>
                        row.QbitInstance == id && row.Hash == current.Hash && row.FreeSpacePaused, ct))
                    throw new IOException("The torrent recovered or was paused for free space.");
            }
        }
        return endpoint ?? throw new IOException("No configured client owns the torrent.");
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
