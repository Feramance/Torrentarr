namespace Torrentarr.Core.Services;

/// <summary>Lexical client paths, independent of the Torrentarr host's native separators.</summary>
public static class NativeClientPath
{
    public static bool IsWindows(string? path) => path != null &&
        (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
            || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\');

    public static bool TryNormalize(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return false;
        // A leading '/' can be a POSIX path containing literal backslashes. Mixed forward UNC is ambiguous.
        if (path.StartsWith("//", StringComparison.Ordinal) && path.Contains('\\')) return false;
        var windows = IsWindows(path);
        var candidate = windows ? path.Replace('\\', '/') : path;
        if (!candidate.StartsWith('/') && !windows) return false;
        if (candidate.StartsWith("//", StringComparison.Ordinal))
        {
            var unc = candidate[2..].Split('/');
            if (unc.Length < 2 || unc[0].Length == 0 || unc[1].Length == 0 || unc[0] == "?") return false;
        }
        if (candidate.Split('/').Any(part => part is "." or "..")) return false;
        normalized = candidate == "/" || windows && candidate.Length == 3 && candidate[1] == ':'
            ? candidate : candidate.TrimEnd('/');
        return normalized.Length > 0;
    }

    public static bool TryNormalizeRelative(string? path, bool windows, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(path) || path.Contains('\0')) return false;
        var candidate = windows ? path.Replace('\\', '/') : path;
        if (candidate.StartsWith('/') || candidate.Length > 1 && candidate[1] == ':'
            || windows && candidate.Contains(':')
            || candidate.Split('/').Any(part => part is "" or "." or "..")) return false;
        normalized = candidate;
        return true;
    }

    public static bool TryJoin(string? savePath, string? relativeName, out string clientPath)
    {
        clientPath = "";
        if (!TryNormalize(savePath, out var root) || !TryNormalizeRelative(relativeName, IsWindows(savePath), out var relative))
            return false;
        clientPath = root.EndsWith('/') ? root + relative : root + "/" + relative;
        return true;
    }

    public static bool WindowsRepresentableRelative(string relative) => relative.Split('/').All(part =>
        !part.Any(c => c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c))
        && !part.EndsWith('.') && !part.EndsWith(' '));

    public static bool MatchesPrefix(string? path, string? configuredPrefix)
    {
        if (!TryNormalize(path, out var candidate) || !TryNormalize(configuredPrefix, out var prefix)
            || IsWindows(path) != IsWindows(configuredPrefix)) return false;
        var comparison = IsWindows(configuredPrefix) ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidate.Equals(prefix, comparison) || candidate.StartsWith(prefix.EndsWith('/') ? prefix : prefix + "/", comparison);
    }
}
