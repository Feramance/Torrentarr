using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

internal static class NativeFileStoragePaths
{
    internal sealed record Candidates(string? Expected, IReadOnlyList<string> Possible);

    internal static bool TryReadAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            // FileSystemInfo.Attributes on Linux uses the missing-path sentinel without throwing.
            // A new FileInfo is a fresh lookup, and permission/other IO failures still propagate.
            // Keep the original API on other platforms (e.g. unavailable Windows drives).
            if (OperatingSystem.IsLinux())
            {
                attributes = new FileInfo(path).Attributes;
                return attributes != (FileAttributes)(-1);
            }
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    internal static bool ExistsFile(string path)
    {
        if (!TryReadAttributes(path, out var attributes)) return false;
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("A possible file alias is not a regular file.");
        return true;
    }

    internal static string? VerifiedLocalSource(TorrentFileInventoryItem file)
    {
        if (file.NativePathAmbiguous || file.PossibleLocalPaths == null)
            throw new IOException("Native file layout is unverified.");
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var existing = InspectExisting(file.PossibleLocalPaths, file.ExpectedLocalPath, comparison);
        if (existing.Length == 0) return null;
        if (existing.Length == 1 && file.ExpectedLocalPath != null && comparison.Equals(existing[0], file.ExpectedLocalPath))
            return existing[0];
        throw new IOException("Native file layout has competing or unverified physical paths.");
    }

    internal static string[] InspectExisting(IEnumerable<string> possible, string? expected, IEqualityComparer<string> comparison)
    {
        var existing = possible.Distinct(comparison).Where(ExistsFile).ToArray();
        if (existing.Length != 2 || expected == null || !OperatingSystem.IsLinux()
            || expected.EndsWith(".!qB", StringComparison.Ordinal)
            || !existing.Contains(expected, comparison) || !existing.Contains(expected + ".!qB", comparison)) return existing;
        // CIFS lookup can retain a stale incomplete-name dentry after the server renames it.
        if (SmbStorageProof.FindMount(expected, FreeSpaceService.ReadLinuxStorageMounts()) is not { IsSmb: true } mount
            || !SmbStorageProof.IsStable(mount)) return existing;
        return IsStaleCompletedAlias(expected, existing, RootHardlinkInspector.ReadSmbAliasIdentity,
            parent => Directory.EnumerateFileSystemEntries(parent).ToHashSet(StringComparer.Ordinal))
            && mount == SmbStorageProof.FindMount(expected, FreeSpaceService.ReadLinuxStorageMounts()) ? [expected] : existing;
    }

    internal static bool IsStaleCompletedAlias(string expected, string[] existing,
        Func<string, (string? Identity, bool ConfirmedAbsent)> identity, Func<string, HashSet<string>> entries)
    {
        if (existing.Length != 2 || !existing.Contains(expected, StringComparer.Ordinal)
            || !existing.Contains(expected + ".!qB", StringComparer.Ordinal)) return false;
        var parent = Path.GetDirectoryName(expected)!;
        var before = identity(expected);
        if (before.Identity == null || before.ConfirmedAbsent) return false;
        bool StaleLookup()
        {
            var alias = identity(expected + ".!qB");
            return alias.ConfirmedAbsent ? alias.Identity == null : alias.Identity == before.Identity;
        }
        bool Exact()
        {
            var names = entries(parent);
            // CIFS lookup can resolve different filename casing even on Linux.
            return names.Contains(expected) && !names.Any(name => name != expected
                && (name.Equals(expected, StringComparison.OrdinalIgnoreCase) || name.Equals(expected + ".!qB", StringComparison.OrdinalIgnoreCase)));
        }
        return StaleLookup() && Exact() && identity(expected) == before && StaleLookup() && Exact();
    }

    internal static bool RequiresLayout(TorrentFileRecord file) => file.Priority == 0 || file.Size > 0 && file.Progress < 1;

    internal static Candidates? Resolve(string storageRoot, TorrentFileRecord file, NativeFileStorageLayout? layout)
    {
        if (!NativeClientPath.TryNormalizeRelative(file.Name, NativeClientPath.IsWindows(storageRoot), out var raw)) return null;
        var mode = layout?.UnwantedFolder ?? NativeUnwantedFolderMode.Unknown;
        var directoryEnd = raw.LastIndexOf('/');
        var parent = directoryEnd < 0 ? "" : raw[..(directoryEnd + 1)];
        var name = raw[(directoryEnd + 1)..];
        var hidden = parent + ".unwanted/" + name;
        var reverse = parent.EndsWith(".unwanted/", StringComparison.Ordinal)
            && (parent.Length == ".unwanted/".Length || parent[..^".unwanted/".Length].EndsWith('/'))
            ? parent[..^".unwanted/".Length] + name : null;
        var baseNames = new List<string> { raw };
        // Selection changes can move a file in either direction without changing its reported root.
        if (file.Priority > 0 || mode != NativeUnwantedFolderMode.LegacyExposed || reverse == null) baseNames.Add(hidden);
        if (reverse != null && (file.Priority > 0 || mode is NativeUnwantedFolderMode.LegacyExposed or NativeUnwantedFolderMode.Unknown))
            baseNames.Add(reverse);
        string? expected = file.Priority > 0 ? raw : mode switch
        {
            NativeUnwantedFolderMode.Direct or NativeUnwantedFolderMode.LegacyExposed => raw,
            NativeUnwantedFolderMode.Hidden => hidden,
            _ => null
        };
        // Both old and modern WebAPIs hide the incomplete suffix. Only the exact native
        // incomplete-file preference and file progress identify the physical spelling.
        if (file.Progress is not (>= 0 and <= 1)) expected = null;
        else if (expected != null && file.Size > 0 && file.Progress < 1)
            expected = layout?.AppendIncomplete switch
            {
                true => expected + ".!qB",
                false => expected,
                _ => null
            };
        var possible = new List<string>();
        foreach (var relative in baseNames.SelectMany(path => new[] { path, path + ".!qB" })
            .Distinct(NativeClientPath.IsWindows(storageRoot) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            if (!NativeClientPath.TryJoin(storageRoot, relative, out var path)) return null;
            possible.Add(path);
        }
        if (expected != null)
        {
            if (!NativeClientPath.TryJoin(storageRoot, expected, out var path)) return null;
            expected = path;
        }
        return new(expected, possible);
    }
}
