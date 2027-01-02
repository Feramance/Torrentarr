using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

internal static class RootHardlinkInspector
{
    private const int OpenIdentityOnly = 0x200000; // Linux O_PATH

    internal static HardlinkRootInspection Inspect(IReadOnlyList<string> files, IReadOnlyList<string> roots,
        IReadOnlyList<string> ignored, int budget, CancellationToken ct)
    {
        var unknown = files.Distinct(StringComparer.Ordinal).ToDictionary(path => path, _ => (bool?)null);
        if (!OperatingSystem.IsLinux() || IntPtr.Size != 8)
            return new(unknown, "Root-aware inspection requires Linux filesystem identity support.");
        if (roots.Count == 0) return new(unknown, "Configure mapped library roots.");
        if (budget < 1) return new(unknown, "Library scan entry budget is exhausted.");
        if (files.Count == 0) return new(unknown, "No inspectable torrent files were selected.");
        var inspected = 0;
        try
        {
            var library = roots.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct(StringComparer.Ordinal).ToArray();
            var excluded = ignored.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))).Distinct(StringComparer.Ordinal).ToArray();
            if (library.Any(root => excluded.Any(ignore => Within(root, ignore))))
                return new(unknown, "An ignored root contains a configured library root.");
            library = library.Where(root => !library.Any(parent => root != parent && Within(root, parent))).ToArray();
            var targets = files.Distinct(StringComparer.Ordinal).ToDictionary(path => path, ReadFile, StringComparer.Ordinal);
            var targetIdentities = targets.GroupBy(target => (target.Value.DeviceMajor, target.Value.DeviceMinor, target.Value.Inode))
                .ToDictionary(group => group.Key, group => group.Select(target => target.Key).ToArray());
            var matches = new HashSet<string>(StringComparer.Ordinal);
            var clock = Stopwatch.StartNew();
            foreach (var root in library)
            {
                using var handle = OpenPath(root, directory: true);
                EnsureSupported(handle);
                var before = Read(handle, "");
                Scan(handle, root, before, 0);
                if (Read(handle, "") != before)
                    throw new IOException("Library root changed during inspection.");
                using var currentRoot = OpenPath(root, directory: true);
                if (Read(currentRoot, "") != before)
                    throw new IOException("Library root identity changed during inspection.");
            }

            foreach (var (path, before) in targets)
                if (ReadFile(path) != before) throw new IOException("Torrent file changed during inspection.");
            return new(targets.Keys.ToDictionary(path => path, path => (bool?)matches.Contains(path)),
                $"Complete scan of {library.Length} library roots and {inspected} entries; matches use filesystem device and inode identity.", inspected);

            void Scan(SafeFileHandle directory, string logicalPath, Metadata parent, int depth)
            {
                if (depth > 64) throw new IOException("Library scan exceeded its directory depth budget.");
                foreach (var entry in Directory.EnumerateFileSystemEntries("/proc/self/fd/" + directory.DangerousGetHandle()))
                {
                    ct.ThrowIfCancellationRequested();
                    if (++inspected > budget || clock.Elapsed > TimeSpan.FromSeconds(30))
                        throw new IOException("Library scan reached its entry or time budget.");
                    var name = Path.GetFileName(entry);
                    var path = Path.Combine(logicalPath, name);
                    if (excluded.Any(ignore => Within(path, ignore))) continue;
                    var metadata = Read(directory, name);
                    if (metadata.DeviceMajor != parent.DeviceMajor || metadata.DeviceMinor != parent.DeviceMinor)
                        throw new IOException("Library scan encountered a nested filesystem mount.");
                    if (metadata.Type == 0x4000)
                    {
                        using var child = OpenAt(directory, name, directory: true);
                        if (Read(child, "") != metadata) throw new IOException("Library directory changed during inspection.");
                        Scan(child, path, metadata, depth + 1);
                        if (Read(child, "") != metadata) throw new IOException("Library directory changed during inspection.");
                    }
                    else if (metadata.Type == 0x8000)
                    {
                        if (targetIdentities.TryGetValue((metadata.DeviceMajor, metadata.DeviceMinor, metadata.Inode), out var targetPaths))
                            foreach (var targetPath in targetPaths)
                                if (Path.GetFullPath(targetPath) != path) matches.Add(targetPath);
                    }
                    else throw new IOException("Library scan encountered a link or unsupported file type.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or EntryPointNotFoundException or DllNotFoundException)
        {
            return new(unknown, ex is IOException ? ex.Message : "Filesystem identity or library coverage is unavailable.", Math.Min(inspected, budget));
        }
    }

    private static bool Within(string path, string root)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + "/";
        return path == root || path.StartsWith(prefix, StringComparison.Ordinal);
    }

    internal static string ReadBackupIdentity(string path, bool directory)
    {
        using var handle = OpenPath(path, directory, identityOnly: true);
        return ReadBackupIdentity(handle);
    }

    internal static string ReadBackupIdentity(SafeFileHandle handle)
    {
        // Linux x64 and arm64 native stat start with dev_t and ino_t. This small
        // identity check does not need statx, which some containers deny.
        if (RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64)
        {
            if (Fstat(handle, out var identity) != 0 || identity.Inode == 0)
                throw new IOException("Filesystem did not provide complete backup identity.");
            return FormattableString.Invariant($"{identity.Device}:{identity.Inode}");
        }

        var value = Read(handle, "");
        return FormattableString.Invariant($"{value.DeviceMajor}:{value.DeviceMinor}:{value.Inode}");
    }

    internal static bool RenameExclusiveAlias(string source, string destination, string expectedVersion)
    {
        if (!OperatingSystem.IsLinux()) return false;
        using var sourceParent = OpenPath(Path.GetDirectoryName(source)!, directory: true);
        using var destinationParent = OpenPath(Path.GetDirectoryName(destination)!, directory: true);
        using var file = OpenAt(sourceParent, Path.GetFileName(source), directory: false, identityOnly: true);
        EnsureSupported(file); EnsureSupported(sourceParent); EnsureSupported(destinationParent);
        var sourceDir = Read(sourceParent, ""); var destinationDir = Read(destinationParent, "");
        var version = Read(file, "");
        if (version.Links != 1 || ReadVersionedOpenFile(file) != expectedVersion
            || version.DeviceMajor != destinationDir.DeviceMajor || version.DeviceMinor != destinationDir.DeviceMinor) return false;
        using var currentSourceParent = OpenPath(Path.GetDirectoryName(source)!, directory: true, identityOnly: true);
        using var currentDestinationParent = OpenPath(Path.GetDirectoryName(destination)!, directory: true, identityOnly: true);
        using var currentFile = OpenAt(currentSourceParent, Path.GetFileName(source), directory: false, identityOnly: true);
        if (!SameObject(sourceDir, Read(currentSourceParent, "")) || !SameObject(destinationDir, Read(currentDestinationParent, ""))
            || Read(currentFile, "") != version) return false;
        // RENAME_NOREPLACE cannot replace a competing entry or copy across mounts.
        try
        {
            return RenameAt2(sourceParent.DangerousGetHandle().ToInt32(), Path.GetFileName(source),
                destinationParent.DangerousGetHandle().ToInt32(), Path.GetFileName(destination), 1) == 0
                && SyncDirectory(sourceParent) == 0 && SyncDirectory(destinationParent) == 0;
        }
        catch (EntryPointNotFoundException) { return false; }
        static bool SameObject(Metadata a, Metadata b) => a.DeviceMajor == b.DeviceMajor
            && a.DeviceMinor == b.DeviceMinor && a.Inode == b.Inode;
    }

    // Reconcile a syscall whose process died before the durable receipt commit.
    internal static bool SyncAliasParents(string source, string destination)
    {
        if (!OperatingSystem.IsLinux()) return false;
        using var sourceParent = OpenPath(Path.GetDirectoryName(source)!, directory: true);
        using var destinationParent = OpenPath(Path.GetDirectoryName(destination)!, directory: true);
        EnsureSupported(sourceParent); EnsureSupported(destinationParent);
        return SyncDirectory(sourceParent) == 0 && SyncDirectory(destinationParent) == 0;
    }

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int SyncDirectory(SafeFileHandle directory);

    [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int RenameAt2(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldName,
        int newDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);

    // Directory ctime changes even when a caller restores the previous mtime.
    // Scope the proof to this boot; mount numbers may be reused after a reboot.
    internal static string? ReadDirectoryChangeVersion(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            using var handle = OpenPath(path, directory: true, identityOnly: true);
            EnsureSupported(handle);
            var value = Read(handle, "");
            var boot = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            if (value.Type != 0x4000 || value.ChangeSeconds <= 0 || !Guid.TryParse(boot, out _)) return null;
            return FormattableString.Invariant($"{boot}:{value.DeviceMajor}:{value.DeviceMinor}:{value.Inode}:{value.ChangeSeconds}:{value.ChangeNanoseconds}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    internal static string ReadVersionedOpenFile(SafeFileHandle handle)
    {
        EnsureSupported(handle);
        var value = Read(handle, "");
        if (value.Type != 0x8000) throw new IOException("The opened payload is no longer a regular file.");
        return FormattableString.Invariant($"{value.DeviceMajor}:{value.DeviceMinor}:{value.Inode}:{value.ChangeSeconds}:{value.ChangeNanoseconds}");
    }

    internal static string ReadOrphanIdentity(string path, bool directory, bool includeFileChangeTime = true,
        bool requireSupportedFilesystem = false, bool smb = false, string? exactShareRoot = null)
    {
        try
        {
            var parentPath = Path.GetDirectoryName(path);
            using var parent = OpenPath(parentPath ?? path, directory: true, identityOnly: true, exactFrom: exactShareRoot);
            using var entry = OpenAt(parent, parentPath == null ? "." : Path.GetFileName(path), directory, identityOnly: true);
            if (requireSupportedFilesystem) EnsureSupported(entry);
            var parentId = Read(parent, "", forceSync: smb);
            var entryId = Read(entry, "", forceSync: smb);
            if (entryId.Type != (directory ? 0x4000 : 0x8000))
                throw new IOException("Orphan path is no longer the expected file or directory type.");
            if (smb)
            {
                EnsureSmb(entry);
                if (exactShareRoot != null)
                {
                    SmbStorageProof.RequireCandidate(directory, entryId.Links,
                        parentId.DeviceMajor == entryId.DeviceMajor && parentId.DeviceMinor == entryId.DeviceMinor);
                    using var current = OpenAt(parent, Path.GetFileName(path), directory, identityOnly: true);
                    using var currentParent = OpenPath(parentPath!, directory: true, identityOnly: true, exactFrom: exactShareRoot);
                    if (!ExactEntry(parent, Path.GetFileName(path)) || Read(current, "", forceSync: true) != entryId
                        || !ExactEntry(currentParent, Path.GetFileName(path)) || Read(currentParent, "", forceSync: true) != parentId
                        || Read(parent, "", forceSync: true) != parentId || Read(entry, "", forceSync: true) != entryId)
                        throw new IOException("SMB directory entry or file identity changed or could not be verified.");
                }
            }
            // Removing children or another hardlink changes ctime without changing the object identity.
            var trackChangeTime = !directory && includeFileChangeTime;
            return OrphanIdentity(parentId, entryId, trackChangeTime);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("Orphan path identity is unavailable.", ex);
        }
    }

    internal static (string? Identity, bool ConfirmedAbsent) ReadSmbAliasIdentity(string path)
    {
        try
        {
            using var parent = OpenPath(Path.GetDirectoryName(path)!, directory: true, identityOnly: true);
            EnsureSmb(parent);
            var parentId = Read(parent, "", forceSync: true);
            var name = Path.GetFileName(path);
            // A cached O_PATH lookup can succeed after a server rename, then force-synced statx returns ENOENT.
            // Query the exact name relative to the verified parent; no other failure establishes absence.
            if (Statx(parent, name, 0x100 | 0x2000, 0x385, out var observed) != 0)
            {
                if (Marshal.GetLastPInvokeError() == 2 && Read(parent, "", forceSync: true) == parentId)
                {
                    // The open parent may have been renamed or replaced while its FD still
                    // refers to the previous directory. Repeat the exact query at the current path.
                    using var reopened = OpenPath(Path.GetDirectoryName(path)!, directory: true, identityOnly: true);
                    EnsureSmb(reopened);
                    if (Read(reopened, "", forceSync: true) == parentId
                        && Statx(reopened, name, 0x100 | 0x2000, 0x385, out _) != 0 && Marshal.GetLastPInvokeError() == 2
                        && Read(reopened, "", forceSync: true) == parentId && Read(parent, "", forceSync: true) == parentId)
                        return (null, true);
                }
                throw new IOException("SMB alias identity is unavailable.");
            }
            if ((observed.Mask & 0x385) != 0x385 || observed.Inode == 0 || observed.Type != 0x8000
                || observed.DeviceMajor != parentId.DeviceMajor || observed.DeviceMinor != parentId.DeviceMinor)
                throw new IOException("SMB alias did not provide a complete regular file identity.");
            using var entry = OpenAt(parent, name, directory: false, identityOnly: true);
            EnsureSmb(entry);
            if (Read(entry, "", forceSync: true) != observed || Read(parent, "", forceSync: true) != parentId)
                throw new IOException("SMB alias or its parent changed during identity verification.");
            return (OrphanIdentity(parentId, observed, trackChangeTime: true), false);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("SMB alias identity is unavailable.", ex);
        }
    }

    // Ownership inspection only, not deletion authority. Force-sync every
    // exact component on one verified share, including the first absent name
    // of a future reservation. Directory/file symlinks and mount changes fail closed.
    internal static (string? Object, string? Entry) ReadSmbReservation(string path, string shareRoot)
    {
        var result = ReadVerifiedReservation(path, shareRoot, smb: true);
        return (result.Object, result.Entry);
    }

    // Return exact object, reserved parent/name and link count for scoped ownership verification.
    internal static (string? Object, string? Entry, uint? Links, ulong? Size) ReadVerifiedReservation(string path, string shareRoot, bool smb)
    {
        path = Path.GetFullPath(path);
        if (!SmbStorageProof.Contains(shareRoot, path) || path == shareRoot) throw new IOException("Reservation is outside its verified storage root.");
        var components = Path.GetRelativePath(shareRoot, path).Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = OpenPath(shareRoot, directory: true, identityOnly: true);
        try
        {
            EnsureStorage(current);
            var root = Read(current, "", forceSync: smb);
            for (var index = 0; index < components.Length; index++)
            {
                var parent = Read(current, "", forceSync: smb);
                var name = components[index];
                var last = index == components.Length - 1;
                if (Statx(current, name, 0x100 | (smb ? 0x2000 : 0), 0x385, out var observed) != 0)
                {
                    if (Marshal.GetLastPInvokeError() != 2 || !SameDirectory(parent, Read(current, "", forceSync: smb)))
                        throw new IOException("Reservation absence could not be verified.");
                    var suffix = string.Join('/', components.Skip(index).Select(part => Name(part)));
                    return (null, Identity(parent) + "/" + suffix, null, null);
                }
                if ((observed.Mask & 0x385) != 0x385 || observed.Inode == 0 || observed.Links == 0
                    || observed.Type != (last ? 0x8000 : 0x4000)
                    || observed.DeviceMajor != root.DeviceMajor || observed.DeviceMinor != root.DeviceMinor)
                    throw new IOException("Reservation contains an unknown or aliased entry.");
                var entry = OpenAt(current, name, directory: !last, identityOnly: true);
                try
                {
                    EnsureStorage(entry);
                    var verified = Read(entry, "", forceSync: smb);
                    if (verified.Type != observed.Type || verified.Links == 0 || !SameObject(verified, observed))
                        throw new IOException("Reservation changed during inspection.");
                    if (!SameDirectory(parent, Read(current, "", forceSync: smb))) throw new IOException("Reservation parent changed during inspection.");
                    if (last) return (Identity(verified), Identity(parent) + "/" + Name(name), verified.Links, verified.Size);
                    current.Dispose(); current = entry; entry = null!;
                }
                finally { entry?.Dispose(); }
            }
            throw new IOException("Reservation has no file name.");
        }
        finally { current.Dispose(); }

        void EnsureStorage(SafeFileHandle handle) { if (smb) EnsureSmb(handle); else EnsureSupported(handle); }
        // Conservatively reserve case-folded names even on local filesystems (e.g. ext4 casefold directories).
        static string Name(string name) => name.Normalize().ToUpperInvariant();
        string Identity(Metadata metadata) => FormattableString.Invariant($"{(smb ? "smb" : "local")}:{metadata.DeviceMajor}:{metadata.DeviceMinor}:{metadata.Inode}");
        static bool SameDirectory(Metadata a, Metadata b) => a.Type == 0x4000 && b.Type == 0x4000 && SameObject(a, b);
        static bool SameObject(Metadata a, Metadata b) => a.DeviceMajor == b.DeviceMajor && a.DeviceMinor == b.DeviceMinor && a.Inode == b.Inode;
    }

    private static string OrphanIdentity(Metadata parent, Metadata entry, bool trackChangeTime)
        => FormattableString.Invariant($"{parent.DeviceMajor}:{parent.DeviceMinor}:{parent.Inode}/{entry.DeviceMajor}:{entry.DeviceMinor}:{entry.Inode}:{(trackChangeTime ? entry.ChangeSeconds : 0)}:{(trackChangeTime ? entry.ChangeNanoseconds : 0)}");

    private static void EnsureSmb(SafeFileHandle handle)
    {
        if (Fstatfs(handle, out var filesystem) != 0 || filesystem.Type is not (0xff534d42 or 0xfe534d42))
            throw new IOException("The inspected path is not on the verified SMB filesystem.");
    }

    private static Metadata ReadFile(string path)
    {
        using var file = OpenPath(path, directory: false);
        EnsureSupported(file);
        var metadata = Read(file, "");
        if (metadata.Type != 0x8000) throw new IOException("Torrent path is not a regular file.");
        return metadata;
    }

    private static bool ExactEntry(SafeFileHandle parent, string name) => Directory.EnumerateFileSystemEntries("/proc/self/fd/" + parent.DangerousGetHandle())
        .Any(entry => Path.GetFileName(entry).Equals(name, StringComparison.Ordinal));

    private static SafeFileHandle OpenPath(string path, bool directory, bool identityOnly = false, string? exactFrom = null)
    {
        if (!Path.IsPathFullyQualified(path)) throw new IOException("Inspection requires absolute local paths.");
        var current = new SafeFileHandle((IntPtr)NativeOpenAt(-100, "/", LinuxOpenFlags.Current.DirectoryOnly | 0x80000 | (identityOnly ? OpenIdentityOnly : 0)), true);
        try
        {
            var parts = Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries);
            var logical = "/";
            for (var i = 0; i < parts.Length; i++)
            {
                if (exactFrom != null)
                {
                    logical = Path.Combine(logical, parts[i]);
                    if (SmbStorageProof.Contains(exactFrom, logical) && !ExactEntry(current, parts[i]))
                        throw new IOException("SMB parent directory entry could not be verified.");
                }
                var next = OpenAt(current, parts[i], i < parts.Length - 1 || directory, identityOnly);
                current.Dispose();
                current = next;
            }
            var result = current;
            current = null!;
            return result;
        }
        finally { current?.Dispose(); }
    }

    private static SafeFileHandle OpenAt(SafeFileHandle parent, string name, bool directory, bool identityOnly = false)
    {
        var handle = new SafeFileHandle((IntPtr)NativeOpenAt(parent.DangerousGetHandle().ToInt32(), name,
            LinuxOpenFlags.Current.NoFollow | 0x80000 | (directory ? LinuxOpenFlags.Current.DirectoryOnly : 0) | (identityOnly || !directory ? OpenIdentityOnly : 0)), true);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new IOException("A file or directory is missing, inaccessible, or a symbolic link.");
    }

    private static Metadata Read(SafeFileHandle handle, string name, bool forceSync = false)
    {
        var flags = (name.Length == 0 ? 0x1000 : 0x100) | (forceSync ? 0x2000 : 0);
        if (Statx(handle, name, flags, 0x385, out var value) != 0
            || (value.Mask & 0x385) != 0x385 || value.Inode == 0)
            throw new IOException("Filesystem did not provide complete stable identity.");
        return value;
    }

    private static void EnsureSupported(SafeFileHandle handle)
    {
        if (Fstatfs(handle, out var filesystem) != 0
            || filesystem.Type is not (0xef53 or 0x58465342 or 0x9123683e or 0x01021994 or 0x858458f6 or 0x794c7630))
            throw new IOException("Filesystem identity is unsupported; use a local ext4, XFS, Btrfs, tmpfs, ramfs, or OverlayFS mount.");
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Metadata : IEquatable<Metadata>
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(96)] public long ChangeSeconds;
        [FieldOffset(104)] public uint ChangeNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        public int Type => Mode & 0xf000;
        public bool Equals(Metadata other) => Inode == other.Inode && DeviceMajor == other.DeviceMajor
            && DeviceMinor == other.DeviceMinor && Size == other.Size && Links == other.Links && Mode == other.Mode
            && ChangeSeconds == other.ChangeSeconds && ChangeNanoseconds == other.ChangeNanoseconds;
        public override bool Equals(object? obj) => obj is Metadata other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(DeviceMajor, DeviceMinor, Inode);
        public static bool operator ==(Metadata left, Metadata right) => left.Equals(right);
        public static bool operator !=(Metadata left, Metadata right) => !left.Equals(right);
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct BackupStat
    {
        [FieldOffset(0)] public ulong Device;
        [FieldOffset(8)] public ulong Inode;
    }

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(SafeFileHandle handle, out BackupStat identity);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Filesystem { [FieldOffset(0)] public long Type; }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int NativeOpenAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(SafeFileHandle directory, string path, int flags, uint mask, out Metadata metadata);
    [DllImport("libc", EntryPoint = "fstatfs", SetLastError = true)]
    private static extern int Fstatfs(SafeFileHandle handle, out Filesystem filesystem);
}
