namespace Torrentarr.Core.Models;

public static class TorrentTags
{
    private const string LegacyPrefix = "qBitrr-";
    private const string Prefix = "torrentarr-";

    public const string Ignored = Prefix + "ignored";
    public const string AllowedSeeding = Prefix + "allowed_seeding";
    public const string AllowedStalled = Prefix + "allowed_stalled";
    public const string FreeSpacePaused = Prefix + "free_space_paused";
    public const string HnrActive = Prefix + "hnr_active";
    public const string Imported = Prefix + "imported";

    public static bool IsLegacy(string tag) => tag.StartsWith(LegacyPrefix, StringComparison.OrdinalIgnoreCase);
    public static string Canonical(string tag) => IsLegacy(tag) ? Prefix + tag[LegacyPrefix.Length..] : tag;

    public static string[] Split(string? tags) =>
        tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    public static bool Equivalent(string left, string right) =>
        Canonical(left).Equals(Canonical(right), StringComparison.OrdinalIgnoreCase);

    public static bool Has(string? tags, string tag) => Split(tags).Any(value => Equivalent(value, tag));

    public static List<string> ForRemoval(string? tags, string tag) => Split(tags)
        .Where(value => Equivalent(value, tag)).Append(tag).Distinct(StringComparer.Ordinal).ToList();

    public static string? MatchAny(string? tags, IEnumerable<string> configured)
    {
        var present = Split(tags).Select(Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return configured.SelectMany(Split).FirstOrDefault(tag => present.Contains(Canonical(tag)));
    }
}
