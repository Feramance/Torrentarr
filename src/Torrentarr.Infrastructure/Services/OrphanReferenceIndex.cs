using Torrentarr.Core.Models;

namespace Torrentarr.Infrastructure.Services;

// A path spelling is not ownership evidence: a bind mount can expose the same
// directory entry under a completely different local path.
internal sealed class OrphanReferenceIndex
{
    private readonly HashSet<string> _paths = new(SafeDeletionService.OrphanReferenceComparer);
    private readonly HashSet<string> _objects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedDirectories = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reservedPaths = new(StringComparer.Ordinal);
    private readonly string[] _payloadReservations;
    private readonly ReservationSnapshot _payloadSnapshot;
    private (string Path, MappedPayloadReferences.DirectoryPayloadManifest? Manifest)[] _payloadDirectories = [];
    private readonly Dictionary<string, string> _directories = new(StringComparer.Ordinal);
    private FreeSpaceService.LinuxStorageMount[]? _mounts;
    private readonly HashSet<(string Device, string Root)> _reservedMountRoots = [];
    private readonly HashSet<(string Device, string Root)> _missingReservedMountPaths = [];
    private readonly CancellationToken _ct;
    private const string BudgetExceededMessage = "Physical file-reference inspection reached its budget.";
    private readonly System.Diagnostics.Stopwatch _budget = System.Diagnostics.Stopwatch.StartNew();
    internal TimeSpan InspectionBudget { get; private set; } = TimeSpan.FromSeconds(30);
    private readonly bool _complete;
    private readonly bool _allowSmb;
    private bool _smbOwner;
    private bool _localOwner;
    internal string? Blocker { get; private set; }
    internal bool BudgetDeferred { get; private set; }

    // Recycle preview constructs different owner-exclusion sets from one observation.
    // Share only reservation observations in that inspection, never across final dispatch checks.
    internal sealed class ReservationSnapshot(int payloadEntryLimit = MappedPayloadReferences.DirectoryPayloadEntryLimit, bool previewBatch = false)
    {
        internal Dictionary<string, (bool Directory, string? Identity)> Paths { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, MappedPayloadReferences.DirectoryPayloadManifest?> Payloads { get; } = new(StringComparer.Ordinal);
        internal System.Diagnostics.Stopwatch PayloadClock { get; } = new();
        internal int PayloadEntryCount { get; set; }
        internal HashSet<string> DeferredPayloads { get; } = new(StringComparer.Ordinal);
        internal int PayloadEntryLimit { get; } = Math.Clamp(payloadEntryLimit, 0, MappedPayloadReferences.DirectoryPayloadEntryLimit);
        internal FreeSpaceService.LinuxStorageMount[]? Mounts { get; set; }
        internal bool PreviewBatch { get; } = previewBatch;
        internal List<Func<CancellationToken, bool>> RetirementFences { get; } = [];
        private readonly HashSet<MappedPayloadReferences.DirectoryPayloadManifest> _checked = new(ReferenceEqualityComparer.Instance);

        internal bool PreparePreviewManifest(MappedPayloadReferences.DirectoryPayloadManifest manifest)
        {
            if (_checked.Contains(manifest)) return true;
            if (!manifest.IsCurrent()) return false;
            _checked.Add(manifest);
            return true;
        }

        // Every cached comparison is a preview only; if anything changed, the
        // caller discards the preview's actions and target verification together.
        internal bool CompletePreviewBatch(CancellationToken ct)
        {
            foreach (var manifest in _checked)
            {
                ct.ThrowIfCancellationRequested();
                if (!manifest.IsCurrent()) return false;
            }
            return true;
        }
    }

    internal OrphanReferenceIndex(TorrentInventory inventory, CancellationToken ct, IEnumerable<string>? reservedPaths = null,
        bool allowSmb = false, ReservationSnapshot? snapshot = null, IEnumerable<string>? payloadReservations = null)
    {
        _ct = ct;
        _payloadSnapshot = snapshot ?? new ReservationSnapshot();
        _payloadReservations = payloadReservations?.Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray() ?? [];
        _allowSmb = allowSmb && OperatingSystem.IsLinux();
        if (!inventory.IsComplete) { _budget.Stop(); return; }
        try
        {
            // Linux ownership keys and visited paths have the same ordinal spelling.
            var visited = OperatingSystem.IsLinux() ? _paths : new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in reservedPaths ?? [])
                _reservedPaths.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)));
            if (_allowSmb)
            {
                _mounts = snapshot?.Mounts ?? FreeSpaceService.ReadLinuxStorageMounts().OrderByDescending(mount => mount.MountPoint.Length).ToArray();
                if (snapshot != null) snapshot.Mounts = _mounts;
                foreach (var path in inventory.LocalPathReferences.Keys)
                {
                    CheckBudget();
                    if (SmbMount(path) != null) _smbOwner = true;
                    else _localOwner = true;
                }
                if (_smbOwner) InspectionBudget = SmbInspectionBudget(inventory.LocalPathReferences.Count);
            }
            foreach (var path in inventory.LocalPathReferences.Keys.Concat(_reservedPaths))
            {
                ct.ThrowIfCancellationRequested();
                for (string? owner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); !string.IsNullOrEmpty(owner) && visited.Add(owner);
                     owner = Path.GetDirectoryName(owner))
                {
                    CheckBudget();
                    if (!ReferenceEquals(visited, _paths)) _paths.Add(SafeDeletionService.OrphanReferenceKey(owner));
                    if (Path.GetDirectoryName(owner) == null) break;
                    bool directory;
                    string? identity;
                    if (snapshot?.Paths.TryGetValue(owner, out var observed) == true)
                    {
                        (directory, identity) = observed;
                        if (identity == null)
                        {
                            AddMissingReservation(owner);
                            continue;
                        }
                        if (directory) _directories[owner] = identity;
                    }
                    else
                    {
                        if (!NativeFileStoragePaths.TryReadAttributes(owner, out var attributes))
                        {
                            snapshot?.Paths.TryAdd(owner, (false, null));
                            AddMissingReservation(owner);
                            continue;
                        }
                        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("A referenced path is redirected.");
                        directory = attributes.HasFlag(FileAttributes.Directory);
                        // CIFS may return a cached positive dentry after a native rename/removal.
                        // Only an exact server-side ENOENT on an unchanged verified parent can
                        // downgrade that positive hint to an absent, still-reserved name.
                        if (!TryReadSmbReference((Index: this, Path: owner, Directory: directory),
                            static item => item.Index.ReadObject(item.Path, item.Directory),
                            static item => item.Index.SmbMount(item.Path) != null && item.Index.MountsCurrent()
                                && RootHardlinkInspector.ReadSmbAliasIdentity(item.Path).ConfirmedAbsent && item.Index.MountsCurrent(), out identity))
                        {
                            snapshot?.Paths.TryAdd(owner, (false, null));
                            AddMissingReservation(owner);
                            continue;
                        }
                        snapshot?.Paths.TryAdd(owner, (directory, identity));
                    }
                    _objects.Add(identity);
                    if (directory && _reservedPaths.Contains(owner)) AddReservedDirectory(owner, identity);
                }
            }
            _payloadDirectories = _payloadReservations.Where(path =>
                NativeFileStoragePaths.TryReadAttributes(path, out var attributes)
                && attributes.HasFlag(FileAttributes.Directory))
                .Select(path => (path, PayloadManifest(path))).ToArray();
            CheckBudget();
            _complete = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Blocker = InspectionBlocker(ex, InspectionBudget) ?? "Physical file references could not be established on every mapped filesystem.";
        }
        finally { _budget.Stop(); }
    }

    internal static bool TryReadSmbReference<T>(T state, Func<T, string> read, Func<T, bool> verifyExactAbsence,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? identity)
    {
        try { identity = read(state); return true; }
        catch (IOException)
        {
            if (!verifyExactAbsence(state)) throw;
            identity = null;
            return false;
        }
    }

    private MappedPayloadReferences.DirectoryPayloadManifest? PayloadManifest(string path)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!_payloadSnapshot.Payloads.TryGetValue(key, out var manifest))
        {
            _payloadSnapshot.PayloadClock.Start();
            var remaining = InspectionBudget - TimeSpan.FromTicks(Math.Max(_budget.Elapsed.Ticks, _payloadSnapshot.PayloadClock.Elapsed.Ticks));
            var entries = _payloadSnapshot.PayloadEntryLimit - _payloadSnapshot.PayloadEntryCount;
            manifest = MappedPayloadReferences.ReadDirectoryPayload(key, _ct, remaining, _allowSmb,
                entries, count => _payloadSnapshot.PayloadEntryCount += count);
            if (manifest == null && (entries <= 0 || remaining <= TimeSpan.Zero
                || _payloadSnapshot.PayloadEntryCount >= _payloadSnapshot.PayloadEntryLimit || _budget.Elapsed >= InspectionBudget
                || _payloadSnapshot.PayloadClock.Elapsed >= InspectionBudget))
                _payloadSnapshot.DeferredPayloads.Add(key);
            _payloadSnapshot.Payloads.Add(key, manifest);
        }
        return manifest;
    }

    // Only positive distinct Linux local-device evidence can isolate an unknown
    // payload tree. Any nested mount could expose an alias of the candidate.
    private static bool DistinctLocalPayloadDevice(string path, bool directory, string reserved)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            reserved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reserved));
            bool TryIdentify(FreeSpaceService.LinuxStorageMount[] mounts, out FreeSpaceService.LinuxStorageMount? candidate,
                out FreeSpaceService.LinuxStorageMount? owner)
            {
                candidate = SmbStorageProof.FindMount(path, mounts);
                owner = SmbStorageProof.FindMount(reserved, mounts);
                if (candidate == null || owner == null || candidate.IsSmb || owner.IsSmb || candidate.Device == owner.Device) return false;
                var candidateMount = candidate;
                var ownerMount = owner;
                if (mounts.Count(mount => mount.MountPoint == candidateMount.MountPoint) != 1
                    || mounts.Count(mount => mount.MountPoint == ownerMount.MountPoint) != 1) return false;
                return !mounts.Any(mount =>
                    mount.MountPoint != reserved && SmbStorageProof.Contains(reserved, mount.MountPoint)
                    || directory && mount.MountPoint != path && SmbStorageProof.Contains(path, mount.MountPoint));
            }
            var before = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
            if (!TryIdentify(before, out var candidate, out var owner)) return false;
            static bool Matches(string? identity, string device)
                => identity != null && identity[(identity.LastIndexOf('/') + 1)..].StartsWith(device + ":", StringComparison.Ordinal);
            if (!Matches(RecycleFileIdentity.ReadIndependentPath(path, directory), candidate!.Device)
                || !Matches(RecycleFileIdentity.ReadIndependentPath(reserved, directory: true), owner!.Device)) return false;
            var after = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
            return TryIdentify(after, out var latestCandidate, out var latestOwner) && candidate == latestCandidate && owner == latestOwner;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
    }

    private void AddMissingReservation(string path)
    {
        if (!OperatingSystem.IsLinux() || !_reservedPaths.Contains(path)) return;
        // Missing names have no inode. A bind alias can still name the same future entry.
        _mounts ??= FreeSpaceService.ReadLinuxStorageMounts().OrderByDescending(mount => mount.MountPoint.Length).ToArray();
        _missingReservedMountPaths.Add(MountCoordinate(path));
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
            if (SmbStorageProof.Contains(path, mount.MountPoint))
                _reservedMountRoots.Add((mount.Device, mount.Root));
    }

    private (string Device, string Root) MountCoordinate(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        FreeSpaceService.LinuxStorageMount? match = null;
        foreach (var mount in _mounts!)
        {
            if (match != null && mount.MountPoint.Length < match.MountPoint.Length) break;
            if (!SmbStorageProof.Contains(mount.MountPoint, path)) continue;
            if (match == null) match = mount;
            else if (mount.Device != match.Device || mount.Root != match.Root)
                throw new IOException("Visible mount coordinates are ambiguous.");
        }
        if (match == null) throw new IOException("Visible mount coordinates are unavailable.");
        var relative = path[match.MountPoint.Length..].TrimStart('/');
        return (match.Device, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(match.Root, relative))));
    }

    // Every native alias reference (including expected-missing paths) still needs a fresh lookup.
    // Give large SMB inventories proportional time without allowing an unbounded inspection.
    internal static TimeSpan SmbInspectionBudget(int references)
        => TimeSpan.FromSeconds(Math.Min(180, 30 + (references + 999L) / 1000));

    private void CheckBudget()
    {
        _ct.ThrowIfCancellationRequested();
        if (_budget.Elapsed > InspectionBudget) { BudgetDeferred = true; throw new IOException(BudgetExceededMessage); }
    }

    internal static string? InspectionBlocker(Exception ex, TimeSpan budget)
    {
        if (ex is not IOException) return null;
        if (ex.Message == BudgetExceededMessage)
            return $"Physical file-reference inspection reached its {budget.TotalSeconds:0}-second budget; complete file references were not verified.";
        return ex.Message.StartsWith("SMB", StringComparison.Ordinal) ? ex.Message : ex.Message switch
        {
            "A referenced path is redirected." => "A referenced path redirects to another location; file references remain unverified.",
            "Physical file references cannot be determined on this filesystem." => ex.Message,
            "A file or directory is missing, inaccessible, or a symbolic link." => ex.Message,
            "Filesystem did not provide complete stable identity." => ex.Message,
            "Orphan path is no longer the expected file or directory type." => ex.Message,
            "Filesystem identity is unsupported; use a local ext4, XFS, Btrfs, tmpfs, ramfs, or OverlayFS mount." => ex.Message,
            _ => null
        };
    }

    private FreeSpaceService.LinuxStorageMount? SmbMount(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!_allowSmb || _mounts == null || !_mounts.Any(mount => mount.IsSmb && SmbStorageProof.Contains(mount.MountPoint, path))) return null;
        return SmbStorageProof.RequireSingleShare(path, _mounts);
    }

    private string ReadObject(string path, bool directory, bool refresh = false)
    {
        CheckBudget();
        if (!refresh && directory && _directories.TryGetValue(path, out var previous)) return previous;
        var identity = (SmbMount(path) is { } mount ? RecycleFileIdentity.ReadSmbOrphan(path, directory, candidate: false, mount)
            : RecycleFileIdentity.ReadIndependentPath(path, directory))
            ?? throw new IOException("Physical file references cannot be determined on this filesystem.");
        var objectId = identity[(identity.LastIndexOf('/') + 1)..];
        if (directory) _directories[path] = objectId;
        return objectId;
    }

    internal void VerifyScanRoot(string root)
    {
        if (SmbMount(root) != null && _localOwner)
            throw new IOException("SMB orphan cleanup cannot establish independence from torrent files on another filesystem.");
    }

    internal bool IsComplete => _complete;
    internal bool InspectionBudgetReached => _budget.Elapsed > InspectionBudget;

    private bool MountsCurrent()
    {
        try { return _mounts == null || _mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts().OrderByDescending(mount => mount.MountPoint.Length)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Only use with a dedicated snapshot: all reserved paths and their ancestor
    // identities (including previously absent names) must remain as inspected.
    internal bool RevalidateRetirementFences(CancellationToken finalToken = default)
    {
        _budget.Start();
        try
        {
            foreach (var fence in _payloadSnapshot.RetirementFences)
            {
                CheckBudget();
                finalToken.ThrowIfCancellationRequested();
                if (!fence(finalToken.CanBeCanceled ? finalToken : _ct)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
        finally { _budget.Stop(); }
    }

    internal bool RevalidateReservations(bool checkRetirementFences = true, CancellationToken finalToken = default)
    {
        if (!_complete || !MountsCurrent() || checkRetirementFences && !RevalidateRetirementFences(finalToken)) return false;
        _budget.Start();
        try
        {
            foreach (var (path, previous) in _payloadSnapshot.Paths)
            {
                CheckBudget();
                finalToken.ThrowIfCancellationRequested();
                var present = NativeFileStoragePaths.TryReadAttributes(path, out var attributes);
                if (!present)
                {
                    if (previous.Identity != null) return false;
                    continue;
                }
                if (previous.Identity == null || (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                    || attributes.HasFlag(FileAttributes.Directory) != previous.Directory
                    || ReadObject(path, previous.Directory, refresh: true) != previous.Identity) return false;
            }
            return MountsCurrent();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
        finally { _budget.Stop(); }
    }

    internal bool? CanRemove(string path, bool directory, bool allowMissing = false, string? scanRoot = null, bool inspectPayload = true)
    {
        if (_complete) { BudgetDeferred = false; Blocker = null; }
        if (SafeDeletionService.OrphanPathIsReserved(_reservedPaths, path, directory)) return false;
        if (!_complete || !MountsCurrent()) return null;
        if (_paths.Contains(SafeDeletionService.OrphanReferenceKey(Path.GetFullPath(path)))) return false;
        _budget.Start();
        try
        {
            CheckBudget();
            var smb = SmbMount(path);
            if (smb != null && scanRoot != null && SmbMount(scanRoot) != smb)
                throw new IOException("SMB orphan cleanup requires a scan root on the same verified share.");
            if (smb != null && _localOwner || smb == null && _smbOwner)
                throw new IOException("SMB orphan cleanup cannot establish independence from torrent files on another filesystem.");
            var missing = false;
            if (allowMissing)
            {
                missing = !NativeFileStoragePaths.TryReadAttributes(path, out _);
            }
            if (!missing)
            {
                var identity = smb == null ? ReadObject(path, directory, refresh: true)
                    : RecycleFileIdentity.ReadSmbOrphan(path, directory, candidate: true, smb, includeFileChangeTime: false);
                if (_objects.Contains(identity[(identity.LastIndexOf('/') + 1)..])) return false;
            }
            if (_reservedMountRoots.Count > 0 || _missingReservedMountPaths.Count > 0)
            {
                var candidate = MountCoordinate(path);
                if (_reservedMountRoots.Any(root => root.Device == candidate.Device && SmbStorageProof.Contains(root.Root, candidate.Root))) return false;
                if (_missingReservedMountPaths.Any(reserved => reserved.Device == candidate.Device
                    && (SmbStorageProof.Contains(reserved.Root, candidate.Root) || directory && SmbStorageProof.Contains(candidate.Root, reserved.Root)))) return false;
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
                        if (!NativeFileStoragePaths.TryReadAttributes(parent, out _)) continue;
                    }
                    string parentIdentity;
                    if (missing && smb != null)
                    {
                        if (SmbMount(parent) != smb) throw new IOException("SMB recycle destination has no verified parent on the same share.");
                        // The mount root itself is never removable but can anchor a new recycle path.
                        string ReadParent() => RecycleFileIdentity.ReadSmbOrphan(parent, directory: true,
                            candidate: parent != smb.MountPoint, smb, includeFileChangeTime: false);
                        var next = Path.GetRelativePath(parent, path).Split(Path.DirectorySeparatorChar)[0];
                        var before = SmbStorageProof.ConfirmAbsentChild(next, ReadParent, () => Directory.EnumerateFileSystemEntries(parent));
                        parentIdentity = before[(before.LastIndexOf('/') + 1)..];
                    }
                    else parentIdentity = ReadObject(parent, directory: true, refresh: true);
                    if (_reservedDirectories.Contains(parentIdentity)) return false;
                    missing = false;
                    if (_reservedDirectories.Count == 0) break;
                }
            // Shared operation-local directory manifests avoid a recursive scan
            // for every active receipt exclusion; actual mutations create a fresh snapshot.
            if (inspectPayload && _payloadDirectories.Length > 0 && NativeFileStoragePaths.TryReadAttributes(path, out var candidateAttributes))
            {
                var isDirectory = candidateAttributes.HasFlag(FileAttributes.Directory);
                var nonempty = isDirectory && Directory.EnumerateFileSystemEntries(path).Any();
                MappedPayloadReferences.DirectoryPayloadManifest? candidate = null;
                OrphanReferenceIndex? reverse = null;
                foreach (var (reservation, manifest) in _payloadDirectories)
                {
                    CheckBudget();
                    if (isDirectory && !nonempty) continue;
                    bool? overlap;
                    if (isDirectory)
                    {
                        // Retain the reverse physical directory/ancestor test as well as payload aliases.
                        reverse ??= new(new TorrentInventory(), _ct, [path], _allowSmb);
                        var allowed = reverse.CanRemove(reservation, directory: true, inspectPayload: false);
                        if (allowed == false) return false;
                        candidate ??= PayloadManifest(path);
                        overlap = allowed == true && candidate != null && manifest != null
                            && (!_payloadSnapshot.PreviewBatch || _payloadSnapshot.PreparePreviewManifest(manifest) && _payloadSnapshot.PreparePreviewManifest(candidate))
                            ? manifest.OverlapsDirectory(candidate, revalidate: !_payloadSnapshot.PreviewBatch) : null;
                    }
                    else overlap = manifest != null && (!_payloadSnapshot.PreviewBatch || _payloadSnapshot.PreparePreviewManifest(manifest))
                        ? manifest.OverlapsFile(path, revalidate: !_payloadSnapshot.PreviewBatch) : null;
                    if (overlap == true) return false;
                    if (overlap == null && !DistinctLocalPayloadDevice(path, isDirectory, reservation))
                    {
                        if (_payloadSnapshot.DeferredPayloads.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(reservation)))
                            || _payloadSnapshot.DeferredPayloads.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                            || _payloadSnapshot.PayloadClock.Elapsed >= InspectionBudget) BudgetDeferred = true;
                        Blocker = BudgetDeferred ? "Recovery directory payload inspection reached its budget."
                            : "Recovery directory payload references could not be established.";
                        return null;
                    }
                }
            }
            CheckBudget();
            return missing || !MountsCurrent() ? null : true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Blocker = InspectionBlocker(ex, InspectionBudget) ?? "Some paths could not be verified using local filesystem identity.";
            return null;
        }
        finally { _budget.Stop(); }
    }
}
