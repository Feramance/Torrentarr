using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    // Content paths are a cheap admission filter, not file-ownership proof. Both
    // incomplete storage and its final destination can reserve the same payload.
    private static string[] NativeRoots(TorrentInfo torrent, string? projectedSave = null)
    {
        var content = NativeKey(torrent.ContentPath);
        var save = NativeKey(torrent.SavePath);
        var incomplete = NativeKey(torrent.ReportedDownloadPath ?? "");
        var parts = TorrentInventoryService.NativePartsPaths(torrent, projectedSave, includeReportedDownloadPath: true).Select(NativeKey).OfType<string>();
        if (content == null) return new[] { save, incomplete, NativeKey(projectedSave ?? "") }.OfType<string>().Concat(parts).Distinct().ToArray();
        var roots = new HashSet<string>(StringComparer.Ordinal) { content };
        var current = new[] { incomplete, save }.OfType<string>()
            .Where(root => WithinRoot(content, root)).OrderByDescending(root => root.Length).FirstOrDefault();
        if (current != null)
        {
            var suffix = content[current.Length..].TrimStart('/');
            foreach (var destination in new[] { save, NativeKey(projectedSave ?? "") }.OfType<string>())
                roots.Add(suffix.Length == 0 ? destination : destination.TrimEnd('/') + "/" + suffix);
        }
        else
        {
            if (save != null) roots.Add(save);
            if (NativeKey(projectedSave ?? "") is { } projected) roots.Add(projected);
        }
        foreach (var path in roots.ToArray())
        {
            var last = path.LastIndexOf('/');
            if (last < 0 || last == path.Length - 1) continue;
            var parent = path[..(last + 1)];
            var name = path[(last + 1)..];
            var windows = NativeClientPath.IsWindows(path);
            var extension = windows ? ".!QB" : ".!qB";
            var unwanted = windows ? ".UNWANTED/" : ".unwanted/";
            // A multi-file content root may itself be the legacy unwanted folder.
            // Its selected children can move back to arbitrary names in the parent.
            if (name == unwanted.TrimEnd('/')) roots.Add(parent.TrimEnd('/').Length == 0 ? parent : parent.TrimEnd('/'));
            // Hidden/reverse and incomplete spellings are independent qBittorrent
            // transformations. Include their cross-product even if the native root
            // already contains a literal incomplete suffix.
            var names = name.EndsWith(extension, StringComparison.Ordinal) ? new[] { name, name[..^extension.Length] } : [name];
            var otherParent = parent.EndsWith(unwanted, StringComparison.Ordinal) && parent.Length > unwanted.Length
                ? parent[..^unwanted.Length] : parent + unwanted;
            foreach (var candidate in names)
                foreach (var directory in new[] { parent, otherParent })
                {
                    roots.Add(directory + candidate);
                    roots.Add(directory + candidate + extension);
                }
        }
        roots.UnionWith(parts);
        return roots.ToArray();
    }

    private static bool WithinRoot(string candidate, string parent)
        => candidate.Equals(parent, StringComparison.Ordinal)
            || candidate.StartsWith(parent.EndsWith('/') ? parent : parent + "/", StringComparison.Ordinal);

    internal static TorrentInfo[] PotentialNativePeers(IReadOnlyList<TorrentInfo> torrents, TorrentInfo target, string? projectedSave = null)
    {
        var roots = NativeRoots(target, projectedSave);
        if (roots.Length == 0) return torrents.Where(peer => !SameIncarnation(peer, target)).ToArray();
        return torrents.Where(peer => !SameIncarnation(peer, target)
            && (peer.EndpointBinding == target.EndpointBinding || peer.EndpointBinding == null)
            && NativeRoots(peer) is var others && (others.Length == 0
                || roots.Any(root => others.Any(other => WithinRoot(root, other) || WithinRoot(other, root)))))
            .ToArray();
    }

    private static bool SameIncarnation(TorrentInfo a, TorrentInfo b)
        => a.EndpointBinding == b.EndpointBinding && a.AddedOn == b.AddedOn && a.Hash.Equals(b.Hash, StringComparison.OrdinalIgnoreCase);

    private static bool SameMutationState(TorrentInfo expected, TorrentInfo current)
        => TorrentInventoryService.MatchesPayloadObservation(expected, current) && expected.State == current.State
        && expected.Category == current.Category && expected.Tags == current.Tags
        && expected.AutoManaged == current.AutoManaged && expected.Progress == current.Progress
        && expected.ObservedAmountLeft == current.ObservedAmountLeft && expected.SuperSeeding == current.SuperSeeding;

    internal static TimeSpan ActionBudget(TorrentarrConfig config, ITorrentClientRegistry registry, string clientId, TimeSpan ordinary)
        => HasDeclaredMappedEndpoint(config, registry, clientId) ? MappedProofBudget + ordinary : ordinary;

    internal static async Task<bool> VerifyPlacementAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, TorrentInfo target, string? category, CancellationToken ct, ProjectionTicket? projection = null)
    {
        if (!db.Database.IsSqlite()) return true;
        if (!TorrentLibraryIdentity.IsBound(target)) return client is not RegisteredTorrentClient { EndpointBinding: not null };
        if (category != null && target.AutoManaged == false) return !IsShared(db, target);
        async Task<string?> DestinationAsync()
        {
            var name = category ?? target.Category;
            var categories = await client.GetCategoriesAsync(ct);
            if (name.Length > 0 && !categories.TryGetValue(name, out _)) return null;
            var path = name.Length == 0 ? "" : categories[name].SavePath;
            if (NativeClientPath.TryNormalize(path, out var absolute)) return absolute;
            var layout = await client.GetNativeFileStorageLayoutAsync(ct);
            if (!NativeClientPath.TryNormalize(layout?.DefaultSavePath, out var root)) return null;
            return path.Length == 0 ? root : NativeClientPath.TryJoin(root, path, out var joined) ? joined : null;
        }
        try
        {
            var destination = await DestinationAsync();
            return destination != null && await VerifyNativeWriteAsync(db, config, registry, client, target, ct, projectedSave: destination, projection: projection)
                && destination == await DestinationAsync() && config.IsOperationCurrent() && !IsShared(db, target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    // Check the existing selected native reservations before a write-capable operation.
    // Unknown or broad overlapping scopes are deferred, never treated as independence.
    internal static async Task<bool> VerifyNativeWriteAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, TorrentInfo target, CancellationToken ct,
        string? projectedSave = null,
        IReadOnlyDictionary<int, int>? proposedPriorities = null, ProjectionTicket? projection = null, MappedResumePlan? resumePlan = null)
    {
        if (!db.Database.IsSqlite()) return true;
        if (!TorrentLibraryIdentity.IsBound(target)) return client is not RegisteredTorrentClient { EndpointBinding: not null };
        if (IsShared(db, target)) return false;
        var observed = DateTime.UtcNow;
        var prospectiveScope = projectedSave != null || proposedPriorities is { Count: > 0 }
            ? ScopeFor(config, target, projectedSave, proposedPriorities) : null;
        if (prospectiveScope != null && ProspectiveDeferred(db, prospectiveScope, observed)) return false;
        var allowed = false;
        var suspect = false;
        var verified = false;
        var hasMapped = HasDeclaredMappedEndpoint(config, registry, target.ClientInstanceId);
        MappedActionScope? mappedScope = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Mapped proof is performed within the existing action owner's bounded
        // worker cycle, not the short native-root probe budget. A slow full
        // inventory must have a chance to finish instead of re-staging forever.
        budget.CancelAfter(hasMapped ? MappedProofBudget : TimeSpan.FromSeconds(15));
        var token = budget.Token;
        try
        {
            if (hasMapped)
            {
                suspect = true;
                mappedScope = OrdinaryMappedScope(config, registry, target.ClientInstanceId);
                token.ThrowIfCancellationRequested();
                if (mappedScope == null) return false;
                var plan = prospectiveScope == null && projection == null ? resumePlan : null;
                var result = await VerifyMappedWriteAsync(db, config, registry, target, mappedScope.Mappings.Keys.ToArray(), projectedSave, proposedPriorities,
                    observed, token, actionScope: mappedScope, projection: projection, allowFilter: plan == null, resumePlan: plan);
                verified = result.HasValue;
                return allowed = result == true;
            }
            var projectionGeneration = MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey);
            var inventory = await client.GetTorrentsAsync(cancellationToken: token);
            foreach (var torrent in inventory) torrent.ClientInstanceId = target.ClientInstanceId;
            var current = inventory.Where(torrent => SameIncarnation(torrent, target)).ToArray();
            if (current is not [var native] || !SameMutationState(target, native)
                || !ReferenceEquals(registry.GetClient(target.ClientInstanceId), client) || !config.IsOperationCurrent()) return false;
            var peers = PotentialNativePeers(inventory, target, projectedSave);
            // Old incomplete reports may expose only the eventual destination.
            // A missing actual download path cannot establish disjoint storage.
            suspect = peers.Length > 0 || inventory.Any(torrent => MayWrite(torrent) && torrent.ReportedDownloadPath == null)
                || prospectiveScope != null || await HasNativeProjectionAsync(db, config, target, token);
            if (!suspect) { verified = true; return allowed = projectionGeneration == MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey); }
            if (inventory.Any(torrent => MayWrite(torrent) && torrent.ReportedDownloadPath == null)) return false;
            if (!client.Capabilities.FileEnumeration) return false;
            var selected = peers.Append(native).ToArray();
            var view = new TorrentInventory { OwnershipRequested = false, OwnershipComplete = false };
            var prospective = new HashSet<string>(StringComparer.Ordinal);
            var layout = await client.GetNativeFileStorageLayoutAsync(token);
            foreach (var batch in selected.Chunk(4))
            {
                var files = await Task.WhenAll(batch.Select(torrent => client.GetTorrentFilesAsync(torrent.Hash, token)));
                for (var index = 0; index < batch.Length; index++)
                {
                    var torrent = batch[index];
                    if (!TorrentInventoryService.HasUsableFiles(torrent, files[index])
                        || !TorrentInventoryService.TryResolveStorageRoot(torrent, files[index], out var root)) return false;
                    var item = new TorrentInventoryItem
                    { Torrent = torrent, Client = new(client.Identity, client.Capabilities), FilesComplete = true, NativeFileStorageLayout = layout };
                    foreach (var file in files[index])
                    {
                        if (file.Priority > 0)
                        {
                            var currentFile = NativeFileStoragePaths.Resolve(root, file, layout);
                            var finalFile = NativeFileStoragePaths.Resolve(torrent.SavePath, file, layout);
                            if (currentFile == null || finalFile == null) return false;
                            item.NativePathReservations.AddRange(currentFile.Possible);
                            item.NativePathReservations.AddRange(finalFile.Possible);
                        }
                        if (SameIncarnation(torrent, target) && proposedPriorities?.TryGetValue(file.Index, out var priority) == true)
                        {
                            var proposed = new TorrentFileRecord { Name = file.Name, Index = file.Index, Size = file.Size, Progress = file.Progress, Priority = priority };
                            var original = NativeFileStoragePaths.Resolve(root, file, layout);
                            var changed = NativeFileStoragePaths.Resolve(root, proposed, layout);
                            var future = NativeFileStoragePaths.Resolve(projectedSave ?? torrent.SavePath, proposed, layout);
                            if (original == null || changed == null || future == null) return false;
                            foreach (var path in original.Possible.Concat(changed.Possible).Concat(future.Possible))
                                if (NativeKey(path) is { } key) prospective.Add(key);
                        }
                        if (SameIncarnation(torrent, target) && projectedSave != null && file.Priority > 0)
                        {
                            var projected = NativeFileStoragePaths.Resolve(projectedSave, file, layout);
                            if (projected == null) return false;
                            foreach (var path in projected.Possible)
                                if (NativeKey(path) is { } key) prospective.Add(key);
                        }
                        item.Files.Add(new TorrentFileInventoryItem { File = file, ClientPath = "" });
                    }
                    if (files[index].Any(file => file.Priority > 0))
                        item.NativePathReservations.AddRange(TorrentInventoryService.NativePartsPaths(torrent, root));
                    if (SameIncarnation(torrent, target) && (projectedSave != null || proposedPriorities?.Values.Any(priority => priority > 0) == true))
                        foreach (var path in TorrentInventoryService.NativePartsPaths(torrent, projectedSave, includeReportedDownloadPath: true))
                            if (NativeKey(path) is { } part) prospective.Add(part);
                    view.Torrents.Add(item);
                }
            }
            // Re-read current native files and native identity before trusting a negative.
            foreach (var batch in view.Torrents.Chunk(4))
            {
                var latest = await Task.WhenAll(batch.Select(item => client.GetTorrentFilesAsync(item.Torrent.Hash, token)));
                for (var i = 0; i < batch.Length; i++)
                {
                    var currentFiles = batch[i].Files.Select(file => file.File).OrderBy(file => file.Index).ToArray();
                    var second = latest[i].OrderBy(file => file.Index).ToArray();
                    if (currentFiles.Length != second.Length || currentFiles.Zip(second).Any(pair => pair.First.Index != pair.Second.Index
                        || pair.First.Name != pair.Second.Name || pair.First.Size != pair.Second.Size || pair.First.Priority != pair.Second.Priority
                        || (pair.First.Progress == 1) != (pair.Second.Progress == 1))) return false;
                }
            }
            if (!Equals(layout, await client.GetNativeFileStorageLayoutAsync(token))) return false;
            var fresh = await client.GetTorrentsAsync(cancellationToken: token);
            foreach (var torrent in fresh) torrent.ClientInstanceId = target.ClientInstanceId;
            var freshPeers = PotentialNativePeers(fresh, target, projectedSave);
            if (fresh.Any(torrent => MayWrite(torrent) && torrent.ReportedDownloadPath == null)
                || freshPeers.Length != peers.Length || !selected.All(previous => fresh.Where(torrent => SameIncarnation(previous, torrent)).ToArray()
                    is [var match] && TorrentInventoryService.MatchesPayloadObservation(previous, match))
                || !freshPeers.All(peer => peers.Any(previous => SameIncarnation(peer, previous)))
                || fresh.Where(torrent => SameIncarnation(torrent, target)).ToArray() is not [var finalTarget]
                || !SameMutationState(target, finalTarget)
                || !ReferenceEquals(registry.GetClient(target.ClientInstanceId), client) || !config.IsOperationCurrent()) return false;
            foreach (var item in view.Torrents)
                item.StorageWriteRisk = MayWrite(item.Torrent) || MayWrite(fresh.Single(torrent => SameIncarnation(torrent, item.Torrent)));
            var targetItem = view.Torrents.Single(item => SameIncarnation(item.Torrent, target));
            var targetFiles = targetItem.Files.Select(file => file.File).ToArray();
            var targetReservations = targetItem.NativePathReservations.Select(NativeKey).OfType<string>().Concat(prospective).Distinct().ToArray();
            // The proof uses reservations; retain only the target's exact file vector for a potential projected claim.
            foreach (var item in view.Torrents) item.Files.Clear();
            if (Find(view, config, new PathMappingService(), token).Any(collision => SameIncarnation(collision.Item.Torrent, target)))
            {
                await ReconcileAsync(db, view, config, new PathMappingService(), observed, ct);
                verified = true;
                return false;
            }
            verified = true;
            // Do not turn a never-dispatched prospective collision into a current
            // positive reservation. The attempted mutation remains withheld only.
            if (view.Torrents.Where(item => !SameIncarnation(item.Torrent, target))
                .SelectMany(item => item.NativePathReservations).Select(NativeKey).OfType<string>().Any(prospective.Contains)) return false;
            var admitted = await CheckOrReserveProjectionAsync(db, config, registry, target, targetReservations, [], prospectiveScope, projection, targetFiles, projectionGeneration, token,
                () => ReferenceEquals(registry.GetClient(target.ClientInstanceId), client));
            verified = admitted.HasValue;
            return allowed = admitted == true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested) { return false; }
        finally
        {
            if (config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(target.ClientInstanceId), client)
                && (!ct.IsCancellationRequested || suspect && !verified))
            {
                // A shorter originating cycle can end during an expensive proof.
                // Only retain the scoped deferral (no remote action) under a
                // separate short cleanup token when the configuration is current.
                using var cleanup = ct.IsCancellationRequested ? new CancellationTokenSource(TimeSpan.FromSeconds(2)) : null;
                var saveToken = cleanup?.Token ?? ct;
                try
                {
                    if (prospectiveScope != null && !HasConfirmedWritableConflict(db, target))
                        await RecordProspectiveAsync(db, config, prospectiveScope, observed, verified ? allowed : null, saveToken);
                    else if (prospectiveScope == null && suspect && !verified)
                    {
                        foreach (var unresolved in resumePlan?.Targets ?? [target])
                            if (unresolved.ClientInstanceId.Equals(target.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                                && unresolved.EndpointBinding == target.EndpointBinding && TorrentLibraryIdentity.IsBound(unresolved))
                                await StagePendingAsync(db, config, unresolved, observed, saveToken, physicalPending: hasMapped, physicalEndpoints: mappedScope?.Endpoints);
                    }
                }
                catch (Exception ex) when (cleanup != null && (ex is IOException or System.Data.Common.DbException or OperationCanceledException or ConfigurationBusyException))
                { /* Cancellation still propagates; no verification or mutation was accepted. */ }
            }
        }
    }

    internal static async Task ScheduleNativeSuspectsAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, string clientId, IReadOnlyList<TorrentInfo> torrents, DateTime observed, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || !ReferenceEquals(registry.GetClient(clientId), client)) return;
        foreach (var torrent in torrents) torrent.ClientInstanceId = clientId;
        // Only write-capable records need proactive inspection; completed read-only
        // peers remain available. Direct action checks still cover rechecks/moves.
        var roots = torrents.Select(torrent => (Torrent: torrent, Roots: NativeRoots(torrent))).ToArray();
        var byRoot = roots.SelectMany(entry => entry.Roots.Select(root => (Root: root, entry.Torrent)))
            .ToLookup(entry => entry.Root, entry => entry.Torrent, StringComparer.Ordinal);
        var suspects = new HashSet<TorrentInfo>();
        if (roots.Any(entry => entry.Roots.Length == 0 || MayWrite(entry.Torrent) && entry.Torrent.ReportedDownloadPath == null)) suspects.UnionWith(torrents);
        else
            foreach (var entry in roots)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var root in entry.Roots)
                {
                    if (byRoot[root].Any(peer => !SameIncarnation(peer, entry.Torrent))) suspects.Add(entry.Torrent);
                    for (var index = root.LastIndexOf('/'); index >= 0; index = index == 0 ? -1 : root.LastIndexOf('/', index - 1))
                    {
                        var parent = root[..index];
                        if (index == 0 || index == 2 && root[1] == ':') parent += "/";
                        var ancestors = byRoot[parent].Where(peer => !SameIncarnation(peer, entry.Torrent)).ToArray();
                        if (ancestors.Length == 0) continue;
                        suspects.Add(entry.Torrent);
                        suspects.UnionWith(ancestors);
                    }
                }
            }
        var pending = suspects.Where(torrent => TorrentLibraryIdentity.IsBound(torrent) && MayWrite(torrent)).ToArray();
        if (pending.Length > 0) await StagePendingBatchAsync(db, config, pending, observed, ct, proactive: true);
    }

    internal static async Task<bool> VerifyIndependentStorageAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, TorrentInfo target, CancellationToken ct, ProjectionTicket? projection = null)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(target) || IsShared(db, target)) return false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            var ids = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value)).Select(pair => pair.Key).ToArray();
            if (!ids.Contains(target.ClientInstanceId, StringComparer.OrdinalIgnoreCase)) return false;
            return await VerifyMappedWriteAsync(db, config, registry, target, ids, null, null, DateTime.UtcNow, budget.Token,
                requireCompleteScope: true, projection: projection) == true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<bool?> VerifyMappedWriteAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo target, string[] ids, string? projectedSave, IReadOnlyDictionary<int, int>? proposedPriorities, DateTime observed, CancellationToken ct,
        bool requireCompleteScope = false, MappedActionScope? actionScope = null, ProjectionTicket? projection = null, bool allowFilter = true,
        MappedResumePlan? resumePlan = null)
    {
        if (actionScope?.Ambiguous == true) return null;
        var projectionGeneration = MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey);
        var proofClients = ids.ToDictionary(id => id, registry.GetClient, StringComparer.OrdinalIgnoreCase);
        var mapper = new PathMappingService();
        var service = new TorrentInventoryService(registry, config, mapper,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentInventoryService>.Instance);
        var required = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
                    | InventoryRequirements.GlobalOwnership | InventoryRequirements.ReuseValidatedMappingRoots;
        var requests = ids.ToDictionary(id => id, _ => required, StringComparer.OrdinalIgnoreCase);
        var cached = requireCompleteScope ? null : ReadCachedMappedVectors(db, config, registry, actionScope?.Stamp);
        MappedCandidateFilter? filter = null;
        if (allowFilter && actionScope != null)
        {
            try { filter = await BuildMappedCandidateFilterAsync(config, registry, target, actionScope, cached, ct, projectedSave, proposedPriorities); }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested) { /* Optional proof must not prevent the full path. */ }
        }
        Task<TorrentInventory> Collect(Func<string, TorrentInfo, List<TorrentFileRecord>?>? hint)
        {
            Func<string, TorrentInfo, List<TorrentFileRecord>?>? fileHint = filter == null ? hint : (id, torrent) => filter.Hint(id, torrent) ?? hint?.Invoke(id, torrent);
            return actionScope == null ? fileHint == null ? service.CollectAsync(requests, ct) : service.CollectWithCachedFilesAsync(requests, fileHint, ct)
                : service.CollectScopedMappedAsync(requests, actionScope.Mappings, fileHint, ct, filter?.Exclude);
        }
        var vectorsVerified = false;
        var scope = await Collect(cached);
        if (cached != null || filter != null)
        {
            vectorsVerified = scope.IsScopeComplete && ids.All(id => scope.InspectedEndpointBindings.ContainsKey(id))
                // Excluded owners are re-inspected physically after the selected-vector and
                // collision proof below. This intermediate pass still checks exact native identities.
                && await VerifySelectedVectorsAsync(scope, registry, config, ct, VectorProofBudget, filter == null ? null : (_, _) => true)
                && (filter == null || filter.TargetCurrent());
            // A changed vector, target or omitted peer cannot provide positive or negative evidence
            // from the previous observation. Retry with authoritative full enumeration.
            if (!vectorsVerified) { filter = null; cached = null; scope = await Collect(null); }
        }
        if (!scope.InspectedEndpointBindings.ContainsKey(target.ClientInstanceId) || requireCompleteScope && !scope.IsComplete) return null;
        var candidates = Candidates(scope, config, mapper, actionScope?.Mappings);
        var actual = candidates.Where(candidate => SameIncarnation(candidate.Item.Torrent, target)
            && candidate.Item.Torrent.ClientInstanceId.Equals(target.ClientInstanceId, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (actual is not [var subject] || !SameMutationState(target, subject.Item.Torrent)) return null;
        // A positive exact reservation is useful even if another mapped file
        // could not be inspected. Negative evidence requires all scoped owners.
        var collisions = Find(candidates, ct, out _, allowSmb: !requireCompleteScope, inspectPhysical: false);
        if (resumePlan == null && collisions.Any(collision => SameIncarnation(collision.Item.Torrent, target)))
        {
            await ReconcileAsync(db, scope, config, mapper, observed, ct, scopeMappings: actionScope?.Mappings);
            return false;
        }
        // Persist an optional hint before the final remote and physical checks;
        // a slow or contended SQLite cache can never extend the dispatch proof interval.
        if (cached == null && !requireCompleteScope) await SaveMappedVectorsAsync(db, config, registry, scope, observed, ct, actionScope?.Stamp);
        if (!scope.IsScopeComplete || !ids.All(id => scope.InspectedEndpointBindings.ContainsKey(id))
            || candidates.Length != scope.Torrents.Count || !candidates.All(candidate => candidate.AllMapped)
            || resumePlan == null && !vectorsVerified && !await VerifySelectedVectorsAsync(scope, registry, config, ct, requireCompleteScope ? TimeSpan.FromMinutes(2) : VectorProofBudget)
            || actionScope != null && OrdinaryMappedScope(config, registry, target.ClientInstanceId)?.Stamp != actionScope.Stamp) return null;
        bool CurrentFence() => config.IsOperationCurrent() && proofClients.All(pair => ReferenceEquals(pair.Value, registry.GetClient(pair.Key)))
            && (actionScope == null || MappedScopeFence(config, registry) == actionScope.Fence);
        if (resumePlan != null && actionScope != null)
            return await PrepareMappedResumePlanAsync(db, config, registry, target, actionScope, scope, candidates, collisions,
                projectionGeneration, observed, resumePlan, CurrentFence, ct);
        collisions = Find(candidates, ct, out var physicalComplete, allowSmb: !requireCompleteScope);
        if (resumePlan == null && collisions.Any(collision => SameIncarnation(collision.Item.Torrent, target)))
        {
            await ReconcileAsync(db, scope, config, mapper, observed, ct, scopeMappings: actionScope?.Mappings);
            return false;
        }
        if (filter != null && (!filter.TargetCurrent() || !await VerifyExcludedOwnersAsync(scope, registry, config, filter, ct) || !filter.TargetCurrent()))
            return await VerifyMappedWriteAsync(db, config, registry, target, ids, projectedSave, proposedPriorities, observed, ct,
                requireCompleteScope, actionScope, projection, allowFilter: false);
        if (!physicalComplete || actionScope != null && OrdinaryMappedScope(config, registry, target.ClientInstanceId)?.Stamp != actionScope.Stamp) return null;
        var files = subject.Item.Files.Select(file => file.File).ToArray();
        if (projectedSave == null && proposedPriorities == null)
        {
            return await CheckOrReserveProjectionAsync(db, config, registry, target, subject.Native, subject.Local, projection == null ? null : ScopeFor(config, target, null, null), projection, files, projectionGeneration, ct, CurrentFence, strict: requireCompleteScope);
        }
        if (!TorrentInventoryService.TryResolveStorageRoot(target, files, out var root)) return null;
        var native = new HashSet<string>(StringComparer.Ordinal);
        var locals = new HashSet<string>(SafeDeletionService.OrphanReferenceComparer);
        var clientMappings = actionScope?.Mappings.GetValueOrDefault(target.ClientInstanceId) ?? config.GetTorrentClient(target.ClientInstanceId)?.Maintenance.PathMappings;
        if (clientMappings == null) return null;
        foreach (var file in files)
        {
            var proposed = file;
            if (proposedPriorities?.TryGetValue(file.Index, out var priority) == true)
                proposed = new TorrentFileRecord { Name = file.Name, Index = file.Index, Size = file.Size, Progress = file.Progress, Priority = priority };
            else if (projectedSave == null || file.Priority == 0) continue;
            foreach (var resolution in new[] { NativeFileStoragePaths.Resolve(root, file, subject.Item.NativeFileStorageLayout),
                NativeFileStoragePaths.Resolve(root, proposed, subject.Item.NativeFileStorageLayout),
                NativeFileStoragePaths.Resolve(projectedSave ?? target.SavePath, proposed, subject.Item.NativeFileStorageLayout) })
            {
                if (resolution == null) return null;
                foreach (var path in resolution.Possible)
                {
                    if (NativeKey(path) is not { } nativeKey) return null;
                    native.Add(nativeKey);
                    var mapped = mapper.Resolve(path, clientMappings);
                    if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return null;
                    locals.Add(Path.GetFullPath(mapped.LocalPath));
                }
            }
        }
        if (projectedSave != null || proposedPriorities?.Values.Any(priority => priority > 0) == true)
            foreach (var path in TorrentInventoryService.NativePartsPaths(target, projectedSave, includeReportedDownloadPath: true))
            {
                if (NativeKey(path) is not { } nativeKey) return null;
                native.Add(nativeKey);
                var mapped = mapper.Resolve(path, clientMappings);
                if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return null;
                locals.Add(Path.GetFullPath(mapped.LocalPath));
            }
        var others = candidates.Where(candidate => !SameIncarnation(candidate.Item.Torrent, target)).ToArray();
        if (others.Any(candidate => candidate.Item.Torrent.EndpointBinding == target.EndpointBinding && candidate.Native.Any(native.Contains))) return false;
        var overlap = MappedPayloadReferences.ReservationsOverlap(locals, others.SelectMany(candidate => candidate.Local), ct,
            timeBudget: PhysicalProofBudget, allowSmb: !requireCompleteScope);
        if (overlap == false && (!config.IsOperationCurrent()
            || actionScope != null && OrdinaryMappedScope(config, registry, target.ClientInstanceId)?.Stamp != actionScope.Stamp)) return null;
        if (overlap != false) return overlap.HasValue ? false : null;
        return await CheckOrReserveProjectionAsync(db, config, registry, target, subject.Native.Concat(native), subject.Local.Concat(locals),
            ScopeFor(config, target, projectedSave, proposedPriorities), projection, files, projectionGeneration, ct, CurrentFence, strict: requireCompleteScope);
    }

    private static Task StagePendingAsync(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent, DateTime observed, CancellationToken ct, bool physicalPending = false, string[]? physicalEndpoints = null)
        => StagePendingBatchAsync(db, config, [torrent], observed, ct, physicalPending: physicalPending, physicalEndpoints: physicalEndpoints);

    private static async Task StagePendingBatchAsync(TorrentarrDbContext db, TorrentarrConfig config,
        IReadOnlyList<TorrentInfo> torrents, DateTime observed, CancellationToken ct, bool proactive = false, bool physicalPending = false, string[]? physicalEndpoints = null)
    {
        if (observed <= DateTime.UtcNow - MaxObservationAge) return;
        await SqliteWriteRetry.RunAsync(db, "shared native inspection pending", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var floor = MaintenancePersistence.ReadRaw(db, ObservationFloorKey);
            if (floor != null && (!long.TryParse(floor, out var ticks) || observed.Ticks <= ticks)) return false;
            var keyed = torrents.Where(TorrentLibraryIdentity.IsBound).DistinctBy(Key).ToDictionary(Key);
            var keys = keyed.Keys.ToArray();
            var existing = await db.MaintenanceState.AsNoTracking().Where(row => keys.Contains(row.Key))
                .ToDictionaryAsync(row => row.Key, row => row.Data, token);
            foreach (var (key, torrent) in keyed)
            {
                Held? prior = null;
                if (existing.TryGetValue(key, out var raw))
                {
                    try { prior = Parse(key, raw); }
                    catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { continue; }
                    if (prior.Shared || prior.ObservedAt >= observed.Ticks || prior.Pending && (!physicalPending || prior.PhysicalPending)
                        || proactive && prior.ObservedAt >= observed.AddMinutes(-30).Ticks) continue;
                }
                var endpoints = physicalPending ? (prior?.PhysicalEndpoints ?? []).Concat(physicalEndpoints ?? []).Distinct(StringComparer.Ordinal).ToArray() : prior?.PhysicalEndpoints;
                var data = Newtonsoft.Json.JsonConvert.SerializeObject(new Held(torrent.AddedOn, torrent.EndpointBinding!, observed.Ticks, false, false, true,
                    physicalPending || prior?.PhysicalPending == true, prior?.PendingSince ?? (prior?.Pending == true ? prior.ObservedAt : observed.Ticks), endpoints is { Length: > 0 } ? endpoints : null));
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", token);
            }
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }
}
