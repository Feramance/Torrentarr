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
    public async Task<TorrentInventory> CollectAsync(IReadOnlyDictionary<string, InventoryRequirements> requirements, CancellationToken ct = default, string? candidateHash = null)
    {
        using var configuration = config.BeginOperation();
        var mappedOwnership = requirements.Values.Any(r => r.HasFlag(InventoryRequirements.GlobalOwnership));
        var ownership = mappedOwnership || requirements.Values.Any(r => r.HasFlag(InventoryRequirements.NativeOwnership));
        var result = new TorrentInventory { OwnershipRequested = ownership && candidateHash == null };
        var configured = config.GetAllTorrentClients();
        var ownershipVerifications = new List<Func<Task>>();
        if (ownership)
        {
            foreach (var (id, cfg) in configured.Where(p => HasEndpoint(p.Value)))
            {
                var files = InventoryRequirements.Files | (mappedOwnership ? InventoryRequirements.LocalFiles : InventoryRequirements.None);
                if (requirements.TryGetValue(id, out var required) && (required & files) == files) continue;
                result.OwnershipComplete = false;
                MaintenanceDiagnostic.Add(result.Diagnostics, "ownership-not-inspected", id,
                    "Global file ownership was not requested for this client.", "Collect files and mapped paths from every configured owner before changing content.");
            }
        }
        foreach (var (id, required) in requirements)
        {
            ct.ThrowIfCancellationRequested();
            if (required == InventoryRequirements.None) continue;
            var cfg = configured.GetValueOrDefault(id);
            if (cfg == null || !HasEndpoint(cfg)) { Issue("client-unavailable", "Torrent client has no usable endpoint."); continue; }
            if (cfg.Disabled) { Issue("client-disabled", "Disabled client ownership is unknown."); continue; }
            var client = registry.GetClient(id);
            if (client == null) { Issue("client-unavailable", "Torrent client is unavailable."); continue; }
            if (required.HasFlag(InventoryRequirements.Files) && !client.Capabilities.FileEnumeration)
                Issue("file-enumeration-unsupported", "Client cannot enumerate file ownership.");
            var local = required.HasFlag(InventoryRequirements.LocalFiles);
            if (local)
                foreach (var error in paths.Validate(cfg.Maintenance.PathMappings))
                    Issue(error.StartsWith("inaccessible-local-root", StringComparison.Ordinal) ? "inaccessible-local-root" : "invalid-mapping", error);
            List<TorrentInfo> torrents;
            try { torrents = await client.GetTorrentsAsync(cancellationToken: ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Unable to list torrents for client {InstanceId}", id);
                Issue("torrent-list-failed", "Torrent listing failed; ownership is unknown."); continue;
            }
            result.InspectedClients.Add(id);
            var candidates = torrents.Where(t => candidateHash == null || t.Hash.Equals(candidateHash, StringComparison.OrdinalIgnoreCase));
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
            }

            async Task InspectTorrentAsync(TorrentInfo torrent, Task<(List<TorrentFileRecord>? Files, bool Missing)>? fileList = null)
            {
                ct.ThrowIfCancellationRequested();
                torrent.ClientInstanceId = id;
                var item = new TorrentInventoryItem { Torrent = torrent, Client = new(client.Identity, client.Capabilities) };
                var filesRequired = required.HasFlag(InventoryRequirements.Files) && client.Capabilities.FileEnumeration;
                var (files, filesNotFound) = filesRequired
                    ? await (fileList ?? FetchFilesAsync(torrent)) : (null, false);
                if (filesNotFound && (await RecheckAsync(torrent)).Absent) return;

                if (required.HasFlag(InventoryRequirements.Trackers))
                {
                    try { item.Trackers.AddRange(await client.GetTorrentTrackersAsync(torrent.Hash, ct)); item.TrackersComplete = true; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (IsNotFound(ex))
                        {
                            var (absent, ownershipUncertain) = await RecheckAsync(torrent);
                            if (absent) return;
                            // The earlier file list cannot prove ownership if we cannot establish the same incarnation.
                            if (ownershipUncertain) files = null;
                        }
                        Issue("tracker-list-failed", "Tracker inspection failed.", torrent, blocksOwnership: false);
                    }
                }

                result.Torrents.Add(item);
                if (required.HasFlag(InventoryRequirements.Properties) && (!torrent.IsPrivate.HasValue || torrent.SeedingTime < 0))
                {
                    try { await TrackerObservation.RefreshPropertiesAsync(client, torrent, ct, readPrivacy: true, readSeedingTime: true); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    { Issue("properties-failed", "Torrent privacy inspection failed.", torrent, blocksOwnership: false); }
                }
                if (required.HasFlag(InventoryRequirements.Files))
                {
                    if (!client.Capabilities.FileEnumeration) Issue("file-enumeration-unsupported", "Client cannot enumerate file ownership.", torrent);
                    else
                    {
                        try
                        {
                            if (candidateHash != null && files != null)
                            {
                                var (absent, changed) = await RecheckAsync(torrent);
                                if (absent)
                                {
                                    result.Torrents.Remove(item);
                                    return;
                                }
                                if (changed) files = null;
                            }
                            if (files == null) throw new IOException("Torrent file enumeration failed.");
                            item.FilesComplete = HasUsableFiles(torrent, files);
                            item.RecycleFilesComplete = item.LocalFilesComplete = local && item.FilesComplete;
                            if (!item.FilesComplete)
                                Issue(files.Count == 0 ? "empty-file-list" : "file-list-failed",
                                    "The file list cannot establish complete ownership.", torrent);
                            foreach (var file in files)
                            {
                                // Adapter names are relative to SavePath, including the top directory for multi-file torrents.
                                var invalidName = !NativeClientPath.TryJoin(torrent.SavePath, file.Name, out var clientPath);
                                if (invalidName)
                                {
                                    item.LocalFilesComplete = item.RecycleFilesComplete = false;
                                    if (ownership && !local)
                                    {
                                        item.FilesComplete = false;
                                        Issue("unsafe-path", LocalError("unsafe-path"), torrent);
                                    }
                                }
                                var mapping = local && !invalidName ? paths.Resolve(clientPath, cfg.Maintenance.PathMappings) : null;
                                var localPath = mapping?.LocalPath;
                                var expectedLocalPath = localPath;
                                var expectedMissing = false;
                                if (local)
                                {
                                    var code = invalidName ? "unsafe-path" : mapping?.Code;
                                    code ??= localPath != null ? paths.ValidateLocalPath(localPath, mapping!.LocalRoot!, true) : "unmatched-prefix";
                                    if (code == "missing-file" && cfg.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)
                                        && paths.ValidateLocalPath(localPath + ".!qB", mapping!.LocalRoot!, true) == null)
                                    {
                                        localPath += ".!qB";
                                        code = null;
                                    }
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

            async Task VerifyOwnershipSnapshotAsync()
            {
                var inspected = result.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
                try
                {
                    // One final full inventory per client fences the batched per-hash reads without N+1 target requests.
                    var current = await client.GetTorrentsAsync(cancellationToken: ct);
                    if (!ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent())
                        throw new IOException("Torrent client changed during ownership inspection.");
                    var byHash = current.ToLookup(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
                    var changed = current.Count != inspected.Length;
                    foreach (var item in inspected)
                    {
                        var matches = byHash[item.Torrent.Hash].ToArray();
                        if (matches.Length == 1 && SameOwner(item.Torrent, matches[0])) continue;
                        changed = true;
                        MarkIncomplete(item);
                    }
                    if (changed) Issue("file-list-failed", "Torrent ownership changed during file enumeration; inspect again.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    foreach (var item in inspected) MarkIncomplete(item);
                    Issue("file-list-failed", "The current torrent ownership inventory could not be verified.");
                }
            }

            static void MarkIncomplete(TorrentInventoryItem item)
            {
                item.FilesComplete = false;
                item.LocalFilesComplete = false;
                item.RecycleFilesComplete = false;
            }

            async Task<(List<TorrentFileRecord>? Files, bool Missing)> FetchFilesAsync(TorrentInfo torrent)
            {
                try { return (await client.GetTorrentFilesAsync(torrent.Hash, ct), false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { return (null, IsNotFound(ex)); }
            }

            async Task<(bool Absent, bool OwnershipUncertain)> RecheckAsync(TorrentInfo torrent)
            {
                try
                {
                    var current = await client.GetTorrentAsync(torrent.Hash, ct);
                    ct.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent()) return (false, true);
                    return current == null ? (true, false) : (false, !SameOwner(torrent, current));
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
            var references = item.Files.SelectMany(f => new[] { f.LocalPath, f.ExpectedLocalPath,
                qbit && f.ExpectedLocalPath != null ? f.ExpectedLocalPath + ".!qB" : null });
            if (qbit && item.Torrent.Hash.All(char.IsAsciiHexDigit) && item.Torrent.Hash.Length > 0)
            {
                var hash = item.Torrent.Hash.ToLowerInvariant();
                var hashes = hash.Length > 40 ? new[] { hash, hash[..40] } : new[] { hash };
                references = references.Concat(hashes.Select(h => NativeClientPath.TryJoin(item.Torrent.SavePath, "." + h + ".parts", out var clientPath)
                    ? paths.MapToLocal(clientPath, configured[item.Torrent.ClientInstanceId].Maintenance.PathMappings) : null));
            }
            foreach (var path in references.OfType<string>().Distinct())
            {
                var full = Path.GetFullPath(path);
                if (!result.LocalPathReferences.TryGetValue(full, out var owners)) result.LocalPathReferences[full] = owners = [];
                owners.Add(item);
            }
        }
        result.Warnings.AddRange(result.Diagnostics.Select(d => $"[{d.ClientInstanceId}] {d.Message} ({d.AffectedFiles} files, {d.AffectedTorrents} torrents)"));
        return result;
    }
    private static bool SameOwner(TorrentInfo expected, TorrentInfo current) =>
        expected.AddedOn > 0 && current.AddedOn == expected.AddedOn
        && current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
        && current.EndpointBinding == expected.EndpointBinding
        && current.SavePath == expected.SavePath && current.ContentPath == expected.ContentPath;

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
    private static bool HasEndpoint(TorrentClientInstanceConfig cfg) => !string.IsNullOrWhiteSpace(cfg.Host) && cfg.Host != "CHANGE_ME";
    private static string LocalError(string code) => code switch
    {
        "missing-file" => "Mapped torrent file does not exist locally.",
        "unsafe-path" => "Torrent path contains traversal or a symlink/reparse-point ancestor.",
        "inaccessible-local-root" => "Mapped local root is missing or inaccessible.",
        _ => "Torrent file has no usable local mapping."
    };
}
