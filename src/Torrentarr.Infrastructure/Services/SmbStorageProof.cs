namespace Torrentarr.Infrastructure.Services;

// A server inode may prove an alias on one verified share, never across separate exports.
internal static class SmbStorageProof
{
    internal static bool IsStable(FreeSpaceService.LinuxStorageMount mount)
    {
        var options = mount.SuperOptions.Split(',');
        return mount.IsSmb && mount.Source.StartsWith("//", StringComparison.Ordinal) && options.Contains("serverino") && !options.Contains("noserverino")
            && (options.Contains("cache=strict") || options.Contains("cache=none"));
    }

    internal static bool Contains(string root, string path)
    {
        if (root == path) return true;
        var prefix = root.AsSpan().TrimEnd('/');
        return path.Length > prefix.Length && path[prefix.Length] == '/' && path.AsSpan().StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static FreeSpaceService.LinuxStorageMount? FindMount(string path, IEnumerable<FreeSpaceService.LinuxStorageMount> mounts)
    {
        FreeSpaceService.LinuxStorageMount? match = null;
        var ambiguous = false;
        foreach (var mount in mounts)
        {
            if (!Contains(mount.MountPoint, path) || match != null && mount.MountPoint.Length < match.MountPoint.Length) continue;
            if (match != null && mount.MountPoint.Length == match.MountPoint.Length) { ambiguous = true; continue; }
            match = mount;
            ambiguous = false;
        }
        return ambiguous ? null : match;
    }

    internal static string ConfirmAbsentChild(string name, Func<string> readParent, Func<IEnumerable<string>> entries)
    {
        var before = readParent();
        bool EntryAbsent() => !entries().Any(entry => name.Equals(Path.GetFileName(entry), StringComparison.OrdinalIgnoreCase));
        if (!EntryAbsent() || readParent() != before || !EntryAbsent())
            throw new IOException("SMB recycle destination or its parent changed during verification.");
        return before;
    }

    internal static void RequireCandidate(bool directory, uint links, bool sameDevice)
    {
        if (!sameDevice) throw new IOException("SMB orphan path crosses a filesystem boundary.");
        if (!directory && links != 1)
            throw new IOException("SMB orphan cleanup protects files without exactly one observed hardlink.");
    }

    internal static FreeSpaceService.LinuxStorageMount RequireSingleShare(string path, IReadOnlyList<FreeSpaceService.LinuxStorageMount> mounts)
    {
        var mount = FindMount(path, mounts);
        if (mount == null || !IsStable(mount) || mounts.Count(candidate => candidate.IsSmb) != 1)
            throw new IOException("SMB orphan cleanup requires a single visible share with serverino and strict or disabled caching.");
        if (mounts.Any(candidate => candidate.Id != mount.Id && Contains(mount.MountPoint, candidate.MountPoint)))
            throw new IOException("SMB orphan cleanup cannot verify nested filesystem mounts.");
        return mount;
    }
}
