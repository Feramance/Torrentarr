using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class PathMappingService : IPathMappingService
{
    private static StringComparison LocalComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string? MapToLocal(string clientPath, IReadOnlyList<PathMappingConfig> mappings)
        => Resolve(clientPath, mappings).LocalPath;

    public PathMappingResult Resolve(string clientPath, IReadOnlyList<PathMappingConfig> mappings)
    {
        if (mappings.Count == 0) return new(null, "missing-mapping", "No explicit path mapping is configured.");
        if (!NativeClientPath.TryNormalize(clientPath, out var normalized))
            return new(null, "unsafe-path", "Client file path must be absolute and cannot contain traversal segments.");
        var windows = NativeClientPath.IsWindows(clientPath);
        PathMappingConfig? match = null;
        var matchPrefix = "";
        var ambiguous = false;
        foreach (var mapping in mappings)
        {
            if (string.IsNullOrWhiteSpace(mapping.ClientPath) || NativeClientPath.IsWindows(mapping.ClientPath) != windows
                || !NativeClientPath.TryNormalize(mapping.ClientPath, out var prefix)) continue;
            if (!NativeClientPath.MatchesNormalizedPrefix(normalized, prefix, windows)) continue;
            if (prefix.Length < matchPrefix.Length) continue;
            if (prefix.Length == matchPrefix.Length) { ambiguous = true; continue; }
            match = mapping;
            matchPrefix = prefix;
            ambiguous = false;
        }
        if (match == null) return new(null, "unmatched-prefix", "No configured client prefix matches this file path.");
        if (ambiguous) return new(null, "invalid-mapping", "Multiple mappings match the same client prefix.");
        if (!Path.IsPathFullyQualified(match.LocalPath))
            return new(null, "invalid-mapping", "Mappings require absolute client and local roots.", match.LocalPath);
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(match.LocalPath));
            var suffix = normalized[matchPrefix.Length..].TrimStart('/');
            // Windows cannot represent POSIX literal separators or other invalid native filename characters.
            if (OperatingSystem.IsWindows() && !windows
                && suffix.Split('/').Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                    || part.EndsWith('.') || part.EndsWith(' ')))
                return new(null, "unsafe-path", "The client path cannot be represented on this host.", root);
            var candidate = Path.GetFullPath(Path.Combine(root, suffix.Replace('/', Path.DirectorySeparatorChar)));
            return IsSafeDescendant(candidate, root)
                ? new(candidate, LocalRoot: root)
                : new(null, "unsafe-path", "Mapped path escapes its configured root.", root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(null, "invalid-mapping", "Mapping contains an invalid filesystem path.", match.LocalPath);
        }
    }

    public IReadOnlyList<string> Validate(IReadOnlyList<PathMappingConfig> mappings)
    {
        var errors = new List<string>();
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in mappings)
        {
            if (!NativeClientPath.TryNormalize(mapping.ClientPath, out var prefix)
                || !Path.IsPathFullyQualified(mapping.LocalPath))
            {
                errors.Add("Path mappings require absolute ClientPath and LocalPath roots without traversal.");
                continue;
            }
            var key = NativeClientPath.IsWindows(mapping.ClientPath) ? prefix.ToUpperInvariant() : prefix;
            if (!prefixes.Add(key)) errors.Add($"Duplicate or ambiguous client path mapping: {mapping.ClientPath}");
            var error = ValidateLocalPath(mapping.LocalPath, mapping.LocalPath);
            if (error != null) errors.Add($"{error} Local root: {mapping.LocalPath}");
        }
        return errors;
    }

    public string? ValidateLocalPath(string path, string root, bool requireFile = false)
        => ValidateLocalPath(path, root, requireFile, inspectRoot: true);

    // Only for orphan preview inventory bracketed by full mapping validation; per-path ancestor checks remain mandatory.
    internal string? ValidateLocalPathAfterRootInspection(string path, string root, bool requireFile = false)
        => ValidateLocalPath(path, root, requireFile, inspectRoot: false);

    private string? ValidateLocalPath(string path, string root, bool requireFile, bool inspectRoot)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path) || !IsSafeDescendant(path, root))
                return "unsafe-path";
            if (inspectRoot)
            {
                if (!Directory.Exists(root)) return "inaccessible-local-root";
                // Probe enumeration so an existing but unreadable mount is not treated as usable.
                using (var entries = Directory.EnumerateFileSystemEntries(root).GetEnumerator()) entries.MoveNext();
            }
            var current = Path.GetFullPath(path);
            while (current != null)
            {
                if ((File.Exists(current) || Directory.Exists(current))
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return "unsafe-path";
                current = Path.GetDirectoryName(current);
            }
            if (requireFile && !File.Exists(path)) return "missing-file";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "inaccessible-local-root";
        }
    }

    public bool IsSafeDescendant(string candidate, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.GetFullPath(candidate);
        var prefix = Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.Equals(fullRoot, LocalComparison) || fullCandidate.StartsWith(prefix, LocalComparison);
    }

}
