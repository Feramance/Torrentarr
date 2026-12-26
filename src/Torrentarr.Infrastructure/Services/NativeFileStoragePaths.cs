using Torrentarr.Core.Models;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

internal static class NativeFileStoragePaths
{
    internal sealed record Candidates(string? Expected, IReadOnlyList<string> Possible);

    internal static bool ExistsFile(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("A possible file alias is not a regular file.");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal static string? VerifiedLocalSource(TorrentFileInventoryItem file)
    {
        if (file.NativePathAmbiguous || file.PossibleLocalPaths == null)
            throw new IOException("Native file layout is unverified.");
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var existing = file.PossibleLocalPaths.Distinct(comparison).Where(ExistsFile).ToArray();
        if (existing.Length == 0) return null;
        if (existing.Length == 1 && file.ExpectedLocalPath != null && comparison.Equals(existing[0], file.ExpectedLocalPath))
            return existing[0];
        throw new IOException("Native file layout has competing or unverified physical paths.");
    }

    internal static Candidates? Resolve(string storageRoot, TorrentFileRecord file, NativeFileStorageLayout? layout)
    {
        if (!NativeClientPath.TryNormalizeRelative(file.Name, NativeClientPath.IsWindows(storageRoot), out var raw)) return null;
        var mode = layout?.UnwantedFolder ?? NativeUnwantedFolderMode.Unknown;
        var directoryEnd = raw.LastIndexOf('/');
        var parent = directoryEnd < 0 ? "" : raw[..(directoryEnd + 1)];
        var name = raw[(directoryEnd + 1)..];
        var hidden = parent + ".unwanted/" + name;
        var reverse = parent.EndsWith(".unwanted/", StringComparison.Ordinal)
            && (parent.Length == ".unwanted/".Length || parent[..^".unwanted/".Length].EndsWith('/'))
            ? parent[..^".unwanted/".Length] + name : null;
        var baseNames = new List<string> { raw };
        if (mode == NativeUnwantedFolderMode.LegacyExposed && reverse != null) baseNames.Add(reverse);
        else
        {
            baseNames.Add(hidden);
            if (mode == NativeUnwantedFolderMode.Unknown && reverse != null) baseNames.Add(reverse);
        }
        string? expected = mode switch
        {
            NativeUnwantedFolderMode.Direct or NativeUnwantedFolderMode.LegacyExposed => raw,
            NativeUnwantedFolderMode.Hidden => hidden,
            _ => null
        };
        // Old exposed layouts report the renamed file name directly. Modern layouts
        // hide the incomplete suffix, so only a verified native setting can select it.
        if (expected != null && mode != NativeUnwantedFolderMode.LegacyExposed
            && file.Size > 0 && file.Progress < 1 && !file.IsSeed)
            expected = layout?.AppendIncomplete switch
            {
                true => expected + ".!qB",
                false => expected,
                _ => null
            };
        var possible = new List<string>();
        foreach (var relative in baseNames.SelectMany(path => new[] { path, path + ".!qB" })
            .Distinct(NativeClientPath.IsWindows(storageRoot) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            if (!NativeClientPath.TryJoin(storageRoot, relative, out var path)) return null;
            possible.Add(path);
        }
        if (expected != null)
        {
            if (!NativeClientPath.TryJoin(storageRoot, expected, out var path)) return null;
            expected = path;
        }
        return new(expected, possible);
    }
}
