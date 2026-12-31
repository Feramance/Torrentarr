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
    private readonly string[] _payloadReservations;
    private HashSet<string>? _payloadObjects;
    private MappedPayloadOwnership.ReservationScope? _payloadScope;
    private string[] _payloadDirectories = [];
    private readonly Dictionary<string, string> _directories = new(StringComparer.Ordinal);
    private FreeSpaceService.LinuxStorageMount[]? _mounts;
    private readonly HashSet<(string Device, string Root)> _reservedMountRoots = [];
    private readonly HashSet<(string Device, string Root)> _missingReservedMountPaths = [];
    private readonly CancellationToken _ct;
    private const string BudgetExceededMessage = "Physical ownership inspection reached its budget.";
    private readonly System.Diagnostics.Stopwatch _budget = System.Diagnostics.Stopwatch.StartNew();
    internal TimeSpan InspectionBudget { get; private set; } = TimeSpan.FromSeconds(30);
    private readonly bool _complete;
    private readonly bool _allowSmb;
    private bool _smbOwner;
    private bool _localOwner;
    internal string? Blocker { get; private set; }

    // Recycle preview constructs different owner-exclusion sets from one observation.
    // Share only reservation observations in that inspection, never across final dispatch checks.
    internal sealed class ReservationSnapshot
    {
        internal Dictionary<string, (bool Directory, string? Identity)> Paths { get; } = new(StringComparer.Ordinal);
        internal FreeSpaceService.LinuxStorageMount[]? Mounts { get; set; }
    }

    internal OrphanOwnershipIndex(TorrentInventory inventory, CancellationToken ct, IEnumerable<string>? reservedPaths = null,
        bool allowSmb = false, ReservationSnapshot? snapshot = null, IEnumerable<string>? payloadReservations = null)
    {
        _ct = ct;
        _payloadReservations = payloadReservations?.Distinct(SafeDeletionService.OrphanOwnershipComparer).ToArray() ?? [];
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
                    if (!ReferenceEquals(visited, _paths)) _paths.Add(SafeDeletionService.OrphanOwnershipKey(owner));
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
                        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("An ownership path is redirected.");
                        directory = attributes.HasFlag(FileAttributes.Directory);
                        identity = ReadObject(owner, directory);
                        snapshot?.Paths.TryAdd(owner, (directory, identity));
                    }
                    _objects.Add(identity);
                    if (directory && _reservedPaths.Contains(owner)) AddReservedDirectory(owner, identity);
                }
            }
            _payloadDirectories = _payloadReservations.Where(path =>
                NativeFileStoragePaths.TryReadAttributes(path, out var attributes)
                && attributes.HasFlag(FileAttributes.Directory)).ToArray();
            if (_payloadDirectories.Length > 0)
            {
                _payloadObjects = MappedPayloadOwnership.ReadDirectoryPayloadObjects(_payloadDirectories, ct, InspectionBudget - _budget.Elapsed, _allowSmb)
                    ?? throw new IOException("Recovery directory payload ownership could not be established.");
                _payloadScope = new MappedPayloadOwnership.ReservationScope(_payloadDirectories, ct, InspectionBudget - _budget.Elapsed, allowSmb: _allowSmb);
            }
            CheckBudget();
            _complete = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Blocker = InspectionBlocker(ex, InspectionBudget) ?? "Physical file ownership could not be established on every mapped filesystem.";
        }
        finally { _budget.Stop(); }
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
        if (_budget.Elapsed > InspectionBudget) throw new IOException(BudgetExceededMessage);
    }

    internal static string? InspectionBlocker(Exception ex, TimeSpan budget)
    {
        if (ex is not IOException) return null;
        if (ex.Message == BudgetExceededMessage)
            return $"Physical ownership inspection reached its {budget.TotalSeconds:0}-second budget; complete ownership was not verified.";
        return ex.Message.StartsWith("SMB", StringComparison.Ordinal) ? ex.Message : null;
    }

    private FreeSpaceService.LinuxStorageMount? SmbMount(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!_allowSmb || _mounts == null || !_mounts.Any(mount => mount.IsSmb && SmbStorageProof.Contains(mount.MountPoint, path))) return null;
        return SmbStorageProof.RequireSingleShare(path, _mounts);
    }

    private string ReadObject(string path, bool directory)
    {
        CheckBudget();
        if (directory && _directories.TryGetValue(path, out var previous)) return previous;
        var identity = (SmbMount(path) is { } mount ? RecycleFileIdentity.ReadSmbOrphan(path, directory, candidate: false, mount)
            : RecycleFileIdentity.ReadIndependentPath(path, directory))
            ?? throw new IOException("Physical ownership cannot be determined on this filesystem.");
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

    internal bool? CanRemove(string path, bool directory, bool allowMissing = false, string? scanRoot = null)
    {
        if (SafeDeletionService.OrphanPathIsReserved(_reservedPaths, path, directory)) return false;
        if (!_complete) return null;
        if (_paths.Contains(SafeDeletionService.OrphanOwnershipKey(Path.GetFullPath(path)))) return false;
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
                var identity = smb == null ? ReadObject(path, directory)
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
                    else parentIdentity = ReadObject(parent, directory: true);
                    if (_reservedDirectories.Contains(parentIdentity)) return false;
                    missing = false;
                    if (_reservedDirectories.Count == 0) break;
                }
            // The operation-local descendant manifest is built once, not once per candidate.
            // Final mutation paths build a fresh index before deleting anything.
            if (_payloadScope != null && NativeFileStoragePaths.TryReadAttributes(path, out var candidateAttributes))
            {
                if (!_payloadScope.IsCurrent()) return null;
                if (candidateAttributes.HasFlag(FileAttributes.Directory))
                {
                    if (Directory.EnumerateFileSystemEntries(path).Any())
                    {
                        var overlap = MappedPayloadOwnership.ReservationsOverlap([path], _payloadDirectories, _ct,
                            timeBudget: InspectionBudget - _budget.Elapsed, allowSmb: _allowSmb);
                        if (overlap != false) return overlap == true ? false : null;
                    }
                }
                else
                {
                    if (_payloadScope.Inspect(path) is not { Object: { } identity }) return null;
                    if (_payloadObjects!.Contains(identity)) return false;
                }
            }
            CheckBudget();
            return missing ? null : true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            Blocker = InspectionBlocker(ex, InspectionBudget) ?? "Some paths could not be verified using local filesystem identity.";
            return null;
        }
        finally { _budget.Stop(); }
    }
}
