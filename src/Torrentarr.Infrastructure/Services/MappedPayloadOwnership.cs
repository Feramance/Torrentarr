namespace Torrentarr.Infrastructure.Services;

// A file's inode can identify an existing hardlink, but after a stage move an
// aliased name is missing. Keep its parent directory identity plus file name too.
internal sealed class MappedPayloadOwnership
{
    private readonly HashSet<string> _paths;
    private readonly HashSet<string> _objects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Parent, string File, long Length, long Modified)> _captured = new(StringComparer.Ordinal);
    private bool _complete = true;
    private readonly Func<string, bool, string?> _read;
    private readonly CancellationToken _ct;
    private readonly System.Diagnostics.Stopwatch _budget = System.Diagnostics.Stopwatch.StartNew();
    private readonly TimeSpan _timeBudget;
    private readonly Dictionary<string, string?> _parents = new(StringComparer.Ordinal);

    internal MappedPayloadOwnership(IEnumerable<string> paths, CancellationToken ct,
        Func<string, bool, string?>? read = null, TimeSpan? timeBudget = null)
    {
        _ct = ct;
        _timeBudget = timeBudget ?? TimeSpan.FromSeconds(30);
        _read = read ?? RecycleFileIdentity.ReadIndependentPath;
        var originals = paths.Distinct(StringComparer.Ordinal).ToArray();
        _paths = originals.Select(Key).ToHashSet(SafeDeletionService.OrphanOwnershipComparer);
        foreach (var path in originals)
        {
            // A filesystem may provide reliable identity for this path without proving independence across mounts.
            try
            {
                if (ReadSource(path) is { } source) _captured[Path.GetFullPath(path)] = source;
            }
            catch (Exception ex) when (IsUnknown(ex)) { }
            if (!_complete) continue;
            try
            {
                var (obj, entry) = Inspect(path);
                if (obj != null) _objects.Add(obj);
                if (entry != null) _entries.Add(entry);
            }
            catch (Exception ex) when (IsUnknown(ex)) { _complete = false; }
        }
        AllSourcesCaptured = originals.All(path => _captured.ContainsKey(Path.GetFullPath(path)));
        _parents.Clear();
    }

    internal bool AllSourcesCaptured { get; }

    // True is positive shared ownership; false is verified independence; null is unknown.
    internal bool? HasOtherOwner(IEnumerable<string> paths)
    {
        var others = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (others.Length == 0) return false;
        if (others.Any(path => _paths.Contains(Key(path)))) return true;
        if (!_complete) return null;
        _parents.Clear();
        _budget.Restart();
        try
        {
            foreach (var path in others)
            {
                var (obj, entry) = Inspect(path);
                if (obj != null && _objects.Contains(obj) || entry != null && _entries.Contains(entry))
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (IsUnknown(ex)) { return null; }
    }

    internal bool SourceIsUnchanged(string path)
    {
        if (!_captured.TryGetValue(Path.GetFullPath(path), out var original)) return false;
        try
        {
            _budget.Restart();
            return ReadSource(path) is { } current && original == current;
        }
        catch (Exception ex) when (IsUnknown(ex)) { return false; }
    }

    private (string Parent, string File, long Length, long Modified)? ReadSource(string path)
    {
        CheckBudget();
        var file = new FileInfo(path);
        if (!file.Exists || (file.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        var parent = RecycleFileIdentity.ReadBackupIdentity(Path.GetDirectoryName(file.FullName)!, directory: true);
        var identity = RecycleFileIdentity.ReadBackupIdentity(file.FullName, directory: false);
        return parent is { Length: > 0 } && identity is { Length: > 0 }
            ? (parent, identity, file.Length, file.LastWriteTimeUtc.Ticks) : null;
    }

    internal (string? Object, string? Entry)? InspectReservation(string path)
    {
        try { return Inspect(path, reserveFuture: true); }
        catch (Exception ex) when (IsUnknown(ex)) { return null; }
    }

    internal sealed class ReservationScope(IEnumerable<string> paths, CancellationToken ct, TimeSpan budget, Func<string, bool, string?>? read = null, bool allowSmb = false)
    {
        private readonly MappedPayloadOwnership _local = new([], ct, read, budget);
        private readonly FreeSpaceService.LinuxStorageMount? _smb = allowSmb && read == null ? SingleSmbShare(paths) : null;
        internal (string? Object, string? Entry)? Inspect(string path)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return _smb != null ? RootHardlinkInspector.ReadSmbReservation(path, _smb.MountPoint) : _local.InspectReservation(path);
            }
            catch (Exception ex) when (IsUnknown(ex)) { return null; }
        }
        internal bool IsCurrent() => _smb == null || SingleSmbShare(paths) == _smb;

        private static FreeSpaceService.LinuxStorageMount? SingleSmbShare(IEnumerable<string> paths)
        {
            if (!OperatingSystem.IsLinux()) return null;
            try
            {
                var all = paths.ToArray();
                if (all.Length == 0) return null;
                var mounts = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
                var first = SmbStorageProof.FindMount(all[0], mounts);
                if (first is not { IsSmb: true }) return null;
                var share = SmbStorageProof.RequireSingleShare(all[0], mounts);
                return all.All(path => SmbStorageProof.FindMount(path, mounts) == share) ? share : null;
            }
            catch (Exception ex) when (IsUnknown(ex)) { return null; }
        }
    }

    internal static bool? ReservationsOverlap(IEnumerable<string> first, IEnumerable<string> second, CancellationToken ct,
        Func<string, bool, string?>? read = null, TimeSpan? timeBudget = null, bool allowSmb = false)
    {
        var left = first.Distinct(SafeDeletionService.OrphanOwnershipComparer).ToArray();
        var right = second.Distinct(SafeDeletionService.OrphanOwnershipComparer).ToArray();
        if (left.Length == 0 || right.Length == 0) return false;
        var names = left.Select(Key).ToHashSet(SafeDeletionService.OrphanOwnershipComparer);
        if (right.Any(path => names.Contains(Key(path)))) return true;
        var budget = timeBudget ?? TimeSpan.FromSeconds(30);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var probe = new ReservationScope(left.Concat(right), ct, budget, read, allowSmb);
        var objects = new HashSet<string>(StringComparer.Ordinal);
        var entries = new HashSet<string>(SafeDeletionService.OrphanOwnershipComparer);
        var complete = true;
        foreach (var path in left)
        {
            if (clock.Elapsed > budget) return null;
            if (probe.Inspect(path) is not { } identity) { complete = false; continue; }
            if (identity.Object != null) objects.Add(identity.Object);
            if (identity.Entry != null) entries.Add(identity.Entry);
        }
        var orderedEntries = entries.OrderBy(entry => entry, SafeDeletionService.OrphanOwnershipComparer).ToArray();
        bool EntryOverlap(string entry)
        {
            if (entries.Contains(entry)) return true;
            // Future entries share the verified existing parent identity plus a relative suffix.
            // A missing file/directory reservation and its missing descendants are incompatible,
            // including case-folded SMB spellings. Avoid a full pairwise comparison.
            for (var split = entry.IndexOf('/'); split >= 0; split = entry.IndexOf('/', split + 1))
                if (entries.Contains(entry[..split])) return true;
            var prefix = entry + "/";
            var index = Array.BinarySearch(orderedEntries, prefix, SafeDeletionService.OrphanOwnershipComparer);
            if (index < 0) index = ~index;
            return index < orderedEntries.Length && orderedEntries[index].StartsWith(prefix,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        foreach (var path in right)
        {
            if (clock.Elapsed > budget) return null;
            if (probe.Inspect(path) is not { } identity) { complete = false; continue; }
            if (identity.Object != null && objects.Contains(identity.Object)
                || identity.Entry != null && EntryOverlap(identity.Entry)) return true;
        }
        return complete && probe.IsCurrent() ? false : null;
    }

    private (string? Object, string? Entry) Inspect(string path, bool reserveFuture = false)
    {
        CheckBudget();
        var parent = Path.GetDirectoryName(path) ?? throw new IOException("Mapped file has no parent.");
        if (!_parents.TryGetValue(parent, out var identity))
        {
            identity = DirectoryIdentity(parent, reserveFuture);
            _parents[parent] = identity;
        }

        string? obj = null;
        try
        {
            if (NativeFileStoragePaths.TryReadAttributes(path, out var attributes))
            {
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Mapped file is no longer a regular file.");
                obj = ObjectIdentity(_read(path, false));
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        return (obj, identity == null ? null : identity + "/" + (reserveFuture
            ? SafeDeletionService.OrphanOwnershipKey(Path.GetFileName(path)) : Path.GetFileName(path).Normalize()));
    }

    private string? DirectoryIdentity(string path, bool reserveFuture)
    {
        // A missing ancestor cannot name an existing entry, but its nearest
        // existing parent must still be on a filesystem with dependable IDs.
        var missing = false;
        var suffix = reserveFuture ? new Stack<string>() : null;
        for (; ; )
        {
            CheckBudget();
            try
            {
                if (NativeFileStoragePaths.TryReadAttributes(path, out var attributes))
                {
                    if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Mapped parent is no longer a directory.");
                    var identity = ObjectIdentity(_read(path, true));
                    return suffix is { Count: > 0 } ? identity + "/" + string.Join("/", suffix) : missing ? null : identity;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            suffix?.Push(SafeDeletionService.OrphanOwnershipKey(Path.GetFileName(path)));
            path = Path.GetDirectoryName(path) ?? throw new IOException("Mapped directory identity is unavailable.");
            missing = true;
        }
    }

    private void CheckBudget()
    {
        _ct.ThrowIfCancellationRequested();
        if (_budget.Elapsed > _timeBudget) throw new IOException("Mapped ownership inspection reached its budget.");
    }

    private static string Key(string path) => SafeDeletionService.OrphanOwnershipKey(Path.GetFullPath(path));

    private static string ObjectIdentity(string? identity) => identity is { Length: > 0 }
        ? identity[(identity.LastIndexOf('/') + 1)..]
        : throw new IOException("Mapped local filesystem identity is unavailable.");

    private static bool IsUnknown(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
