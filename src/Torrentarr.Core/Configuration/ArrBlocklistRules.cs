using System.Text.RegularExpressions;
using Tomlyn.Model;

namespace Torrentarr.Core.Configuration;

/// <summary>Stable opt-in queue rejection rules; upstream provenance in docs/configuration/arr/blocklist-rules.md.</summary>
public static class ArrBlocklistRules
{
    private const string CustomFormatUpgrade = "Not a Custom Format upgrade";
    private const string CustomFormatId = "arr-rule:custom-format-upgrade";
    private const string RulePrefix = "arr-rule:";
    private const string ExactPrefix = "arr-exact:";
    internal const string FormatKey = "ArrBlocklistSelectionsVersion";
    private const StringComparison MessageComparison = StringComparison.OrdinalIgnoreCase;
    private static readonly string[] All = ["radarr", "sonarr", "lidarr", "readarr"];
    private static readonly string[] Video = ["radarr", "sonarr"];
    private static readonly string[] Sonarr = ["sonarr"];
    private static readonly string[] Radarr = ["radarr"];
    private static readonly string[] Lidarr = ["lidarr"];
    private static readonly string[] Readarr = ["readarr"];
    private static readonly string[] AudioBook = ["lidarr", "readarr"];
    private static readonly string[] VideoMusic = ["radarr", "sonarr", "lidarr"];

    private sealed record Rule(ArrBlocklistOption Option, string? Exact, Regex? Pattern = null, string[]? OlderExact = null);
    private static Rule Exact(string id, string message, string[] kinds, params string[] olderMessages)
        => new(new("arr-rule:" + id, message, kinds), message, OlderExact: olderMessages);
    private static Rule Template(string id, string message, string[] kinds, string? olderMessage = null, params string[] alternateWordings)
    {
        // Match a whole known upstream template, not text merely containing a keyword.
        static string Pattern(string template) => string.Join("[^\\r\\n]*", Regex.Split(template, @"\{[^{}]+\}").Select(Regex.Escape));
        var pattern = "\\A(?:" + string.Join("|", alternateWordings.Prepend(message).Select(Pattern)) + ")\\z";
        return new(new("arr-rule:" + id, message, kinds), olderMessage, new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
    }

    private static readonly Rule[] Rules =
    [
        new(new(CustomFormatId, "Not a Custom Format upgrade (including score comparisons)", Video), null),
        Exact("sample", "Sample", Video),
        Exact("sample-indeterminate", "Unable to determine if file is a sample", Video),
        Exact("invalid-episode", "Invalid season or episode", Sonarr),
        Exact("invalid-movie", "Invalid movie", Radarr),
        Exact("unknown-series", "Unknown Series", Sonarr),
        Exact("unknown-movie", "Unknown Movie", Radarr),
        Exact("unknown-artist", "Unknown Artist", Lidarr),
        Exact("unknown-author", "Unknown Author", Readarr),
        Template("unknown-series-file", "Unknown Series for file: {file}", Sonarr),
        Template("unknown-movie-file", "Unknown Movie for file: {file}", Radarr),
        Template("unknown-artist-file", "Unknown Artist for file: {file}", Lidarr),
        Template("unknown-author-file", "Unknown Author for file: {file}", Readarr),
        Template("ambiguous-series", "Matches multiple series: {series}", Sonarr),
        Template("ambiguous-series-import", "Unable to import automatically. Matches multiple series: {series}", Sonarr, null, "Unable to import automatically, found multiple series: {series}"),
        Exact("invalid-video-filename", "Invalid video file, filename starts with '._'", Video),
        Exact("invalid-music-filename", "Invalid music file, filename starts with '._'", AudioBook),
        Exact("file-locked", "Locked file, try again later", All),
        Exact("series-folder-import", "Import path is mapped to a series folder", Sonarr),
        Exact("movie-folder-import", "Import path is mapped to a movie folder", Radarr),
        Exact("artist-folder-import", "Import path is mapped to an artist folder", Lidarr),
        Exact("archive-file", "Found archive file, might need to be extracted", VideoMusic),
        Template("dangerous-file", "Caution: Found potentially dangerous file with extension: {extension}", Radarr, "Caution: Found potentially dangerous file"),
        Template("executable-file", "Caution: Found executable file with extension: '{extension}'", ["radarr", "lidarr"], "Caution: Found executable file"),
        Exact("no-audio", "No audio tracks detected", Video),
        Exact("unable-to-parse-file", "Unable to parse file", All),
        Exact("unexpected-file-error", "Unexpected error processing file", All),
        Exact("unpacking", "File is still being unpacked", All),
        Exact("free-space", "Not enough free space", All),
        Template("episode-quality", "Not an upgrade for existing episode file(s). Existing quality: {quality}. New Quality {quality}.", Sonarr, "Not an upgrade for existing episode file(s)", "Not an upgrade for existing episode file(s). New Quality is {quality}"),
        Template("movie-quality", "Not an upgrade for existing movie file. Existing quality: {quality}. New Quality {quality}.", Radarr, "Not an upgrade for existing movie file(s)", "Not an upgrade for existing movie file. New Quality is {quality}", "Not a quality upgrade for existing movie file(s)"),
        Exact("episode-revision", "Not a quality revision upgrade for existing episode file(s)", Sonarr),
        Exact("episode-language-legacy", "Not a language upgrade for existing episode file(s)", Sonarr),
        Exact("movie-revision", "Not a quality revision upgrade for existing movie file(s)", Radarr),
        Template("episode-imported-at", "Episode file already imported at {date}", Sonarr),
        Template("movie-imported-at", "Movie file already imported at {date}", Radarr),
        Exact("episode-imported", "Episode has already been imported", Sonarr),
        Exact("movie-imported", "Movie has already been imported", Radarr),
        Exact("episode-partial-season", "Partial season packs are not supported", Sonarr),
        Exact("episode-extra", "Extras are not supported", Sonarr),
        Exact("episode-absolute-number", "Episode does not have an absolute episode number and recently aired", Sonarr),
        Template("episode-season-mismatch", "File is in a season {season} folder, but its absolute episode number maps to a different season. Manually import", Sonarr),
        Exact("episode-multi-season", "Unable to determine season of file in multi-season pack. Review file name or manually import", Sonarr),
        Exact("multi-season-download", "Multi-season download, unable to import automatically", Sonarr),
        Exact("episode-full-season", "Single episode file contains all episodes in seasons. Review file name or manually import", Sonarr, "Single episode file contains all episodes in seasons"),
        Template("episode-unexpected-season-legacy", "Season number {season} was unexpected considering the folder name {folder}", Sonarr),
        Exact("episode-split", "Single episode split into multiple files", Sonarr),
        Exact("episode-title-missing", "Episode does not have a title and recently aired", Sonarr),
        Exact("episode-title-tba", "Episode has a TBA title and recently aired", Sonarr),
        Exact("episode-existing-more", "Episode file on disk contains more episodes than this file contains", Sonarr),
        Exact("episode-unverified-mapping", "This show has individual episode mappings on TheXEM but the mapping for this episode has not been confirmed yet by their administrators. TheXEM needs manual input.", Sonarr),
        Exact("episode-not-selected", "Episodes not selected", Sonarr),
        Template("episode-missing-in-release", "Episode {episode} was not found in the grabbed release: {release}", Sonarr),
        Template("episodes-missing-in-release", "Episodes {episodes} were not found in the grabbed release: {release}", Sonarr),
        Template("episode-unexpected", "Episode {episode} was unexpected considering the {folder} folder name", Sonarr),
        Template("episodes-unexpected", "Episodes {episodes} were unexpected considering the {folder} folder name", Sonarr),
        Template("movie-missing-in-release", "Movie {movie} was not found in the grabbed release: {release}", Radarr),
        Exact("movie-multipart", "File is suspected multi-part file, Radarr doesn't support this", Radarr, "File is suspected multi-part file, Radarr doesn't support"),
        Template("dangerous-extension", "Caution: Found potentially dangerous file with extension: {extensions}", Sonarr, "Caution: Found potentially dangerous file"),
        Template("executable-extension", "Caution: Found executable file with extension: {extensions}", Sonarr, "Caution: Found executable file", "Caution: Found executable file with extension: '{extension}'"),
        Template("rejected-extension", "Caution: Found file with user defined rejected extension: {extensions}", Sonarr, null, "Caution: Found file with user defined rejected extension: '{extension}'", "Caution: Found executable file with user defined rejected extension: '{extension}'"),
        Template("unsupported-video-extension", "Invalid video file, unsupported extension: '{extension}'", Video),
        Exact("album-upgrade", "Not an upgrade for existing album file(s)", Lidarr),
        Exact("track-upgrade", "Not an upgrade for existing track file(s)", Lidarr),
        Template("track-quality", "Not an upgrade for existing track file(s). New Quality is {quality}", Lidarr),
        Exact("track-preferred-word-legacy", "Not a preferred word upgrade for existing track file(s)", Lidarr),
        Exact("book-preferred-word-legacy", "Not a preferred word upgrade for existing book file(s)", Readarr),
        Exact("book-upgrade", "Not an upgrade for existing book file(s)", Readarr),
        Exact("album-not-requested", "Album release not requested", Lidarr),
        Exact("album-multiple-versions", "Multiple versions of an album not supported", Lidarr),
        Exact("tracks-no-match", "No tracks matched", Lidarr),
        Exact("tracks-fewer", "Has fewer tracks than existing release", Lidarr),
        Exact("tracks-missing", "Has missing tracks", Lidarr),
        Exact("tracks-unmatched", "Has unmatched tracks", Lidarr),
        Exact("track-existing-more", "Track file on disk contains more tracks than this file contains", Lidarr),
        Exact("book-same-size", "Has the same filesize as existing file", Readarr),
        Template("album-imported-at", "Album already imported at {date}", Lidarr),
        Template("book-imported-at", "Book already imported at {date}", Readarr),
        Exact("track-imported", "Track has already been imported", Lidarr),
        Exact("book-imported", "Book has already been imported", Readarr),
        Template("worst-track-match", "Worst track match: {score} vs {threshold} {reasons}", Lidarr),
        Template("track-match", "Track match is not close enough: {score} vs {threshold} {reasons}", Lidarr),
        Template("album-match", "Album match is not close enough: {score} vs {threshold} {reasons}", Lidarr),
        Template("book-match", "Book match is not close enough: {score} vs {threshold} {reasons}", Readarr),
        Template("album-parse", "Couldn't parse album from: {file}", Lidarr),
        Template("track-parse", "Couldn't parse track from: {file}", Lidarr),
        Template("album-similar", "Couldn't find similar album for {release}", Lidarr),
        Template("book-parse", "Couldn't parse book from: {file}", Readarr),
        Template("book-similar", "Couldn't find similar book for {release}", Readarr),
        Exact("artist-add-failed", "Failed to add missing artist", Lidarr),
        Exact("album-add-failed", "Failed to add missing album", Lidarr),
        Exact("author-add-failed", "Failed to add missing author", Readarr),
        Exact("book-add-failed", "Failed to add missing book", Readarr),
        Exact("unable-process-file", "Unable to process file", Lidarr),
        Template("artist-root", "Destination artist folder {path} is not in a Root Folder", Lidarr),
        Template("author-root", "Destination author folder {path} is not in a Root Folder", Readarr),
        Template("destination-root", "Destination folder {path} is not in a Root Folder", AudioBook),
        Exact("episode-import-root", "Failed to import episode, Root folder missing.", Sonarr),
        Exact("movie-import-root", "Failed to import movie, Root folder missing.", Radarr),
        Exact("track-import-root", "Failed to import track, Root folder missing.", Lidarr),
        Exact("book-import-root", "Failed to import book, root folder missing.", Readarr),
        Exact("episode-destination-exists", "Failed to import episode, Destination already exists.", Sonarr),
        Exact("movie-destination-exists", "Failed to import movie, Destination already exists.", Radarr),
        Exact("track-destination-exists", "Failed to import track, Destination already exists.", Lidarr),
        Exact("book-destination-exists", "Failed to import book, destination already exists.", Readarr),
        Exact("episode-recycle-failed", "Failed to import episode, unable to move existing file to the Recycle Bin.", Sonarr),
        Exact("movie-recycle-failed", "Failed to import movie, unable to move existing file to the Recycle Bin.", Radarr),
        Exact("track-recycle-failed", "Failed to import track, unable to move existing file to the Recycle Bin.", Lidarr),
        Exact("book-recycle-failed", "Failed to import book, unable to move existing file to the Recycle Bin.", Readarr),
        Exact("episode-permissions", "Failed to import episode due to permission issues.", Sonarr),
        Exact("movie-permissions", "Failed to import movie due to permission issues.", Radarr),
        Exact("track-permissions", "Failed to import track, Permissions error", Lidarr),
        Exact("book-permissions", "Failed to import book, permissions error", Readarr),
        Exact("episode-import-failed", "Failed to import episode", Sonarr),
        Exact("movie-import-failed", "Failed to import movie", Radarr),
        Exact("track-import-failed", "Failed to import track", Lidarr),
        Exact("book-import-failed", "Failed to import book.", Readarr),
        Exact("book-calibre", "Failed to import book, error communicating with Calibre.  Check log for details.", Readarr),
        Template("no-eligible-files", "No files found are eligible for import in {path}", All),
        Exact("unparseable-download", "Unable to parse download, automatic import is not possible.", VideoMusic),
        Exact("no-intermediate-path", "Download doesn't contain intermediate path, Skipping.", All),
        Template("invalid-local-path", "[{path}] is not a valid local path. You may need a Remote Path Mapping.", ["radarr", "lidarr", "readarr"]),
        Template("invalid-local-sonarr-path", "[{path}] is not a valid local path. You may need a Remote Path Mapping. Check the download troubleshooting entry on the wiki for details.", Sonarr, null, "[{path}] is not a valid local path. You may need a Remote Path Mapping."),
        Exact("sonarr-ungrabbed", "Download wasn't grabbed by Sonarr and not in a category, Skipping.", Sonarr),
        Exact("radarr-ungrabbed", "Download wasn't grabbed by Radarr and not in a category, Skipping.", Radarr),
        Exact("sonarr-failed-ungrabbed-legacy", "Download wasn't grabbed by sonarr, skipping", Sonarr),
        Exact("radarr-failed-ungrabbed-legacy", "Download wasn't grabbed by Radarr, skipping", Radarr),
        Exact("sonarr-failed-ungrabbed", "Download has failed wasn't grabbed by Sonarr, skipping automatic download handling", Sonarr),
        Exact("radarr-failed-ungrabbed", "Download has failed wasn't grabbed by Radarr, skipping automatic download handling", Radarr),
        Exact("sonarr-encrypted-ungrabbed", "Download is encrypted and wasn't grabbed by Sonarr, skipping automatic download handling", Sonarr),
        Exact("radarr-encrypted-ungrabbed", "Download is encrypted and wasn't grabbed by Radarr, skipping automatic download handling", Radarr),
        Exact("lidarr-ungrabbed", "Download wasn't grabbed by Lidarr and not in a category, Skipping.", Lidarr),
        Exact("readarr-ungrabbed", "Download wasn't grabbed by Readarr and not in a category, Skipping.", Readarr),
        Exact("readarr-failed-ungrabbed", "Download wasn't grabbed by Readarr, skipping", Readarr),
        Exact("series-title-mismatch", "Series title mismatch; automatic import is not possible. Check the download troubleshooting entry on the wiki for common causes.", Sonarr, "Series title mismatch; automatic import is not possible.", "Series title mismatch, automatic import is not possible."),
        Exact("movie-title-mismatch", "Movie title mismatch, automatic import is not possible. Manual Import required.", Radarr, "Movie title mismatch, automatic import is not possible.", "Movie title mismatch, Manual Import required."),
        Exact("artist-name-mismatch", "Artist name mismatch, automatic import is not possible. Check the download troubleshooting entry on the wiki for common causes.", Lidarr),
        Exact("series-grab-title-mismatch-legacy", "Found matching series via grab history, but release title doesn't match series title. Automatic import is not possible.", Sonarr),
        Exact("series-id-match", "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible. See the FAQ for details.", Sonarr, "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible."),
        Exact("movie-id-match", "Found matching movie via grab history, but release was matched to movie by ID. Manual Import required.", Radarr),
        Exact("unparseable-episode-title", "Unable to parse episodes from title", Sonarr),
        Exact("unparseable-movie-title", "Unable to parse movie from title", Radarr),
        Exact("unparseable-album-title", "Unable to parse albums from title", Lidarr),
        Template("multiple-movies", "Unable to import automatically, found multiple movies: {movies}", Radarr),
        Template("multiple-artists", "Unable to import automatically, found multiple artists: {artists}", Lidarr),
        Exact("episodes-not-imported", "One or more episodes expected in this release were not imported or missing from the release", Sonarr, "One or more episodes expected in this release were not imported or missing"),
        Exact("movies-not-imported", "One or more movies expected in this release were not imported or missing", Radarr),
        Exact("tracks-not-imported", "One or more tracks expected in this release were not imported or missing from the release", Lidarr),
        // Unknown exception text and arbitrary user-supplied strings stay exact-match entries; no catch-all template.
    ];

    public static IReadOnlyList<ArrBlocklistOption> Options { get; } = Rules.Select(rule => rule.Option).ToArray();
    /// <summary>Choices proved by the source of the exact installed Arr release. Never fall back to the cross-version union.</summary>
    public static IReadOnlyList<ArrBlocklistOption> OptionsForVersion(string? arrType, string? version)
    {
        var profile = ArrBlocklistVersionData.Find(arrType, version);
        if (profile == null) return [];
        return Options.Where(option => option.arrKinds.Contains(arrType, StringComparer.OrdinalIgnoreCase)
                && profile.ContainsKey(option.id))
            .Select(option => option with { label = profile[option.id] }).ToArray();
    }

    private static bool Applies(Rule rule, string? arrType) => rule.Option.arrKinds.Contains(arrType, StringComparer.OrdinalIgnoreCase);

    private static bool MatchesExact(Rule rule, string? message) =>
        message != null && (rule.Exact == message || rule.OlderExact?.Contains(message, StringComparer.Ordinal) == true);

    private static string? MediaType(string? arrType) => arrType?.ToLowerInvariant() switch
    {
        "radarr" => "movie",
        "sonarr" => "episode",
        _ => null
    };

    private static string? UpgradeMessage(string? arrType) =>
        MediaType(arrType) is { } media ? $"{CustomFormatUpgrade} for existing {media} file(s)." : null;

    internal static string? RecommendedUpgradeRule(string? arrType) => MediaType(arrType) != null ? CustomFormatId : null;

    private static bool IsUpgradeRule(string media, string? entry)
    {
        if (entry == null) return false;
        var normalized = entry.Trim().TrimEnd('.');
        return normalized.Equals(CustomFormatUpgrade, MessageComparison)
            || normalized.Equals($"{CustomFormatUpgrade} for existing {media} file(s)", MessageComparison)
            || normalized.Equals($"Not a preferred word upgrade for existing {media} file(s)", MessageComparison);
    }

    public static bool EnablesUpgradeRule(string? arrType, IEnumerable<string> entries) =>
        MediaType(arrType) is { } media && entries.Any(entry => entry == CustomFormatId || EquivalentVideoSelection(media, entry) == CustomFormatId);

    public static bool MatchesUpgradeRejection(string? arrType, string? message)
    {
        if (message == null || MediaType(arrType) is not { } media) return false;
        if (IsUpgradeRule(media, message)) return true;

        var prefix = UpgradeMessage(arrType)!;
        if (!message.StartsWith(prefix + " ", MessageComparison)) return false;
        var suffix = message.AsSpan(prefix.Length + 1);
        // Only these upstream templates add dynamic names/scores; arbitrary text isn't a rejection.
        if (!suffix.Contains(") do not improve on Existing: [", MessageComparison)) return false;
        return suffix.StartsWith("New: [", MessageComparison) && suffix.EndsWith(")", StringComparison.Ordinal)
            || suffix.StartsWith("AfterRename: [", MessageComparison)
                && suffix.Contains(") even though BeforeRename: [", MessageComparison)
                && suffix.EndsWith(") did.", MessageComparison);
    }

    public static bool Matches(string? arrType, IEnumerable<string> selected, string? message)
    {
        if (message == null) return false;
        foreach (var choice in selected)
        {
            if (choice?.StartsWith(ExactPrefix, StringComparison.Ordinal) == true)
            {
                if (choice[ExactPrefix.Length..] == message) return true;
                continue;
            }
            var selectedRule = EquivalentSelection(arrType, choice) ?? choice;
            var rule = Rules.FirstOrDefault(r => r.Option.id == selectedRule);
            if (rule == null)
            {
                if (!IsRetiredRuleId(choice) && choice == message) return true;
            }
            else if (Applies(rule, arrType) && (selectedRule == CustomFormatId ? MatchesUpgradeRejection(arrType, message)
                : MatchesExact(rule, message) || rule.Pattern?.IsMatch(message) == true)) return true;
        }
        return false;
    }

    // These are the only fixed upstream warning messages that are emitted as the title of an otherwise empty status message.
    // Other titles contain release or file names, not rejection codes.
    public static bool MatchesTitle(string? arrType, IEnumerable<string> selected, string? title) =>
        title != null && Rules.Any(rule => Applies(rule, arrType)
            && (rule.Option.id is "arr-rule:episodes-not-imported" or "arr-rule:movies-not-imported" or "arr-rule:tracks-not-imported")
            && MatchesExact(rule, title) && selected.Any(choice => choice == rule.Option.id || MatchesExact(rule, choice) || choice == ExactPrefix + title));

    // These are equivalent decisions across the verified Arr versions, not a fuzzy text replacement.
    // Queue messages can outlive an Arr upgrade, so accepting both verified forms is safer than relying on a version probe.
    private static string? EquivalentVideoSelection(string media, string? entry)
    {
        if (IsUpgradeRule("episode", entry) || IsUpgradeRule("movie", entry)) return CustomFormatId;
        return entry switch
        {
            "Not an upgrade for existing episode file(s)" or "Not an upgrade for existing movie file(s)" or "Not a quality upgrade for existing movie file(s)"
                or "arr-rule:episode-quality-legacy" or "arr-rule:movie-quality-legacy"
                or "arr-rule:episode-quality" or "arr-rule:movie-quality" => $"arr-rule:{media}-quality",
            "Not a quality revision upgrade for existing episode file(s)" or "Not a quality revision upgrade for existing movie file(s)"
                or "arr-rule:episode-revision" or "arr-rule:movie-revision" => $"arr-rule:{media}-revision",
            _ => null
        };
    }

    private static bool IsRetiredRuleId(string? entry) => entry is
        "arr-rule:episode-quality-legacy" or "arr-rule:movie-quality-legacy" or "arr-rule:episode-full-season-legacy";

    private static string? EquivalentSelection(string? arrType, string? entry)
    {
        if (MediaType(arrType) is not { } media) return null;
        if (media == "episode" && entry == "arr-rule:episode-full-season-legacy") return "arr-rule:episode-full-season";
        return EquivalentVideoSelection(media, entry);
    }

    private static string Normalize(string? arrType, string entry)
    {
        if (string.IsNullOrEmpty(entry)) return entry;
        if (EquivalentSelection(arrType, entry) is { } equivalent) return equivalent;
        // Preserve arbitrary exact values; only the explicitly verified equivalents above may broaden a known historical wording.
        return Rules.FirstOrDefault(rule => Applies(rule, arrType) && MatchesExact(rule, entry))?.Option.id
            ?? (entry.StartsWith(RulePrefix, StringComparison.Ordinal) && !IsRetiredRuleId(entry) && !Rules.Any(rule => rule.Option.id == entry)
                ? ExactPrefix + entry : entry);
    }

    private static List<string> Normalize(string? arrType, IEnumerable<string> entries)
    {
        var migrated = new List<string>();
        foreach (var entry in entries)
        {
            var value = Normalize(arrType, entry);
            if ((IsRetiredRuleId(value) || Rules.Any(rule => rule.Option.id == value)) && migrated.Contains(value)) continue;
            migrated.Add(value);
        }
        return migrated;
    }

    public static void Normalize(TorrentarrConfig config)
    {
        foreach (var (section, arr) in config.ArrInstances)
            if (arr.ArrErrorCodesToBlocklist != null)
                arr.ArrErrorCodesToBlocklist = Normalize(ArrSectionHelper.ArrTypeFromSectionName(section) ?? arr.Type, arr.ArrErrorCodesToBlocklist);
    }

    internal static bool Migrate(TomlTable root)
    {
        var changed = false;
        foreach (var (section, value) in root)
        {
            var arrType = ArrSectionHelper.ArrTypeFromSectionName(section);
            if (arrType == null || value is not TomlTable arr
                || !arr.TryGetValue("ArrErrorCodesToBlocklist", out var entryList) || entryList is not TomlArray entries) continue;
            var legacy = !arr.TryGetValue(FormatKey, out var format);
            if (!legacy && format is not 1L)
                throw new InvalidDataException($"Unsupported {FormatKey} in '{section}'.");
            // Before IDs existed, even a string identical to a new ID was an exact user message.
            var values = entries.Select(entry => entry?.ToString() ?? "").Select(entry => legacy && (entry.StartsWith(RulePrefix, StringComparison.Ordinal)
                || entry.StartsWith(ExactPrefix, StringComparison.Ordinal)) ? ExactPrefix + entry : entry);
            var migrated = new TomlArray();
            foreach (var entry in Normalize(arrType, values)) migrated.Add(entry);
            if (!legacy && entries.SequenceEqual(migrated)) continue;
            arr["ArrErrorCodesToBlocklist"] = migrated;
            arr[FormatKey] = 1L;
            changed = true;
        }
        return changed;
    }
}

public sealed record ArrBlocklistOption(string id, string label, IReadOnlyList<string> arrKinds);
