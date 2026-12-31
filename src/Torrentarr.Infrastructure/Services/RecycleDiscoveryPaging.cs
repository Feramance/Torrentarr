using Newtonsoft.Json;

namespace Torrentarr.Infrastructure.Services;

// A scheduling bookmark only: no cursor or prior page can authorize a mutation.
internal sealed record RecycleDiscoveryPosition(string Scope, string RootAfter = "", string Category = "", string ChildAfter = "", int RootFailures = 0)
{
    internal static RecycleDiscoveryPosition Read(string raw, string scope)
    {
        if (raw.Length == 0) return new(scope);
        var cursor = JsonConvert.DeserializeObject<RecycleDiscoveryPosition>(raw)
            ?? throw new InvalidDataException("Invalid recycle discovery cursor.");
        if (cursor.RootAfter == null || cursor.Category == null || cursor.ChildAfter == null || cursor.RootFailures is < 0 or > 3)
            throw new InvalidDataException("Invalid recycle discovery cursor.");
        return cursor.Scope == scope ? cursor : new(scope);
    }

    internal string Save() => RootAfter.Length == 0 && Category.Length == 0 && RootFailures == 0 ? "" : JsonConvert.SerializeObject(this);
}

internal static class RecycleDiscoveryPaging
{
    internal const int PageSize = 128;

    // Directory enumeration order is unspecified. A bounded lexical selection
    // proves the next page only after completing the cheap raw names listing.
    internal static (string[] Paths, bool More) Page(IEnumerable<string> paths, string after, Func<string, bool> eligible,
        Action check, int capacity = PageSize)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var selected = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            check();
            if (StringComparer.Ordinal.Compare(path, after) <= 0 || !eligible(path)) continue;
            if (selected.Add(path) && selected.Count > capacity + 1) selected.Remove(selected.Max!);
        }
        check();
        return (selected.Take(capacity).ToArray(), selected.Count > capacity);
    }
}
