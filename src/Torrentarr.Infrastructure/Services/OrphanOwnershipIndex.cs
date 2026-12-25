using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

// A path spelling is not ownership evidence: a bind mount can expose the same
// directory entry under a completely different local path.
internal sealed class OrphanOwnershipIndex
{
    private readonly HashSet<string> _paths = new(SafeDeletionService.OrphanOwnershipComparer);
    private readonly HashSet<string> _objects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedDirectories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedPaths = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _directories = new(StringComparer.Ordinal);
    private FreeSpaceService.LinuxStorageMount[]? _mounts;
    private readonly HashSet<(string Device, string Root)> _reservedMountRoots = [];
    private readonly CancellationToken _ct;
    private readonly System.Diagnostics.Stopwatch _budget = System.Diagnostics.Stopwatch.StartNew();
    private readonly bool _complete;

    internal OrphanOwnershipIndex(TorrentInventory inventory, CancellationToken ct, IEnumerable<string>? reservedPaths = null)
    {
        _ct = ct;
        if (!inventory.IsComplete) { _budget.Stop(); return; }
        try
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in reservedPaths ?? [])
                _reservedPaths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            foreach (var path in inventory.LocalPathReferences.Keys.Concat(_reservedPaths))
            {
                ct.ThrowIfCancellationRequested();
                for (string? owner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); !string.IsNullOrEmpty(owner) && visited.Add(owner);
                     owner = Path.GetDirectoryName(owner))
                {
                    CheckBudget();
                    _paths.Add(SafeDeletionService.OrphanOwnershipKey(owner));
                    if (Path.GetDirectoryName(owner) == null) break;
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(owner); }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("An ownership path is redirected.");
                    var directory = attributes.HasFlag(FileAttributes.Directory);
                    var identity = ReadObject(owner, directory);
                    _objects.Add(identity);
                    if (directory && _reservedPaths.Contains(owner)) AddReservedDirectory(owner, identity);
                }
            }
            _complete = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        finally { _budget.Stop(); }
    }

    private void AddReservedDirectory(string path, string identity)
    {
        _reservedDirectories.Add(identity);
        if (!OperatingSystem.IsLinux()) return;
        // A separately mounted child of a reserved directory may not expose
        // the reserved root's inode in any of its visible ancestors.
        _mounts ??= FreeSpaceService.ReadLinuxStorageMounts().OrderByDescending(mount => mount.MountPoint.Length).ToArray();
        _reservedMountRoots.Add(MountCoordinate(path));
        foreach (var mount in _mounts)
            if (ContainsLinuxPath(path, mount.MountPoint))
                _reservedMountRoots.Add((mount.Device, mount.Root));
    }

    private static bool ContainsLinuxPath(string root, string path) =>
        path == root || path.StartsWith(root == "/" ? root : root.TrimEnd('/') + "/", StringComparison.Ordinal);

    private (string Device, string Root) MountCoordinate(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        FreeSpaceService.LinuxStorageMount? match = null;
        foreach (var mount in _mounts!)
        {
            if (match != null && mount.MountPoint.Length < match.MountPoint.Length) break;
            if (!ContainsLinuxPath(mount.MountPoint, path)) continue;
            if (match == null) match = mount;
            else if (mount.Device != match.Device || mount.Root != match.Root)
                throw new IOException("Visible mount coordinates are ambiguous.");
        }
        if (match == null) throw new IOException("Visible mount coordinates are unavailable.");
        var relative = path[match.MountPoint.Length..].TrimStart('/');
        return (match.Device, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(match.Root, relative))));
    }

    private void CheckBudget()
    {
        _ct.ThrowIfCancellationRequested();
        if (_budget.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("Physical ownership inspection reached its budget.");
    }

    private string ReadObject(string path, bool directory)
    {
        CheckBudget();
        if (directory && _directories.TryGetValue(path, out var previous)) return previous;
        var identity = RecycleFileIdentity.ReadIndependentPath(path, directory)
            ?? throw new IOException("Physical ownership cannot be determined on this filesystem.");
        var objectId = identity[(identity.LastIndexOf('/') + 1)..];
        if (directory) _directories[path] = objectId;
        return objectId;
    }

    internal bool IsComplete => _complete;

    internal bool? CanRemove(string path, bool directory, bool allowMissing = false)
    {
        if (SafeDeletionService.OrphanPathIsReserved(_reservedPaths, path, directory)) return false;
        if (!_complete) return null;
        if (_paths.Contains(SafeDeletionService.OrphanOwnershipKey(Path.GetFullPath(path)))) return false;
        _budget.Start();
        try
        {
            var missing = false;
            if (allowMissing)
            {
                try { _ = File.GetAttributes(path); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { missing = true; }
            }
            if (!missing && _objects.Contains(ReadObject(path, directory))) return false;
            if (_reservedMountRoots.Count > 0)
            {
                var candidate = MountCoordinate(path);
                if (_reservedMountRoots.Any(root => root.Device == candidate.Device && ContainsLinuxPath(root.Root, candidate.Root))) return false;
            }
            // Native deletion can name a presently absent file (including partial/parts names).
            // Its closest existing parent must still prove a safe filesystem, and reserved aliases
            // in the parent chain remain protected even when the candidate itself does not exist.
            if (_reservedDirectories.Count > 0 || missing)
                for (var parent = Path.GetDirectoryName(path); parent != null && Path.GetDirectoryName(parent) != null;
                     parent = Path.GetDirectoryName(parent))
                {
                    if (allowMissing)
                    {
                        try { _ = File.GetAttributes(parent); }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    }
                    if (_reservedDirectories.Contains(ReadObject(parent, directory: true))) return false;
                    missing = false;
                    if (_reservedDirectories.Count == 0) break;
                }
            return missing ? null : true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
        finally { _budget.Stop(); }
    }
}
