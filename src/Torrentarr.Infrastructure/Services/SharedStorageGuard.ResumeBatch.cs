using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    // One proof authorizes at most one native multi-torrent resume request.
    // The durable checked layout is evidence, not permission for a later mutation.
    internal sealed class MappedResumePlan(IReadOnlyList<TorrentInfo> targets)
    {
        internal IReadOnlyList<TorrentInfo> Targets { get; } = targets;
        internal HashSet<string> Allowed { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, TorrentInfo> CurrentTargets { get; } = new(StringComparer.Ordinal);
        internal Func<CancellationToken, Task<bool>> VerifyPhysical { get; set; } = _ => Task.FromResult(false);
        internal Func<CancellationToken, Task<bool>> VerifyMembership { get; set; } = _ => Task.FromResult(false);
        internal Func<bool>? Fence { get; set; }
        internal bool Checked { get; set; }
        internal Task<bool> VerifyPhysicalAsync(CancellationToken ct) => Checked ? Task.FromResult(false) : VerifyPhysical(ct);
        internal Task<bool> VerifyMembershipAsync(CancellationToken ct) => VerifyMembership(ct);
        internal bool Allows(TorrentInfo torrent) => Allowed.Contains(Key(torrent));
        internal void Exclude(TorrentInfo torrent) => Allowed.Remove(Key(torrent));
        internal TorrentInfo? Current(TorrentInfo torrent) => CurrentTargets.GetValueOrDefault(Key(torrent));
        internal bool IsCurrent() => Fence?.Invoke() == true;
    }

    private sealed record CheckedLayout(string Client, string Endpoint, string Hash, long AddedOn, string Layout, bool Conflict);
    private sealed record CheckedScope(string Stamp, long CheckedAt, CheckedLayout[] Torrents);
    private static string CheckedScopeKey(string client) => "monitor:shared-storage-checked:v1:" + client.ToUpperInvariant();

    private static async Task<bool?> PrepareMappedResumePlanAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, TorrentInfo target, MappedActionScope actionScope, TorrentInventory inventory,
        Candidate[] candidates, Collision[] collisions, string? projectionGeneration, DateTime observed, MappedResumePlan plan,
        Func<bool> currentFence, CancellationToken ct)
    {
        bool Fence() => currentFence() && MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey) == projectionGeneration;
        if (inventory.ScopedExcludedReferences.Count != 0 || !Fence()) return null;
        var conflicted = collisions.Select(item => Key(item.Item.Torrent)).ToHashSet(StringComparer.Ordinal);
        foreach (var requested in plan.Targets)
        {
            if (!Fence()) return null;
            var owner = candidates.SingleOrDefault(candidate => Key(candidate.Item.Torrent) == Key(requested));
            if (owner == null || !SameMutationState(owner.Item.Torrent, requested) || conflicted.Contains(Key(requested)) || IsShared(db, requested)) continue;
            if (await CheckOrReserveProjectionAsync(db, config, registry, requested, owner.Native, owner.Local, null, null,
                owner.Item.Files.Select(file => file.File).ToArray(), projectionGeneration, ct, Fence) == true)
                plan.Allowed.Add(Key(requested));
        }
        if (!Fence()) { plan.Allowed.Clear(); return null; }
        plan.Fence = Fence;
        plan.VerifyPhysical = async cancellationToken =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(MappedProofBudget);
            var token = budget.Token;
            var complete = false;
            try
            {
                // Finish the full native vector check before the expensive filesystem proof.
                if (!Fence() || !await VerifySelectedVectorsAsync(inventory, registry, config, token, VectorProofBudget) || !Fence()) return false;
                var physical = Find(candidates, token, out var physicalComplete, allowSmb: true);
                if (!physicalComplete || !Fence()) return false;
                if (physical.Length > 0)
                    await ReconcileAsync(db, inventory, config, new PathMappingService(), observed, token,
                        scopeMappings: actionScope.Mappings, scopedCollisions: physical);
                conflicted.UnionWith(physical.Select(item => Key(item.Item.Torrent)));
                plan.Allowed.ExceptWith(conflicted);
                var stamp = new CheckedScope(actionScope.Stamp, observed.Ticks, candidates.Select(candidate =>
                {
                    var torrent = candidate.Item.Torrent;
                    var layout = Digest(JsonConvert.SerializeObject(new
                    {
                        torrent.SavePath,
                        torrent.ContentPath,
                        torrent.ReportedDownloadPath,
                        candidate.Item.NativeFileStorageLayout,
                        Native = candidate.Native.Order(StringComparer.Ordinal),
                        Local = candidate.Local.Order(SafeDeletionService.OrphanReferenceComparer),
                        Files = candidate.Item.Files.Select(item => item.File).OrderBy(file => file.Index)
                            .Select(file => new { file.Index, file.Name, file.Size, file.Priority, Complete = file.Progress == 1, file.IsSeed })
                    }));
                    return new CheckedLayout(torrent.ClientInstanceId, torrent.EndpointBinding!, torrent.Hash, torrent.AddedOn, layout,
                        conflicted.Contains(Key(torrent)));
                }).ToArray());
                var key = CheckedScopeKey(target.ClientInstanceId);
                var data = JsonConvert.SerializeObject(stamp);
                if (!await SqliteWriteRetry.RunAsync(db, "record checked storage layouts", async writeToken =>
                {
                    using var admission = ConfigMutationGuard.EnterActionAdmission(writeToken);
                    if (!Fence()) return false;
                    return await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data})
                        ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data
                        WHERE CASE WHEN json_valid(torrentarr_maintenance_state.Data)
                            THEN COALESCE(CAST(json_extract(torrentarr_maintenance_state.Data, '$.CheckedAt') AS INTEGER), 0) <= {observed.Ticks}
                            ELSE 1 END
                        """, writeToken) == 1;
                }, token)) return false;
                plan.Fence = () => Fence() && MaintenancePersistence.ReadRaw(db, key) == data;
                complete = plan.IsCurrent();
                plan.Checked = complete;
                return complete;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && budget.IsCancellationRequested) { return false; }
            finally
            {
                if (!complete)
                {
                    plan.Allowed.Clear();
                    if (currentFence() && !cancellationToken.IsCancellationRequested)
                        await StagePendingBatchAsync(db, config, plan.Targets, observed, cancellationToken,
                            physicalPending: true, physicalEndpoints: actionScope.Endpoints);
                }
            }
        };
        plan.VerifyMembership = async token =>
        {
            // The physical proof can take minutes. A peer can change its selected paths or
            // priorities without changing its aggregate torrent state during that interval.
            if (!plan.Checked || !plan.IsCurrent()
                || !await VerifySelectedVectorsAsync(inventory, registry, config, token, VectorProofBudget)
                || !plan.IsCurrent()) return false;
            foreach (var (id, endpoint) in inventory.InspectedEndpointBindings)
            {
                if (registry.GetClient(id) is not RegisteredTorrentClient client || client.EndpointBinding != endpoint) return false;
                var expected = inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
                var current = await client.GetTorrentsAsync(cancellationToken: token);
                var byHash = current.ToLookup(item => item.Hash, StringComparer.OrdinalIgnoreCase);
                if (current.Count != expected.Length || expected.Any(item => byHash[item.Torrent.Hash].ToArray() is not [var native]
                    || !TorrentInventoryService.MatchesPayloadObservation(item.Torrent, native)
                    || !(item.StorageWriteRisk ?? MayWrite(item.Torrent)) && MayWrite(native))) return false;
                foreach (var requested in plan.Targets.Where(t => t.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) && plan.Allows(t)))
                {
                    if (byHash[requested.Hash].ToArray() is not [var native] || !SameMutationState(requested, native))
                    { plan.Exclude(requested); continue; }
                    native.ClientInstanceId = id;
                    plan.CurrentTargets[Key(requested)] = native;
                }
            }
            return plan.IsCurrent();
        };
        return plan.Allows(target);
    }
}
