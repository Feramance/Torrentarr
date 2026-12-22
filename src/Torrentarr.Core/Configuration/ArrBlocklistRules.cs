using Tomlyn.Model;

namespace Torrentarr.Core.Configuration;

public static class ArrBlocklistRules
{
    private const string CustomFormatUpgrade = "Not a Custom Format upgrade";
    private const StringComparison MessageComparison = StringComparison.OrdinalIgnoreCase;

    private static string? MediaType(string? arrType) => arrType?.ToLowerInvariant() switch
    {
        "radarr" => "movie",
        "sonarr" => "episode",
        _ => null
    };

    internal static string? RecommendedUpgradeRule(string? arrType) =>
        MediaType(arrType) is { } media ? $"{CustomFormatUpgrade} for existing {media} file(s)." : null;

    private static bool IsUpgradeRule(string media, string? entry)
    {
        if (entry == null) return false;
        var normalized = entry.Trim().TrimEnd('.');
        return normalized.Equals(CustomFormatUpgrade, MessageComparison)
            || normalized.Equals($"{CustomFormatUpgrade} for existing {media} file(s)", MessageComparison)
            || normalized.Equals($"Not a preferred word upgrade for existing {media} file(s)", MessageComparison);
    }

    public static bool EnablesUpgradeRule(string? arrType, IEnumerable<string> entries) =>
        MediaType(arrType) is { } media && entries.Any(entry => IsUpgradeRule(media, entry));

    public static bool MatchesUpgradeRejection(string? arrType, string? message)
    {
        if (message == null || MediaType(arrType) is not { } media) return false;
        if (IsUpgradeRule(media, message)) return true;

        var prefix = RecommendedUpgradeRule(arrType)!;
        if (!message.StartsWith(prefix + " ", MessageComparison)) return false;
        var suffix = message.AsSpan(prefix.Length + 1);
        // Only these upstream templates add dynamic names/scores; arbitrary text isn't a rejection.
        if (!suffix.Contains(") do not improve on Existing: [", MessageComparison)) return false;
        return suffix.StartsWith("New: [", MessageComparison) && suffix.EndsWith(")", StringComparison.Ordinal)
            || suffix.StartsWith("AfterRename: [", MessageComparison)
                && suffix.Contains(") even though BeforeRename: [", MessageComparison)
                && suffix.EndsWith(") did.", MessageComparison);
    }

    internal static bool Migrate(TomlTable root)
    {
        var changed = false;
        foreach (var (section, value) in root)
        {
            var arrType = ArrSectionHelper.ArrTypeFromSectionName(section);
            if (MediaType(arrType) is not { } media || value is not TomlTable arr
                || !arr.TryGetValue("ArrErrorCodesToBlocklist", out var entryList) || entryList is not TomlArray entries)
                continue;

            var canonical = RecommendedUpgradeRule(arrType)!;
            var migrated = new TomlArray();
            var hasUpgradeRule = false;
            foreach (var entry in entries)
            {
                if (entry is string text && IsUpgradeRule(media, text))
                {
                    if (!hasUpgradeRule) migrated.Add(canonical);
                    hasUpgradeRule = true;
                }
                else migrated.Add(entry);
            }
            if (entries.SequenceEqual(migrated)) continue;
            arr["ArrErrorCodesToBlocklist"] = migrated;
            changed = true;
        }
        return changed;
    }
}
