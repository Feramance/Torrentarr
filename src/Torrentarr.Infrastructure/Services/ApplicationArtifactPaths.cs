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

    internal static IEnumerable<string> Update(string? host, string? configuredWorker, string dataDirectory,
        string? entryAssemblyPath = null, string? baseDirectory = null)
    {
        var result = Path.Combine(dataDirectory, "update-result.json");
        foreach (var path in Generated(dataDirectory, Path.GetFileName(result) + ".new-"))
            yield return path;
        foreach (var path in Generated(dataDirectory, Path.GetFileName(result) + ".", ".tmp"))
            yield return path;
        if (!string.IsNullOrWhiteSpace(entryAssemblyPath))
            foreach (var path in ManagedAssemblyArtifacts(entryAssemblyPath)) yield return path;
        if (!string.IsNullOrEmpty(host) && !IsDotnet(host))
        {
            host = Path.GetFullPath(host);
            if (ExistingArtifact(host) is { } activeHost && !IsDotnet(activeHost)) yield return activeHost;
        }
        else host = null;
        var workerDirectory = baseDirectory ?? (host != null ? Path.GetDirectoryName(host) : Path.GetDirectoryName(entryAssemblyPath));
        if (workerDirectory != null)
        {
            var launch = WorkerProcessSupervisor.ResolveWorkerLaunch(configuredWorker, workerDirectory);
            if (launch.Dll != null)
                foreach (var path in ManagedAssemblyArtifacts(launch.Dll)) yield return path;
            else if (!IsDotnet(launch.Executable))
            {
                foreach (var executable in ExecutableCandidates(launch.Executable))
                {
                    if (ExistingArtifact(executable) is not { } activeWorker || IsDotnet(activeWorker)) continue;
                    yield return activeWorker;
                    if (Path.GetExtension(executable).Equals(".dll", StringComparison.OrdinalIgnoreCase))
                        foreach (var path in ManagedAssemblyArtifacts(executable)) yield return path;
                    else
                        foreach (var location in new[] { executable, activeWorker }.Distinct(StringComparer.Ordinal))
                            foreach (var path in ManagedAssemblyArtifacts(Path.Combine(Path.GetDirectoryName(location)!, "Torrentarr.Workers.dll")))
                                yield return path;
                }
            }
        }
        if (host == null) yield break;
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
            if (hasUpdateState && ExistingArtifact(target) is { } updateTarget) yield return updateTarget;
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

    private static bool IsDotnet(string executable)
        => Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> ExecutableCandidates(string executable)
    {
        yield return Path.GetFullPath(executable);
        if (!string.IsNullOrEmpty(Path.GetDirectoryName(executable))) yield break;
        // A bare worker command may be resolved through PATH by Process.Start.
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, executable));
            yield return candidate;
            if (OperatingSystem.IsWindows() && !Path.HasExtension(executable)) yield return candidate + ".exe";
        }
    }

    private static IEnumerable<string> ManagedAssemblyArtifacts(string assemblyPath)
    {
        assemblyPath = Path.GetFullPath(assemblyPath);
        if (ExistingArtifact(assemblyPath) is not { } assembly) yield break;
        yield return assembly;
        foreach (var location in new[] { assemblyPath, assembly }.Distinct(StringComparer.Ordinal))
        {
            if (ExistingArtifact(Path.ChangeExtension(location, ".runtimeconfig.json")) is { } runtimeConfig) yield return runtimeConfig;
            if (ExistingArtifact(Path.ChangeExtension(location, ".deps.json")) is not { } manifest) continue;
            yield return manifest;
            foreach (var dependency in DependencyArtifacts(manifest, Path.GetDirectoryName(location)!))
                yield return dependency;
        }
    }

    private static IReadOnlyCollection<string> DependencyArtifacts(string manifest, string directory)
    {
        try
        {
            var identity = RecycleFileIdentity.ReadIndependentFile(manifest)
                ?? throw new IOException("Application dependency evidence is not on a verifiable local filesystem.");
            var lastWrite = File.GetLastWriteTimeUtc(manifest);
            using var stream = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > 4 * 1024 * 1024) throw new IOException("Application dependency evidence exceeds its inspection limit.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) throw new IOException("Application dependency evidence changed during inspection.");
            using var json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            var targetName = root.GetProperty("runtimeTarget").GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(targetName)) throw new IOException("Application dependency evidence has no active runtime target.");
            var target = root.GetProperty("targets").GetProperty(targetName);
            var candidates = new HashSet<string>(StringComparer.Ordinal);
            var inspected = 0;
            foreach (var library in target.EnumerateObject())
                foreach (var kind in new[] { "runtime", "native", "resources", "runtimeTargets" })
                {
                    if (!library.Value.TryGetProperty(kind, out var assets)) continue;
                    foreach (var asset in assets.EnumerateObject())
                    {
                        if (++inspected > 4096) throw new IOException("Application dependency inspection reached its limit.");
                        var parts = AssetPathParts(asset.Name);
                        if (parts[^1] == "_._") continue;
                        // SDK builds/publishes retain native runtime paths, but flatten managed assets.
                        candidates.Add(Path.Combine(directory, Path.Combine(parts)));
                        candidates.Add(Path.Combine(directory, parts[^1]));
                        if (asset.Value.TryGetProperty("locale", out var locale))
                        {
                            var culture = AssetPathParts(locale.GetString() ?? "");
                            if (culture.Length != 1) throw new IOException("Invalid application dependency resource locale.");
                            candidates.Add(Path.Combine(directory, culture[0], parts[^1]));
                        }
                    }
                }
            if (RecycleFileIdentity.ReadIndependentFile(manifest) != identity || File.GetLastWriteTimeUtc(manifest) != lastWrite)
                throw new IOException("Application dependency evidence changed during inspection.");
            return candidates.Select(ExistingArtifact).OfType<string>().ToArray();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException)
        { throw new IOException("Application dependency evidence could not be verified.", ex); }
    }

    private static string[] AssetPathParts(string path)
    {
        var parts = path.Split('/');
        if (parts.Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."
            || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(['\\', ':']) >= 0
            || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("Invalid application dependency asset path.");
        return parts;
    }

    private static string? ExistingArtifact(string path)
    {
        if (!Exists(path)) return null;
        FileSystemInfo file = new FileInfo(path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            file = file.ResolveLinkTarget(returnFinalTarget: true)
                ?? throw new IOException("An active application executable link could not be resolved.");
        return file.Attributes.HasFlag(FileAttributes.Directory) ? null : file.FullName;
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
