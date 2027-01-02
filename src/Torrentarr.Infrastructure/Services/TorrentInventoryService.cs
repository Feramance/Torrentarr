using System.Net;
using Torrentarr.Core.Configuration;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class TorrentInventoryService(ITorrentClientRegistry registry, TorrentarrConfig config,
    IPathMappingService paths, ILogger<TorrentInventoryService> logger) : ITorrentInventoryService
{
    public Task<TorrentInventory> BuildAsync(IEnumerable<string>? instanceIds = null, CancellationToken ct = default)
        => CollectAsync((instanceIds ?? config.GetAllTorrentClients().Keys).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, _ => InventoryRequirements.All, StringComparer.OrdinalIgnoreCase), ct);
    public Task<TorrentInventory> CollectAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements, CancellationToken ct = default, string? candidateHash = null)
        => CollectCoreAsync(requirements, ct, candidateHash, null, null, null);

    // Cached file names are only inputs for a reconstructed inventory, never
    // negative ownership evidence. The mapped write caller re-reads every
    // selected vector and current endpoint before using this result.
    internal Task<TorrentInventory> CollectWithCachedFilesAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements,
        Func<string, TorrentInfo, List<TorrentFileRecord>?> cachedFiles, CancellationToken ct)
        => CollectCoreAsync(requirements, ct, null, cachedFiles, null, null);

    internal Task<TorrentInventory> CollectScopedMappedAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements,
        IReadOnlyDictionary<string, IReadOnlyList<PathMappingConfig>> mappings, Func<string, TorrentInfo, List<TorrentFileRecord>?>? cachedFiles, CancellationToken ct,
        Func<string, TorrentInfo, bool>? excludeOwner = null)
        => CollectCoreAsync(requirements, ct, null, cachedFiles, mappings, excludeOwner);

    private async Task<TorrentInventory> CollectCoreAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements,
        CancellationToken ct, string? candidateHash, Func<string, TorrentInfo, List<TorrentFileRecord>?>? cachedFiles,
        IReadOnlyDictionary<string, IReadOnlyList<PathMappingConfig>>? scopeMappings, Func<string, TorrentInfo, bool>? excludeOwner)
    {
        using var configuration = config.BeginOperation();
        var mappedOwnership = requirements.Values.Any(r => r.HasFlag(InventoryRequirements.GlobalOwnership));
        var ownership = mappedOwnership || requirements.Values.Any(r => r.HasFlag(InventoryRequirements.NativeOwnership));
        var result = new TorrentInventory { OwnershipRequested = ownership && candidateHash == null, GlobalOwnershipScope = scopeMappings == null };
        var configured = config.GetAllTorrentClients();
        var ownershipVerifications = new List<Func<Task>>();
        var storageRoots = new Dictionary<TorrentInventoryItem, string>();
        var futureReferences = new Dictionary<TorrentInventoryItem, List<string>>();
        if (ownership)
        {
            foreach (var (id, cfg) in configured.Where(p => HasEndpoint(p.Value) && (scopeMappings == null || scopeMappings.ContainsKey(p.Key))))
            {
                var files = InventoryRequirements.Files | (mappedOwnership ? InventoryRequirements.LocalFiles : InventoryRequirements.None);
                if (requirements.TryGetValue(id, out var required) && (required & files) == files) continue;
                result.OwnershipComplete = false;
                MaintenanceDiagnostic.Add(result.Diagnostics, "ownership-not-inspected", id,
                    "Global file references were not requested for this client.", "Collect files and mapped paths from every configured client before changing content.");
            }
        }
        foreach (var (id, required) in requirements)
        {
            ct.ThrowIfCancellationRequested();
            if (required == InventoryRequirements.None) continue;
            var cfg = configured.GetValueOrDefault(id);
            if (cfg == null || !HasEndpoint(cfg)) { Issue("client-unavailable", "Torrent client has no usable endpoint."); continue; }
            if (cfg.Disabled) { Issue("client-disabled", "Disabled client file references are unknown."); continue; }
            var mappings = scopeMappings?.GetValueOrDefault(id) ?? cfg.Maintenance.PathMappings;
            var client = registry.GetClient(id);
            if (client == null) { Issue("client-unavailable", "Torrent client is unavailable."); continue; }
            if (required.HasFlag(InventoryRequirements.Files) && !client.Capabilities.FileEnumeration)
                Issue("file-enumeration-unsupported", "Client cannot enumerate file references.");
            var local = required.HasFlag(InventoryRequirements.LocalFiles);
            var mappingsValid = !local || ValidateMappings();
            var reuseMappingRoots = mappingsValid && candidateHash == null && paths is PathMappingService
                && required == (InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles
                    | InventoryRequirements.GlobalOwnership | InventoryRequirements.ReuseValidatedMappingRoots);
            List<TorrentInfo> torrents;
            try { torrents = await client.GetTorrentsAsync(cancellationToken: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Unable to list torrents for client {InstanceId}", id);
                Issue("torrent-list-failed", "Torrent listing failed; file references are unknown."); continue;
            }
            result.InspectedClients.Add(id);
            var candidates = torrents.Where(t => candidateHash == null || t.Hash.Equals(candidateHash, StringComparison.OrdinalIgnoreCase));
            if (excludeOwner != null)
            {
                var excluded = new List<TorrentInfo>();
                var included = new List<TorrentInfo>();
                foreach (var torrent in candidates)
                {
                    if (excludeOwner(id, torrent)) excluded.Add(torrent);
                    else included.Add(torrent);
                }
                if (excluded.Count > 0) result.ScopedExcludedReferences[id] = excluded;
                candidates = included;
            }
            var qbitStorage = cfg.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase);
            var layoutRead = false;
            NativeFileStorageLayout? layout = null;
            var layoutAffected = new HashSet<TorrentInventoryItem>();
            var prefetchFiles = result.OwnershipRequested && required.HasFlag(InventoryRequirements.Files)
                && client.Capabilities.FileEnumeration;
            if (prefetchFiles)
            {
                foreach (var batch in candidates.Chunk(4))
                {
                    ct.ThrowIfCancellationRequested();
                    var requests = batch.Select(FetchFilesAsync).ToArray();
                    await Task.WhenAll(requests);
                    for (var index = 0; index < batch.Length; index++)
                        await InspectTorrentAsync(batch[index], requests[index]);
                }
                ownershipVerifications.Add(VerifyOwnershipSnapshotAsync);
            }
            else
            {
                foreach (var torrent in candidates)
                    await InspectTorrentAsync(torrent);
                if (layoutRead) ownershipVerifications.Add(async () =>
                {
                    await VerifyLayoutAsync();
                    if (candidateHash == null) return;
                    foreach (var item in layoutAffected)
                    {
                        var (absent, changed) = await RecheckAsync(item.Torrent, item.Files.Select(file => file.File).ToList());
                        if (absent) result.Torrents.Remove(item);
                        else if (changed)
                        {
                            MarkIncomplete(item);
                            Issue("file-list-failed", "Native file references changed during layout inspection.", item.Torrent);
                        }
                    }
                });
            }

            async Task<NativeFileStorageLayout?> ReadLayoutAsync()
            {
                try { return await client.GetNativeFileStorageLayoutAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
            }

            async Task VerifyLayoutAsync()
            {
                if (!layoutRead) return;
                if (Equals(layout, await ReadLayoutAsync()) && ReferenceEquals(registry.GetClient(id), client)
                    && config.IsOperationCurrent()) return;
                foreach (var item in layoutAffected) MarkIncomplete(item);
                Issue("file-list-failed", "Native file layout changed during file-reference inspection.");
            }

            async Task InspectTorrentAsync(TorrentInfo torrent, Task<(List<TorrentFileRecord>? Files, bool Absent)>? fileList = null)
            {
                ct.ThrowIfCancellationRequested();
                torrent.ClientInstanceId = id;
                var item = new TorrentInventoryItem
                {
                    Torrent = torrent,
                    Client = new(client.Identity, client.Capabilities),
                    StorageWriteRisk = !TorrentStateCommands.StorageDownloadCompleted(torrent)
                };
                var filesRequired = required.HasFlag(InventoryRequirements.Files) && client.Capabilities.FileEnumeration;
                var (files, filesAbsent) = filesRequired
                    ? await (fileList ?? FetchFilesAsync(torrent)) : (null, false);
                if (filesAbsent) return;

                if (required.HasFlag(InventoryRequirements.Trackers))
                {
                    using var missing = new WorkerHistory.InventoryNotFoundObservation(id, torrent.Hash, "api/v2/torrents/trackers");
                    try { item.Trackers.AddRange(await client.GetTorrentTrackersAsync(torrent.Hash, ct)); item.TrackersComplete = true; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (IsNotFound(ex))
                        {
                            var (absent, ownershipUncertain) = await RecheckAsync(torrent);
                            if (absent) { missing.ConfirmAbsent(); return; }
                            // The earlier file list cannot prove ownership if we cannot establish the same incarnation.
                            if (ownershipUncertain) files = null;
                        }
                        Issue("tracker-list-failed", "Tracker inspection failed.", torrent, blocksOwnership: false);
                    }
                }

                if (required.HasFlag(InventoryRequirements.Properties) && (!torrent.IsPrivate.HasValue || torrent.SeedingTime < 0))
                {
                    try { await TrackerObservation.RefreshPropertiesAsync(client, torrent, ct, readPrivacy: true, readSeedingTime: true); }
                    catch (NativeTorrentAbsentException) { return; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { Issue("properties-failed", "Torrent privacy inspection failed.", torrent, blocksOwnership: false); }
                }
                result.Torrents.Add(item);
                if (required.HasFlag(InventoryRequirements.Files))
                {
                    if (!client.Capabilities.FileEnumeration) Issue("file-enumeration-unsupported", "Client cannot enumerate file references.", torrent);
                    else
                    {
                        try
                        {
                            if (candidateHash != null && files != null)
                            {
                                var (absent, changed) = await RecheckAsync(torrent, files);
                                if (absent)
                                {
                                    result.Torrents.Remove(item);
                                    return;
                                }
                                if (changed) files = null;
                            }
                            if (files == null) throw new IOException("Torrent file enumeration failed.");
                            var usableFiles = HasUsableFiles(torrent, files);
                            var storageRoot = "";
                            var rootKnown = usableFiles && TryResolveStorageRoot(torrent, files, out storageRoot);
                            item.FilesComplete = rootKnown;
                            if (rootKnown) storageRoots[item] = storageRoot;
                            item.RecycleFilesComplete = item.LocalFilesComplete = local && item.FilesComplete;
                            if (!item.FilesComplete)
                            {
                                var invalidPath = usableFiles && files.Any(file => !NativeClientPath.TryJoin(torrent.SavePath, file.Name, out _));
                                Issue(files.Count == 0 ? "empty-file-list" : invalidPath ? "unsafe-path" : "file-list-failed",
                                    invalidPath ? LocalError("unsafe-path") : usableFiles
                                        ? "File paths do not agree with the reported torrent content location; file references are unknown."
                                        : "The file list cannot establish complete file references.", torrent);
                            }
                            foreach (var file in files)
                            {
                                // Native names are relative to actual storage, including a multi-file torrent's top directory.
                                var clientPath = "";
                                var invalidName = !rootKnown || !NativeClientPath.TryJoin(storageRoot, file.Name, out clientPath);
                                if (invalidName)
                                {
                                    item.LocalFilesComplete = item.RecycleFilesComplete = false;
                                    if (ownership && !local && rootKnown)
                                    {
                                        item.FilesComplete = false;
                                        Issue("unsafe-path", LocalError("unsafe-path"), torrent);
                                    }
                                }
                                if (qbitStorage && rootKnown && (local || result.OwnershipRequested || file.Priority == 0))
                                {
                                    if (NativeFileStoragePaths.RequiresLayout(file))
                                    {
                                        if (!layoutRead)
                                        {
                                            layout = await ReadLayoutAsync();
                                            layoutRead = true;
                                        }
                                        item.NativeFileStorageLayout = layout;
                                        layoutAffected.Add(item);
                                    }
                                    if (NativeFileStoragePaths.Resolve(storageRoot, file, layout) is not { } aliases)
                                    {
                                        MarkIncomplete(item);
                                        Issue("unsafe-path", LocalError("unsafe-path"), torrent);
                                        continue;
                                    }
                                    item.Files.Add(InspectAliasFile(item, file, clientPath, aliases));
                                    if (file.Priority > 0) item.NativePathReservations.AddRange(aliases.Possible);
                                    if (!SameNativePath(storageRoot, torrent.SavePath))
                                    {
                                        var future = NativeFileStoragePaths.Resolve(torrent.SavePath, file, layout);
                                        if (future == null) MarkIncomplete(item);
                                        else
                                        {
                                            if (file.Priority > 0) item.NativePathReservations.AddRange(future.Possible);
                                            if (local)
                                            {
                                                if (!ReserveAliases(item, future.Possible, out var names)) MarkIncomplete(item);
                                                else
                                                {
                                                    if (!futureReferences.TryGetValue(item, out var saved)) futureReferences[item] = saved = [];
                                                    saved.AddRange(names);
                                                }
                                            }
                                        }
                                    }
                                    continue;
                                }
                                var mapping = local && !invalidName ? paths.Resolve(clientPath, mappings) : null;
                                var localPath = mapping?.LocalPath;
                                var expectedLocalPath = localPath;
                                var expectedMissing = false;
                                if (local && rootKnown)
                                {
                                    var code = invalidName ? "unsafe-path" : mapping?.Code;
                                    code ??= localPath != null ? ValidateLocalPath(localPath, mapping!.LocalRoot!, true) : "unmatched-prefix";
                                    if (code != null)
                                    {
                                        item.LocalFilesComplete = false;
                                        expectedMissing = code == "missing-file" && (file.Priority == 0
                                            || file.Progress < 1 && !file.IsSeed
                                                && !torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase));
                                        if (!expectedMissing)
                                        {
                                            item.RecycleFilesComplete = false;
                                            Issue(code, mapping?.Error ?? LocalError(code), torrent, clientPath, localPath ?? mapping?.LocalRoot, true, code != "missing-file");
                                        }
                                        if (code != "missing-file") localPath = null;
                                    }
                                }
                                item.Files.Add(new() { File = file, ClientPath = clientPath, LocalPath = localPath, ExpectedLocalPath = localPath != null ? expectedLocalPath : null, ExpectedMissing = expectedMissing });
                                if (local && !qbitStorage && rootKnown && !SameNativePath(storageRoot, torrent.SavePath))
                                {
                                    // Actual incomplete storage and the eventual final destination are both reserved.
                                    var future = NativeClientPath.TryJoin(torrent.SavePath, file.Name, out var finalPath)
                                        ? paths.Resolve(finalPath, mappings) : null;
                                    var futureError = future?.Code
                                        ?? (future?.LocalPath is { } mapped ? ValidateLocalPath(mapped, future.LocalRoot!) : "unmatched-prefix");
                                    if (futureError != null)
                                    {
                                        item.RecycleFilesComplete = item.LocalFilesComplete = false;
                                        Issue(futureError, "The torrent's final destination cannot be reserved safely.", torrent, finalPath, future?.LocalPath, true);
                                    }
                                    else
                                    {
                                        if (!futureReferences.TryGetValue(item, out var names)) futureReferences[item] = names = [];
                                        names.Add(future!.LocalPath!);
                                    }
                                }
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            item.FilesComplete = false; item.LocalFilesComplete = false; item.RecycleFilesComplete = false;
                            Issue("file-list-failed", "Torrent file enumeration failed.", torrent);
                        }
                    }
                }
            }

            bool ValidateMappings()
            {
                var errors = paths.Validate(mappings);
                foreach (var error in errors)
                    Issue(error.StartsWith("inaccessible-local-root", StringComparison.Ordinal) ? "inaccessible-local-root" : "invalid-mapping", error);
                return errors.Count == 0;
            }

            string? ValidateLocalPath(string path, string root, bool requireFile = false)
                => reuseMappingRoots && paths is PathMappingService mapper
                    ? mapper.ValidateLocalPathAfterRootInspection(path, root, requireFile)
                    : paths.ValidateLocalPath(path, root, requireFile);

            bool ReserveAliases(TorrentInventoryItem item, IReadOnlyList<string> possible, out List<string> localPaths)
            {
                localPaths = [];
                foreach (var name in possible)
                {
                    var mapping = paths.Resolve(name, mappings);
                    var error = mapping.Code ?? (mapping.LocalPath is { } mapped
                        ? ValidateLocalPath(mapped, mapping.LocalRoot!) : "unmatched-prefix");
                    if (error != null)
                    {
                        Issue(error, "A possible native file alias could not be reserved safely.", item.Torrent, name, mapping.LocalPath, true);
                        return false;
                    }
                    localPaths.Add(mapping.LocalPath!);
                }
                return true;
            }

            TorrentFileInventoryItem InspectAliasFile(TorrentInventoryItem item, TorrentFileRecord file, string clientPath,
                NativeFileStoragePaths.Candidates aliases)
            {
                List<string>? possible = null;
                string? expected = null;
                string? source = null;
                var missing = false;
                bool ExpectedMissing() => file.Priority == 0 || file.Progress < 1 && !file.IsSeed
                    && !item.Torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase);
                var ambiguous = aliases.Expected == null;
                if (local)
                {
                    if (!ReserveAliases(item, aliases.Possible, out possible))
                    {
                        item.LocalFilesComplete = item.RecycleFilesComplete = false;
                        ambiguous = true;
                    }
                    else
                    {
                        expected = aliases.Expected == null ? null : paths.Resolve(aliases.Expected, mappings).LocalPath;
                        try
                        {
                            var existing = NativeFileStoragePaths.InspectExisting(possible, expected, result.LocalPathReferences.Comparer);
                            source = expected != null && existing.Length == 1
                                && result.LocalPathReferences.Comparer.Equals(existing[0], expected) ? expected : null;
                            missing = existing.Length == 0;
                            ambiguous = !missing && source == null;
                            if (missing) source = expected ?? possible.FirstOrDefault();
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
                        {
                            ambiguous = true;
                            Issue("inaccessible-local-root", "A possible native file alias could not be inspected.", item.Torrent, clientPath, file: true);
                        }
                        if (missing || ambiguous) item.LocalFilesComplete = false;
                        if (missing && !ExpectedMissing())
                        {
                            item.RecycleFilesComplete = false;
                            Issue("missing-file", LocalError("missing-file"), item.Torrent, aliases.Expected ?? clientPath,
                                expected, file: true, blocksOwnership: false);
                        }
                        if (ambiguous)
                        {
                            item.RecycleFilesComplete = false;
                            Issue("native-file-layout-unknown", "The current native file layout does not identify a sole physical payload.", item.Torrent,
                                clientPath, file: true, blocksOwnership: false);
                        }
                    }
                }
                return new()
                {
                    File = file,
                    ClientPath = aliases.Expected ?? clientPath,
                    LocalPath = source,
                    ExpectedLocalPath = expected,
                    ExpectedMissing = missing && ExpectedMissing(),
                    PossibleClientPaths = aliases.Possible,
                    PossibleLocalPaths = possible,
                    NativePathAmbiguous = ambiguous
                };
            }

            async Task VerifyOwnershipSnapshotAsync()
            {
                var inspected = result.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
                try
                {
                    await VerifyLayoutAsync();
                    // One final full inventory per client fences the batched per-hash reads without N+1 target requests.
                    var current = await client.GetTorrentsAsync(cancellationToken: ct);
                    if (!ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent())
                        throw new IOException("Torrent client changed during file-reference inspection.");
                    var byHash = current.ToLookup(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
                    var excluded = result.ScopedExcludedReferences.GetValueOrDefault(id) ?? [];
                    var changed = current.Count != inspected.Length + excluded.Count;
                    if (excluded.Any(owner => byHash[owner.Hash].ToArray() is not [var match] || !MatchesPayloadObservation(owner, match))) changed = true;
                    foreach (var item in inspected)
                    {
                        var matches = byHash[item.Torrent.Hash].ToArray();
                        var same = matches.Length == 1 && MatchesPayloadObservation(item.Torrent, matches[0]);
                        if (same)
                            item.StorageWriteRisk = !TorrentStateCommands.StorageDownloadCompleted(item.Torrent)
                                || !TorrentStateCommands.StorageDownloadCompleted(matches[0]);
                        if (same
                            && (!item.FilesComplete || storageRoots.TryGetValue(item, out var previousRoot)
                                && TryResolveStorageRoot(matches[0], item.Files.Select(file => file.File).ToArray(), out var currentRoot)
                                && SameNativePath(previousRoot, currentRoot))) continue;
                        changed = true;
                        MarkIncomplete(item);
                    }
                    if (changed) Issue("file-list-failed", "Torrent references changed during file enumeration; inspect again.");
                    else if (client is RegisteredTorrentClient { EndpointBinding: { } binding })
                        result.InspectedEndpointBindings[id] = binding;
                    if (reuseMappingRoots && !ValidateMappings())
                        foreach (var item in inspected) MarkIncomplete(item);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    foreach (var item in inspected) MarkIncomplete(item);
                    Issue("file-list-failed", "The current torrent reference inventory could not be verified.");
                }
            }

            static void MarkIncomplete(TorrentInventoryItem item)
            {
                item.FilesComplete = false;
                item.LocalFilesComplete = false;
                item.RecycleFilesComplete = false;
            }

            async Task<(List<TorrentFileRecord>? Files, bool Absent)> FetchFilesAsync(TorrentInfo torrent)
            {
                using var missing = new WorkerHistory.InventoryNotFoundObservation(id, torrent.Hash, "api/v2/torrents/files");
                try { return (cachedFiles?.Invoke(id, torrent) ?? await client.GetTorrentFilesAsync(torrent.Hash, ct), false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var absent = IsNotFound(ex) && (await RecheckAsync(torrent)).Absent;
                    if (absent) missing.ConfirmAbsent();
                    return (null, absent);
                }
            }

            async Task<(bool Absent, bool OwnershipUncertain)> RecheckAsync(TorrentInfo torrent, List<TorrentFileRecord>? observedFiles = null)
            {
                try
                {
                    var current = await client.GetTorrentAsync(torrent.Hash, ct);
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent()) return (false, true);
                    if (current == null) return (true, false);
                    if (!MatchesPayloadObservation(torrent, current)) return (false, true);
                    if (observedFiles != null && TryResolveStorageRoot(torrent, observedFiles, out var previousRoot)
                        && (!TryResolveStorageRoot(current, observedFiles, out var currentRoot) || !SameNativePath(previousRoot, currentRoot)))
                        return (false, true);
                    return (false, false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return (false, true); }
            }

            void Issue(string code, string message, TorrentInfo? torrent = null, string? clientPath = null,
                string? localPath = null, bool file = false, bool blocksOwnership = true)
            {
                if (blocksOwnership) result.OwnershipComplete = false;
                MaintenanceDiagnostic.Add(result.Diagnostics, code, id, message,
                    code == "missing-file"
                        ? "Check this file's download progress and selection in the torrent client. If it should already exist, verify its mapped local path."
                        : code is "client-unavailable" or "client-disabled" or "torrent-list-failed" or "tracker-list-failed" or "file-list-failed"
                            ? "Check the client's connection and permissions, then preview again."
                            : "Check Maintenance.PathMappings and the local filesystem mount in Config, then preview again.",
                    torrent != null || clientPath != null || localPath != null ? new(torrent?.Hash, torrent?.Name, clientPath, localPath) : null, file);
            }
        }
        foreach (var verify in ownershipVerifications)
            await verify();
        foreach (var item in result.Torrents)
        {
            var qbit = configured[item.Torrent.ClientInstanceId].Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase);
            var references = item.Files.SelectMany(f => f.PossibleLocalPaths ?? new[] { f.LocalPath, f.ExpectedLocalPath,
                qbit && f.ExpectedLocalPath != null ? f.ExpectedLocalPath + ".!qB" : null }.OfType<string>().ToArray());
            if (futureReferences.TryGetValue(item, out var future)) references = references.Concat(future);
            if (qbit && item.Files.Any(file => file.File.Priority > 0) && item.Torrent.Hash.All(char.IsAsciiHexDigit) && item.Torrent.Hash.Length > 0
                && storageRoots.TryGetValue(item, out var actualRoot))
            {
                var parts = NativePartsPaths(item.Torrent, actualRoot).ToArray();
                item.NativePathReservations.AddRange(parts);
                references = references.Concat(parts.Select(path => paths.MapToLocal(path,
                    scopeMappings?.GetValueOrDefault(item.Torrent.ClientInstanceId) ?? configured[item.Torrent.ClientInstanceId].Maintenance.PathMappings)).OfType<string>());
            }
            foreach (var path in references.Distinct(result.LocalPathReferences.Comparer))
            {
                var full = Path.GetFullPath(path);
                if (!result.LocalPathReferences.TryGetValue(full, out var owners)) result.LocalPathReferences[full] = owners = [];
                owners.Add(item);
            }
        }
        result.Warnings.AddRange(result.Diagnostics.Select(d => $"[{d.ClientInstanceId}] {d.Message} ({d.AffectedFiles} files, {d.AffectedTorrents} torrents)"));
        return result;
    }
    internal static IEnumerable<string> NativePartsPaths(TorrentInfo torrent, string? actualRoot = null, bool includeReportedDownloadPath = false)
    {
        if (torrent.Hash.Length == 0 || !torrent.Hash.All(char.IsAsciiHexDigit)) yield break;
        var hash = torrent.Hash.ToLowerInvariant();
        var roots = new[] { torrent.SavePath, actualRoot, includeReportedDownloadPath ? torrent.ReportedDownloadPath : null }.OfType<string>().Distinct(StringComparer.Ordinal);
        foreach (var root in roots)
            foreach (var variant in hash.Length > 40 ? new[] { hash, hash[..40] } : [hash])
                if (NativeClientPath.TryJoin(root, "." + variant + ".parts", out var path)) yield return path;
    }

    internal static bool MatchesPayloadObservation(TorrentInfo expected, TorrentInfo current) =>
        expected.AddedOn > 0 && current.AddedOn == expected.AddedOn
        && current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
        && current.EndpointBinding == expected.EndpointBinding
        && current.SavePath == expected.SavePath && current.ContentPath == expected.ContentPath
        && current.ReportedDownloadPath == expected.ReportedDownloadPath
        && current.HasVerifiedNoContentPath == expected.HasVerifiedNoContentPath
        && current.ReportedHasMetadata != false && !current.State.Equals("moving", StringComparison.OrdinalIgnoreCase);

    internal static bool SameNativePath(string? left, string? right)
        => NativeClientPath.TryNormalize(left, out var l) && NativeClientPath.TryNormalize(right, out var r)
            && NativeClientPath.IsWindows(left) == NativeClientPath.IsWindows(right)
            && l.Equals(r, NativeClientPath.IsWindows(left) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool TryResolveStorageRoot(TorrentInfo torrent, IReadOnlyList<TorrentFileRecord> files, out string storageRoot)
    {
        storageRoot = "";
        var legacyWithoutContent = torrent.HasVerifiedNoContentPath && torrent.ReportedDownloadPath == null
            && string.IsNullOrEmpty(torrent.ContentPath);
        if (files.Count == 0 || torrent.ReportedHasMetadata == false
            || torrent.State.Equals("moving", StringComparison.OrdinalIgnoreCase)
            || !NativeClientPath.TryNormalize(torrent.SavePath, out var save)
            || !legacyWithoutContent && !NativeClientPath.TryNormalize(torrent.ContentPath, out _)) return false;

        // Before the separate download_path field, qBittorrent exposed only intended final paths.
        // An incomplete legacy torrent's actual temporary storage therefore remains unknown.
        if (torrent.ReportedDownloadPath == null && (torrent.Progress != 1 || torrent.ObservedAmountLeft != 0
            || torrent.State.ToLowerInvariant() is not ("uploading" or "stalledup" or "pausedup" or "stoppedup" or "queuedup" or "forcedup"))) return false;
        var windows = NativeClientPath.IsWindows(save);
        var relative = new List<string>(files.Count);
        foreach (var file in files)
        {
            if (!NativeClientPath.TryNormalizeRelative(file.Name, windows, out var name)) return false;
            relative.Add(name);
        }
        if (relative.Distinct(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).Count() != relative.Count)
            return false;
        // Exact old-client capability plus complete/zero remaining and a valid native file list.
        // Never fabricate a ContentPath when the endpoint does not expose it.
        if (legacyWithoutContent) { storageRoot = save; return true; }
        // A single file's ContentPath is that exact file. A multi-file torrent reports its
        // common first-level folder (if any), or the actual storage root for no-subfolder layout.
        var first = relative[0].Split('/')[0];
        var commonRoot = relative.All(name => name.StartsWith(first + "/", windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) ? first : null;
        var suffix = relative.Count == 1 ? relative[0] : commonRoot;
        bool MatchesRoot(string root)
        {
            if (suffix == null) return SameNativePath(root, torrent.ContentPath);
            if (NativeClientPath.TryJoin(root, suffix, out var expected) && SameNativePath(expected, torrent.ContentPath)) return true;
            // A no-subfolder layout can retain that layout after files are renamed into one folder.
            return relative.Count > 1 && SameNativePath(root, torrent.ContentPath);
        }
        if (MatchesRoot(save)) { storageRoot = save; return true; }
        if (torrent.Progress < 1 && torrent.ObservedAmountLeft is > 0
            && NativeClientPath.TryNormalize(torrent.ReportedDownloadPath, out var incomplete)
            && NativeClientPath.IsWindows(incomplete) == windows && MatchesRoot(incomplete))
        {
            storageRoot = incomplete;
            return true;
        }
        return false;
    }

    internal static bool HasUsableFiles(TorrentInfo torrent, IReadOnlyList<TorrentFileRecord> files)
    {
        if (files.Count == 0 || files.Any(file => string.IsNullOrWhiteSpace(file.Name) || file.Index < 0 || file.Priority < 0 || file.Size < 0)
            || files.Select(file => file.Index).Distinct().Count() != files.Count) return false;
        if (torrent.ObservedTotalSize is not { } remaining) return true;
        if (remaining < 0) return false;
        // qBittorrent's total size can include invisible padding files; a smaller sum is not proof of truncation.
        foreach (var file in files)
        {
            if (file.Size > remaining) return false;
            remaining -= file.Size;
        }
        return true;
    }

    internal static bool IsMappingBlocker(string code) =>
        code is "missing-mapping" or "unmatched-prefix" or "invalid-mapping" or "inaccessible-local-root";

    private static bool IsNotFound(Exception ex) => ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound };
    internal static bool HasEndpoint(TorrentClientInstanceConfig cfg) => !string.IsNullOrWhiteSpace(cfg.Host) && cfg.Host != "CHANGE_ME";
    private static string LocalError(string code) => code switch
    {
        "missing-file" => "Mapped torrent file does not exist locally.",
        "unsafe-path" => "Torrent path contains traversal or a symlink/reparse-point ancestor.",
        "inaccessible-local-root" => "Mapped local root is missing or inaccessible.",
        _ => "Torrent file has no usable local mapping."
    };
}
