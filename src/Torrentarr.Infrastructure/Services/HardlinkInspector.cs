using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class HardlinkInspector : IHardlinkInspector
{
    public Task<HardlinkRootInspection> InspectLibraryRootsAsync(IReadOnlyList<string> files, IReadOnlyList<string> roots,
        IReadOnlyList<string> ignored, int budget, CancellationToken ct = default)
        => Task.FromResult(RootHardlinkInspector.Inspect(files, roots, ignored, budget, ct));

    public async Task<int?> GetLinkCountAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) return null;
        ct.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) return GetWindowsLinkCount(path);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "stat",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        if (OperatingSystem.IsMacOS())
        {
            process.StartInfo.ArgumentList.Add("-f");
            process.StartInfo.ArgumentList.Add("%l");
        }
        else
        {
            process.StartInfo.ArgumentList.Add("-c");
            process.StartInfo.ArgumentList.Add("%h");
        }
        process.StartInfo.ArgumentList.Add(path);
        process.Start();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await Task.WhenAll(output, drain);
            await process.WaitForExitAsync(ct);
            return process.ExitCode == 0 && int.TryParse((await output).Trim(), out var count) ? count : null;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static int? GetWindowsLinkCount(string path)
    {
        using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return GetFileInformationByHandle(handle, out var info) ? checked((int)info.NumberOfLinks) : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
}
