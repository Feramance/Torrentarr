using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

// A shared native destination and identical expected pieces permit a redundant record
// to be retired, not a byte to be changed. All protection and paired outcomes are durable.
internal static class NativeDuplicateRetirement
{
    private const string Marker = "|native-duplicate-check:";
    private sealed record Suspect(string Client, string Endpoint, string Hash, long AddedOn, string PeerHash, long PeerAddedOn, long Next = 0, long Revision = 0);
    private sealed record Pair(TorrentInfo Candidate, TorrentInfo Survivor, string Witness, IReadOnlyList<TorrentFileRecord> CandidateFiles);
    private static string Key(Suspect suspect) => MaintenancePersistence.Key(suspect.Client, suspect.Hash,
        "native-duplicate-check:" + suspect.Endpoint + ":" + suspect.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static async Task StageAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ITorrentClient native, string clientId, IReadOnlyList<TorrentInfo> torrents, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !config.IsOperationCurrent() || !ReferenceEquals(registry.GetClient(clientId), native)
            || native is not RegisteredTorrentClient { EndpointBinding: { } endpoint }) return;
        // Native DTOs do not carry the configured instance name. Bind it before
        // routing/category checks, not after the protection inspection starts.
        foreach (var torrent in torrents)
            if (torrent.EndpointBinding == endpoint) torrent.ClientInstanceId = clientId;
        var candidates = new List<(TorrentInfo Target, TorrentInfo[] Complete)>();
        string? Content(TorrentInfo torrent) => NativeClientPath.TryNormalize(torrent.ContentPath, out var path)
            ? NativeClientPath.IsWindows(path) ? path.ToUpperInvariant() : path : null;
        // Reuse the already gathered authoritative native inventory. Even two complete
        // records need inspection, but do not manufacture a writable conflict warning.
        foreach (var group in torrents.Where(t => t.EndpointBinding == endpoint && TorrentLibraryIdentity.IsBound(t)
            && !t.IsAutomationExcluded() && Content(t) != null).GroupBy(Content, StringComparer.Ordinal).Where(group => group.Count() > 1))
        {
            var complete = group.Where(TorrentStateCommands.StorageDownloadCompleted).OrderBy(t => t.AddedOn)
                .ThenBy(t => t.Hash, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var target in group.Where(t => TorrentProcessor.IsUnregisteredCleanupScope(config, t)))
                if (complete.Any(peer => !peer.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) && peer.ObservedTotalSize == target.ObservedTotalSize))
                    candidates.Add((target, complete));
        }
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(registry.GetClient(clientId), native)) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var prefix = clientId.ToUpperInvariant() + "|";
        var prior = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.Contains(Marker)).ToDictionaryAsync(row => row.Key, row => row.Data, ct);
        foreach (var (target, complete) in candidates)
        {
            var peer = complete.First(peer => !peer.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) && peer.ObservedTotalSize == target.ObservedTotalSize);
            var suspect = new Suspect(clientId, endpoint, target.Hash, target.AddedOn, peer.Hash, peer.AddedOn, Revision: config.Revision);
            var key = Key(suspect);
            if (prior.Remove(key, out var raw))
            {
                try
                {
                    var existing = JsonConvert.DeserializeObject<Suspect>(raw);
                    if (existing != null && existing.Revision == config.Revision && existing.Client == clientId && existing.Endpoint == endpoint && existing.Hash == target.Hash && existing.AddedOn == target.AddedOn
                        && complete.Any(peer => !peer.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) && peer.ObservedTotalSize == target.ObservedTotalSize
                            && peer.Hash == existing.PeerHash && peer.AddedOn == existing.PeerAddedOn)) continue;
                }
                catch (JsonException) { }
                var replacement = JsonConvert.SerializeObject(suspect);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={replacement} WHERE Key={key} AND Data={raw}", ct);
            }
            else
            {
                var record = JsonConvert.SerializeObject(suspect);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {record})", ct);
            }
        }
        foreach (var (key, raw) in prior)
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={key} AND Data={raw}", ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task RecoverAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ISeedingService seeding, SharedFileFilterService? filters, IServiceScopeFactory scopes, ILogger logger, DateTime now, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains(Marker)).Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        var due = rows.Select(row =>
        {
            try { return (row.Key, row.Data, Target: JsonConvert.DeserializeObject<Suspect>(row.Data)); }
            catch (JsonException) { return (row.Key, row.Data, Target: (Suspect?)null); }
        }).Where(row => row.Target != null && Key(row.Target) == row.Key && (row.Target.Next <= now.Ticks || row.Target.Revision != config.Revision)
                && registry.GetClient(row.Target.Client) is RegisteredTorrentClient connected && connected.EndpointBinding == row.Target.Endpoint)
            .OrderBy(row => row.Target!.Next).ThenByDescending(row => row.Target!.AddedOn).ThenByDescending(row => row.Target!.Hash, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        if (due.Target is not { } target || registry.GetClient(target.Client) is not RegisteredTorrentClient native
            || native.EndpointBinding != target.Endpoint) return;
        var claimed = JsonConvert.SerializeObject(target with { Next = now.AddMinutes(5).Ticks, Revision = config.Revision });
        if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={claimed} WHERE Key={due.Key} AND Data={due.Data}", ct) != 1) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            bool Current() => config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
                && ReferenceEquals(registry.GetClient(target.Client), native) && native.EndpointBinding == target.Endpoint;
            async Task<Pair?> ReadPairAsync()
            {
                var candidate = await native.GetTorrentAsync(target.Hash, token);
                var survivor = await native.GetTorrentAsync(target.PeerHash, token);
                if (candidate == null || survivor == null || candidate.EndpointBinding != target.Endpoint || survivor.EndpointBinding != target.Endpoint
                    || candidate.AddedOn != target.AddedOn || survivor.AddedOn != target.PeerAddedOn
                    || !candidate.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) || !survivor.Hash.Equals(target.PeerHash, StringComparison.OrdinalIgnoreCase)
                    || !Current()) return null;
                candidate.ClientInstanceId = survivor.ClientInstanceId = target.Client;
                if (!SeedingService.IsIdleDuplicateCandidate(candidate) || !TorrentProcessor.IsUnregisteredCleanupScope(config, candidate)
                    || !TorrentStateCommands.StorageDownloadCompleted(survivor) || survivor.IsAutomationExcluded()) return null;
                var left = await native.GetTorrentFilesAsync(candidate.Hash, token);
                var right = await native.GetTorrentFilesAsync(survivor.Hash, token);
                var a = await native.GetTorrentPieceEvidenceAsync(candidate.Hash, token);
                var b = await native.GetTorrentPieceEvidenceAsync(survivor.Hash, token);
                if (!DuplicateTorrentPayload.SameExpectedNativePayload(candidate, left, a, survivor, right, b) || b == null
                    || !await CurrentVector(candidate, left) || !await CurrentVector(survivor, right) || !Current()) return null;
                return new(candidate, survivor, DuplicateTorrentPayload.NativeRecordProof(survivor, right, b), left);
            }
            async Task<bool> CurrentVector(TorrentInfo expected, IReadOnlyList<TorrentFileRecord> files)
            {
                var observed = await native.GetTorrentFilesAsync(expected.Hash, token);
                return observed.Count == files.Count && files.OrderBy(file => file.Index).Zip(observed.OrderBy(file => file.Index)).All(p =>
                    p.First.Index == p.Second.Index && p.First.Name == p.Second.Name && p.First.Size == p.Second.Size
                    && p.First.Priority == p.Second.Priority && p.First.Progress == p.Second.Progress && p.First.PieceRange.SequenceEqual(p.Second.PieceRange))
                    && await SeedingService.ReadMutationTargetAsync(config, registry, native, expected, token, exactRemovalCandidate: true) is not null;
            }
            // Do not fetch a whole piece vector for a record already known to be protected.
            const TorrentRemovalIntent intent = TorrentRemovalIntent.RedundantUnprotectedDownload;
            var prospective = await native.GetTorrentAsync(target.Hash, token);
            if (prospective == null || prospective.EndpointBinding != target.Endpoint || prospective.AddedOn != target.AddedOn
                || !prospective.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) || !Current()) return;
            prospective.ClientInstanceId = target.Client;
            if (!SeedingService.IsIdleDuplicateCandidate(prospective) || !TorrentProcessor.IsUnregisteredCleanupScope(config, prospective)
                || TorrentStateCommands.PendingCommand(db, prospective) != null || FailedTorrentReceipt.BlocksRemoval(db, prospective)
                || !(await seeding.EvaluateRemovalAsync(prospective, intent, token)).Allowed) return;
            async Task<bool> CanRetainAsync(TorrentInfo survivor)
            {
                try { return await DuplicateTorrentPolicy.NativeRetentionKnownAsync(native, survivor, token); }
                catch (Exception ex) when (ex is HttpRequestException or IOException) { return false; }
            }
            async Task RotatePeerAsync()
            {
                // A different completed record may match even when the first one does not,
                // or when that peer cannot safely be retained.
                // Rotate a single advisory row, never persist a quadratic set of pair combinations.
                var inventory = await native.GetTorrentsAsync(cancellationToken: token);
                var candidate = inventory.SingleOrDefault(item => item.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) && item.AddedOn == target.AddedOn);
                if (candidate == null || !Current()) return;
                var peers = inventory.Where(item => item.EndpointBinding == target.Endpoint && TorrentStateCommands.StorageDownloadCompleted(item)
                    && !item.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase) && !item.IsAutomationExcluded()
                    && item.ObservedTotalSize == candidate.ObservedTotalSize && TorrentInventoryService.SameNativePath(item.ContentPath, candidate.ContentPath))
                    .OrderBy(item => item.AddedOn).ThenBy(item => item.Hash, StringComparer.OrdinalIgnoreCase).ToArray();
                if (peers.Length > 1)
                {
                    var previous = Array.FindIndex(peers, item => item.Hash == target.PeerHash && item.AddedOn == target.PeerAddedOn);
                    var next = peers[(previous + 1) % peers.Length];
                    var rotated = JsonConvert.SerializeObject(target with { PeerHash = next.Hash, PeerAddedOn = next.AddedOn, Next = now.AddMinutes(1).Ticks, Revision = config.Revision });
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={rotated} WHERE Key={due.Key} AND Data={claimed}", token);
                }
            }
            if (await ReadPairAsync() is not { } pair) { await RotatePeerAsync(); return; }
            if (TorrentStateCommands.PendingCommand(db, pair.Candidate) != null) return;
            var decision = await seeding.EvaluateRemovalAsync(pair.Candidate, intent, token);
            if (!decision.Allowed) return;
            if (TorrentStateCommands.PendingCommand(db, pair.Survivor) != null
                || !await CanRetainAsync(pair.Survivor)) { await RotatePeerAsync(); return; }
            if (!await ArrImportService.VerifyDuplicateImportInactiveAsync(db, config, registry, native, pair.Candidate, filters, token)) return;
            (TorrentStateCommands.Dispatch Removal, TorrentStateCommands.Dispatch Survivor)? command;
            using (ConfigMutationGuard.EnterActionAdmission(token))
            {
                if (!Current()) return;
                command = TorrentStateCommands.TryDispatchDuplicatePair(db, pair.Candidate, pair.Survivor, pair.Witness);
            }
            if (command == null) return;
            var outcome = "not-dispatched";
            try
            {
                if (!await ArrImportService.VerifyDuplicateImportInactiveAsync(db, config, registry, native, pair.Candidate, filters, token)
                    || await ReadPairAsync() is not { } latest || latest.Witness != pair.Witness
                    || !SeedingService.SameRemovalCandidate(pair.Candidate, latest.Candidate)
                    || !await CanRetainAsync(latest.Survivor)) return;
                if (!await DuplicateTorrentPayload.VerifySurvivorAsync(config, registry, latest.Survivor, pair.Witness, token)
                    || await SeedingService.ReadMutationTargetAsync(config, registry, native, latest.Survivor, token) is not { } retained
                    || !await CanRetainAsync(retained)
                    || !await CurrentVector(latest.Candidate, latest.CandidateFiles)
                    || await SeedingService.ReadRemovalTargetAsync(config, registry, native, latest.Candidate, intent, false, token) is not { } final) return;
                var historyFence = SeedingService.ReadDuplicateProgress(db, final, DateTimeOffset.UtcNow);
                if (historyFence == null || seeding is not SeedingService concrete) return;
                // Refresh tracker membership after the expensive survivor/vector reads, then
                // fence native progress again: an idle target can start transferring during the tracker RPC.
                var finalTrackers = await TrackerObservation.ReadAsync(native, final, token, readPrivacy: true);
                // The native aggregate size can lag selection changes; recheck the
                // exact file vector as well as native progress after the tracker RPC.
                if (!await CurrentVector(final, latest.CandidateFiles)
                    || await SeedingService.ReadRemovalTargetAsync(config, registry, native, final, intent, false, token) is not { } afterTrackers
                    || afterTrackers.Tracker != final.Tracker) return;
                afterTrackers.IsPrivate ??= final.IsPrivate;
                final = afterTrackers;
                var finalDecision = await concrete.EvaluateDuplicateRemovalAsync(final, finalTrackers, token);
                if (!finalDecision.Allowed || !Current() || SeedingService.ReadDuplicateProgress(db, final, DateTimeOffset.UtcNow) != historyFence
                    || FailedTorrentReceipt.BlocksRemoval(db, final) || ImportRescueReceipt.BlocksRemoval(db, final, intent)
                    || ArrImportService.HasPendingSecondaryQueueAttribution(db, final)
                    || TorrentStateCommands.PendingCommand(db, final) != command.Value.Removal.Receipt
                    || TorrentStateCommands.PendingCommand(db, latest.Survivor) != command.Value.Survivor.Receipt) return;
                token.ThrowIfCancellationRequested();
                using var historyScope = WorkerHistory.BeginHostRemoval(scopes, logger, maintenance: true);
                using var history = WorkerHistory.ForRemoval(final, intent, finalDecision);
                using var observation = FailureObservation.Begin();
                outcome = "uncertain";
                var accepted = await native.DeleteTorrentsAsync([final.Hash], deleteFiles: false, token);
                if (accepted) outcome = "awaiting-observation";
                else if (TorrentStateCommands.IsDefinitiveRejection(observation.Failure)) outcome = "rejected";
            }
            catch (MutationNotDispatchedException) { outcome = "not-dispatched"; }
            finally { TorrentStateCommands.RecordOutcome(db, command.Value.Removal, outcome); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException or ConfigurationBusyException)
        { logger.LogDebug("Native duplicate record retirement deferred ({ErrorType}); existing records retained.", ex.GetType().Name); }
    }
}
