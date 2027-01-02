using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    // Ordinary write admission considers declared mapped relationships, not every
    // unrelated native-only endpoint. Strict destructive verification stays global.
    private sealed record MappedActionScope(Dictionary<string, IReadOnlyList<PathMappingConfig>> Mappings, string Stamp, string Fence, bool Ambiguous, string[] Endpoints, string[] IndependentEndpoints);

    private static string? ConfiguredEndpoint(TorrentClientInstanceConfig client)
    {
        if (!client.Type.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            return TagAssignmentCommands.Scope("qbittorrent|" + QBittorrentClient.CanonicalEndpoint(client.Host, client.Port));
        }
        catch (UriFormatException) { return null; }
    }

    internal static bool HasDeclaredMappedEndpoint(TorrentarrConfig config, ITorrentClientRegistry registry, string targetId)
    {
        var configured = config.GetAllTorrentClients();
        if (!configured.TryGetValue(targetId, out var target)) return false;
        if (target.Maintenance.PathMappings.Count > 0) return true;
        var endpoint = (registry.GetClient(targetId) as RegisteredTorrentClient)?.EndpointBinding ?? ConfiguredEndpoint(target);
        return endpoint != null && configured.Any(pair => pair.Value.Maintenance.PathMappings.Count > 0
            && ((registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding ?? ConfiguredEndpoint(pair.Value)) == endpoint);
    }

    private static bool ConflictingAliasMappings(IEnumerable<TorrentClientInstanceConfig> clients)
    {
        var aliases = clients.Select(client => client.Maintenance.PathMappings).ToArray();
        var mapper = new PathMappingService();
        for (var i = 0; i < aliases.Length; i++)
            for (var j = i + 1; j < aliases.Length; j++)
                foreach (var first in aliases[i])
                    foreach (var second in aliases[j])
                    {
                        if (NativeKey(first.ClientPath) is not { } a || NativeKey(second.ClientPath) is not { } b) return true;
                        if (NativeClientPath.IsWindows(first.ClientPath) != NativeClientPath.IsWindows(second.ClientPath)) continue;
                        if (!WithinRoot(a, b) && !WithinRoot(b, a)) continue;
                        var shortMapping = a.Length <= b.Length ? first : second;
                        var longMapping = a.Length <= b.Length ? second : first;
                        var mapped = mapper.MapToLocal(longMapping.ClientPath, [shortMapping]);
                        if (mapped == null || !Path.IsPathFullyQualified(longMapping.LocalPath)
                            || !SafeDeletionService.OrphanReferenceComparer.Equals(Path.TrimEndingDirectorySeparator(mapped),
                                Path.TrimEndingDirectorySeparator(Path.GetFullPath(longMapping.LocalPath)))) return true;
                    }
        return false;
    }

    // Cheap transaction-time fence. Physical validation stays outside SQLite's writer lease.
    private static string MappedScopeFence(TorrentarrConfig config, ITorrentClientRegistry registry)
        => Digest(Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            Clients = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
                .Select(pair => new
                {
                    pair.Key,
                    pair.Value.Disabled,
                    Configured = ConfiguredEndpoint(pair.Value),
                    Binding = (registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding,
                    pair.Value.Maintenance.PathMappings
                })
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
            Mounts = OperatingSystem.IsLinux() ? FreeSpaceService.ReadLinuxStorageMounts().Select(m => new { m.Id, m.Device, m.Root, m.MountPoint, m.Filesystem, m.Source }).ToArray() : null
        }));

    private static MappedActionScope? OrdinaryMappedScope(TorrentarrConfig config, ITorrentClientRegistry registry, string targetId)
    {
        var fence = MappedScopeFence(config, registry);
        var configured = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
            .Select(pair => new
            {
                pair.Key,
                Settings = pair.Value,
                Configured = ConfiguredEndpoint(pair.Value),
                Binding = (registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding
            }).ToArray();
        var target = configured.SingleOrDefault(pair => pair.Key.Equals(targetId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return null;
        // The production registry filters stale connection settings on GetClient and
        // RegisteredTorrentClient checks the latest configuration before every call.
        var groups = configured.GroupBy(pair => pair.Binding ?? pair.Configured ?? "unbound:" + pair.Key).ToArray();
        var own = groups.Single(group => group.Any(pair => pair.Key.Equals(targetId, StringComparison.OrdinalIgnoreCase)));
        IReadOnlyList<PathMappingConfig> Combine(IEnumerable<TorrentClientInstanceConfig> clients) => clients.SelectMany(client => client.Maintenance.PathMappings)
            .GroupBy(mapping => (NativeKey(mapping.ClientPath) ?? mapping.ClientPath,
                SafeDeletionService.OrphanReferenceKey(mapping.LocalPath))).Select(group => group.First()).ToArray();
        var targetMappings = Combine(own.Select(pair => pair.Settings));
        var ambiguous = ConflictingAliasMappings(own.Select(pair => pair.Settings));
        if (targetMappings.Count == 0) return null;
        var mapped = new Dictionary<string, IReadOnlyList<PathMappingConfig>>(StringComparer.OrdinalIgnoreCase)
        { [targetId] = targetMappings };
        var devices = VerifiedDistinctMounts(targetMappings);
        var endpoints = new List<string> { own.Key };
        var independent = new List<string>();
        foreach (var group in groups.Where(group => !ReferenceEquals(group, own)))
        {
            var mappings = Combine(group.Select(pair => pair.Settings));
            if (mappings.Count == 0) continue; // No declared shared-storage relationship.
            var otherDevices = VerifiedDistinctMounts(mappings);
            if (devices != null && otherDevices != null && !devices.Overlaps(otherDevices)) { independent.Add(group.Key); continue; }
            var representative = group.OrderBy(pair => pair.Settings.Disabled || pair.Binding == null).ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).First();
            mapped.Add(representative.Key, mappings);
            endpoints.Add(group.Key);
            ambiguous |= ConflictingAliasMappings(group.Select(pair => pair.Settings));
        }
        var stamp = Digest(Newtonsoft.Json.JsonConvert.SerializeObject(new
        {
            Scope = mapped.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
            Ambiguous = ambiguous,
            Fence = fence
        }));
        return MappedScopeFence(config, registry) == fence ? new(mapped, stamp, fence, ambiguous, endpoints.ToArray(), independent.ToArray()) : null;
    }

    // Only clearly independent local Linux devices may exclude mapped peers.
    // Bind/nested mounts, SMB, unsupported filesystems and unknown roots remain relevant.
    private static HashSet<string>? VerifiedDistinctMounts(IReadOnlyList<PathMappingConfig> mappings)
    {
        if (!OperatingSystem.IsLinux() || mappings.Count == 0) return null;
        try
        {
            if (new PathMappingService().Validate(mappings).Count != 0) return null;
            var mounts = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
            var devices = new HashSet<string>(StringComparer.Ordinal);
            foreach (var mapping in mappings)
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath));
                var mount = SmbStorageProof.FindMount(path, mounts);
                if (mount == null || mount.Filesystem is not ("ext4" or "xfs")
                    || mounts.Any(other => other.Id != mount.Id && other.MountPoint != path && SmbStorageProof.Contains(path, other.MountPoint))
                    || RecycleFileIdentity.ReadIndependentPath(path, directory: true) == null) return null;
                devices.Add(mount.Device);
            }
            return devices;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
