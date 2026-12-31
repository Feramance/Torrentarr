using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

internal static class RecycleFileIdentity
{
    internal static bool IsSupported => OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    internal static string? Read(string path) => Read(path, directory: false);

    // Distinct IDs prove independence only on known local filesystems. Remote
    // exports of one file can expose different local volume and inode identities.
    // A resumed content comparison must bind to a native file version, not
    // merely a path, object ID, size and user-preservable last-write timestamp.
    internal static string? ReadVersionedIndependentFile(string path, SafeFileHandle? opened = null)
        => ReadVersionedIndependentPath(path, directory: false, opened);

    internal static string? ReadDirectoryChangeVersion(string path)
    {
        if (!OperatingSystem.IsLinux()) return ReadVersionedIndependentPath(path, directory: true);
        var version = RootHardlinkInspector.ReadDirectoryChangeVersion(path);
        // Some supported local filesystems report only whole-second directory ctime.
        // Fall back to real names/identities rather than trust an indistinguishable change.
        return version?.EndsWith(":0", StringComparison.Ordinal) == true ? null : version;
    }

    private static string? ReadVersionedIndependentPath(string path, bool directory, SafeFileHandle? opened = null)
    {
        if (OperatingSystem.IsLinux())
        {
            var pathIdentity = RootHardlinkInspector.ReadOrphanIdentity(path, directory: false,
                includeFileChangeTime: true, requireSupportedFilesystem: true);
            var identity = pathIdentity[(pathIdentity.LastIndexOf('/') + 1)..];
            return opened == null || RootHardlinkInspector.ReadVersionedOpenFile(opened) == identity ? identity : null;
        }
        var independent = ReadIndependentPath(path, directory);
        if (independent == null) return null;
        if (OperatingSystem.IsWindows())
        {
            const uint readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
            using var owned = opened == null ? CreateFile(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero, openExisting, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero) : null;
            var handle = opened ?? owned!;
            if (handle.IsInvalid || ReadWindows(handle, directory) != independent
                || !GetBasicInfo(handle, 0, out var basic, (uint)Marshal.SizeOf<WindowsBasicInfo>())
                || basic.ChangeTime <= 0 || directory && basic.ChangeTime % TimeSpan.TicksPerSecond == 0) return null;
            return FormattableString.Invariant($"{independent}:{basic.ChangeTime}");
        }
        if (OperatingSystem.IsMacOS())
        {
            const uint deviceId = 0x2, objectType = 0x8, changeTime = 0x800, fileId = 0x02000000;
            var requested = new MacAttributeList { BitmapCount = 5, Common = deviceId | objectType | changeTime | fileId };
            var bytes = (nuint)Marshal.SizeOf<MacVersionAttributes>();
            MacVersionAttributes info;
            var result = opened == null ? GetVersionAttributes(path, ref requested, out info, bytes, 1)
                : GetVersionAttributes(opened, ref requested, out info, bytes, 0);
            if (result != 0 || info.Length != bytes || info.Type != (directory ? 2 : 1) || info.FileId == 0
                || info.ChangeSeconds <= 0 || info.ChangeNanoseconds is < 0 or >= 1_000_000_000 || directory && info.ChangeNanoseconds == 0
                || FormattableString.Invariant($"{info.Device}:{info.FileId}") != independent) return null;
            return FormattableString.Invariant($"{independent}:{info.ChangeSeconds}:{info.ChangeNanoseconds}");
        }
        return null;
    }

    internal static string? ReadIndependentFile(string path) => ReadIndependentPath(path, directory: false);

    internal static string? ReadIndependentPath(string path, bool directory)
    {
        if (OperatingSystem.IsLinux())
            return RootHardlinkInspector.ReadOrphanIdentity(path, directory, includeFileChangeTime: false,
                requireSupportedFilesystem: true);
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return null;

        var drive = DriveInfo.GetDrives().Where(d => StorageConfigMigration.Contains(d.Name, path))
            .OrderByDescending(d => d.Name.Length).FirstOrDefault();
        if (drive == null || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Ram))
            return null;
        var format = drive.DriveFormat;
        if (OperatingSystem.IsWindows() && !new[] { "NTFS", "ReFS" }.Contains(format, StringComparer.OrdinalIgnoreCase)
            || OperatingSystem.IsMacOS() && !new[] { "apfs", "hfs", "hfsplus" }.Contains(format, StringComparer.OrdinalIgnoreCase))
            return null;
        return Read(path, directory);
    }

    internal static string? ReadBackupIdentity(string path, bool directory)
        => OperatingSystem.IsLinux() ? RootHardlinkInspector.ReadBackupIdentity(path, directory) : Read(path, directory);

    // Reading the opened object prevents a replaced path from impersonating a private copy.
    internal static string? ReadBackupIdentity(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return RootHardlinkInspector.ReadBackupIdentity(handle);
            if (OperatingSystem.IsWindows()) return ReadWindows(handle, directory: false);
            if (OperatingSystem.IsMacOS()) return ReadMac(null, directory: false, handle);
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("Maintenance file handle identity is unavailable.", ex);
        }
    }

    internal static string? ReadOrphan(string path, bool directory)
    {
        if (OperatingSystem.IsLinux())
            return RootHardlinkInspector.ReadOrphanIdentity(path, directory);
        if (!IsSupported) return null;
        return $"{Read(Path.GetDirectoryName(path)!, directory: true)}/{Read(path, directory)}";
    }

    internal static string? ReadReviewedOrphan(string path, bool directory)
        => OperatingSystem.IsLinux() && SmbStorageProof.FindMount(path, FreeSpaceService.ReadLinuxStorageMounts()) is { IsSmb: true }
            ? ReadSmbOrphan(path, directory, candidate: true) : ReadOrphan(path, directory);

    internal static string ReadSmbOrphan(string path, bool directory, bool candidate, FreeSpaceService.LinuxStorageMount? expectedMount = null, bool includeFileChangeTime = true)
    {
        var before = SmbStorageProof.RequireSingleShare(path, FreeSpaceService.ReadLinuxStorageMounts().ToArray());
        if (expectedMount != null && expectedMount != before) throw new IOException("SMB mount changed during reference verification.");
        if (candidate && path == before.MountPoint) throw new IOException("The SMB mount root is protected.");
        var identity = RootHardlinkInspector.ReadOrphanIdentity(path, directory, includeFileChangeTime: candidate && includeFileChangeTime,
            smb: true, exactShareRoot: candidate ? before.MountPoint : null);
        var after = SmbStorageProof.RequireSingleShare(path, FreeSpaceService.ReadLinuxStorageMounts().ToArray());
        if (before != after) throw new IOException("The SMB mount changed during reference verification.");
        var scope = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            before.Id + "\n" + before.Device + "\n" + before.Root + "\n" + before.Source + "\n" + before.SuperOptions)));
        return scope + ":" + identity;
    }

    private static string? Read(string path, bool directory)
    {
        if (OperatingSystem.IsLinux())
            return RootHardlinkInspector.ReadOrphanIdentity(path, directory, includeFileChangeTime: false);
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindows(path, directory);
            if (OperatingSystem.IsMacOS()) return ReadMac(path, directory);
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            throw new IOException("Maintenance path identity is unavailable.", ex);
        }
    }

    private static string ReadWindows(string path, bool directory)
    {
        const uint readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        using var handle = CreateFile(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
            IntPtr.Zero, openExisting, openReparsePoint | (directory ? backupSemantics : 0), IntPtr.Zero);
        return ReadWindows(handle, directory);
    }

    private static string ReadWindows(SafeFileHandle handle, bool directory)
    {
        const int fileAttributeTagInfo = 9, fileIdInfo = 18;
        if (handle.IsInvalid ||
            !GetAttributes(handle, fileAttributeTagInfo, out var attributes, (uint)Marshal.SizeOf<WindowsAttributes>()) ||
            (attributes.Flags & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            attributes.Flags.HasFlag(FileAttributes.Directory) != directory ||
            !GetIdentity(handle, fileIdInfo, out var identity, (uint)Marshal.SizeOf<WindowsIdentity>()) ||
            identity.FileId == Guid.Empty)
            throw new IOException("Maintenance path identity is unavailable.");
        return FormattableString.Invariant($"{identity.Volume}:{identity.FileId:N}");
    }

    private static string ReadMac(string? path, bool directory, SafeFileHandle? handle = null)
    {
        const uint deviceId = 0x2, objectType = 0x8, fileId = 0x02000000, regularFile = 1, directoryType = 2;
        const nuint noFollow = 1;
        var requested = new MacAttributeList { BitmapCount = 5, Common = deviceId | objectType | fileId };
        var bytes = (nuint)Marshal.SizeOf<MacAttributes>();
        MacAttributes info;
        var result = handle == null ? GetAttributes(path!, ref requested, out info, bytes, noFollow)
            : GetAttributes(handle, ref requested, out info, bytes, 0);
        if (result != 0 ||
            info.Length != bytes || info.Type != (directory ? directoryType : regularFile) || info.FileId == 0)
            throw new IOException("Maintenance path identity is unavailable.");
        return FormattableString.Invariant($"{info.Device}:{info.FileId}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsBasicInfo { public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime; public uint Attributes; }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetBasicInfo(SafeFileHandle handle, int informationClass, out WindowsBasicInfo result, uint length);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MacVersionAttributes { public uint Length; public int Device; public uint Type; public long ChangeSeconds, ChangeNanoseconds; public ulong FileId; }

    [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetVersionAttributes([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref MacAttributeList requested, out MacVersionAttributes result, nuint length, nuint options);

    [DllImport("libc", EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetVersionAttributes(SafeFileHandle handle,
        ref MacAttributeList requested, out MacVersionAttributes result, nuint length, nuint options);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsAttributes { public FileAttributes Flags; public uint ReparseTag; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsIdentity { public ulong Volume; public Guid FileId; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle, int informationClass, out WindowsAttributes result, uint length);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIdentity(SafeFileHandle handle, int informationClass, out WindowsIdentity result, uint length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MacAttributeList { public ushort BitmapCount, Reserved; public uint Common, Volume, Directory, File, Fork; }

    // getattrlist packs its length and requested attributes on 4-byte boundaries on both macOS architectures.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct MacAttributes { public uint Length; public int Device; public uint Type; public ulong FileId; }

    [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetAttributes([MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        ref MacAttributeList requested, out MacAttributes result, nuint length, nuint options);

    [DllImport("libc", EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetAttributes(SafeFileHandle handle,
        ref MacAttributeList requested, out MacAttributes result, nuint length, nuint options);
}
