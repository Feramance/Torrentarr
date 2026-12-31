using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    private sealed record MappedCandidateFilter(Func<string, TorrentInfo, bool> Exclude,
        Func<string, TorrentInfo, List<TorrentFileRecord>?> Hint, Func<bool> TargetCurrent);

    // Only exclude an exact regular-file native content root in one verified
    // physical namespace. Folder roots and unknown/missing native roots still
    // enumerate their full file vectors; lexical disjointness alone is not proof.
    private static async Task<MappedCandidateFilter?> BuildMappedCandidateFilterAsync(TorrentarrConfig config,
        ITorrentClientRegistry registry, TorrentInfo target, MappedActionScope actionScope, Func<string, TorrentInfo, List<TorrentFileRecord>?>? hint, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || actionScope.Ambiguous || actionScope.Mappings.Count != 1
            || !actionScope.Mappings.TryGetValue(target.ClientInstanceId, out var mappings) || mappings is not [var mapping]
            || registry.GetClient(target.ClientInstanceId) is not RegisteredTorrentClient client
            || client.EndpointBinding != target.EndpointBinding || NativeClientPath.IsWindows(target.SavePath)) return null;
        var paths = new PathMappingService();
        if (paths.Validate(mappings).Count != 0) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath));
        var mounts = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
        var mount = SmbStorageProof.FindMount(root, mounts);
        if (mount == null || mounts.Any(other => other.Id != mount.Id && other.MountPoint != root && SmbStorageProof.Contains(root, other.MountPoint))) return null;
        var smb = mount.IsSmb;
        if (smb ? !SmbStorageProof.IsStable(mount) : mount.Filesystem is not ("ext4" or "xfs" or "tmpfs" or "ramfs")) return null;
        if (smb) SmbStorageProof.RequireSingleShare(root, mounts);
        var physicalRoot = smb ? mount.MountPoint : root;
        (string? Object, string? Entry, uint? Links, ulong? Size)? Inspect(string nativePath)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var local = paths.MapToLocal(nativePath, mappings);
                if (local == null || paths.ValidateLocalPathAfterRootInspection(local, root) != null) return null;
                return RootHardlinkInspector.ReadVerifiedReservation(local, physicalRoot, smb);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        }
        var current = await client.GetTorrentAsync(target.Hash, ct);
        if (current == null || !SameMutationState(target, current)) return null;
        var files = hint?.Invoke(target.ClientInstanceId, current) ?? await client.GetTorrentFilesAsync(target.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(current, files) || !TorrentInventoryService.TryResolveStorageRoot(current, files, out var storageRoot)) return null;
        var layout = files.Any(NativeFileStoragePaths.RequiresLayout) ? await client.GetNativeFileStorageLayoutAsync(ct) : null;
        var reservations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.Where(file => file.Priority > 0))
        {
            if (!double.IsFinite(file.Progress) || file.Progress is < 0 or > 1) return null;
            foreach (var aliases in new[] { NativeFileStoragePaths.Resolve(storageRoot, file, layout), NativeFileStoragePaths.Resolve(current.SavePath, file, layout) })
            {
                if (aliases == null) return null;
                reservations.UnionWith(aliases.Possible);
            }
        }
        if (reservations.Count == 0) return null;
        reservations.UnionWith(TorrentInventoryService.NativePartsPaths(current, storageRoot, includeReportedDownloadPath: true));
        // The small-target fast path avoids an unbounded target-alias × peer-alias
        // comparison. Larger payloads retain the complete relevant proof.
        if (reservations.Count > 32) return null;
        var targetIdentities = new Dictionary<string, (string? Object, string? Entry, uint? Links, ulong? Size)>(StringComparer.Ordinal);
        foreach (var name in reservations)
        {
            if (Inspect(name) is not { } identity || identity.Links is > 1) return null;
            targetIdentities.Add(name, identity);
        }
        var nativeKeys = reservations.Select(NativeKey).OfType<string>().ToArray();
        bool IsDisjoint((string? Object, string? Entry, uint? Links, ulong? Size) peer)
            => targetIdentities.Values.All(ours => (peer.Object == null || peer.Object != ours.Object)
                && (peer.Entry == null || ours.Entry == null || !WithinRoot(peer.Entry, ours.Entry) && !WithinRoot(ours.Entry, peer.Entry)));
        bool Exclude(string id, TorrentInfo peer)
        {
            if (!id.Equals(target.ClientInstanceId, StringComparison.OrdinalIgnoreCase) || SameIncarnation(peer, target)
                || peer.EndpointBinding != target.EndpointBinding || NativeClientPath.IsWindows(peer.SavePath)
                || peer.ReportedHasMetadata == false || !NativeClientPath.TryNormalize(peer.ContentPath, out _) || MayWrite(peer) && peer.ReportedDownloadPath == null) return false;
            // A regular file at the native content path establishes the single-file
            // namespace. For a folder, a hidden nested alias cannot be excluded from metadata.
            var total = peer.ObservedTotalSize;
            if (!TorrentStateCommands.StorageDownloadCompleted(peer) || total is not > 0
                || Inspect(peer.ContentPath) is not { Object: not null } content || content.Size != (ulong)total.Value || !IsDisjoint(content)) return false;
            // Match the exact complete selected-file alias cross-product, including
            // hidden + incomplete spelling and reverse hidden names. Metadata roots
            // alone do not include every reservation in the full inventory.
            if (!NativeClientPath.TryNormalize(peer.SavePath, out var save) || !NativeClientPath.TryNormalize(peer.ContentPath, out var contentPath)
                || contentPath == save || !WithinRoot(contentPath, save)) return false;
            var relative = contentPath[save.Length..].TrimStart('/');
            var file = new TorrentFileRecord { Name = relative, Priority = 1, Progress = 1, Size = total.Value };
            var aliases = NativeFileStoragePaths.Resolve(save, file, null);
            if (aliases == null) return false;
            var roots = NativeRoots(peer).Concat(aliases.Possible).Concat(TorrentInventoryService.NativePartsPaths(peer, includeReportedDownloadPath: true)).Distinct(StringComparer.Ordinal).ToArray();
            return roots.Length > 0 && roots.All(path => NativeKey(path) is { } key
                && !nativeKeys.Any(ours => WithinRoot(ours, key) || WithinRoot(key, ours))
                && Inspect(path) is { } identity && IsDisjoint(identity));
        }
        List<TorrentFileRecord>? Hint(string id, TorrentInfo incoming)
            => id.Equals(target.ClientInstanceId, StringComparison.OrdinalIgnoreCase) && SameMutationState(current, incoming) ? files : null;
        bool TargetCurrent() => config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(target.ClientInstanceId), client)
            && MappedScopeFence(config, registry) == actionScope.Fence && targetIdentities.All(pair => Inspect(pair.Key) == pair.Value);
        return new(Exclude, Hint, TargetCurrent);
    }

    private static async Task<bool> VerifyExcludedOwnersAsync(TorrentInventory inventory, ITorrentClientRegistry registry,
        TorrentarrConfig config, MappedCandidateFilter filter, CancellationToken ct)
    {
        foreach (var (id, excluded) in inventory.ScopedExcludedOwners)
        {
            if (registry.GetClient(id) is not RegisteredTorrentClient client || client.EndpointBinding != inventory.InspectedEndpointBindings.GetValueOrDefault(id)) return false;
            var latest = await client.GetTorrentsAsync(cancellationToken: ct);
            var included = inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (latest.Count != included.Length + excluded.Count || !ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent()) return false;
            var byHash = latest.ToLookup(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
            if (included.Any(item => byHash[item.Torrent.Hash].ToArray() is not [var current] || !TorrentInventoryService.SameOwner(item.Torrent, current)
                    || !(item.StorageWriteRisk ?? MayWrite(item.Torrent)) && MayWrite(current))
                || excluded.Any(owner => byHash[owner.Hash].ToArray() is not [var current] || !TorrentInventoryService.SameOwner(owner, current) || !filter.Exclude(id, current))) return false;
        }
        return true;
    }

}
