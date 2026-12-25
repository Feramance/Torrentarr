namespace Torrentarr.Core.Configuration;

/// <summary>
/// qBittorrent hierarchical category path helpers (qBitrr category_paths.py parity).
/// </summary>
public static class CategoryPathHelper
{
    public const char Separator = '/';

    public static string NormalizeCategory(object? value)
    {
        if (value is null)
            return "";
        var s = value.ToString()?.Trim() ?? "";
        if (s.Length == 0)
            return "";
        var parts = s.Split(Separator)
            .Select(seg => seg.Trim())
            .Where(seg => seg.Length > 0);
        return string.Join(Separator, parts);
    }

    public static IReadOnlyList<string> SplitCategory(string value)
    {
        var norm = NormalizeCategory(value);
        return norm.Length == 0 ? Array.Empty<string>() : norm.Split(Separator);
    }

    public static IReadOnlyList<string> CategoryParents(string value)
    {
        var parts = SplitCategory(value);
        if (parts.Count < 2)
            return Array.Empty<string>();
        return Enumerable.Range(1, parts.Count - 1)
            .Select(i => string.Join(Separator, parts.Take(i)))
            .ToList();
    }

    public static bool IsSubcategoryOf(string child, string parent)
    {
        var c = NormalizeCategory(child);
        var p = NormalizeCategory(parent);
        if (c.Length == 0 || p.Length == 0 || string.Equals(c, p, StringComparison.Ordinal))
            return false;
        return c.StartsWith(p + Separator, StringComparison.Ordinal);
    }

    public static bool HasSubcategorySeparator(object? value)
        => (value?.ToString() ?? "").Contains(Separator);

    /// <summary>
    /// Returns the configured key that owns <paramref name="category"/> (or null).
    /// With <paramref name="prefix"/> false: exact match after normalization.
    /// With <paramref name="prefix"/> true: longest configured ancestor wins.
    /// </summary>
    public static string? MatchesConfigured(string category, IEnumerable<string> configured, bool prefix = false)
        => MatchesObserved(NormalizeCategory(category), configured, prefix);

    /// <summary>Special-category commands use the configured native name, never a normalized alias.</summary>
    public static string SpecialCategoryTarget(string? configured)
        => string.IsNullOrWhiteSpace(configured) ? "" : configured;

    public static bool MatchesSpecialCategory(string? category, string? configured)
        => !string.IsNullOrEmpty(category) && string.Equals(category, SpecialCategoryTarget(configured), StringComparison.Ordinal);

    /// <summary>Match a raw native category without treating distinct case or whitespace as aliases.</summary>
    public static string? MatchesObserved(string? category, IEnumerable<string> configured, bool prefix = false)
    {
        if (string.IsNullOrEmpty(category)) return null;
        string? best = null;
        foreach (var raw in configured)
        {
            var key = NormalizeCategory(raw);
            if (key.Length == 0) continue;
            if (string.Equals(category, key, StringComparison.Ordinal)) return key;
            if (prefix && category.StartsWith(key + Separator, StringComparison.Ordinal)
                && (best == null || key.Length > best.Length))
                best = key;
        }

        return best;
    }

    // Stock qBit allows internal whitespace in a segment. Preserve that literal native identity;
    // only legacy invalid separators retain the historic normalization behavior.
    public static string SeedingOverrideCategory(string? name)
    {
        var raw = name?.Trim() ?? "";
        return raw.StartsWith(Separator) || raw.EndsWith(Separator) || raw.Contains("//", StringComparison.Ordinal)
            || raw.Contains('\\') ? NormalizeCategory(raw) : raw;
    }

    private static bool MatchesSeedingCategory(string category, string key, bool descendants)
        => key.Length > 0 && (category.Equals(key, StringComparison.Ordinal)
            || descendants && category.StartsWith(key + Separator, StringComparison.Ordinal));

    public static CategorySeedingCategoryOverride? FindSeedingOverride(
        CategorySeedingConfig defaults, string? category, bool matchSubcategories)
    {
        if (string.IsNullOrWhiteSpace(category)) return null;
        CategorySeedingCategoryOverride? best = null;
        var bestLength = 0;
        foreach (var rule in defaults.Categories)
        {
            var key = SeedingOverrideCategory(rule.Name);
            if (key == category) return rule;
            if (key.Length > bestLength && MatchesSeedingCategory(category, key, matchSubcategories))
            {
                best = rule;
                bestLength = key.Length;
            }
        }
        return best;
    }

    public static bool HasAmbiguousSeedingProtection(CategorySeedingConfig defaults, string? category, bool matchSubcategories)
    {
        if (string.IsNullOrWhiteSpace(category) || defaults.Categories.Count == 0) return false;
        static bool Protective(CategorySeedingCategoryOverride rule) => rule.Protection != null || rule.RemoveTorrent == -1;
        var resolved = FindSeedingOverride(defaults, category, matchSubcategories);
        if (resolved != null)
        {
            var key = SeedingOverrideCategory(resolved.Name);
            var sameKey = defaults.Categories.Where(rule => SeedingOverrideCategory(rule.Name) == key).ToArray();
            if (sameKey.Length > 1 && sameKey.Any(Protective)) return true;
            if (key == category) return false;
        }

        // A legacy normalized alias could previously carry HnR or a removal veto. Do not lose that
        // safeguard by guessing the weaker policy when no exact native override resolves the ambiguity.
        var normalized = NormalizeCategory(category);
        return defaults.Categories.Where(Protective).Any(rule =>
        {
            var key = SeedingOverrideCategory(rule.Name);
            var alias = NormalizeCategory(key);
            return MatchesSeedingCategory(normalized, alias, matchSubcategories)
                && !MatchesSeedingCategory(category, key, matchSubcategories);
        });
    }

    public static IReadOnlyList<(string Parent, string Child)> FindOverlapConflicts(IEnumerable<string> configured)
    {
        var items = configured
            .Select(NormalizeCategory)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var outList = new List<(string, string)>();
        foreach (var parent in items)
        {
            foreach (var child in items)
            {
                if (string.Equals(parent, child, StringComparison.Ordinal))
                    continue;
                if (IsSubcategoryOf(child, parent))
                    outList.Add((parent, child));
            }
        }

        return outList;
    }

    public static bool CategoryEquals(string? a, string? b)
        => string.Equals(NormalizeCategory(a), NormalizeCategory(b), StringComparison.Ordinal);
}
