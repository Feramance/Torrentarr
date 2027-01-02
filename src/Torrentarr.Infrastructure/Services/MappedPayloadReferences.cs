namespace Torrentarr.Infrastructure.Services;

// A file's inode can identify an existing hardlink, but after a stage move an
// aliased name is missing. Keep its parent directory identity plus file name too.
internal sealed class MappedPayloadReferences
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

    internal MappedPayloadReferences(IEnumerable<string> paths, CancellationToken ct,
        Func<string, bool, string?>? read = null, TimeSpan? timeBudget = null)
    {
        _ct = ct;
        _timeBudget = timeBudget ?? TimeSpan.FromSeconds(30);
        _read = read ?? RecycleFileIdentity.ReadIndependentPath;
        var originals = paths.Distinct(StringComparer.Ordinal).ToArray();
        _paths = originals.Select(Key).ToHashSet(SafeDeletionService.OrphanReferenceComparer);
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
    internal bool? HasOtherFileReference(IEnumerable<string> paths)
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

    internal sealed class ReservationScope(IEnumerable<string> paths, CancellationToken ct, TimeSpan budget, Func<string, bool, string?>? read = null,
        bool allowSmb = false, Func<IEnumerable<string>, FreeSpaceService.LinuxStorageMount?>? smbResolver = null, Func<string, string?>? directoryVersion = null)
    {
        private readonly MappedPayloadReferences _local = new([], ct, read, budget);
        private readonly FreeSpaceService.LinuxStorageMount? _smb = allowSmb && read == null ? (smbResolver ?? SingleSmbShare)(paths) : null;
        internal (string? Object, string? Entry)? Inspect(string path)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return _smb != null ? RootHardlinkInspector.ReadSmbReservation(path, _smb.MountPoint) : _local.InspectReservation(path);
            }
            catch (Exception ex) when (IsUnknown(ex)) { return null; }
        }
        internal bool IsCurrent() => _smb == null || (smbResolver ?? SingleSmbShare)(paths) == _smb;
        internal bool HasVerifiedSmbShare => _smb != null;
        internal FreeSpaceService.LinuxStorageMount? SmbMount => _smb;
        internal string? DirectoryVersion(string path) => _smb != null ? null : (directoryVersion ?? RecycleFileIdentity.ReadDirectoryChangeVersion)(path);
        internal void RefreshParentObservations() => _local._parents.Clear();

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

    // SMB reservation throughput varies with concurrent workers; budget for 100 names/s,
    // plus setup time, without removing the ten-minute bound or accepting partial evidence.
    internal static TimeSpan NativeSmbInspectionBudget(int targets, int references)
        => TimeSpan.FromSeconds(Math.Clamp(60 + Math.Ceiling((targets + (double)references) / 100), 180, 600));

    internal static bool? ReservationsOverlap(IEnumerable<string> first, IEnumerable<string> second, CancellationToken ct,
        Func<string, bool, string?>? read = null, TimeSpan? timeBudget = null, bool allowSmb = false, Action<string>? reportUnknown = null,
        bool parallelSmb = false)
    {
        var left = first.Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
        var right = second.Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
        if (left.Length == 0 || right.Length == 0) return false;
        var names = left.Select(Key).ToHashSet(SafeDeletionService.OrphanReferenceComparer);
        if (right.Any(path => names.Contains(Key(path)))) return true;
        var budget = timeBudget ?? TimeSpan.FromSeconds(30);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var probe = new ReservationScope(left.Concat(right), ct, budget, read, allowSmb);
        var objects = new HashSet<string>(StringComparer.Ordinal);
        var entries = new HashSet<string>(SafeDeletionService.OrphanReferenceComparer);
        var inspected = 0;
        var unknown = 0;
        bool? Unverified(string reason)
        {
            reportUnknown?.Invoke($"{reason} ({inspected} of {left.Length + right.Length} reservations inspected, {unknown} unverified).");
            return null;
        }
        foreach (var path in left)
        {
            if (clock.Elapsed > budget) return Unverified("Physical file-reference inspection reached its time budget");
            inspected++;
            if (probe.Inspect(path) is not { } identity) { unknown++; continue; }
            if (identity.Object != null) objects.Add(identity.Object);
            if (identity.Entry != null) entries.Add(identity.Entry);
        }
        var orderedEntries = entries.OrderBy(entry => entry, SafeDeletionService.OrphanReferenceComparer).ToArray();
        bool EntryOverlap(string entry)
        {
            if (entries.Contains(entry)) return true;
            // Future entries share the verified existing parent identity plus a relative suffix.
            // A missing file/directory reservation and its missing descendants are incompatible,
            // including case-folded SMB spellings. Avoid a full pairwise comparison.
            for (var split = entry.IndexOf('/'); split >= 0; split = entry.IndexOf('/', split + 1))
                if (entries.Contains(entry[..split])) return true;
            var prefix = entry + "/";
            var index = Array.BinarySearch(orderedEntries, prefix, SafeDeletionService.OrphanReferenceComparer);
            if (index < 0) index = ~index;
            return index < orderedEntries.Length && orderedEntries[index].StartsWith(prefix,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        bool InspectOther(string path)
        {
            Interlocked.Increment(ref inspected);
            if (probe.Inspect(path) is not { } identity) { Interlocked.Increment(ref unknown); return false; }
            return identity.Object != null && objects.Contains(identity.Object)
                || identity.Entry != null && EntryOverlap(identity.Entry);
        }
        if (parallelSmb && probe.HasVerifiedSmbShare && right.Length >= 64)
        {
            // Every SMB probe independently validates its exact path; only the
            // immutable target identities are shared. Bound native I/O concurrency
            // and stop at the same deadline, never treat a partial scan as clear.
            var overlap = 0;
            var timedOut = 0;
            Parallel.ForEach(right, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 }, (path, loop) =>
            {
                if (clock.Elapsed > budget) { Interlocked.Exchange(ref timedOut, 1); loop.Stop(); return; }
                if (InspectOther(path)) { Interlocked.Exchange(ref overlap, 1); loop.Stop(); }
            });
            if (overlap != 0) return true;
            if (timedOut != 0 || inspected != left.Length + right.Length || clock.Elapsed > budget)
                return Unverified("Physical file-reference inspection reached its time budget");
        }
        else
        {
            foreach (var path in right)
            {
                if (clock.Elapsed > budget) return Unverified("Physical file-reference inspection reached its time budget");
                if (InspectOther(path)) return true;
            }
        }
        if (unknown == 0) return probe.IsCurrent() ? false : Unverified("Verified storage scope changed");
        try
        {
            bool DirectoryPath(string path) => NativeFileStoragePaths.TryReadAttributes(path, out var attributes)
                && attributes.HasFlag(FileAttributes.Directory);
            if (read == null && (left.Any(DirectoryPath) || right.Any(DirectoryPath)))
            {
                // The orphan index already checks real directory identities, ancestor aliases,
                // mount coordinates and missing descendants. Check both directions; a file-only
                // reservation probe must not treat a directory as an unknown regular file.
                bool? Check(string[] candidates, string[] reserved)
                {
                    var index = new OrphanReferenceIndex(new Torrentarr.Core.Models.TorrentInventory(), ct, reserved,
                        allowSmb: probe.HasVerifiedSmbShare);
                    var verified = true;
                    foreach (var path in candidates)
                    {
                        if (clock.Elapsed > budget) return null;
                        var allowed = index.CanRemove(path, DirectoryPath(path), allowMissing: true);
                        if (allowed == false) return true;
                        verified &= allowed == true;
                    }
                    return verified ? false : null;
                }
                var forward = Check(left, right);
                if (forward == true) return true;
                var reverse = Check(right, left);
                if (reverse == true) return true;
                // A directory reservation also owns the bytes reachable through hardlinks
                // to its descendants, not just paths under its visible spelling.
                var payload = DirectoryPayloadOverlap(left, right, ct, budget - clock.Elapsed, probe, DirectoryPayloadEntryLimit, out _, out _, out _);
                return payload == true ? true : forward == false && reverse == false && payload == false && probe.IsCurrent() ? false : Unverified("Directory or file-reference inspection could not establish independence");
            }
        }
        catch (Exception ex) when (IsUnknown(ex)) { return Unverified("Physical file-reference inspection could not complete"); }
        return Unverified("Physical file-reference identity could not be verified");
    }

    internal const int DirectoryPayloadEntryLimit = 10000;

    internal sealed record DirectoryPayloadManifest(string Root, HashSet<string> Objects, ReservationScope Scope,
        (string Identity, string Mount, DateTime Modified, string? Version) RootStamp, int EntryCount = 0, Func<bool>? DescendantsCurrent = null)
    {
        internal bool IsCurrent()
        {
            try { return Scope.IsCurrent() && DirectoryStamp(Root, Scope) == RootStamp && DescendantsCurrent?.Invoke() == true && Scope.IsCurrent(); }
            catch (Exception ex) when (IsUnknown(ex)) { return false; }
        }

        internal bool? OverlapsFile(string path, bool revalidate = true)
        {
            if (!Scope.IsCurrent() || revalidate && !IsCurrent()) return null;
            Scope.RefreshParentObservations();
            if (Scope.Inspect(path) is not { Object: { } identity }) return null;
            var overlaps = Objects.Contains(identity);
            return Scope.IsCurrent() && (!revalidate || IsCurrent()) ? overlaps : null;
        }

        internal bool? OverlapsDirectory(DirectoryPayloadManifest candidate, bool revalidate = true)
        {
            if (Scope.SmbMount != candidate.Scope.SmbMount || !Scope.IsCurrent() || !candidate.Scope.IsCurrent()
                || revalidate && (!IsCurrent() || !candidate.IsCurrent())) return null;
            var overlaps = Objects.Overlaps(candidate.Objects);
            return Scope.IsCurrent() && candidate.Scope.IsCurrent() && (!revalidate || IsCurrent() && candidate.IsCurrent()) ? overlaps : null;
        }
    }

    private static (string Identity, string Mount, DateTime Modified, string? Version) DirectoryStamp(string path, ReservationScope scope)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException("A reserved directory changed or was redirected.");
        var identity = scope.SmbMount is { } mount
            ? RecycleFileIdentity.ReadSmbOrphan(path, directory: true, candidate: false, expectedMount: mount)
            : RecycleFileIdentity.ReadIndependentPath(path, directory: true);
        return (identity ?? throw new IOException("Directory reservation identity is unavailable."),
            FreeSpaceService.StorageIdentity(path, distinguishMounts: true), Directory.GetLastWriteTimeUtc(path),
            scope.DirectoryVersion(path));
    }

    internal static DirectoryPayloadManifest? ReadDirectoryPayload(string directory, CancellationToken ct, TimeSpan budget, bool allowSmb,
        int entryLimit = DirectoryPayloadEntryLimit, Action<int>? charge = null, Func<string, string?>? directoryVersion = null)
    {
        if (budget <= TimeSpan.Zero || entryLimit <= 0) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var entryCount = 0;
        try
        {
            var scope = new ReservationScope([directory], ct, budget, allowSmb: allowSmb, directoryVersion: directoryVersion);
            var before = DirectoryStamp(directory, scope);
            if (!scope.IsCurrent() || DirectoryPayloadOverlap([directory], [], ct, budget - clock.Elapsed, scope, entryLimit, out var objects, out entryCount, out var descendantsCurrent) != false
                || objects == null || DirectoryStamp(directory, scope) != before || !scope.IsCurrent() || clock.Elapsed > budget) return null;
            scope.RefreshParentObservations();
            return new(directory, objects, scope, before, entryCount, descendantsCurrent);
        }
        catch (Exception ex) when (IsUnknown(ex)) { return null; }
        finally { charge?.Invoke(entryCount); }
    }

    private static bool? DirectoryPayloadOverlap(string[] left, string[] right, CancellationToken ct, TimeSpan budget, ReservationScope probe,
        int entryLimit, out HashSet<string>? verifiedLeftObjects, out int entryCount, out Func<bool>? descendantsCurrent)
    {
        verifiedLeftObjects = null;
        descendantsCurrent = null;
        entryCount = 0;
        if (budget <= TimeSpan.Zero || !probe.IsCurrent()) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        probe.RefreshParentObservations();
        var directories = new Dictionary<string, ((string Identity, string Mount, DateTime Modified, string? Version) Stamp, string[] Children)>(StringComparer.Ordinal);
        var files = new Dictionary<string, (string? Object, string? Entry)>(StringComparer.Ordinal);
        var discovered = new HashSet<string>(StringComparer.Ordinal);
        var mounts = OperatingSystem.IsLinux() ? FreeSpaceService.ReadLinuxStorageMounts().ToArray() : null;
        void Discover(string path)
        {
            if (discovered.Contains(path)) return;
            if (discovered.Count >= entryLimit)
                throw new IOException("Directory reservation inspection reached its entry budget.");
            discovered.Add(path);
        }
        void CheckBudget()
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > budget) throw new IOException("Directory reservation inspection reached its budget.");
        }
        string[] Children(string path, bool discovery = false)
        {
            var children = new List<string>();
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                CheckBudget();
                // Count every discovered child before retaining it in a name vector
                // or on the pending stack. Revalidation never charges it again.
                if (discovery) Discover(child);
                if (children.Count >= entryLimit) throw new IOException("Directory reservation inspection reached its entry budget.");
                children.Add(child);
            }
            return children.Order(StringComparer.Ordinal).ToArray();
        }
        HashSet<string> Objects(string[] paths)
        {
            var objects = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<(string Path, string? Mount, int Depth)>();
            void Push(string path, string? mount, int depth)
            {
                if (stack.Count >= entryLimit) throw new IOException("Directory reservation inspection reached its pending-entry budget.");
                stack.Push((path, mount, depth));
            }
            foreach (var root in paths) { CheckBudget(); Discover(root); Push(root, null, 0); }
            while (stack.TryPop(out var item))
            {
                CheckBudget();
                if (item.Depth > 64) throw new IOException("Directory reservation depth is unavailable.");
                var present = NativeFileStoragePaths.TryReadAttributes(item.Path, out var attributes);
                if (present && (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException("A reservation contains a redirected or unsupported path.");
                if (present && attributes.HasFlag(FileAttributes.Directory))
                {
                    var stamp = DirectoryStamp(item.Path, probe);
                    if (item.Mount != null && item.Mount != stamp.Mount) throw new IOException("A reserved subtree crosses a mount.");
                    var children = Children(item.Path, discovery: true);
                    if (DirectoryStamp(item.Path, probe) != stamp) throw new IOException("A reserved directory changed during inspection.");
                    directories[item.Path] = (stamp, children);
                    foreach (var child in children) Push(child, stamp.Mount, item.Depth + 1);
                }
                else
                {
                    if (probe.Inspect(item.Path) is not { Entry: not null } proof || present && proof.Object == null)
                        throw new IOException("A reserved file could not be verified.");
                    if (item.Mount != null && !present) throw new IOException("A reserved descendant disappeared during inspection.");
                    files[item.Path] = proof;
                    if (proof.Object != null) objects.Add(proof.Object);
                }
            }
            return objects;
        }
        try
        {
            var leftObjects = Objects(left);
            if (leftObjects.Overlaps(Objects(right))) return true;
            // Re-observe both names and identities, including the original directory roots,
            // before treating the absence of an aliased descendant as positive independence.
            foreach (var (path, saved) in directories)
            {
                CheckBudget();
                if (DirectoryStamp(path, probe) != saved.Stamp || !Children(path).SequenceEqual(saved.Children)
                    || DirectoryStamp(path, probe) != saved.Stamp) return null;
            }
            // Fresh parent lookups while retaining exactly the original native share scope.
            probe.RefreshParentObservations();
            foreach (var (path, saved) in files)
            {
                CheckBudget();
                if (probe.Inspect(path) != saved) return null;
            }
            foreach (var (path, saved) in directories)
            {
                CheckBudget();
                if (DirectoryStamp(path, probe) != saved.Stamp
                    || saved.Stamp.Version == null && (!Children(path).SequenceEqual(saved.Children)
                        || DirectoryStamp(path, probe) != saved.Stamp)) return null;
            }
            if (!probe.IsCurrent() || !MountTopologyCurrent(mounts) || clock.Elapsed > budget) return null;
            // Keep only the evidence needed to revalidate this manifest, not the
            // original discovery maps and per-file identities on versioned storage.
            var stamps = directories.Select(pair => (pair.Key, pair.Value.Stamp,
                Children: pair.Value.Stamp.Version == null ? pair.Value.Children : null)).ToArray();
            var fallbackFiles = stamps.Any(stamp => stamp.Children != null) ? files.ToArray() : [];
            descendantsCurrent = CreateDescendantValidator(stamps, fallbackFiles, mounts, probe, ct, clock, budget, entryLimit);
            verifiedLeftObjects = leftObjects;
            return false;
        }
        catch (Exception ex) when (IsUnknown(ex)) { return null; }
        finally { entryCount = discovered.Count; }
    }

    private static bool MountTopologyCurrent(FreeSpaceService.LinuxStorageMount[]? mounts)
        => mounts == null || mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts());

    private static Func<bool> CreateDescendantValidator(
        (string Path, (string Identity, string Mount, DateTime Modified, string? Version) Stamp, string[]? Names)[] stamps,
        KeyValuePair<string, (string? Object, string? Entry)>[] fallbackFiles, FreeSpaceService.LinuxStorageMount[]? mounts,
        ReservationScope probe, CancellationToken ct, System.Diagnostics.Stopwatch clock, TimeSpan budget, int entryLimit)
    {
        void CheckBudget()
        {
            ct.ThrowIfCancellationRequested();
            if (clock.Elapsed > budget) throw new IOException("Directory reservation inspection reached its budget.");
        }
        bool NamesCurrent(string path, string[] names)
        {
            var current = new List<string>();
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                CheckBudget();
                if (current.Count >= entryLimit) return false;
                current.Add(child);
            }
            return current.Order(StringComparer.Ordinal).SequenceEqual(names);
        }
        return () =>
        {
            CheckBudget();
            if (!MountTopologyCurrent(mounts)) return false;
            foreach (var (path, stamp, names) in stamps)
            {
                CheckBudget();
                if (DirectoryStamp(path, probe) != stamp || names != null && !NamesCurrent(path, names)) return false;
            }
            if (fallbackFiles.Length > 0)
            {
                probe.RefreshParentObservations();
                foreach (var (path, saved) in fallbackFiles)
                {
                    CheckBudget();
                    if (probe.Inspect(path) != saved) return false;
                }
            }
            // Re-observe names after the last file identity, even for empty
            // versionless folders whose timestamps cannot prove freshness.
            foreach (var (path, stamp, names) in stamps)
            {
                CheckBudget();
                if (DirectoryStamp(path, probe) != stamp
                    || names != null && (!NamesCurrent(path, names) || DirectoryStamp(path, probe) != stamp)) return false;
            }
            return MountTopologyCurrent(mounts) && clock.Elapsed <= budget;
        };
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
            ? SafeDeletionService.OrphanReferenceKey(Path.GetFileName(path)) : Path.GetFileName(path).Normalize()));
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
            suffix?.Push(SafeDeletionService.OrphanReferenceKey(Path.GetFileName(path)));
            path = Path.GetDirectoryName(path) ?? throw new IOException("Mapped directory identity is unavailable.");
            missing = true;
        }
    }

    private void CheckBudget()
    {
        _ct.ThrowIfCancellationRequested();
        if (_budget.Elapsed > _timeBudget) throw new IOException("Mapped file-reference inspection reached its budget.");
    }

    private static string Key(string path) => SafeDeletionService.OrphanReferenceKey(Path.GetFullPath(path));

    private static string ObjectIdentity(string? identity) => identity is { Length: > 0 }
        ? identity[(identity.LastIndexOf('/') + 1)..]
        : throw new IOException("Mapped local filesystem identity is unavailable.");

    private static bool IsUnknown(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
