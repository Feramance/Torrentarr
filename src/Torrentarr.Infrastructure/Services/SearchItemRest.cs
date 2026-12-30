using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal sealed record SearchRestState(long SearchRestUntil);

internal sealed class SearchItemRest(IReadOnlyDictionary<string, long>? expiries)
{
    internal const int ConfirmationSeconds = 30 * 60;
    private static string ItemKey(int id, string scope) => id + ":" + scope.ToUpperInvariant();
    private static string Prefix(string instance, ArrInstanceConfig arr) =>
        MaintenancePersistence.Key(instance, "", "search-rest:" + ArrActivityTracking.ServerKey(arr) + ":");

    internal string? Hold(int id, string scope, int minutes, long now)
    {
        if (minutes <= 0) return null;
        if (expiries == null) return "Item rest evidence unavailable";
        var expiry = expiries.GetValueOrDefault(ItemKey(id, scope));
        return expiry > now ? $"Unsuccessful-search rest until {DateTimeOffset.FromUnixTimeSeconds(expiry):O}" : null;
    }

    internal static async Task<SearchItemRest> ObserveAsync(TorrentarrDbContext? db, string? instance,
        ArrInstanceConfig arr, CancellationToken ct)
    {
        if (arr.Search.UnsuccessfulSearchRestMinutes <= 0) return new(new Dictionary<string, long>());
        if (db == null || instance == null) return new(null);
        try
        {
            var prefix = Prefix(instance, arr);
            var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix)).ToListAsync(ct);
            var result = new Dictionary<string, long>();
            foreach (var row in rows)
            {
                var state = Newtonsoft.Json.JsonConvert.DeserializeObject<SearchRestState>(row.Data);
                if (state == null || state.SearchRestUntil is <= 0 or > 253402300799) return new(null);
                result[row.Key[prefix.Length..]] = state.SearchRestUntil;
            }
            return new(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return new(null); }
    }

    internal static async Task ReconcileAsync(TorrentarrDbContext db, string instance, ArrInstanceConfig arr,
        IReadOnlyList<(SearchDecision Row, SearchDecisionHistory.Decision? Entry)> decisions,
        JArray history, DateTimeOffset now, CancellationToken ct, ArrActivityCollector.SearchGrabIndex? grabs = null,
        IReadOnlyList<KeyValuePair<string, ArrInstanceConfig>>? peers = null)
    {
        if (arr.Search.UnsuccessfulSearchRestMinutes <= 0 || !db.Database.IsSqlite()) return;
        var dates = SearchPacing.ReadGrabDates(arr.Type, history, now.ToUnixTimeSeconds());
        if (dates == null || history.Any(token => token is not JObject
            || token["eventType"]?.Value<string>()?.ToLowerInvariant() is not ("grabbed" or "1")
            || string.IsNullOrWhiteSpace(token["downloadId"]?.Value<string>()))) return;
        if (db.Database.CurrentTransaction != null) return; // caller owns a different proof boundary
        var ids = decisions.Where(pair => pair.Entry?.CommandId != null).Select(pair => pair.Entry!.CommandId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return;
        var server = ArrActivityTracking.ServerKey(arr);
        var peerServers = ArrCommandIncarnation.PeerServerKeys(arr, peers);
        var timeout = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(1);
        var advanced = new List<(SearchDecision Row, long At)>();
        var marked = new List<ArrActivityOperation>();
        try
        {
            // SQLite takes the short writer transaction before reading the proof. A newly
            // registered incarnation cannot race an independently committed rest insert.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var operations = await db.ArrActivityOperations.AsNoTracking().Where(operation =>
                peerServers.Contains(operation.Server) && operation.Type == arr.Type && ids.Contains(operation.CommandId)).ToListAsync(ct);
            var byId = operations.Where(operation => operation.Instance == instance && operation.Server == server).ToLookup(operation => operation.CommandId);
            var known = await ArrActivityCollector.ReadKnownIncarnationsAsync(db, ids, [instance], arr, ct, peers: peers);
            var groups = ArrCommandIncarnation.NormalizeKnown(operations.Concat(known)
                .Where(operation => peerServers.Contains(operation.Server) && operation.Type == arr.Type))
                .ToLookup(operation => operation.CommandId);
            foreach (var operation in operations.Where(operation => !operation.ReusedCommandId && groups[operation.CommandId].Count() > 1))
            {
                await db.ArrActivityOperations.Where(row => row.Instance == operation.Instance && row.Server == operation.Server
                        && row.Type == operation.Type && row.CommandId == operation.CommandId && row.SubmissionId == operation.SubmissionId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ReusedCommandId, true), ct);
                operation.ReusedCommandId = true;
                marked.Add(operation);
            }
            foreach (var (row, decision) in decisions)
            {
                if (decision?.CommandId is not int id || row.GrabbedAt != null || row.NoGrabAt != null
                    || ArrCommandIncarnation.MatchSubmission(byId[id], id, decision.SubmittedAt, decision.SubmissionId)
                        is not { Kind: "search", Outcome: "completed", ConfirmedAt: long completed } operation
                    || !ArrCommandIncarnation.CanUseTerminalProof(operation, groups[id].ToArray())
                    || completed < operation.SubmittedAt
                    || completed + ConfirmationSeconds > now.ToUnixTimeSeconds()
                    // Late collection cannot establish absence during a missed confirmation window.
                    || now.ToUnixTimeSeconds() - completed - ConfirmationSeconds > 15 * 60
                    || !SearchDecisionHistory.MatchesSource(decision, server, arr.Type) || !SearchDecisionHistory.HasCompleteCoverage(decision)
                    || (grabs == null ? ArrActivityCollector.FindSearchGrab(decision, history, now) : grabs.Find(decision, now)) != null
                    || decision.Item.Reason.Equals("Retry", StringComparison.OrdinalIgnoreCase)) continue;
                var at = completed + ConfirmationSeconds;
                // Confirm the exact pending decision is still present. NoGrab and every rest
                // row are committed together, never as independent writes.
                if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE torrentarr_search_decisions SET NoGrabAt={at} WHERE Instance={row.Instance} AND Key={row.Key}
                        AND Data={row.Data} AND ObservedAt={row.ObservedAt} AND GrabbedAt IS NULL AND NoGrabAt IS NULL
                    """, ct) != 1) continue;
                var expiry = at + arr.Search.UnsuccessfulSearchRestMinutes * 60L;
                var prefix = Prefix(instance, arr);
                var data = Newtonsoft.Json.JsonConvert.SerializeObject(new SearchRestState(expiry));
                var keys = System.Text.Json.JsonSerializer.Serialize(decision.CoveredIds.Distinct().Select(item => prefix + ItemKey(item, decision.Item.Scope)));
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data) SELECT value, {data} FROM json_each({keys}) WHERE 1
                    ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data
                    WHERE CASE WHEN json_valid(Data) THEN json_extract(Data, '$.SearchRestUntil') END < {expiry}
                    """, ct);
                advanced.Add((row, at));
            }
            await transaction.CommitAsync(ct);
        }
        finally { db.Database.SetCommandTimeout(timeout); }
        // The enclosing activity pass may already track these rows. Reflect committed raw
        // updates without rewriting them or tripping its own concurrency tokens.
        foreach (var operation in marked)
        {
            var tracked = db.ChangeTracker.Entries<ArrActivityOperation>().FirstOrDefault(entry =>
                entry.Entity.Instance == operation.Instance && entry.Entity.Server == operation.Server && entry.Entity.Type == operation.Type
                && entry.Entity.CommandId == operation.CommandId && entry.Entity.SubmissionId == operation.SubmissionId);
            if (tracked == null) continue;
            var property = tracked.Property(entry => entry.ReusedCommandId);
            property.CurrentValue = property.OriginalValue = true;
            property.IsModified = false;
        }
        foreach (var (row, at) in advanced)
        {
            row.NoGrabAt = at;
            var tracked = db.Entry(row);
            if (tracked.State == EntityState.Detached) continue;
            var property = tracked.Property(entry => entry.NoGrabAt);
            property.OriginalValue = at;
            property.IsModified = false;
        }

    }
}
