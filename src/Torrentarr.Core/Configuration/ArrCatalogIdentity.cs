namespace Torrentarr.Core.Configuration;

/// <summary>
/// Resolves catalog route slugs (qBit category or Arr section name) to the
/// <c>ArrInstance</c> values workers stamp in SQLite.
/// </summary>
public static class ArrCatalogIdentity
{
    /// <summary>
    /// Keys that may appear in <c>ArrInstance</c> columns for one catalog slug.
    /// Workers store the ArrInstances dictionary key (e.g. <c>Readarr-Books</c>);
    /// the WebUI passes <c>Category</c> (e.g. <c>readarr-books</c>). Older rows and
    /// tests may use either. qBitrr queries both (<c>_lidarr_instance_keys</c> parity).
    /// </summary>
    public static KeyValuePair<string, ArrInstanceConfig> ResolveInstance(
        IReadOnlyDictionary<string, ArrInstanceConfig> instances, string? categoryOrName)
    {
        var named = instances.FirstOrDefault(pair => string.Equals(pair.Key, categoryOrName, StringComparison.OrdinalIgnoreCase));
        if (named.Key != null) return named;
        var matches = instances.Where(pair => CategoryPathHelper.CategoryEquals(pair.Value.Category, categoryOrName)).Take(2).ToList();
        return matches.Count == 1 ? matches[0] : default;
    }

    public static List<string> QueryKeys(
        IReadOnlyDictionary<string, ArrInstanceConfig>? instances,
        string? categoryOrName)
    {
        if (instances == null) return [categoryOrName ?? ""];
        var instance = ResolveInstance(instances, categoryOrName);
        if (instance.Key == null)
        {
            // Legacy callers may query a catalog slug even when no integration is configured.
            return instances.Values.Any(value => CategoryPathHelper.CategoryEquals(value.Category, categoryOrName))
                ? [] : [categoryOrName ?? ""];
        }
        var keys = new List<string>();
        Add(keys, instance.Key);
        var category = instance.Value.Category;
        // A legacy category alias must not identify a different configured section or category.
        if (!instances.Any(pair => !string.Equals(pair.Key, instance.Key, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(pair.Key, category, StringComparison.OrdinalIgnoreCase)
                || CategoryPathHelper.CategoryEquals(pair.Value.Category, category))))
            Add(keys, category);
        return keys;
    }

    public static List<string> QueryKeys(TorrentarrConfig config, string? categoryOrName)
        => QueryKeys(config.ArrInstances, categoryOrName);

    private static void Add(List<string> keys, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        // Keep original casings. Workers stamp the section key (Readarr-Books);
        // the UI passes Category (readarr-books). Those can be equal ignore-case
        // but SQLite ArrInstance compares are ordinal.
        if (keys.Any(existing => string.Equals(existing, value, StringComparison.Ordinal)))
            return;
        keys.Add(value);
    }
}
