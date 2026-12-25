using System.Runtime.InteropServices;
using System.Text.Json;

namespace Torrentarr.Infrastructure.Services;

// Exact installation artifacts are reserved independently of user-configured download roots.
internal static class ApplicationArtifactPaths
{
    internal static IEnumerable<string> Probe(string directory)
    {
        var executable = Path.Combine(directory, MediaValidationService.ProbeExecutableName);
        var version = Path.Combine(directory, MediaValidationService.ProbeVersionName);
        if (Exists(executable))
        {
            var binary = new FileInfo(executable);
            if ((binary.Attributes & FileAttributes.ReparsePoint) != 0)
                yield return binary.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    ?? throw new IOException("The configured ffprobe link could not be resolved.");
            else yield return executable;
        }
        if (Exists(version)) yield return version;
        foreach (var path in Generated(directory, ".ffprobe-", Path.GetExtension(MediaValidationService.ProbeExecutableName)))
            yield return path;
        foreach (var path in Generated(directory, Path.GetFileName(version) + ".", ".tmp"))
            yield return path;
    }

    internal static IEnumerable<string> Update(string? host, string? configuredWorker, string dataDirectory)
    {
        var result = Path.Combine(dataDirectory, "update-result.json");
        foreach (var path in Generated(dataDirectory, Path.GetFileName(result) + ".new-"))
            yield return path;
        foreach (var path in Generated(dataDirectory, Path.GetFileName(result) + ".", ".tmp"))
            yield return path;
        if (string.IsNullOrEmpty(host)) yield break;
        host = Path.GetFullPath(host);
        var directory = Path.GetDirectoryName(host)!;
        var platform = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var worker = string.IsNullOrWhiteSpace(configuredWorker)
            ? Path.Combine(directory, $"torrentarr-workers-{platform}-{arch}" + (OperatingSystem.IsWindows() ? ".exe" : ""))
            : Path.GetFullPath(configuredWorker);
        var pending = host + ".update-pending";
        var updateLock = host + ".update-lock";
        var hasUpdateState = Exists(updateLock) || Exists(pending);
        if (Exists(updateLock)) yield return updateLock;
        if (Exists(pending)) yield return pending;
        foreach (var target in new[] { host, worker })
        {
            if (hasUpdateState && Exists(target)) yield return target;
            foreach (var prefix in new[] { ".new-", ".bak-" })
                foreach (var path in Generated(Path.GetDirectoryName(target)!, Path.GetFileName(target) + prefix))
                    yield return path;
        }
        foreach (var path in Generated(directory, Path.GetFileName(pending) + ".new-"))
            yield return path;
        if (ReadPending(pending) is { } journal)
        {
            yield return journal.Worker;
            yield return journal.Worker + ".new-" + journal.Suffix;
            yield return journal.Worker + ".bak-" + journal.Suffix;
        }
    }

    private static (string Worker, string Suffix)? ReadPending(string path)
    {
        if (!Exists(path)) return null;
        try
        {
            var identity = RecycleFileIdentity.ReadIndependentFile(path)
                ?? throw new IOException("The update recovery journal is not on a verifiable local filesystem.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[64 * 1024 + 1];
            var length = stream.ReadAtLeast(bytes, bytes.Length, false);
            if (length == bytes.Length) throw new IOException("The update recovery journal exceeds the inspection limit.");
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length));
            var worker = json.RootElement.GetProperty("WorkerPath").GetString();
            var suffix = json.RootElement.GetProperty("Suffix").GetString();
            if (worker == null || !Path.IsPathFullyQualified(worker) || !Guid.TryParseExact(suffix, "N", out _))
                throw new IOException("The update recovery journal is invalid; orphan cleanup is blocked.");
            if (RecycleFileIdentity.ReadIndependentFile(path) != identity)
                throw new IOException("The update recovery journal changed during inspection.");
            return (Path.GetFullPath(worker), suffix!);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { throw new IOException("The update recovery journal could not be verified.", ex); }
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    private static IEnumerable<string> Generated(string directory, string prefix, string suffix = "")
    {
        if (!Directory.Exists(directory)) yield break;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var inspected = 0;
        foreach (var path in Directory.EnumerateFiles(directory, prefix.IndexOfAny(['*', '?']) >= 0 ? "*" : prefix + "*"))
        {
            if (++inspected > 1024) throw new IOException("Installation artifact inspection reached its limit.");
            var name = Path.GetFileName(path);
            if (name.Length == prefix.Length + 32 + suffix.Length && name.StartsWith(prefix, comparison)
                && name.EndsWith(suffix, comparison) && Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _))
                yield return path;
        }
    }
}
