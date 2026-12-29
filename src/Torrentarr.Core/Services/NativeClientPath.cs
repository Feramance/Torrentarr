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
            var unc = candidate.AsSpan(2);
            var serverEnd = unc.IndexOf('/');
            if (serverEnd <= 0 || serverEnd == unc.Length - 1 || unc[serverEnd + 1] == '/'
                || unc[..serverEnd].SequenceEqual("?")) return false;
        }
        if (HasInvalidSegments(candidate, rejectEmpty: false)) return false;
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
            || HasInvalidSegments(candidate, rejectEmpty: true)) return false;
        normalized = candidate;
        return true;
    }

    private static bool HasInvalidSegments(string candidate, bool rejectEmpty)
    {
        var text = candidate.AsSpan();
        foreach (var range in text.Split('/'))
        {
            var segment = text[range];
            if (rejectEmpty && segment.IsEmpty || segment.SequenceEqual(".") || segment.SequenceEqual("..")) return true;
        }
        return false;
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
        return MatchesNormalizedPrefix(candidate, prefix, IsWindows(configuredPrefix));
    }

    // Both paths must already be normalized, with the same native path style.
    public static bool MatchesNormalizedPrefix(string candidate, string prefix, bool windows)
    {
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidate.Equals(prefix, comparison) || candidate.StartsWith(prefix, comparison)
            && (prefix.EndsWith('/') || candidate.Length > prefix.Length && candidate[prefix.Length] == '/');
    }
}
