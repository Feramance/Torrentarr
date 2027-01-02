using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    private const string ScopedPendingRetryPrefix = "monitor:shared-storage-scoped-pending:";
    private sealed record ScopedPendingRetry(string Scope, long Next);

    internal static bool IsScopedPendingIssue(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry? registry, OperationalIssue issue)
    {
        if (registry == null || issue.Code != PendingCode || SubjectTorrent(issue.ClientInstance, issue.SubjectId) is not { } torrent) return false;
        try
        {
            return HasDeclaredMappedEndpoint(config, registry, torrent.ClientInstanceId)
                && MaintenancePersistence.ReadRaw(db, Key(torrent)) is { } raw
                && Parse(Key(torrent), raw) is { Pending: true, PhysicalPending: true, Shared: false };
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { return false; }
    }

    // One due physical scope per monitor pass, rather than a global retry shared
    // by unrelated endpoints. This only retires unconfirmed suspicion. Confirmed
    // collisions continue to require the stricter recovery path.
    internal static async Task RecoverScopedPendingAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, IOperationalIssueReporter reporter, DateTime now, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith(Suffix))
            .Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        var pending = new List<(string Key, string Data, Held State, TorrentInfo Torrent)>();
        var configured = config.GetAllTorrentClients();
        var names = configured.Keys.ToDictionary(id => id.ToUpperInvariant(), StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var separator = row.Key.IndexOf('|');
            if (separator <= 0 || !names.TryGetValue(row.Key[..separator], out var id) || KeyTorrent(row.Key, id) is not { } torrent) continue;
            try
            {
                var held = Parse(row.Key, row.Data);
                if (held.Pending && !held.Shared && held.PhysicalPending) pending.Add((row.Key, row.Data, held, torrent));
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { }
        }
        foreach (var group in pending.GroupBy(row => row.State.EndpointBinding).OrderBy(group => group.Min(row => row.State.ObservedAt)))
        {
            var targetId = configured.Keys.FirstOrDefault(id => registry.GetClient(id) is RegisteredTorrentClient registered
                && registered.EndpointBinding == group.Key && HasDeclaredMappedEndpoint(config, registry, id));
            if (targetId == null) continue;
            var actionScope = OrdinaryMappedScope(config, registry, targetId);
            if (actionScope == null || actionScope.Ambiguous) continue;
            var retryKey = ScopedPendingRetryPrefix + group.Key;
            var previous = MaintenancePersistence.ReadRaw(db, retryKey);
            try
            {
                if (previous != null && Newtonsoft.Json.JsonConvert.DeserializeObject<ScopedPendingRetry>(previous) is { } retry
                    && retry.Scope == actionScope.Stamp && retry.Next > now.Ticks && retry.Next <= now.AddMinutes(30).Ticks) continue;
            }
            catch (Newtonsoft.Json.JsonException) { }
            var observed = DateTime.UtcNow;
            var record = Newtonsoft.Json.JsonConvert.SerializeObject(new ScopedPendingRetry(actionScope.Stamp, observed.AddMinutes(5).Ticks));
            if (previous == null)
            {
                if (await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({retryKey}, {record})", ct) != 1) continue;
            }
            else if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={record} WHERE Key={retryKey} AND Data={previous}", ct) != 1) continue;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(MappedProofBudget);
            try
            {
                var token = budget.Token;
                var paths = new PathMappingService();
                var service = new TorrentInventoryService(registry, config, paths,
                    Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentInventoryService>.Instance);
                const InventoryRequirements required = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
                    | InventoryRequirements.GlobalOwnership | InventoryRequirements.ReuseValidatedMappingRoots;
                var requests = actionScope.Mappings.Keys.ToDictionary(id => id, _ => required, StringComparer.OrdinalIgnoreCase);
                var inventory = await service.CollectScopedMappedAsync(requests, actionScope.Mappings, null, token);
                if (!inventory.IsScopeComplete || !requests.Keys.All(id => inventory.InspectedEndpointBindings.ContainsKey(id))) return;
                var candidates = Candidates(inventory, config, paths, actionScope.Mappings);
                if (candidates.Length != inventory.Torrents.Count || !candidates.All(candidate => candidate.AllMapped)
                    || !await VerifySelectedVectorsAsync(inventory, registry, config, token, VectorProofBudget)) return;
                var collisions = Find(candidates, token, out var physicalComplete);
                if (OrdinaryMappedScope(config, registry, targetId)?.Stamp != actionScope.Stamp || !config.IsOperationCurrent()) return;
                // Preserve positive observations even if another current storage identity was unavailable.
                if (collisions.Length > 0) await ObserveAsync(db, inventory, config, paths, reporter, observed, token, registry, actionScope.Mappings, collisions);
                if (!physicalComplete) return;
                if (OrdinaryMappedScope(config, registry, targetId)?.Stamp != actionScope.Stamp) return;
                using (var admission = ConfigMutationGuard.EnterActionAdmission(token))
                {
                    if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;
                    await using var tx = await db.Database.BeginTransactionAsync(token);
                    if (!config.IsOperationCurrent() || MappedScopeFence(config, registry) != actionScope.Fence) return;
                    var floor = MaintenancePersistence.ReadRaw(db, ObservationFloorKey);
                    if (floor != null && (!long.TryParse(floor, out var floorTicks) || floorTicks > observed.Ticks)) return;
                    var coveredEndpoints = actionScope.Endpoints.Concat(actionScope.IndependentEndpoints).ToHashSet(StringComparer.Ordinal);
                    foreach (var row in group)
                    {
                        if (row.State.PhysicalEndpoints is { } previousScope && !previousScope.All(coveredEndpoints.Contains)) continue;
                        if (row.State.ObservedAt >= observed.Ticks || collisions.Any(collision => SameIncarnation(collision.Item.Torrent, row.Torrent))) continue;
                        // The exact endpoint was inspected; absence/replacement can retire this provisional reservation.
                        // A current incarnation requires complete mapped file evidence for its own candidate.
                        var match = candidates.SingleOrDefault(candidate => SameIncarnation(candidate.Item.Torrent, row.Torrent));
                        if (match != null && !match.AllMapped) continue;
                        var clear = Newtonsoft.Json.JsonConvert.SerializeObject(row.State with { Shared = false, WritableConflict = false, Pending = false, PhysicalPending = false, PendingSince = null, PhysicalEndpoints = null, ObservedAt = observed.Ticks });
                        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={clear} WHERE Key={row.Key} AND Data={row.Data}", token);
                    }
                    await tx.CommitAsync(token);
                }
                foreach (var row in group)
                {
                    var subject = Subject(row.Torrent);
                    var active = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == PendingCode && issue.ClientInstance == row.Torrent.ClientInstanceId
                        && issue.SubjectId == subject && issue.ResolvedAt == null).ToArrayAsync(token);
                    foreach (var issue in active) await TryResolveSharedIssueAsync(db, config, issue, observed, token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException or ConfigurationBusyException) { }
            return;
        }
    }
}
