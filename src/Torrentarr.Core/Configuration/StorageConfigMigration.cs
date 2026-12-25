using Tomlyn;
using Tomlyn.Model;
using Torrentarr.Core.Services;

namespace Torrentarr.Core.Configuration;

public static class StorageConfigMigration
{
    public const string DownloadPathNotice = "could not translate the old completed folder to a client download path";
    public const string EnvironmentDownloadPathNotice = "legacy environment download folder cannot be reverse-mapped";
    private const string AmbiguousMonitorNotice = "legacy monitor ownership is ambiguous; the inherited path is disabled for review";
    private const string MissingMonitorNotice = "no unambiguous local monitor path; free-space protection remains disabled until configured";

    public static bool IsFreeSpaceNotice(string notice) => notice is AmbiguousMonitorNotice or MissingMonitorNotice;

    public static string? KeepFreeSpaceProtectionOff(TorrentarrConfig candidate, string field,
        IEnumerable<string> submittedArrayFields)
    {
        if (!submittedArrayFields.Contains(field, StringComparer.OrdinalIgnoreCase))
            return "Submit the client's free-space monitor list to keep protection off.";

        var clients = candidate.QBitInstances.Select(pair => (Field: $"{pair.Key}.FreeSpace", Client: (TorrentClientInstanceConfig)pair.Value))
            .Concat(candidate.TorrentClients.Select(pair => (Field: $"TorrentClient.{pair.Key}.FreeSpace", Client: pair.Value)));
        var client = clients.FirstOrDefault(pair => pair.Field.Equals(field, StringComparison.OrdinalIgnoreCase)).Client;
        if (client?.FreeSpace == null || client.FreeSpace.Any(m => m.Enabled))
            return "Keeping free-space protection off requires a client with no enabled free-space monitors.";

        client.Migration?.Notices?.RemoveAll(IsFreeSpaceNotice);
        return null;
    }

    private static readonly string[] LegacyKeys = ["CompletedDownloadFolder", "FreeSpace", "FreeSpaceFolder", "AutoPauseResume", "FreeSpaceThresholdGB"];
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static bool TryNormalizeLocalPath(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0') || path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "." or "..")) return false;
        try
        {
            if (!Path.IsPathFullyQualified(path)) return false;
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public static bool TryLocalRelativePath(string root, string path, out string relative)
    {
        relative = "";
        if (!TryNormalizeLocalPath(root, out var prefix) || !TryNormalizeLocalPath(path, out var candidate)) return false;
        // UNC roots with or without a final separator identify the same local directory.
        prefix = prefix.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        candidate = candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (candidate.Equals(prefix, Comparison)) return true;
        prefix += Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(prefix, Comparison)) return false;
        relative = candidate[prefix.Length..];
        return true;
    }

    // All callers outside migration compare paths on the Torrentarr host, not on the client.
    public static bool Contains(string root, string path) => TryLocalRelativePath(root, path, out _);

    public static string? LocalDownloadPath(TorrentClientInstanceConfig client)
        => Map(client.DownloadPath, client.Maintenance.PathMappings, reverse: false);

    private static bool WindowsRepresentable(string relative) => relative.Split('/').All(part =>
        !part.Any(c => c is '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c))
        && !part.EndsWith('.') && !part.EndsWith(' '));

    private static string? Map(string? path, List<PathMappingConfig> mappings, bool reverse)
    {
        if (!Usable(path)) return null;
        if (mappings.Count == 0)
            return NativeClientPath.TryNormalize(path, out _) && NativeClientPath.IsWindows(path) == OperatingSystem.IsWindows()
                && TryNormalizeLocalPath(path, out _) ? path : null;
        if (reverse)
        {
            var matches = mappings.Select(m => (Mapping: m, Relative: TryLocalRelativePath(m.LocalPath, path!, out var suffix) ? suffix : null))
                .Where(m => m.Relative != null).ToArray();
            if (matches.Length != 1 || !NativeClientPath.TryNormalize(matches[0].Mapping.ClientPath, out var target)) return null;
            var relative = matches[0].Relative!;
            if (OperatingSystem.IsWindows()) relative = relative.Replace('\\', '/');
            if (relative.Length == 0) return target;
            if (NativeClientPath.IsWindows(target) && !WindowsRepresentable(relative)) return null;
            return NativeClientPath.TryJoin(target, relative, out var mapped) ? mapped : null;
        }
        if (!NativeClientPath.TryNormalize(path, out var source)) return null;
        var matching = mappings.Where(m => NativeClientPath.MatchesPrefix(path, m.ClientPath))
            .Select(m => (Mapping: m, Prefix: NativeClientPath.TryNormalize(m.ClientPath, out var prefix) ? prefix : ""))
            .OrderByDescending(m => m.Prefix.Length).ToArray();
        if (matching.Length == 0 || matching.Length > 1 && matching[0].Prefix.Length == matching[1].Prefix.Length) return null;
        var match = matching[0];
        if (!TryNormalizeLocalPath(match.Mapping.LocalPath, out var localRoot)) return null;
        var suffixPath = source[match.Prefix.Length..].TrimStart('/');
        if (OperatingSystem.IsWindows() && !NativeClientPath.IsWindows(path) && !WindowsRepresentable(suffixPath)) return null;
        var local = Path.Combine(localRoot, suffixPath.Replace('/', Path.DirectorySeparatorChar));
        return TryNormalizeLocalPath(local, out var normalized) && Contains(localRoot, normalized) ? normalized : null;
    }

    private static object? Value(TomlTable table, string key) => table.TryGetValue(key, out var value) ? value : null;
    private static bool Usable(string? path) => !string.IsNullOrWhiteSpace(path) && path != "CHANGE_ME";
    public static TomlTable ReadLegacy(TomlTable root)
    {
        var result = new TomlTable();
        if (root.TryGetValue("Settings", out var value) && value is TomlTable settings)
            foreach (var key in LegacyKeys)
                if (settings.TryGetValue(key, out var field)) result[key] = field;
        return result;
    }

    private static IEnumerable<(string Id, TomlTable Table)> Clients(TomlTable root)
    {
        foreach (var (id, value) in root)
        {
            if ((id.Equals("qBit", StringComparison.OrdinalIgnoreCase) || id.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)) && value is TomlTable legacy)
                yield return (id, legacy);
            if (id == "TorrentClient" && value is TomlTable clients)
                foreach (var entry in clients)
                    if (entry.Value is TomlTable client) yield return (entry.Key, client);
        }
    }

    public static bool Migrate(TomlTable root)
    {
        var settings = ReadLegacy(root);
        if (settings.Count == 0) return false;
        ConvertClients(root, settings);
        if (root["Settings"] is TomlTable table)
            foreach (var key in LegacyKeys) table.Remove(key);
        return true;
    }

    private static TorrentClientInstanceConfig ReadStorage(TomlTable table)
    {
        // Seeding and tracker durations are parsed separately by ConfigurationLoader.
        var storage = new TomlTable();
        foreach (var key in new[] { "DownloadPath", "FreeSpace" })
            if (table.TryGetValue(key, out var value)) storage[key] = value;
        if (table.TryGetValue("Maintenance", out var maintenance))
        {
            if (maintenance is TomlTable fields)
            {
                if (fields.TryGetValue("PathMappings", out var mappings))
                    storage["Maintenance"] = new TomlTable { ["PathMappings"] = mappings };
            }
            else storage["Maintenance"] = maintenance;
        }
        return TomlSerializer.Deserialize<TorrentClientInstanceConfig>(TomlSerializer.Serialize(storage))!;
    }

    private static void ConvertClients(TomlTable root, TomlTable legacy)
    {
        var clients = Clients(root).ToList();
        foreach (var (id, table) in clients)
        {
            // Preserve explicit legacy user intent separately from storage monitor enablement.
            if (!table.ContainsKey("AutoResume") && legacy.TryGetValue("AutoPauseResume", out var autoResume))
                table["AutoResume"] = Convert.ToBoolean(autoResume);
            var client = ReadStorage(table);
            var completed = Value(legacy, "CompletedDownloadFolder")?.ToString();
            var completedUnmapped = false;
            if (clients.Count == 1 && !Usable(client.DownloadPath) && Usable(completed))
            {
                var download = Map(completed, client.Maintenance.PathMappings, reverse: true);
                if (download != null) { table["DownloadPath"] = download; client.DownloadPath = download; }
                else { completedUnmapped = true; Warn(id, table, DownloadPathNotice); }
            }
            if (table.ContainsKey("FreeSpace")) continue;
            var path = LocalDownloadPath(client);
            var explicitMonitor = Value(legacy, "FreeSpaceFolder")?.ToString();
            var ambiguous = clients.Count > 1 && !Usable(path) || completedUnmapped && !Usable(explicitMonitor);
            if (clients.Count == 1 || ambiguous)
                path = new[] { explicitMonitor, completed, path }.FirstOrDefault(Usable);
            var validPath = TryNormalizeLocalPath(path, out _);
            var limit = Value(legacy, "FreeSpace")?.ToString() ?? "-1";
            if (!FreeSpaceThreshold.TryParse(limit, out var bytes)) throw new FormatException("Invalid legacy FreeSpace threshold.");
            var enabled = validPath && !ambiguous && bytes > 0 && (!legacy.TryGetValue("AutoPauseResume", out var auto) || Convert.ToBoolean(auto));
            if (bytes < 0)
            {
                var gb = legacy.TryGetValue("FreeSpaceThresholdGB", out var oldGb) ? Convert.ToDouble(oldGb) : 10;
                limit = checked((long)(gb * 1024 * 1024 * 1024)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            table["FreeSpace"] = validPath
                ? new TomlTableArray { new TomlTable { ["Path"] = path!, ["Enabled"] = enabled, ["Limit"] = limit } }
                : new TomlTableArray();
            if (ambiguous && validPath) Warn(id, table, AmbiguousMonitorNotice);
            if (!validPath) Warn(id, table, MissingMonitorNotice);
        }
    }

    internal static string? ApplyEnvironment(TomlTable root, TomlTable legacy, IEnumerable<string> overrides)
    {
        string? failedDownloadPathClient = null;
        var keys = overrides.ToHashSet();
        var clients = Clients(root).ToList();
        foreach (var (id, table) in clients)
        {
            if (keys.Contains("AutoPauseResume")) table["AutoResume"] = Convert.ToBoolean(legacy["AutoPauseResume"]);
            var client = ReadStorage(table);
            if (clients.Count == 1 && keys.Contains("CompletedDownloadFolder"))
            {
                var rootPath = Map(legacy["CompletedDownloadFolder"].ToString(), client.Maintenance.PathMappings, reverse: true);
                if (rootPath != null) { table["DownloadPath"] = rootPath; client.DownloadPath = rootPath; }
                else
                {
                    failedDownloadPathClient = id;
                    Console.Error.WriteLine($"Storage migration [{id}]: {EnvironmentDownloadPathNotice}.");
                }
            }
            if (client.FreeSpace.Count == 0)
            {
                // A failed legacy override must not create an enabled monitor on the wrong filesystem.
                if (failedDownloadPathClient != id || keys.Contains("FreeSpaceFolder")) table.Remove("FreeSpace");
                else table["FreeSpace"] = new TomlTableArray();
            }
            else
            {
                foreach (var monitor in client.FreeSpace)
                {
                    if (keys.Contains("FreeSpace"))
                    {
                        var bytes = FreeSpaceThreshold.Parse(legacy["FreeSpace"]?.ToString());
                        if (bytes >= 0) monitor.Limit = legacy["FreeSpace"].ToString()!;
                        monitor.Enabled = bytes > 0 && (!legacy.TryGetValue("AutoPauseResume", out var enabled) || Convert.ToBoolean(enabled));
                    }
                    if (keys.Contains("AutoPauseResume")) monitor.Enabled = Convert.ToBoolean(legacy["AutoPauseResume"]) && FreeSpaceThreshold.Parse(Value(legacy, "FreeSpace")?.ToString() ?? monitor.Limit) > 0;
                    if (clients.Count == 1 && keys.Contains("FreeSpaceFolder")) monitor.Path = legacy["FreeSpaceFolder"].ToString()!;
                    else if (clients.Count == 1 && failedDownloadPathClient != id && keys.Contains("CompletedDownloadFolder") && !Usable(Value(legacy, "FreeSpaceFolder")?.ToString()))
                        monitor.Path = legacy["CompletedDownloadFolder"].ToString()!;
                }
                table["FreeSpace"] = TomlSerializer.Deserialize<TomlTable>(TomlSerializer.Serialize(client))!["FreeSpace"];
            }
        }
        ConvertClients(root, legacy);
        return failedDownloadPathClient;
    }

    public static string? Validate(TorrentClientInstanceConfig client)
    {
        if (client.FreeSpace == null) return "FreeSpace must be a list.";
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var row in client.FreeSpace)
        {
            if (row == null || !TryNormalizeLocalPath(row.Path, out var normalized))
                return "FreeSpace paths must be absolute local paths without traversal segments.";
            if (!paths.Add(normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))) return "FreeSpace contains a duplicate path.";
            if (!FreeSpaceThreshold.TryParse(row.Limit, out var limit) || limit < 0) return "FreeSpace limits must be nonnegative integers with an optional K, M, G, or T suffix.";
        }
        return null;
    }

    private static void Warn(string id, TomlTable client, string message)
    {
        if (!client.TryGetValue("Migration", out var value)) client["Migration"] = value = new TomlTable();
        var migration = value as TomlTable ?? throw new InvalidDataException("Migration must be a table.");
        if (!migration.TryGetValue("Notices", out var noticesValue)) migration["Notices"] = noticesValue = new TomlArray();
        var notices = noticesValue as TomlArray ?? throw new InvalidDataException("Migration.Notices must be a list.");
        if (!notices.Contains(message)) notices.Add(message);
        Console.Error.WriteLine($"Storage migration [{id}]: {message}.");
    }
}
