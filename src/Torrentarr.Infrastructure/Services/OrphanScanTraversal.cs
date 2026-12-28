using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

internal readonly record struct OrphanScanEntry(string Path, bool IsDirectory, PathMappingConfig Mapping, bool InspectionFailed = false)
{
    // NUL cannot occur in a filesystem name. Existing absolute file cursors need no migration.
    internal string Position => IsDirectory ? "\0" + Path : Path;
}

internal static class OrphanScanTraversal
{
    private static string Prefix(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
    private static (string Path, bool Directory) Parse(string cursor) => cursor.StartsWith('\0') ? (cursor[1..], true) : (cursor, false);

    private static int Compare(string left, string right)
    {
        var a = Parse(left); var b = Parse(right);
        if (a.Directory && b.Path.StartsWith(Prefix(a.Path), StringComparison.Ordinal)) return 1;
        if (b.Directory && a.Path.StartsWith(Prefix(b.Path), StringComparison.Ordinal)) return -1;
        return string.CompareOrdinal(a.Directory ? Prefix(a.Path) : a.Path, b.Directory ? Prefix(b.Path) : b.Path);
    }

    // Directory markers follow all children; file names retain the original global ordinal ordering.
    internal static IEnumerable<OrphanScanEntry> Read(IReadOnlyList<PathMappingConfig> mappings, string previous,
        Func<string, bool> skipDirectory, Action<string, string> verifyDirectory, Action checkBudget,
        Func<string, IEnumerable<FileSystemInfo>>? readEntries = null)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false, ReturnSpecialDirectories = false };
        readEntries ??= path => new DirectoryInfo(path).EnumerateFileSystemInfos("*", options);
        IEnumerable<OrphanScanEntry> ReadDirectory(string path, PathMappingConfig mapping, bool root = false)
        {
            checkBudget();
            var marker = new OrphanScanEntry(path, true, mapping);
            if (Compare(marker.Position, previous) <= 0 || skipDirectory(path)) yield break;
            List<OrphanScanEntry>? children;
            try
            {
                if (!root) verifyDirectory(path, mapping.LocalPath);
                // shortcut: sort immediate names only; very large single flat directories require a filesystem index to resume enumeration itself.
                children = new List<OrphanScanEntry>();
                using var stream = readEntries(path).GetEnumerator();
                while (true)
                {
                    checkBudget();
                    if (!stream.MoveNext()) break;
                    checkBudget();
                    var entry = stream.Current;
                    var child = new OrphanScanEntry(entry.FullName, entry is DirectoryInfo, mapping);
                    if (Compare(child.Position, previous) <= 0 || child.IsDirectory && skipDirectory(child.Path)) continue;
                    children.Add(child);
                }
                children.Sort((a, b) => string.CompareOrdinal(a.IsDirectory ? Prefix(a.Path) : a.Path, b.IsDirectory ? Prefix(b.Path) : b.Path));
                checkBudget();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { children = null; }
            if (children == null)
            {
                yield return marker with { InspectionFailed = true };
                yield break;
            }
            foreach (var child in children)
            {
                checkBudget();
                if (child.IsDirectory)
                {
                    foreach (var nested in ReadDirectory(child.Path, mapping)) yield return nested;
                }
                else yield return child;
            }
            if (!root) yield return marker;
        }

        var comparer = Comparer<(string Position, int Root)>.Create((a, b) =>
        {
            var order = Compare(a.Position, b.Position);
            return order != 0 ? order : a.Root.CompareTo(b.Root);
        });
        var queue = new PriorityQueue<(IEnumerator<OrphanScanEntry> Stream, int Root), (string Position, int Root)>(comparer);
        // Disjoint roots have disjoint ordinal ranges. Open a later root only when its range could precede the next entry.
        var roots = mappings.Select((mapping, index) => (Mapping: mapping, Index: index, Prefix: Prefix(Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapping.LocalPath)))))
            .OrderBy(item => item.Prefix, StringComparer.Ordinal).ThenBy(item => item.Index).ToArray();
        var opened = new List<IEnumerator<OrphanScanEntry>>(); var nextRoot = 0;
        try
        {
            while (queue.Count != 0 || nextRoot < roots.Length)
            {
                checkBudget();
                if (nextRoot < roots.Length && (!queue.TryPeek(out _, out var first)
                    || Compare(roots[nextRoot].Prefix, first.Position) <= 0))
                {
                    var next = roots[nextRoot++];
                    var stream = ReadDirectory(Path.TrimEndingDirectorySeparator(Path.GetFullPath(next.Mapping.LocalPath)), next.Mapping, root: true).GetEnumerator();
                    opened.Add(stream);
                    if (stream.MoveNext()) queue.Enqueue((stream, next.Index), (stream.Current.Position, next.Index));
                    continue;
                }
                var current = queue.Dequeue();
                yield return current.Stream.Current;
                if (current.Stream.MoveNext()) queue.Enqueue(current, (current.Stream.Current.Position, current.Root));
            }
        }
        finally { foreach (var stream in opened) stream.Dispose(); }
    }
}
