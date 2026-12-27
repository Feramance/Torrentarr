using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;
using Tomlyn.Syntax;

namespace Torrentarr.Core.Configuration;

internal sealed class TrackerConfigDocument
{
    public List<ScopedTrackerConfig> Trackers { get; set; } = [];
}

internal sealed class TorrentClientConfigDocument
{
    public Dictionary<string, TorrentClientInstanceConfig> TorrentClient { get; init; } = new();
}

/// <summary>
/// Loads configuration from TOML files with backwards compatibility for qBitrr config.toml
/// </summary>
public class ConfigurationLoader
{
    // Bumped only by the release workflow (.bumpversion.cfg). Never edit by hand.
    private const string ReleaseConfigVersion = "7.1.0";
    private static readonly Version ExpectedSchemaVersion = Version.Parse(ReleaseConfigVersion);

    /// <summary>Expected config schema version, owned by the release workflow.</summary>
    public static string ExpectedConfigVersion { get; } = ExpectedSchemaVersion.ToString();

    /// <summary>
    /// TEST USE ONLY. When set by test fixtures, GetDefaultConfigPath() returns this instead of env/defaults.
    /// Ensures the correct config is loaded when the host builds. Must never be set in production —
    /// doing so would redirect config loading to an arbitrary path and is a security/maintainability risk.
    /// </summary>
    public static string? TestConfigPathOverride { get; set; }

    private readonly string _configPath;
    public string ConfigPath => _configPath;

    public ConfigurationLoader(string? configPath = null)
    {
        _configPath = configPath ?? GetDefaultConfigPath();
    }

    public static string GetDefaultConfigPath()
    {
        if (!string.IsNullOrEmpty(TestConfigPathOverride))
            return TestConfigPathOverride;

        // Allow test harnesses and Docker to override the config path via an environment variable
        var envOverride = ReadConfigPathEnv();
        if (!string.IsNullOrEmpty(envOverride))
            return envOverride;

        // Try multiple locations (qBitrr parity, with cwd .config first for first-run from project / install dir)
        var homePath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cwd = Directory.GetCurrentDirectory();

        var possiblePaths = new[]
        {
            Path.Combine(cwd, ".config", "config.toml"),
            Path.Combine(homePath, "config", "config.toml"),
            Path.Combine(homePath, ".config", "qbitrr", "config.toml"),
            Path.Combine(homePath, ".config", "torrentarr", "config.toml"),
            Path.Combine(cwd, "config.toml")
        };

        foreach (var path in possiblePaths)
        {
            if (File.Exists(path))
                return path;
        }

        // Default to first location
        return possiblePaths[0];
    }

    /// <summary>
    /// Directory for SQLite, process logs, and related files. Matches Docker layout (<c>/config</c>),
    /// the directory of <c>TORRENTARR_CONFIG</c> when set to a file path, or the directory of
    /// <see cref="GetDefaultConfigPath"/> otherwise (not <c>cwd/config</c> when config resolves elsewhere).
    /// </summary>
    public static string GetDataDirectoryPath() => GetDataDirectoryPath(null);

    public static string GetDataDirectoryPath(string? configPath)
    {
        var dataOverride = ReadEnv("TORRENTARR_OVERRIDES_DATA_PATH", "QBITRR_OVERRIDES_DATA_PATH");
        if (!string.IsNullOrEmpty(dataOverride))
            return Path.GetFullPath(dataOverride);

        var resolved = Path.GetFullPath(configPath ?? GetDefaultConfigPath());
        var envOverride = ReadConfigPathEnv();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrEmpty(envOverride) && envOverride.StartsWith("/config/", StringComparison.Ordinal)
            && resolved.Equals(Path.GetFullPath(envOverride), comparison)
            && resolved.StartsWith(Path.GetFullPath("/config").TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            return "/config";
        return Path.GetDirectoryName(resolved) ?? Path.Combine(Directory.GetCurrentDirectory(), "config");
    }

    public TorrentarrConfig Load(bool persistMigrations = true) => Load(persistMigrations, out _);

    public TorrentarrConfig LoadSnapshot(out string persistedContent) => Load(false, out persistedContent);

    private TorrentarrConfig Load(bool persistMigrations, out string persistedContent)
    {
        if (!File.Exists(_configPath))
        {
            throw new FileNotFoundException($"Configuration file not found at: {_configPath}");
        }

        var tomlContent = persistedContent = File.ReadAllText(_configPath);
        var tomlTable = TomlSerializer.Deserialize<TomlTable>(tomlContent)!;
        ValidateStoredArrIdentities(tomlTable);
        ReadCanonicalTorrentClients(tomlTable);
        RestoreInterleavedTrackerRows(tomlContent, tomlTable);

        if (!persistMigrations && !tomlTable.ContainsKey("Settings"))
            throw new FormatException("Live configuration requires a Settings section.");

        // Environment overrides are runtime-only; migration persists only file values.
        var runtimeStorage = StorageConfigMigration.ReadLegacy(tomlTable);
        var storageEnvironment = new TomlTable();
        foreach (var (key, suffix) in new[] { ("CompletedDownloadFolder", "COMPLETED_DOWNLOAD_FOLDER"),
            ("FreeSpace", "FREE_SPACE"), ("FreeSpaceFolder", "FREE_SPACE_FOLDER"), ("AutoPauseResume", "AUTO_PAUSE_RESUME") })
        {
            var value = ReadEnv("TORRENTARR_SETTINGS_" + suffix, "QBITRR_SETTINGS_" + suffix);
            if (string.IsNullOrEmpty(value)) continue;
            if (key == "AutoPauseResume")
            {
                ApplyEnvBool("TORRENTARR_SETTINGS_" + suffix, "QBITRR_SETTINGS_" + suffix, enabled => storageEnvironment[key] = enabled);
            }
            else storageEnvironment[key] = value;
        }
        foreach (var (key, value) in storageEnvironment) runtimeStorage[key] = value;

        var newerSchema = ReadConfigVersion(tomlTable) > ExpectedSchemaVersion;

        // Apply migrations in memory so a newer file can still be inspected without rewriting it.
        var scanMigrated = TorrentScanInterval.Migrate(tomlTable);
        var migrated = ApplyConfigMigrations(tomlTable) || scanMigrated;
        if (MigrateTorrentClientSections(tomlTable))
        {
            // The old parser serializes model defaults; normalize the new tables before persisting.
            MaintenanceSimplificationMigration.Migrate(tomlTable);
            migrated = true;
        }
        var migrationContent = migrated && persistMigrations && !newerSchema ? TomlSerializer.Serialize(tomlTable) : null;

        var failedEnvironmentDownloadPathClient = storageEnvironment.Count > 0
            ? StorageConfigMigration.ApplyEnvironment(tomlTable, runtimeStorage, storageEnvironment.Keys)
            : null;

        var config = new TorrentarrConfig();

        // Parse Settings section
        if (tomlTable.TryGetValue("Settings", out var settingsObj) && settingsObj is TomlTable settingsTable)
        {
            config.Settings = ParseSettings(settingsTable);
        }

        // Old root qBit sections are migration inputs only; all loaded clients are canonical.
        if (ReadCanonicalTorrentClients(tomlTable) is { } clientTable)
        {
            foreach (var (id, value) in clientTable)
            {
                var instance = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(
                    TomlSerializer.Serialize((TomlTable)value)) ?? new TorrentClientInstanceConfig();
                config.TorrentClients[id] = instance;
            }
        }

        if (ConfigValidationHelper.DuplicateTorrentClientIdError(config) is { } duplicateClientId)
            throw new InvalidDataException(duplicateClientId);
        config.TorrentClients = new(config.TorrentClients, StringComparer.OrdinalIgnoreCase);

        // Parse WebUI section
        if (tomlTable.TryGetValue("WebUI", out var webuiObj) && webuiObj is TomlTable webuiTable)
        {
            config.WebUI = ParseWebUI(webuiTable);
        }

        // Parse Arr instances (Radarr-*, Sonarr-*, Lidarr-*, Readarr-*)
        config.ArrInstances = ParseArrInstances(tomlTable);
        if (ConfigValidationHelper.DuplicateArrCategoryError(config) is { } duplicateCategory)
            throw new InvalidDataException(duplicateCategory);

        if (tomlTable.TryGetValue("Trackers", out var trackerRows))
            config.Trackers = ReadTrackerRows(trackerRows).Select(ParseScopedTracker).ToList();
        if (ConfigValidationHelper.ValidateProtection(config) is { } hnrError)
            throw new InvalidDataException(hnrError);
        if (TrackerRules.Validate(config) is { } trackerError)
            throw new InvalidDataException(trackerError);

        // Apply TORRENTARR_* environment variable overrides (qBitrr parity: QBITRR_* env vars)
        if (ObsoleteClientEnvironmentError(config, warn: true) is { } obsoleteEnvironmentError)
            throw new InvalidDataException(obsoleteEnvironmentError);
        ApplyEnvironmentOverrides(config);
        if (ConfigValidationHelper.SpecialCategoryCollisionError(config) is { } specialError)
            throw new InvalidDataException(specialError);
        foreach (var (id, client) in config.GetAllTorrentClients())
        {
            if (id == failedEnvironmentDownloadPathClient)
                client.Migration.EnvironmentDownloadPathFailed = true;
            var error = TorrentScanInterval.Validate(client.TorrentScanIntervalSeconds) ?? StorageConfigMigration.Validate(client) ?? MaintenanceConfigValidation.Validate(client.Maintenance) ?? StorageConfigurationValidation.Validate(client);
            if (error != null) throw new InvalidDataException($"Torrent client '{id}': {error}");
        }

        if (migrationContent != null)
        {
            try
            {
                // Write back the migrated TOML and create a backup
                using var mutation = ConfigMutationGuard.EnterPublication(_configPath);
                var backupPath = _configPath + ".bak";
                if (File.ReadAllText(_configPath) == tomlContent)
                {
                    File.Copy(_configPath, backupPath, overwrite: true);
                    ConfigMutationGuard.WriteAtomic(_configPath, migrationContent);
                }
            }
            catch
            {
                // Migration save failed — continue with in-memory migrated table
            }
        }

        return MaintenanceSimplificationMigration.Normalize(config);
    }

    /// <summary>
    /// Apply TORRENTARR_* environment variable overrides after TOML parsing.
    /// For compatibility with qBitrr deployments, also accepts QBITRR_* aliases.
    /// Non-empty values override the TOML-parsed values. If the primary <c>TORRENTARR_*</c>
    /// variable is set to an empty string, the alias is not consulted (primary wins).
    /// </summary>
    private static void ApplyEnvironmentOverrides(TorrentarrConfig config)
    {
        ApplyGlobalEnvironmentOverrides(config);
        ApplyOverridesSearchProcessing(config);

        // Canonical overrides apply to every configured torrent client by ID.
        foreach (var (id, client) in config.TorrentClients)
        {
            var overrides = ReadClientEnvironmentOverrides(id);
            if (overrides.TryGetValue("Type", out var type)) client.Type = (string)type;
            if (overrides.TryGetValue("Disabled", out var disabled)) client.Disabled = (bool)disabled;
            if (overrides.TryGetValue("AutoResume", out var autoResume)) client.AutoResume = (bool)autoResume;
            if (overrides.TryGetValue("Host", out var host)) client.Host = (string)host;
            if (overrides.TryGetValue("Port", out var port)) client.Port = (int)(long)port;
            if (overrides.TryGetValue("UserName", out var username)) client.UserName = (string)username;
            if (overrides.TryGetValue("Password", out var password)) client.Password = (string)password;
        }
    }

    // Keep the effective values and the serialization guard driven by the same parsed overrides.
    private static TomlTable ApplyGlobalEnvironmentOverrides(TorrentarrConfig config)
    {
        var settings = new TomlTable();
        var webui = new TomlTable();
        void Record<T>(string field, T value, Action<T> assign, object? toml = null)
        {
            assign(value);
            settings[field] = toml ?? value!;
        }
        var s = config.Settings;
        void String(string field, string suffix, Action<string> assign)
            => ApplyEnvString("TORRENTARR_SETTINGS_" + suffix, "QBITRR_SETTINGS_" + suffix, v => Record(field, v, assign));
        void Bool(string field, string suffix, Action<bool> assign)
            => ApplyEnvBool("TORRENTARR_SETTINGS_" + suffix, "QBITRR_SETTINGS_" + suffix, v => Record(field, v, assign));
        void Int(string field, string suffix, Action<int> assign)
            => ApplyEnvInt("TORRENTARR_SETTINGS_" + suffix, "QBITRR_SETTINGS_" + suffix, v => Record(field, v, assign, (long)v));
        String(nameof(s.ConsoleLevel), "CONSOLE_LEVEL", v => s.ConsoleLevel = v);
        Bool(nameof(s.Logging), "LOGGING", v => s.Logging = v);
        Int(nameof(s.NoInternetSleepTimer), "NO_INTERNET_SLEEP_TIMER", v => s.NoInternetSleepTimer = v);
        Int(nameof(s.LoopSleepTimer), "LOOP_SLEEP_TIMER", v => s.LoopSleepTimer = v);
        Int(nameof(s.SearchLoopDelay), "SEARCH_LOOP_DELAY", v => s.SearchLoopDelay = v);
        String(nameof(s.FailedCategory), "FAILED_CATEGORY", v => s.FailedCategory = v);
        String(nameof(s.RecheckCategory), "RECHECK_CATEGORY", v => s.RecheckCategory = v);
        Bool(nameof(s.Tagless), "TAGLESS", v => s.Tagless = v);
        Int(nameof(s.IgnoreTorrentsYoungerThan), "IGNORE_TORRENTS_YOUNGER_THAN", v => s.IgnoreTorrentsYoungerThan = v);
        Bool(nameof(s.FFprobeAutoUpdate), "FFPROBE_AUTO_UPDATE", v => s.FFprobeAutoUpdate = v);
        Bool(nameof(s.AutoUpdateEnabled), "AUTO_UPDATE_ENABLED", v => s.AutoUpdateEnabled = v);
        String(nameof(s.AutoUpdateCron), "AUTO_UPDATE_CRON", v => s.AutoUpdateCron = v);
        String(nameof(s.AutoUpdateChannel), "AUTO_UPDATE_CHANNEL", v => s.AutoUpdateChannel = v);
        ApplyEnvList("TORRENTARR_SETTINGS_PING_URLS", "QBITRR_SETTINGS_PING_URLS", v =>
        {
            var array = new TomlArray();
            foreach (var item in v) array.Add(item);
            Record(nameof(s.PingURLS), v, items => s.PingURLS = items, array);
        });
        ApplyEnvString("TORRENTARR_WEBUI_URL_BASE", "QBITRR_WEBUI_URL_BASE", v =>
            webui[nameof(config.WebUI.UrlBase)] = config.WebUI.UrlBase = UrlBaseHelper.NormalizeUrlBase(v));
        return new TomlTable { ["Settings"] = settings, ["WebUI"] = webui };
    }

    private static bool SearchOnlyOverride() => IsEnvTruthy(ReadEnv("TORRENTARR_OVERRIDES_SEARCH_ONLY", "QBITRR_OVERRIDES_SEARCH_ONLY"));
    private static bool ProcessingOnlyOverride() => IsEnvTruthy(ReadEnv("TORRENTARR_OVERRIDES_PROCESSING_ONLY", "QBITRR_OVERRIDES_PROCESSING_ONLY"));
    internal static bool HasArrModeEnvironmentOverrides() => SearchOnlyOverride() || ProcessingOnlyOverride();

    private static TomlTable ReadClientEnvironmentOverrides(string id)
    {
        var values = new TomlTable();
        ApplyEnvBool("TORRENTARR_SETTINGS_AUTO_PAUSE_RESUME", "QBITRR_SETTINGS_AUTO_PAUSE_RESUME", v => values["AutoResume"] = v);
        var prefix = ConfigValidationHelper.TorrentClientEnvironmentPrefix(id);
        ApplyEnvString(prefix + "TYPE", null, v => values["Type"] = v);
        ApplyEnvBool(prefix + "DISABLED", null, v => values["Disabled"] = v);
        ApplyEnvBool(prefix + "AUTO_RESUME", null, v => values["AutoResume"] = v);
        ApplyEnvString(prefix + "HOST", null, v => values["Host"] = v);
        ApplyEnvInt(prefix + "PORT", null, v => values["Port"] = (long)v);
        ApplyEnvString(prefix + "USERNAME", null, v => values["UserName"] = v);
        ApplyEnvString(prefix + "PASSWORD", null, v => values["Password"] = v);
        // Search-only is a process-wide safety barrier, not a per-client preference.
        if (SearchOnlyOverride()) values["Disabled"] = true;
        return values;
    }

    internal static bool HasClientEnvironmentOverrides(string id)
    {
        var prefix = ConfigValidationHelper.TorrentClientEnvironmentPrefix(id);
        return SearchOnlyOverride() || new[] { "TYPE", "DISABLED", "AUTO_RESUME", "HOST", "PORT", "USERNAME", "PASSWORD" }
            .Any(suffix => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(prefix + suffix)));
    }

    internal static bool HasClientConnectionEnvironmentOverrides(string id) => ReadClientEnvironmentOverrides(id).Keys
        .Any(field => field is "Type" or "Host" or "Port" or "UserName" or "Password");

    private static string? ReadConfigPathEnv() =>
        ReadEnv("TORRENTARR_CONFIG", "QBITRR_CONFIG");

    /// <summary>
    /// qBitrr <c>QBITRR_OVERRIDES_SEARCH_ONLY</c> / <c>_PROCESSING_ONLY</c>: force all Arr instances
    /// into search-only (and disable qBit) or processing-only.
    /// </summary>
    private static void ApplyOverridesSearchProcessing(TorrentarrConfig config)
    {
        if (SearchOnlyOverride())
        {
            foreach (var instance in config.ArrInstances.Values)
                instance.SearchOnly = true;
        }

        if (ProcessingOnlyOverride())
        {
            foreach (var instance in config.ArrInstances.Values)
                instance.ProcessingOnly = true;
        }
    }

    private static bool IsEnvTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;
        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
            || value.Equals("on", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadEnv(string primaryEnvName, string? aliasEnvName)
    {
        var primary = Environment.GetEnvironmentVariable(primaryEnvName);
        if (primary != null)
            return primary;
        if (!string.IsNullOrEmpty(aliasEnvName))
            return Environment.GetEnvironmentVariable(aliasEnvName);
        return null;
    }

    private static void ApplyEnvString(string primaryEnvName, string? aliasEnvName, Action<string> setter)
    {
        var value = ReadEnv(primaryEnvName, aliasEnvName);
        if (!string.IsNullOrEmpty(value))
            setter(value);
    }

    private static void ApplyEnvBool(string primaryEnvName, string? aliasEnvName, Action<bool> setter)
    {
        var value = ReadEnv(primaryEnvName, aliasEnvName);
        if (string.IsNullOrEmpty(value)) return;
        var lower = value.Trim().ToLowerInvariant();
        if (lower is "true" or "1" or "yes" or "on" or "y" or "t")
            setter(true);
        else if (lower is "false" or "0" or "no" or "off" or "n" or "f")
            setter(false);
    }

    private static void ApplyEnvInt(string primaryEnvName, string? aliasEnvName, Action<int> setter)
    {
        var value = ReadEnv(primaryEnvName, aliasEnvName);
        if (!string.IsNullOrEmpty(value) && int.TryParse(value, out var intVal))
            setter(intVal);
    }

    private static void ApplyEnvList(string primaryEnvName, string? aliasEnvName, Action<List<string>> setter)
    {
        var value = ReadEnv(primaryEnvName, aliasEnvName);
        if (!string.IsNullOrEmpty(value))
            setter(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList());
    }

    /// <summary>
    /// Apply config migrations on the raw TOML table before parsing into C# models.
    /// Matches qBitrr's apply_config_migrations() (WebUI migration, quality profile list→dict,
    /// HnR settings, category seeding defaults). Returns true if any changes were made.
    /// </summary>
    private static bool ApplyConfigMigrations(TomlTable root)
    {
        var changed = false;

        var currentVersion = ReadConfigVersion(root);
        var expected = ExpectedSchemaVersion;
        var needsMigration = currentVersion < expected;

        // Migration 1: Move WebUI Host/Port/Token from [Settings] to [WebUI]
        if (MigrateWebUIConfig(root))
            changed = true;

        // Migration 2: Convert MainQualityProfile/TempQualityProfile lists to QualityProfileMappings dict
        if (MigrateQualityProfileMappings(root))
            changed = true;

        // Migration 3: Add process restart settings defaults (< 0.0.3)
        if (currentVersion < new Version(0, 0, 3) && MigrateProcessRestartSettings(root))
            changed = true;

        // Migration 4: Add qBit category settings defaults (< 0.0.4)
        if (currentVersion < new Version(0, 0, 4) && MigrateQBitCategorySettings(root))
            changed = true;

        // Migration 5: Move HnR from SeedingMode to trackers, promote trackers to qBit level (< 5.8.8)
        if (currentVersion < new Version(5, 8, 8) && MigrateHnrSettings(root))
            changed = true;

        // Migration 6: Consolidate HitAndRunMode bool + HitAndRunClearMode → single string key
        if (MigrateHnrMode(root))
            changed = true;

        // qBitrr 5.14.6 changed StalledDelay sentinels: -1 is infinite grace,
        // 0 is immediate cleanup. Swap legacy values once before parsing.
        if (MigrateStalledDelaySentinels(root, currentVersion))
            changed = true;

        // Migration 7: Expand unmodified Readarr ebook-only allowlists to include audiobook extensions
        if (MigrateReadarrEbookAllowlist(root))
            changed = true;

        if (ArrBlocklistRules.Migrate(root))
            changed = true;

        if (MaintenanceSimplificationMigration.Migrate(root)) changed = true;
        if (StorageConfigMigration.Migrate(root)) changed = true;
        if (TrackerRecoveryMigration.Migrate(root)) changed = true;

        // Validate and fill missing config values with defaults
        if (ValidateAndFillConfig(root))
            changed = true;

        if (MigrateTrackerScopes(root)) changed = true;
        if (NormalizeTrackerAliases(root)) changed = true;
        if (UnifiedProtectionMigration.Migrate(root, oldSchema: currentVersion < ExpectedSchemaVersion))
        {
            changed = true;
            Console.WriteLine("Migrated HnR protection: incomplete torrents at or above the download threshold are always preserved; seeding observations restart conservatively.");
        }

        // Bump ConfigVersion to this build's expected when the file is older or equal; never downgrade a newer
        // ConfigVersion (forward-compatible / prerelease configs) just because ValidateAndFill added keys.
        if (needsMigration || changed)
        {
            if (!root.ContainsKey("Settings"))
                root["Settings"] = new TomlTable();
            if (root["Settings"] is TomlTable s && currentVersion <= expected)
            {
                s["ConfigVersion"] = ExpectedConfigVersion;
                // Version-only bump must persist; otherwise needsMigration stays true every startup.
                changed = true;
            }
        }

        return changed;
    }

    private static void RestoreInterleavedTrackerRows(string content, TomlTable root)
    {
        static string Key(BareKeyOrStringValueSyntax? key) => key switch
        {
            BareKeySyntax bare => bare.Key?.Text ?? "",
            StringValueSyntax quoted => quoted.Value ?? "",
            _ => ""
        };

        // Tomlyn 2.10.1 drops preceding array entries when the next block follows another
        // table. Reparse only affected tracker arrays, with their subtables in source order.
        var tables = SyntaxParser.ParseStrict(content).Tables.Select(table => (Table: table, Path: new[]
        {
            Key(table.Name?.Key)
        }.Concat(table.Name?.DotKeys?.Select(part => Key(part.Key)) ?? []).ToArray())).ToArray();
        var arrays = tables.Where(entry => entry.Table is TableArraySyntax && entry.Path switch
        {
            ["Trackers"] => true,
            [var client, "Trackers"] => client.Equals("qBit", StringComparison.OrdinalIgnoreCase) || client.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase),
            ["TorrentClient", _, "Trackers"] => true,
            [var arr, "Torrent", "Trackers"] => ArrSectionHelper.IsArrSection(arr),
            _ => false
        }).GroupBy(entry => (entry.Path[0], entry.Path.ElementAtOrDefault(1), entry.Path.ElementAtOrDefault(2)));

        static TomlTable Parent(TomlTable document, string[] path)
        {
            foreach (var segment in path[..^1])
            {
                if (!document.TryGetValue(segment, out var item) || item is not TomlTable child)
                    throw new InvalidDataException("Could not read all tracker rules; configuration was not changed.");
                document = child;
            }
            return document;
        }

        foreach (var array in arrays)
        {
            var path = array.First().Path;
            var parent = Parent(root, path);
            var expected = array.Count();
            if (parent.TryGetValue("Trackers", out var current) && current is TomlTableArray rows && rows.Count == expected)
                continue;

            var source = string.Join("\n", tables.Where(entry => entry.Path.AsSpan().StartsWith(path)).Select(entry => entry.Table));
            var parsed = Parent(TomlSerializer.Deserialize<TomlTable>(source)!, path);
            if (!parsed.TryGetValue("Trackers", out var value) || value is not TomlTableArray recovered || recovered.Count != expected)
                throw new InvalidDataException("Could not read all tracker rules; configuration was not changed.");
            parent["Trackers"] = recovered;
        }
    }

    private static bool MigrateTrackerScopes(TomlTable root)
    {
        var rows = new TomlTableArray();
        if (root.TryGetValue("Trackers", out var existing))
            foreach (var row in ReadTrackerRows(existing)) rows.Add(row);

        var changed = false;
        void Move(TomlTable section, string scope, string id)
        {
            if (!section.TryGetValue("Trackers", out var legacy)) return;
            foreach (var source in ReadTrackerRows(legacy))
            {
                // The historical Arr promotion can place the same table in two scopes.
                var row = new TomlTable();
                foreach (var (key, value) in source) row.Add(key, value);
                MigrateHnrModeField(row);
                row[scope] = new TomlArray { id };
                rows.Add(row);
            }
            section.Remove("Trackers");
            changed = true;
        }

        foreach (var (id, value) in root)
        {
            if (value is not TomlTable section) continue;
            if (id == "TorrentClient")
            {
                foreach (var (clientId, client) in section)
                    if (client is TomlTable clientTable) Move(clientTable, "ClientIds", clientId);
            }
            else if (id.Equals("qBit", StringComparison.OrdinalIgnoreCase) || id.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase))
                Move(section, "ClientIds", id);
            else if (ArrSectionHelper.IsArrSection(id) &&
                section.TryGetValue("Torrent", out var torrent) && torrent is TomlTable torrentTable)
                Move(torrentTable, "ArrInstances", id);
        }

        if (changed)
        {
            if (rows.Count == 0) root.Remove("Trackers");
            else root["Trackers"] = rows;
        }
        return changed;
    }

    private static bool NormalizeTrackerAliases(TomlTable root)
    {
        if (!root.TryGetValue("Trackers", out var rows)) return false;
        var changed = false;
        foreach (var tracker in ReadTrackerRows(rows))
        {
            if (!tracker.TryGetValue("Aliases", out var value) || value is not TomlArray aliases || aliases.Any(alias => alias is not string)) continue;
            var canonical = aliases.Cast<string>().Select(TrackerRules.CanonicalAlias).ToArray();
            // Preserve invalid values for validation instead of rewriting them to a different host.
            if (canonical.Any(alias => alias.Length == 0) || canonical.SequenceEqual(aliases.Cast<string>(), StringComparer.Ordinal)) continue;
            var normalized = new TomlArray();
            foreach (var alias in canonical) normalized.Add(alias);
            tracker["Aliases"] = normalized;
            changed = true;
        }
        return changed;
    }

    private static IEnumerable<TomlTable> ReadTrackerRows(object value) => value switch
    {
        TomlTableArray tables => tables,
        TomlArray array when array.All(row => row is TomlTable) => array.Cast<TomlTable>(),
        _ => throw new InvalidDataException("Trackers must be an array of tables.")
    };

    private ScopedTrackerConfig ParseScopedTracker(TomlTable table)
    {
        List<string>? Scope(string key)
        {
            if (!table.TryGetValue(key, out var value)) return null;
            if (value is not TomlArray ids || ids.Any(id => id is not string))
                throw new InvalidDataException($"Tracker {key} must be an array of IDs.");
            return ids.Cast<string>().ToList();
        }

        var rule = new ScopedTrackerConfig { ClientIds = Scope("ClientIds"), ArrInstances = Scope("ArrInstances") };
        ParseTrackerConfig(table, rule);
        return rule;
    }

    private static bool MigrateStalledDelaySentinels(TomlTable root, Version currentVersion)
    {
        var swapBoth = currentVersion.Major == 5 && currentVersion < new Version(5, 14, 6);
        var migrateZeroToDisabled = swapBoth
            || currentVersion.Major == 6 && currentVersion < new Version(6, 15, 2)
            || currentVersion == new Version(0, 0, 1);
        if (!migrateZeroToDisabled)
            return false;

        var changed = false;
        foreach (var (name, value) in root)
        {
            if (value is not TomlTable section)
                continue;

            if (ArrSectionHelper.IsArrSection(name)
                && section.TryGetValue("Torrent", out var torrentObj)
                && torrentObj is TomlTable torrent)
                changed |= SwapStalledDelayValues(torrent, swapBoth, migrateZeroToDisabled);

            if ((name.Equals("qBit", StringComparison.OrdinalIgnoreCase)
                 || name.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase))
                && section.TryGetValue("CategorySeeding", out var seedingObj)
                && seedingObj is TomlTable seeding)
                changed |= SwapStalledDelayValues(seeding, swapBoth, migrateZeroToDisabled);
        }

        return changed;
    }

    private static bool SwapStalledDelayValues(TomlTable table, bool swapBoth, bool migrateZeroToDisabled)
    {
        var changed = false;
        if (table.TryGetValue("StalledDelay", out var value))
        {
            var parsed = DurationParser.ParseToMinutes(value, int.MinValue);
            if (migrateZeroToDisabled && parsed == 0)
            {
                table["StalledDelay"] = -1;
                changed = true;
            }
            else if (swapBoth && parsed == -1)
            {
                table["StalledDelay"] = 0;
                changed = true;
            }
        }

        foreach (var itemValue in table.Values)
        {
            if (itemValue is TomlTable child)
                changed |= SwapStalledDelayValues(child, swapBoth, migrateZeroToDisabled);
            else if (itemValue is TomlTableArray tableArray)
                foreach (var childItem in tableArray)
                    changed |= SwapStalledDelayValues(childItem, swapBoth, migrateZeroToDisabled);
            else if (itemValue is TomlArray array)
                foreach (var item in array)
                    if (item is TomlTable childItem)
                        changed |= SwapStalledDelayValues(childItem, swapBoth, migrateZeroToDisabled);
        }

        return changed;
    }

    /// <summary>
    /// Migration: Move Host/Port/Token from [Settings] to [WebUI] if present in wrong section.
    /// </summary>
    private static bool MigrateWebUIConfig(TomlTable root)
    {
        TomlTable settings;
        if (!root.TryGetValue("Settings", out var sObj) || sObj is not TomlTable settingsTable)
        {
            settings = new TomlTable();
            root["Settings"] = settings;
        }
        else
        {
            settings = settingsTable;
        }

        if (!root.ContainsKey("WebUI"))
            root["WebUI"] = new TomlTable();
        if (root["WebUI"] is not TomlTable webui)
            return false;

        var migrated = false;
        foreach (var key in new[] { "Host", "Port", "Token" })
        {
            if (settings.ContainsKey(key))
            {
                if (!webui.ContainsKey(key)) webui[key] = settings[key];
                settings.Remove(key);
                migrated = true;
            }
        }

        if (webui.ContainsKey("SecureCookies"))
        {
            if (!webui.ContainsKey("BehindHttpsProxy")) webui["BehindHttpsProxy"] = webui["SecureCookies"];
            webui.Remove("SecureCookies");
            migrated = true;
        }

        if (webui.TryGetValue("AuthMode", out var authMode))
        {
            var keys = new[] { "AuthDisabled", "LocalAuthEnabled", "OIDCEnabled" };
            // Existing canonical flags already took precedence over the old enum, including omitted flags.
            if (keys.Any(webui.ContainsKey))
            {
                foreach (var key in keys)
                    if (!webui.ContainsKey(key)) webui[key] = false;
            }
            else
            {
                var mode = authMode?.ToString()?.Trim().ToLowerInvariant();
                if (mode is not ("disabled" or "tokenonly" or "local" or "oidc"))
                    throw new FormatException("Unrecognised legacy WebUI.AuthMode; authentication cannot be safely migrated.");
                webui["AuthDisabled"] = mode == "disabled";
                webui["LocalAuthEnabled"] = mode == "local";
                webui["OIDCEnabled"] = mode == "oidc";
            }
            webui.Remove("AuthMode");
            migrated = true;
        }

        // qBitrr 5.14: browse is always series/artist rows; drop the obsolete toggles.
        foreach (var obsoleteKey in new[] { "GroupSonarr", "GroupLidarr" })
        {
            if (webui.ContainsKey(obsoleteKey))
            {
                webui.Remove(obsoleteKey);
                migrated = true;
            }
        }

        return migrated;
    }

    public static string NormalizeAutoUpdateChannel(string? value)
    {
        var channel = (value ?? "latest").Trim().ToLowerInvariant();
        return channel is "latest" or "stable" or "nightly" ? channel : "latest";
    }

    /// <summary>
    /// Expand unmodified Readarr ebook-only FileExtensionAllowlist defaults to include audiobook extensions.
    /// Custom allowlists are never changed.
    /// </summary>
    private static bool MigrateReadarrEbookAllowlist(TomlTable root)
    {
        var changed = false;
        foreach (var kvp in root)
        {
            if (ArrSectionHelper.ArrTypeFromSectionName(kvp.Key) != "readarr")
                continue;
            if (kvp.Value is not TomlTable arrTable)
                continue;
            if (!arrTable.TryGetValue("Torrent", out var tObj) || tObj is not TomlTable torrentTable)
                continue;
            if (!torrentTable.TryGetValue("FileExtensionAllowlist", out var extObj) || extObj is not TomlArray extArray)
                continue;

            var current = extArray.Select(x => x?.ToString() ?? "").Where(s => s.Length > 0).ToList();
            if (!ArrSectionHelper.IsUnmodifiedReadarrEbookOnlyAllowlist(current))
                continue;

            var expanded = new TomlArray();
            foreach (var ext in ArrSectionHelper.ReadarrAllowlist)
                expanded.Add(ext);
            torrentTable["FileExtensionAllowlist"] = expanded;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Migration: Convert MainQualityProfile + TempQualityProfile lists to QualityProfileMappings dict.
    /// </summary>
    private static bool MigrateQualityProfileMappings(TomlTable root)
    {
        var changed = false;
        foreach (var kvp in root)
        {
            if (!ArrSectionHelper.IsArrSection(kvp.Key))
                continue;
            if (kvp.Value is not TomlTable arrTable)
                continue;
            if (!arrTable.TryGetValue("EntrySearch", out var esObj) || esObj is not TomlTable entrySearch)
                continue;

            var hasMain = entrySearch.TryGetValue("MainQualityProfile", out var mainObj);
            var hasTemp = entrySearch.TryGetValue("TempQualityProfile", out var tempObj);
            if (!hasMain && !hasTemp) continue;

            if ((hasMain && (mainObj is not TomlArray mainValues || mainValues.Any(value => value is not string)))
                || (hasTemp && (tempObj is not TomlArray tempValues || tempValues.Any(value => value is not string)))
                || (entrySearch.TryGetValue("QualityProfileMappings", out var canonical) && canonical is not TomlTable))
                throw new InvalidDataException($"[{kvp.Key}] Invalid legacy quality profile list or canonical mapping; correct configuration before migration.");

            var mainArr = (TomlArray?)mainObj ?? new TomlArray();
            var tempArr = (TomlArray?)tempObj ?? new TomlArray();
            if (mainArr.Count != tempArr.Count)
            {
                Console.WriteLine($"[{kvp.Key}] Legacy quality profile lists cannot be paired safely; original values retained for review.");
                continue;
            }

            var mappings = entrySearch.TryGetValue("QualityProfileMappings", out var existing)
                ? (TomlTable)existing : new TomlTable();
            var pairs = mainArr.Zip(tempArr).Select(pair => (Main: (pair.First as string)?.Trim(), Temp: (pair.Second as string)?.Trim())).ToArray();
            var unresolved = pairs.Any(pair => string.IsNullOrEmpty(pair.Main) || string.IsNullOrEmpty(pair.Temp));
            foreach (var group in pairs.Where(pair => !string.IsNullOrEmpty(pair.Main)).GroupBy(pair => pair.Main!, StringComparer.OrdinalIgnoreCase))
            {
                if (mappings.Keys.Any(key => key.Equals(group.Key, StringComparison.OrdinalIgnoreCase))) continue;
                var distinct = group.Distinct().ToArray();
                if (distinct is not [var pair] || string.IsNullOrEmpty(pair.Temp))
                {
                    unresolved = true;
                    continue;
                }
                mappings.Add(pair.Main!, pair.Temp);
                entrySearch["QualityProfileMappings"] = mappings;
                changed = true;
            }
            if (unresolved)
            {
                Console.WriteLine($"[{kvp.Key}] Ambiguous legacy quality profile pairs retained for review; current mappings take precedence.");
                continue;
            }

            entrySearch["QualityProfileMappings"] = mappings;
            entrySearch.Remove("MainQualityProfile");
            entrySearch.Remove("TempQualityProfile");
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Migration: Convert bool HitAndRunMode values to string "and"/"or"/"disabled".
    /// qBitrr pre-5.9.2 used booleans; 5.9.2+ uses string.
    /// </summary>
    private static bool MigrateHnrMode(TomlTable root)
    {
        var changed = false;

        void MigrateClient(TomlTable client)
        {
            if (client.TryGetValue("CategorySeeding", out var seeding) && seeding is TomlTable category)
            {
                changed |= MigrateHnrModeField(category);
                if (category.TryGetValue("Categories", out var overrides))
                    foreach (var item in GetTrackerTables(overrides))
                        changed |= MigrateHnrModeField(item);
            }
            if (client.TryGetValue("Trackers", out var clientTrackers))
                foreach (var tracker in GetTrackerTables(clientTrackers))
                    changed |= MigrateHnrModeField(tracker);
        }

        if (root.TryGetValue("Trackers", out var scopedTrackers))
            foreach (var tracker in ReadTrackerRows(scopedTrackers))
                changed |= MigrateHnrModeField(tracker);

        foreach (var (name, value) in root)
        {
            if (value is not TomlTable section) continue;
            if (name == "TorrentClient")
            {
                foreach (var client in section.Values.OfType<TomlTable>())
                    MigrateClient(client);
            }
            else if (name.Equals("qBit", StringComparison.OrdinalIgnoreCase) || name.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase))
                MigrateClient(section);
        }

        // Migrate in all Arr Tracker sections
        foreach (var kvp in root)
        {
            if (!ArrSectionHelper.IsArrSection(kvp.Key))
                continue;
            if (kvp.Value is not TomlTable arrTable) continue;
            if (!arrTable.TryGetValue("Torrent", out var tObj) || tObj is not TomlTable torrentTable) continue;
            if (!torrentTable.TryGetValue("Trackers", out var trObj)) continue;
            foreach (var trackerTable in GetTrackerTables(trObj))
            {
                if (MigrateHnrModeField(trackerTable))
                    changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Get tracker tables from a TOML value that may be either a TomlArray or TomlTableArray.
    /// TOML [[...]] syntax creates TomlTableArray; programmatic creation uses TomlArray.
    /// </summary>
    private static IEnumerable<TomlTable> GetTrackerTables(object? trackersObj)
    {
        if (trackersObj is TomlTableArray tableArray)
        {
            foreach (var t in tableArray)
                yield return t;
        }
        else if (trackersObj is TomlArray array)
        {
            foreach (var item in array)
                if (item is TomlTable t)
                    yield return t;
        }
    }

    /// <summary>
    /// Resolve HitAndRunMode from a table, handling bool, string, and HitAndRunClearMode consolidation.
    /// </summary>
    private static string ResolveHnrMode(TomlTable table)
    {
        var validModes = new[] { "and", "or", "ratio", "time", "disabled" };

        // HitAndRunClearMode takes priority (newer key that supersedes bool HitAndRunMode)
        if (table.TryGetValue("HitAndRunClearMode", out var clearVal) && clearVal is string clearStr)
        {
            var normalized = clearStr.Trim().ToLowerInvariant();
            if (validModes.Contains(normalized))
                return normalized;
        }

        // Then check existing HitAndRunMode
        if (table.TryGetValue("HitAndRunMode", out var modeVal))
        {
            if (modeVal is string modeStr)
            {
                var normalized = modeStr.Trim().ToLowerInvariant();
                if (validModes.Contains(normalized))
                    return normalized;
            }
            if (modeVal is bool boolVal)
                return boolVal ? "and" : "disabled";
        }

        return "disabled";
    }

    private static bool MigrateHnrModeField(TomlTable table)
    {
        var hadClear = table.ContainsKey("HitAndRunClearMode");
        var hadBool = table.TryGetValue("HitAndRunMode", out var val) && val is bool;

        if (!hadClear && !hadBool) return false;

        var resolved = ResolveHnrMode(table);
        table["HitAndRunMode"] = resolved;
        if (hadClear)
            table.Remove("HitAndRunClearMode");
        return true;
    }

    /// <summary>
    /// Migration 3: Add process restart settings defaults to [Settings] if missing (qBitrr &lt; 0.0.3).
    /// </summary>
    private static bool MigrateProcessRestartSettings(TomlTable root)
    {
        if (!root.ContainsKey("Settings"))
            root["Settings"] = new TomlTable();
        if (root["Settings"] is not TomlTable settings)
            return false;

        var changed = false;
        if (!settings.ContainsKey("AutoRestartProcesses")) { settings["AutoRestartProcesses"] = true; changed = true; }
        if (!settings.ContainsKey("MaxProcessRestarts")) { settings["MaxProcessRestarts"] = (long)5; changed = true; }
        if (!settings.ContainsKey("ProcessRestartWindow")) { settings["ProcessRestartWindow"] = (long)300; changed = true; }
        if (!settings.ContainsKey("ProcessRestartDelay")) { settings["ProcessRestartDelay"] = (long)5; changed = true; }
        return changed;
    }

    /// <summary>
    /// Migration 4: Add ManagedCategories and CategorySeeding defaults to all qBit instances (qBitrr &lt; 0.0.4).
    /// </summary>
    private static bool MigrateQBitCategorySettings(TomlTable root)
    {
        var changed = false;
        foreach (var kvp in root)
        {
            if (!(kvp.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase) ||
                  kvp.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (kvp.Value is not TomlTable qbitTable) continue;

            if (!qbitTable.ContainsKey("ManagedCategories"))
            {
                qbitTable["ManagedCategories"] = new TomlArray();
                changed = true;
            }

            if (!qbitTable.ContainsKey("MatchSubcategories"))
            {
                qbitTable["MatchSubcategories"] = false;
                changed = true;
            }

            if (!qbitTable.ContainsKey("CategorySeeding"))
            {
                var seeding = new TomlTable
                {
                    ["DownloadRateLimitPerTorrent"] = (long)(-1),
                    ["UploadRateLimitPerTorrent"] = (long)(-1),
                    ["MaxUploadRatio"] = -1.0,
                    ["MaxSeedingTime"] = (long)(-1),
                    ["HitAndRunMode"] = "disabled",
                    ["MinSeedRatio"] = 1.0,
                    ["MinSeedingTimeDays"] = (long)0,
                    ["HitAndRunMinimumDownloadPercent"] = (long)10,
                    ["HitAndRunPartialSeedRatio"] = 1.0,
                    ["TrackerUpdateBuffer"] = (long)0
                };
                qbitTable["CategorySeeding"] = seeding;
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>
    /// Migration 5: Move HnR fields from Arr SeedingMode to trackers, promote Arr trackers to qBit level (qBitrr &lt; 5.8.8).
    /// </summary>
    private static bool MigrateHnrSettings(TomlTable root)
    {
        var changed = false;
        var hnrFields = new[] { "HitAndRunMode", "MinSeedRatio", "MinSeedingTimeDays",
            "HitAndRunMinimumDownloadPercent", "HitAndRunPartialSeedRatio", "TrackerUpdateBuffer" };
        var hnrDefaults = new Dictionary<string, object>
        {
            ["HitAndRunMode"] = "disabled",
            ["MinSeedRatio"] = 1.0,
            ["MinSeedingTimeDays"] = (long)0,
            ["HitAndRunMinimumDownloadPercent"] = (long)10,
            ["HitAndRunPartialSeedRatio"] = 1.0,
            ["TrackerUpdateBuffer"] = (long)0
        };

        // Step 1: Remove HnR fields from Arr SeedingMode sections + add to Arr tracker entries
        foreach (var kvp in root)
        {
            if (!ArrSectionHelper.IsArrSection(kvp.Key))
                continue;
            if (kvp.Value is not TomlTable arrTable) continue;
            if (!arrTable.TryGetValue("Torrent", out var tObj) || tObj is not TomlTable torrentTable) continue;

            // Remove HnR from SeedingMode
            if (torrentTable.TryGetValue("SeedingMode", out var smObj) && smObj is TomlTable seedingMode)
            {
                foreach (var field in hnrFields)
                {
                    if (seedingMode.ContainsKey(field))
                    {
                        seedingMode.Remove(field);
                        changed = true;
                    }
                }
            }

            // Add HnR defaults to each tracker entry
            if (torrentTable.TryGetValue("Trackers", out var trObj))
            {
                foreach (var trackerTable in GetTrackerTables(trObj))
                {
                    foreach (var (field, defaultVal) in hnrDefaults)
                    {
                        if (ShouldFillHnrField(trackerTable, field))
                        {
                            trackerTable[field] = defaultVal;
                            changed = true;
                        }
                    }
                }
            }
        }

        // Step 2: Add HnR defaults to qBit CategorySeeding sections
        foreach (var kvp in root)
        {
            if (!(kvp.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase) ||
                  kvp.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (kvp.Value is not TomlTable qbitTable) continue;
            if (!qbitTable.TryGetValue("CategorySeeding", out var csObj) || csObj is not TomlTable catSeeding) continue;

            foreach (var (field, defaultVal) in hnrDefaults)
            {
                if (ShouldFillHnrField(catSeeding, field))
                {
                    catSeeding[field] = defaultVal;
                    changed = true;
                }
            }
        }

        // Step 3: Promote Arr-level trackers to qBit.Trackers (deduplicate by URI)
        foreach (var kvp in root)
        {
            if (!(kvp.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase) ||
                  kvp.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (kvp.Value is not TomlTable qbitTable) continue;
            if (qbitTable.ContainsKey("Trackers")) continue; // Already has trackers

            // Collect trackers from all Arr instances, deduplicate by URI
            var promoted = new Dictionary<string, TomlTable>(StringComparer.OrdinalIgnoreCase);
            foreach (var arrKvp in root)
            {
                if (!ArrSectionHelper.IsArrSection(arrKvp.Key))
                    continue;
                if (arrKvp.Value is not TomlTable arrTable) continue;
                if (!arrTable.TryGetValue("Torrent", out var tObj) || tObj is not TomlTable torrentTable) continue;
                if (!torrentTable.TryGetValue("Trackers", out var trObj)) continue;

                foreach (var trackerTable in GetTrackerTables(trObj))
                {
                    var uri = trackerTable.TryGetValue("URI", out var uriObj) ? uriObj?.ToString()?.Trim().TrimEnd('/') ?? "" : "";
                    if (!string.IsNullOrEmpty(uri) && !promoted.ContainsKey(uri))
                        promoted[uri] = trackerTable;
                }
            }

            if (promoted.Count > 0)
            {
                var trackerArray = new TomlArray();
                foreach (var t in promoted.Values)
                    trackerArray.Add(t);
                qbitTable["Trackers"] = trackerArray;
                changed = true;
            }
            else
            {
                qbitTable["Trackers"] = new TomlArray();
                changed = true;
            }
        }

        return changed;
    }

    /// <summary>
    /// Validate configuration and fill missing values with defaults. Normalize Theme/ViewDensity casing.
    /// Matches qBitrr's _validate_and_fill_config().
    /// </summary>
    private static bool ValidateAndFillConfig(TomlTable root)
    {
        var changed = false;

        // --- Settings defaults ---
        if (!root.ContainsKey("Settings"))
            root["Settings"] = new TomlTable();
        if (root["Settings"] is TomlTable settings)
        {
            var settingsDefaults = new (string Key, object Default)[]
            {
                ("HistoryRetentionDays", (long)30),
                ("ConsoleLevel", "INFO"),
                ("Logging", true),
                ("NoInternetSleepTimer", (long)15),
                ("LoopSleepTimer", (long)5),
                ("SearchLoopDelay", (long)(-1)),
                ("FailedCategory", "failed"),
                ("RecheckCategory", "recheck"),
                ("Tagless", false),
                ("IgnoreTorrentsYoungerThan", (long)180),
                ("FFprobeAutoUpdate", true),
                ("AutoUpdateEnabled", false),
                ("AutoUpdateCron", "0 3 * * 0"),
                ("AutoUpdateChannel", "latest"),
                ("AutoRestartProcesses", true),
                ("MaxProcessRestarts", (long)5),
                ("ProcessRestartWindow", (long)300),
                ("ProcessRestartDelay", (long)5),
            };
            foreach (var (key, defaultVal) in settingsDefaults)
            {
                if (!settings.ContainsKey(key))
                {
                    settings[key] = defaultVal;
                    changed = true;
                }
            }

            // PingURLS default (array)
            if (!settings.ContainsKey("PingURLS"))
            {
                var pingArr = new TomlArray { "one.one.one.one", "dns.google.com" };
                settings["PingURLS"] = pingArr;
                changed = true;
            }
        }

        // --- WebUI defaults ---
        if (!root.ContainsKey("WebUI"))
            root["WebUI"] = new TomlTable();
        if (root["WebUI"] is TomlTable webui)
        {
            var webuiDefaults = new (string Key, object Default)[]
            {
                ("Host", "0.0.0.0"),
                ("Port", (long)6969),
                ("Token", ""),
                ("AuthDisabled", false),
                ("OIDCEnabled", false),
                ("BehindHttpsProxy", false),
                ("UrlBase", ""),
                ("Username", ""),
                ("PasswordHash", ""),
                ("LiveArr", true),
                ("Theme", "System"),
                ("ViewDensity", "Comfortable"),
            };
            foreach (var (key, defaultVal) in webuiDefaults)
            {
                if (!webui.ContainsKey(key))
                {
                    webui[key] = defaultVal;
                    changed = true;
                }
            }

            // New installs: LocalAuthEnabled=false (qBitrr opt-in). Existing configs that already
            // have a password and auth enabled omitted the key when Torrentarr defaulted it to true.
            if (!webui.ContainsKey("LocalAuthEnabled"))
            {
                var authDisabled = webui.ContainsKey("AuthDisabled") && Convert.ToBoolean(webui["AuthDisabled"]);
                var hash = webui.TryGetValue("PasswordHash", out var passwordHashVal)
                    ? passwordHashVal?.ToString() ?? ""
                    : "";
                webui["LocalAuthEnabled"] = !authDisabled && !string.IsNullOrWhiteSpace(hash);
                changed = true;
            }

            // Normalize Theme casing
            if (webui.TryGetValue("Theme", out var themeVal))
            {
                var themeStr = themeVal?.ToString()?.Trim().ToLowerInvariant() ?? "system";
                var normalized = themeStr switch
                {
                    "light" => "Light",
                    "dark" => "Dark",
                    "midnight" => "Midnight",
                    _ => "System",
                };
                if (themeVal?.ToString() != normalized)
                {
                    webui["Theme"] = normalized;
                    changed = true;
                }
            }

            // Normalize ViewDensity casing
            if (webui.TryGetValue("ViewDensity", out var densityVal))
            {
                var densityStr = densityVal?.ToString()?.Trim().ToLowerInvariant() ?? "comfortable";
                var normalized = densityStr == "compact" ? "Compact" : "Comfortable";
                if (densityVal?.ToString() != normalized)
                {
                    webui["ViewDensity"] = normalized;
                    changed = true;
                }
            }
        }

        // --- qBit defaults ---
        foreach (var kvp in root)
        {
            if (!(kvp.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase) ||
                  kvp.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (kvp.Value is not TomlTable qbitTable) continue;

            var qbitDefaults = new (string Key, object Default)[]
            {
                ("Disabled", false),
                ("Host", "CHANGE_ME"),
                ("Port", (long)8080),
                ("UserName", "CHANGE_ME"),
                ("Password", "CHANGE_ME"),
                ("SkipTLSVerify", false),
            };
            foreach (var (key, defaultVal) in qbitDefaults)
            {
                if (!qbitTable.ContainsKey(key))
                {
                    qbitTable[key] = defaultVal;
                    changed = true;
                }
            }
        }

        // --- Arr EntrySearch defaults ---
        foreach (var kvp in root)
        {
            if (!ArrSectionHelper.IsArrSection(kvp.Key))
                continue;
            if (kvp.Value is not TomlTable arrTable) continue;

            if (!arrTable.ContainsKey("SkipTLSVerify"))
            {
                arrTable["SkipTLSVerify"] = false;
                changed = true;
            }

            if (!arrTable.TryGetValue("EntrySearch", out var esObj) || esObj is not TomlTable entrySearch) continue;

            var esDefaults = new (string Key, object Default)[]
            {
                ("ForceResetTempProfiles", false),
                ("TempProfileResetTimeoutMinutes", (long)0),
                ("ProfileSwitchRetryAttempts", (long)3),
            };
            foreach (var (key, defaultVal) in esDefaults)
            {
                if (!entrySearch.ContainsKey(key))
                {
                    entrySearch[key] = defaultVal;
                    changed = true;
                }
            }

            if (ArrSectionHelper.ArrTypeFromSectionName(kvp.Key) == "sonarr"
                && entrySearch.TryGetValue("SearchBySeries", out var mode))
            {
                var normalized = new SearchConfig { SearchBySeries = mode?.ToString() ?? "smart" }.SearchBySeries;
                if (normalized is "smart" or "series" or "season" or "episode" && !Equals(mode, normalized))
                {
                    entrySearch["SearchBySeries"] = normalized;
                    changed = true;
                }
            }

            // QualityProfileMappings as inline table
            if (!entrySearch.ContainsKey("QualityProfileMappings"))
            {
                entrySearch["QualityProfileMappings"] = new TomlTable();
                changed = true;
            }

            foreach (var providerKey in new[] { "Ombi", "Overseerr" })
            {
                if (!entrySearch.TryGetValue(providerKey, out var providerObj) || providerObj is not TomlTable providerTable)
                    continue;
                if (!providerTable.ContainsKey("SkipTLSVerify"))
                {
                    providerTable["SkipTLSVerify"] = false;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private SettingsConfig ParseSettings(TomlTable table)
    {
        var settings = new SettingsConfig();

        if (table.TryGetValue("ConfigVersion", out var configVersion))
            settings.ConfigVersion = configVersion?.ToString() ?? ExpectedConfigVersion;

        if (table.TryGetValue("ConsoleLevel", out var consoleLevel))
            settings.ConsoleLevel = consoleLevel?.ToString() ?? "INFO";

        if (table.TryGetValue("Logging", out var logging))
            settings.Logging = Convert.ToBoolean(logging);

        if (table.TryGetValue("NoInternetSleepTimer", out var noInternetSleep))
            settings.NoInternetSleepTimer = DurationParser.ParseToSeconds(noInternetSleep, 15);

        if (table.TryGetValue("LoopSleepTimer", out var loopSleep))
            settings.LoopSleepTimer = DurationParser.ParseToSeconds(loopSleep, 5);

        if (table.TryGetValue("SearchLoopDelay", out var searchDelay))
            settings.SearchLoopDelay = DurationParser.ParseToSeconds(searchDelay, -1);

        if (table.TryGetValue("FailedCategory", out var failedCat))
            settings.FailedCategory = failedCat?.ToString() ?? "failed";

        if (table.TryGetValue("RecheckCategory", out var recheckCat))
            settings.RecheckCategory = recheckCat?.ToString() ?? "recheck";

        if (table.TryGetValue("Tagless", out var tagless))
            settings.Tagless = Convert.ToBoolean(tagless);

        if (table.TryGetValue("IgnoreTorrentsYoungerThan", out var ignoreYounger))
            settings.IgnoreTorrentsYoungerThan = DurationParser.ParseToSeconds(ignoreYounger, 180);

        if (table.TryGetValue("PingURLS", out var pingUrls) && pingUrls is TomlArray pingArray)
            settings.PingURLS = pingArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("FFprobeAutoUpdate", out var ffprobeAuto))
            settings.FFprobeAutoUpdate = Convert.ToBoolean(ffprobeAuto);

        if (table.TryGetValue("AutoUpdateEnabled", out var autoUpdate))
            settings.AutoUpdateEnabled = Convert.ToBoolean(autoUpdate);

        if (table.TryGetValue("HistoryRetentionDays", out var retention))
            settings.HistoryRetentionDays = Convert.ToInt32(retention);
        if (settings.HistoryRetentionDays <= 0) throw new FormatException("HistoryRetentionDays must be positive.");

        if (table.TryGetValue("AutoUpdateCron", out var updateCron))
            settings.AutoUpdateCron = updateCron?.ToString() ?? "0 3 * * 0";
        if (table.TryGetValue("SharedFileFilters", out var sharedFilters) && sharedFilters is IEnumerable<object> filterDefinitions)
            settings.SharedFileFilters = filterDefinitions.OfType<TomlTable>().Select(row => new SharedFileFilterDefinition
            {
                Name = row.TryGetValue("Name", out var name) ? name?.ToString() ?? "" : "",
                Source = row.TryGetValue("Source", out var source) ? source?.ToString() ?? "" : ""
            }).ToList();
        if (table.TryGetValue("IssueAlertsEnabled", out var issueAlertsEnabled))
            settings.IssueAlertsEnabled = Convert.ToBoolean(issueAlertsEnabled);
        if (table.TryGetValue("IssueAlertsSecretUrl", out var issueAlertsUrl))
            settings.IssueAlertsSecretUrl = issueAlertsUrl?.ToString() ?? "";
        if (table.TryGetValue("IssueAlertTypes", out var issueAlertTypes) && issueAlertTypes is TomlArray alertArray)
            settings.IssueAlertTypes = alertArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("AutoUpdateChannel", out var updateChannel))
            settings.AutoUpdateChannel = NormalizeAutoUpdateChannel(updateChannel?.ToString());

        if (table.TryGetValue("AutoRestartProcesses", out var autoRestart))
            settings.AutoRestartProcesses = Convert.ToBoolean(autoRestart);

        if (table.TryGetValue("MaxProcessRestarts", out var maxRestarts))
            settings.MaxProcessRestarts = Convert.ToInt32(maxRestarts);

        if (table.TryGetValue("ProcessRestartWindow", out var restartWindow))
            settings.ProcessRestartWindow = DurationParser.ParseToSeconds(restartWindow, 300);

        if (table.TryGetValue("ProcessRestartDelay", out var restartDelay))
            settings.ProcessRestartDelay = DurationParser.ParseToSeconds(restartDelay, 5);

        if (table.ContainsKey("TrackerRules") || table.ContainsKey("CategorySeedingRules"))
        {
            var minima = TomlSerializer.Deserialize<SettingsConfig>(TomlSerializer.Serialize(table));
            settings.TrackerRules = minima?.TrackerRules;
            settings.CategorySeedingRules = minima?.CategorySeedingRules;
        }

        return settings;
    }

    private static TomlTable? ReadCanonicalTorrentClients(TomlTable root)
    {
        if (!root.TryGetValue("TorrentClient", out var value)) return null;
        if (value is not TomlTable clients)
            throw new InvalidDataException("The torrent client configuration must be a table (TorrentClient).");
        if (clients.Values.Any(client => client is not TomlTable))
            throw new InvalidDataException("Each torrent client entry must be a table.");
        return clients;
    }

    private bool MigrateTorrentClientSections(TomlTable root)
    {
        var old = root.Where(pair => pair.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase)
            || pair.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (old.Length == 0) return false;
        if (!root.TryGetValue("TorrentClient", out var value))
            root["TorrentClient"] = value = new TomlTable();
        if (value is not TomlTable clients)
            throw new InvalidDataException("TorrentClient must be a table.");
        if (old.Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != old.Length)
            throw new InvalidDataException("A torrent client instance is declared more than once (IDs are case-insensitive).");
        foreach (var (id, source) in old)
        {
            if (clients.Keys.Contains(id, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"Torrent client instance '{id}' is declared in both legacy and canonical sections.");
            if (source is not TomlTable table)
                throw new InvalidDataException($"Torrent client '{id}' must be a table.");
            // Normalize old durations, aliases and defaults through the same parser as the previous build.
            clients[id] = TomlSerializer.Deserialize<TomlTable>(TomlSerializer.Serialize(ParseQBit(table)))!;
            root.Remove(id);
        }
        return true;
    }

    internal static string? ObsoleteClientEnvironmentError(TorrentarrConfig config, bool warn = false)
    {
        foreach (var field in new[] { "DISABLED", "AUTO_RESUME", "HOST", "PORT", "USERNAME", "PASSWORD" })
        {
            var obsolete = new[] { "TORRENTARR_QBIT_" + field, "QBITRR_QBIT_" + field }
                .Where(name => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))).ToArray();
            if (obsolete.Length == 0) continue;
            var replacement = ConfigValidationHelper.TorrentClientEnvironmentPrefix("qBit") + field;
            var supplied = Environment.GetEnvironmentVariable(replacement);
            var valid = !string.IsNullOrEmpty(supplied) && (field switch
            {
                "PORT" => int.TryParse(supplied, out var port) && port is > 0 and <= 65535,
                "HOST" => !string.IsNullOrWhiteSpace(supplied),
                "DISABLED" or "AUTO_RESUME" => supplied.Trim().ToLowerInvariant() is "true" or "false" or "1" or "0" or "yes" or "no" or "on" or "off" or "y" or "n" or "t" or "f",
                _ => true
            });
            if (config.GetTorrentClient("qBit") is not { } client
                || !string.Equals(ReadClientEnvironmentOverrides("qBit").TryGetValue("Type", out var type) ? (string)type : client.Type,
                    "qbittorrent", StringComparison.OrdinalIgnoreCase) || !valid)
                return $"Obsolete torrent client environment variable(s): {string.Join(", ", obsolete)}. Move them to the intended client's TORRENTARR_CLIENT_<ID>_* variables and remove the old names (for qBit: {replacement}). Configuration was not changed.";
            if (warn) Console.Error.WriteLine($"Ignoring obsolete torrent client environment variable(s) {string.Join(", ", obsolete)} in favor of {replacement}. Remove the old names.");
        }
        return null;
    }

    public static string? LegacyStorageEnvironmentSaveError()
    {
        var active = new List<string>();
        foreach (var suffix in new[] { "COMPLETED_DOWNLOAD_FOLDER", "FREE_SPACE", "FREE_SPACE_FOLDER", "AUTO_PAUSE_RESUME" })
        {
            var primary = "TORRENTARR_SETTINGS_" + suffix;
            var alias = "QBITRR_SETTINGS_" + suffix;
            // Match load-time precedence, including an explicitly empty primary suppressing its alias.
            var name = Environment.GetEnvironmentVariable(primary) != null ? primary : alias;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name))) active.Add(name);
        }
        return active.Count == 0 ? null
            : $"Legacy global storage environment overrides ({string.Join(", ", active)}) can affect client paths and protection monitors. Remove them, configure each client's DownloadPath, FreeSpace and AutoResume in the canonical configuration, then reload before saving or publishing settings.";
    }

    private TorrentClientInstanceConfig ParseQBit(TomlTable table)
    {
        var qbit = new TorrentClientInstanceConfig();
        if (table.TryGetValue("AutoResume", out var autoResume))
            qbit.AutoResume = Convert.ToBoolean(autoResume);
        if (table.TryGetValue("TrackerRecoveryEnabled", out var recoveryEnabled))
            qbit.TrackerRecoveryEnabled = Convert.ToBoolean(recoveryEnabled);
        if (table.TryGetValue("TorrentScanIntervalSeconds", out var scanInterval))
            qbit.TorrentScanIntervalSeconds = Convert.ToInt32(scanInterval);

        if (table.TryGetValue("Disabled", out var disabled))
            qbit.Disabled = Convert.ToBoolean(disabled);

        if (table.TryGetValue("Host", out var host))
            qbit.Host = host?.ToString() ?? "CHANGE_ME";
        else
            qbit.Host = "CHANGE_ME";

        if (table.TryGetValue("Port", out var port))
            qbit.Port = Convert.ToInt32(port);
        else
            qbit.Port = 8080;

        if (table.TryGetValue("UserName", out var username))
            qbit.UserName = username?.ToString() ?? "CHANGE_ME";
        else
            qbit.UserName = "CHANGE_ME";

        if (table.TryGetValue("Password", out var password))
            qbit.Password = password?.ToString() ?? "CHANGE_ME";
        else
            qbit.Password = "CHANGE_ME";
        if (table.TryGetValue("AuthMode", out var authMode)) qbit.AuthMode = authMode?.ToString() ?? "";
        if (table.TryGetValue("APIKey", out var apiKey)) qbit.APIKey = apiKey?.ToString() ?? "";

        if (table.TryGetValue("SkipTLSVerify", out var skipTls))
            qbit.SkipTLSVerify = Convert.ToBoolean(skipTls);

        if (table.TryGetValue("FreeSpace", out var monitors))
            qbit.FreeSpace = TomlSerializer.Deserialize<TorrentClientInstanceConfig>(
                TomlSerializer.Serialize(new TomlTable { ["FreeSpace"] = monitors }))!.FreeSpace;

        if (table.TryGetValue("DownloadPath", out var downloadPath))
            qbit.DownloadPath = downloadPath?.ToString();

        if (table.TryGetValue("ManagedCategories", out var categories) && categories is TomlArray catArray)
            qbit.ManagedCategories = catArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("MatchSubcategories", out var matchSub))
            qbit.MatchSubcategories = Convert.ToBoolean(matchSub);

        if (table.TryGetValue("CategorySeeding", out var seedingObj) && seedingObj is TomlTable seedingTable)
            qbit.CategorySeeding = ParseCategorySeeding(seedingTable);

        if (table.TryGetValue("Trackers", out var trackersObj))
            qbit.Trackers = GetTrackerTables(trackersObj).Select(t => ParseTrackerConfig(t)).Where(t => t != null).ToList()!;

        if (table.TryGetValue("Maintenance", out var maintenanceObj) && maintenanceObj is TomlTable maintenanceTable)
            qbit.Maintenance = TomlSerializer.Deserialize<MaintenanceConfig>(TomlSerializer.Serialize(maintenanceTable)) ?? new();
        if (table.TryGetValue("Migration", out var migrationObj) && migrationObj is TomlTable migrationTable)
            qbit.Migration = TomlSerializer.Deserialize<MigrationNoticeDocument>(TomlSerializer.Serialize(migrationTable)) ?? new();

        return qbit;
    }

    private static bool HasMinSeedingTimeAlias(TomlTable table) =>
        table.ContainsKey("MinSeedingTime") || table.ContainsKey("MinSeedTime");

    private static bool ShouldFillHnrField(TomlTable table, string field) =>
        !table.ContainsKey(field)
        && (field != "MinSeedingTimeDays" || !HasMinSeedingTimeAlias(table));

    private TrackerConfig? ParseTrackerConfig(TomlTable? table, TrackerConfig? target = null)
    {
        if (table == null) return null;

        var tracker = target ?? new TrackerConfig();
        if (table.TryGetValue("Protection", out var protection))
        {
            if (protection is not TomlTable policy)
                throw new InvalidDataException("Tracker Protection must be a table.");
            tracker.Protection = TomlSerializer.Deserialize<ProtectionOverrideConfig>(TomlSerializer.Serialize(policy));
        }

        if (table.TryGetValue("Name", out var name))
            tracker.Name = name?.ToString();

        if (table.TryGetValue("URI", out var uri) || table.TryGetValue("Uri", out uri))
            tracker.Uri = uri?.ToString() ?? "";

        if (table.TryGetValue("Aliases", out var aliases))
        {
            if (aliases is not TomlArray values || values.Any(value => value is not string))
                throw new InvalidDataException("Tracker Aliases must be an array of hostnames.");
            tracker.Aliases = values.Cast<string>().ToList();
        }

        if (table.TryGetValue("Priority", out var priority))
            tracker.Priority = Convert.ToInt32(priority);

        if (table.TryGetValue("SortTorrents", out var sortTorrents))
            tracker.SortTorrents = Convert.ToBoolean(sortTorrents);

        if (table.TryGetValue("MaxUploadRatio", out var maxRatio))
            tracker.MaxUploadRatio = Convert.ToDouble(maxRatio);

        if (table.TryGetValue("MaxSeedingTime", out var maxTime))
            tracker.MaxSeedingTime = DurationParser.ParseToSeconds(maxTime);

        if (table.TryGetValue("RemoveTorrent", out var removeTorrent))
            tracker.RemoveTorrent = Convert.ToInt32(removeTorrent);

        if (table.TryGetValue("DownloadRateLimit", out var downloadLimit))
            tracker.DownloadRateLimit = Convert.ToInt32(downloadLimit);

        if (table.TryGetValue("UploadRateLimit", out var uploadLimit))
            tracker.UploadRateLimit = Convert.ToInt32(uploadLimit);

        if (table.TryGetValue("MaxETA", out var maxEta))
            tracker.MaxETA = DurationParser.ParseToSeconds(maxEta);

        // qBitrr Arr tracker sections use MaximumETA (not MaxETA)
        if (table.TryGetValue("MaximumETA", out var maximumEta))
            tracker.MaxETA = DurationParser.ParseToSeconds(maximumEta);

        if (table.TryGetValue("SuperSeedMode", out var superSeedMode))
            tracker.SuperSeedMode = Convert.ToBoolean(superSeedMode);

        // §3.1: Tracker management fields
        if (table.TryGetValue("RemoveIfExists", out var removeIfExists))
            tracker.RemoveIfExists = Convert.ToBoolean(removeIfExists);
        if (table.TryGetValue("AddTrackerIfMissing", out var addTrackerIfMissing))
            tracker.AddTrackerIfMissing = Convert.ToBoolean(addTrackerIfMissing);
        if (table.TryGetValue("AddTags", out var addTagsVal) && addTagsVal is Tomlyn.Model.TomlArray addTagsArr)
            tracker.AddTags = addTagsArr.OfType<string>().ToList();

        var protectionError = TrackerProtectionValidation.Validate(tracker.Protection);
        if (protectionError != null) throw new InvalidOperationException(protectionError);
        return tracker;
    }

    private CategorySeedingConfig ParseCategorySeeding(TomlTable table)
    {
        var seeding = new CategorySeedingConfig();
        if (table.TryGetValue("Protection", out var protection) && protection is TomlTable policy)
            seeding.Protection = TomlSerializer.Deserialize<ProtectionOverrideConfig>(TomlSerializer.Serialize(policy));

        if (table.TryGetValue("DownloadRateLimitPerTorrent", out var downloadLimit))
            seeding.DownloadRateLimitPerTorrent = Convert.ToInt32(downloadLimit);

        if (table.TryGetValue("UploadRateLimitPerTorrent", out var uploadLimit))
            seeding.UploadRateLimitPerTorrent = Convert.ToInt32(uploadLimit);

        if (table.TryGetValue("MaxUploadRatio", out var maxRatio))
            seeding.MaxUploadRatio = Convert.ToDouble(maxRatio);

        if (table.TryGetValue("MaxSeedingTime", out var maxTime))
            seeding.MaxSeedingTime = DurationParser.ParseToSeconds(maxTime);

        if (table.TryGetValue("RemoveMode", out var removeMode))
            seeding.RemoveTorrent = Convert.ToInt32(removeMode);

        if (table.TryGetValue("RemoveTorrent", out var removeTorrent))
            seeding.RemoveTorrent = Convert.ToInt32(removeTorrent);

        if (table.TryGetValue("StalledDelay", out var stalledDelay))
            seeding.StalledDelay = DurationParser.ParseToMinutes(stalledDelay, -1);
        if (table.TryGetValue("MinimumReportedSeeders", out var minimumReportedSeeders))
            seeding.MinimumReportedSeeders = Convert.ToInt32(minimumReportedSeeders);
        if (table.TryGetValue("MinimumUploadInactivitySeconds", out var minimumUploadInactivity))
            seeding.MinimumUploadInactivitySeconds = Convert.ToInt32(minimumUploadInactivity);

        if (table.TryGetValue("IgnoreTorrentsYoungerThan", out var ignoreYounger))
            seeding.IgnoreTorrentsYoungerThan = DurationParser.ParseToSeconds(ignoreYounger, 180);

        if (table.TryGetValue("Categories", out var categoriesObj))
        {
            seeding.Categories = GetTrackerTables(categoriesObj)
                .Select(ParseCategorySeedingOverride)
                .Where(category => category != null)
                .Cast<CategorySeedingCategoryOverride>()
                .ToList();
        }

        return seeding;
    }

    private CategorySeedingCategoryOverride? ParseCategorySeedingOverride(TomlTable table)
    {
        var category = new CategorySeedingCategoryOverride();
        if (table.TryGetValue("Protection", out var protection) && protection is TomlTable policy)
            category.Protection = TomlSerializer.Deserialize<ProtectionOverrideConfig>(TomlSerializer.Serialize(policy));
        if (table.TryGetValue("Name", out var name))
            category.Name = name?.ToString()?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(category.Name))
            return null;

        if (table.TryGetValue("DownloadRateLimitPerTorrent", out var downloadLimit))
            category.DownloadRateLimitPerTorrent = Convert.ToInt32(downloadLimit);
        if (table.TryGetValue("UploadRateLimitPerTorrent", out var uploadLimit))
            category.UploadRateLimitPerTorrent = Convert.ToInt32(uploadLimit);
        if (table.TryGetValue("MaxUploadRatio", out var maxRatio))
            category.MaxUploadRatio = Convert.ToDouble(maxRatio);
        if (table.TryGetValue("MaxSeedingTime", out var maxTime))
            category.MaxSeedingTime = DurationParser.ParseToSeconds(maxTime);
        if (table.TryGetValue("RemoveTorrent", out var removeTorrent))
            category.RemoveTorrent = Convert.ToInt32(removeTorrent);
        else if (table.TryGetValue("RemoveMode", out var removeMode))
            category.RemoveTorrent = Convert.ToInt32(removeMode);
        if (table.TryGetValue("StalledDelay", out var stalledDelayOverride))
            category.StalledDelay = DurationParser.ParseToMinutes(stalledDelayOverride, -1);
        if (table.TryGetValue("MinimumReportedSeeders", out var minimumReportedSeeders))
            category.MinimumReportedSeeders = Convert.ToInt32(minimumReportedSeeders);
        if (table.TryGetValue("MinimumUploadInactivitySeconds", out var minimumUploadInactivity))
            category.MinimumUploadInactivitySeconds = Convert.ToInt32(minimumUploadInactivity);
        if (table.TryGetValue("IgnoreTorrentsYoungerThan", out var ignoreOverride))
            category.IgnoreTorrentsYoungerThan = DurationParser.ParseToSeconds(ignoreOverride, 180);
        return category;
    }

    private WebUIConfig ParseWebUI(TomlTable table)
    {
        var webui = new WebUIConfig();

        if (table.TryGetValue("Host", out var host))
            webui.Host = host?.ToString() ?? "0.0.0.0";

        if (table.TryGetValue("Port", out var port))
            webui.Port = Convert.ToInt32(port);

        if (table.TryGetValue("Token", out var token))
            webui.Token = token?.ToString() ?? "";

        if (table.TryGetValue("BehindHttpsProxy", out var behindHttpsProxy))
            webui.BehindHttpsProxy = Convert.ToBoolean(behindHttpsProxy);

        if (table.TryGetValue("UrlBase", out var urlBase))
            webui.UrlBase = UrlBaseHelper.NormalizeUrlBase(urlBase);

        if (table.TryGetValue("AuthDisabled", out var authDisabledVal))
            webui.AuthDisabled = Convert.ToBoolean(authDisabledVal);
        if (table.TryGetValue("LocalAuthEnabled", out var localAuthVal))
            webui.LocalAuthEnabled = Convert.ToBoolean(localAuthVal);
        if (table.TryGetValue("OIDCEnabled", out var oidcEnabledVal))
            webui.OIDCEnabled = Convert.ToBoolean(oidcEnabledVal);

        if (table.TryGetValue("Username", out var username))
            webui.Username = username?.ToString() ?? "";

        if (table.TryGetValue("PasswordHash", out var passwordHash))
            webui.PasswordHash = passwordHash?.ToString() ?? "";

        if (!table.ContainsKey("LocalAuthEnabled")
            && !webui.AuthDisabled
            && !string.IsNullOrWhiteSpace(webui.PasswordHash))
        {
            webui.LocalAuthEnabled = true;
        }

        if (table.TryGetValue("LiveArr", out var liveArr))
            webui.LiveArr = Convert.ToBoolean(liveArr);

        if (table.TryGetValue("AllowInsecureExposure", out var allowInsecureExposure))
            webui.AllowInsecureExposure = Convert.ToBoolean(allowInsecureExposure);

        if (table.TryGetValue("AllowInsecureTokenQuery", out var allowInsecureTokenQuery))
            webui.AllowInsecureTokenQuery = Convert.ToBoolean(allowInsecureTokenQuery);

        if (table.TryGetValue("Theme", out var theme))
            webui.Theme = theme?.ToString() ?? "System";

        if (table.TryGetValue("ViewDensity", out var viewDensity))
            webui.ViewDensity = viewDensity?.ToString() ?? "Comfortable";

        if (table.TryGetValue("CorsAllowedOrigins", out var corsOrigins))
        {
            if (corsOrigins is not TomlArray origins || origins.Any(origin => origin is not string))
                throw new InvalidOperationException("CorsAllowedOrigins must be an array of HTTP(S) origin strings.");
            webui.CorsAllowedOrigins = origins.Cast<string>().ToList();
        }
        if (ConfigValidationHelper.ValidateCorsOrigins(webui) is { } corsError)
            throw new InvalidOperationException(corsError);

        if (table.TryGetValue("OIDC", out var oidcObj) && oidcObj is TomlTable oidcTable)
            webui.OIDC = ParseOIDC(oidcTable);

        return webui;
    }

    private static OIDCConfig ParseOIDC(TomlTable table)
    {
        var oidc = new OIDCConfig();
        if (table.TryGetValue("Authority", out var v)) oidc.Authority = v?.ToString() ?? "";
        if (table.TryGetValue("ClientId", out v)) oidc.ClientId = v?.ToString() ?? "";
        if (table.TryGetValue("ClientSecret", out v)) oidc.ClientSecret = v?.ToString() ?? "";
        if (table.TryGetValue("AdminClaimType", out v)) oidc.AdminClaimType = v?.ToString() ?? "";
        if (table.TryGetValue("AdminClaimValue", out v)) oidc.AdminClaimValue = v?.ToString() ?? "";
        if (table.TryGetValue("Scopes", out v)) oidc.Scopes = v?.ToString() ?? "openid profile";
        if (table.TryGetValue("CallbackPath", out v)) oidc.CallbackPath = v?.ToString() ?? "/signin-oidc";
        if (table.TryGetValue("RequireHttpsMetadata", out v)) oidc.RequireHttpsMetadata = Convert.ToBoolean(v);
        return oidc;
    }

    private static void ValidateStoredArrIdentities(TomlTable rootTable)
    {
        var sections = rootTable.Where(pair => ArrSectionHelper.IsArrSection(pair.Key)).ToArray();
        if (ArrSectionHelper.ValidateSectionNames(sections.Select(pair => pair.Key)) is { } nameError)
            throw new InvalidDataException(nameError);
        foreach (var (name, value) in sections)
        {
            if (value is not TomlTable table) throw new InvalidDataException($"Arr instance '{name}' must be a table.");
            var types = table.Where(pair => pair.Key.Equals("Type", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (types.Length > 1 || types.Length == 1 && types[0].Value is not string)
                throw new InvalidDataException($"Arr instance '{name}' Type must be a single string matching its section.");
            if (types.Length == 1 && ArrSectionHelper.TypeError(name, (string)types[0].Value) is { } typeError)
                throw new InvalidDataException(typeError);
        }
    }

    private Dictionary<string, ArrInstanceConfig> ParseArrInstances(TomlTable rootTable)
    {
        var instances = new Dictionary<string, ArrInstanceConfig>();

        foreach (var kvp in rootTable)
        {
            var sectionName = kvp.Key;
            if (kvp.Value is not TomlTable instanceTable)
                continue;

            var arrType = ArrSectionHelper.ArrTypeFromSectionName(sectionName);
            if (arrType == null)
                continue;

            var instance = new ArrInstanceConfig { Type = arrType };

            if (instanceTable.TryGetValue("URI", out var uri))
                instance.URI = uri?.ToString() ?? "";

            if (instanceTable.TryGetValue("APIKey", out var apiKey))
                instance.APIKey = apiKey?.ToString() ?? "";

            if (instanceTable.TryGetValue("SkipTLSVerify", out var skipTls))
                instance.SkipTLSVerify = Convert.ToBoolean(skipTls);

            if (instanceTable.TryGetValue("Managed", out var managed))
                instance.Managed = Convert.ToBoolean(managed);

            if (instanceTable.TryGetValue("Category", out var category))
                instance.Category = category?.ToString() ?? "";

            if (instanceTable.TryGetValue("SearchOnly", out var searchOnly))
                instance.SearchOnly = Convert.ToBoolean(searchOnly);

            if (instanceTable.TryGetValue("ProcessingOnly", out var procOnly))
                instance.ProcessingOnly = Convert.ToBoolean(procOnly);

            if (instanceTable.TryGetValue("MatchSubcategories", out var matchSub))
                instance.MatchSubcategories = Convert.ToBoolean(matchSub);

            if (instanceTable.TryGetValue("ReSearch", out var reSearch))
                instance.ReSearch = Convert.ToBoolean(reSearch);

            if (instanceTable.TryGetValue("importMode", out var importMode) ||
                instanceTable.TryGetValue("ImportMode", out importMode))
                instance.ImportMode = importMode?.ToString();

            if (instanceTable.TryGetValue("RssSyncTimer", out var rssSyncTimer))
                instance.RssSyncTimer = DurationParser.ParseToMinutes(rssSyncTimer, 1);

            if (instanceTable.TryGetValue("RefreshDownloadsTimer", out var refreshDownloadsTimer))
                instance.RefreshDownloadsTimer = DurationParser.ParseToMinutes(refreshDownloadsTimer, 1);

            if (instanceTable.TryGetValue("ArrErrorCodesToBlocklist", out var arrErrorCodes) && arrErrorCodes is TomlArray errorArray)
                instance.ArrErrorCodesToBlocklist = errorArray.Select(x => x?.ToString() ?? "").ToList();

            // Parse Torrent section with type-aware allowlist / exclusion defaults
            if (instanceTable.TryGetValue("Torrent", out var torrentObj) && torrentObj is TomlTable torrentTable)
                instance.Torrent = ParseTorrentConfig(torrentTable, arrType, instance.Category);
            else
            {
                instance.Torrent.FileExtensionAllowlist = ArrSectionHelper.DefaultFileExtensionAllowlist(arrType).ToList();
                instance.Torrent.FolderExclusionRegex = ArrSectionHelper.DefaultFolderExclusionRegex(arrType, instance.Category).ToList();
                instance.Torrent.FileNameExclusionRegex = ArrSectionHelper.DefaultFileNameExclusionRegex(arrType, instance.Category).ToList();
            }

            // Parse EntrySearch section
            if (instanceTable.TryGetValue("EntrySearch", out var searchObj) && searchObj is TomlTable searchTable)
                instance.Search = ParseSearchConfig(searchTable, instance.Type);

            instances[sectionName] = instance;
        }

        return instances;
    }

    private TorrentConfig ParseTorrentConfig(TomlTable table, string? arrType = null, string? category = null)
    {
        var torrent = new TorrentConfig
        {
            FileExtensionAllowlist = ArrSectionHelper.DefaultFileExtensionAllowlist(arrType).ToList(),
            FolderExclusionRegex = ArrSectionHelper.DefaultFolderExclusionRegex(arrType, category).ToList(),
            FileNameExclusionRegex = ArrSectionHelper.DefaultFileNameExclusionRegex(arrType, category).ToList()
        };

        if (table.TryGetValue("CaseSensitiveMatches", out var caseSensitive))
            torrent.CaseSensitiveMatches = Convert.ToBoolean(caseSensitive);

        if (table.TryGetValue("SharedFileFilters", out var sharedFilters) && sharedFilters is TomlArray sharedArray)
            torrent.SharedFileFilters = sharedArray.Select(x => x?.ToString() ?? "").ToList();
        if (table.TryGetValue("FailedTorrentAction", out var failedAction))
            torrent.FailedTorrentAction = failedAction?.ToString() ?? "";
        if (table.TryGetValue("FailedTorrentDestinations", out var failedRoutes) && failedRoutes is IEnumerable<object> routes)
            torrent.FailedTorrentDestinations = routes.OfType<TomlTable>().Select(row => new FailedTorrentDestination
            {
                Client = row.TryGetValue("Client", out var client) ? client?.ToString() ?? "" : "",
                Category = row.TryGetValue("Category", out var category) ? category?.ToString() ?? "" : ""
            }).ToList();
        if (table.TryGetValue("RescueBlockedImports", out var rescueBlockedImports))
            torrent.RescueBlockedImports = Convert.ToBoolean(rescueBlockedImports);
        if (table.TryGetValue("RequireImportConfirmationBeforeRemoval", out var requireImportConfirmation))
            torrent.RequireImportConfirmationBeforeRemoval = Convert.ToBoolean(requireImportConfirmation);
        if (table.TryGetValue("FolderExclusionRegex", out var folderExclusions) && folderExclusions is TomlArray folderArray)
            torrent.FolderExclusionRegex = folderArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("FileNameExclusionRegex", out var fileNameExclusions) && fileNameExclusions is TomlArray fileNameArray)
            torrent.FileNameExclusionRegex = fileNameArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("FileExtensionAllowlist", out var fileExtensions) && fileExtensions is TomlArray extArray)
            torrent.FileExtensionAllowlist = extArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("AutoDelete", out var autoDelete))
            torrent.AutoDelete = Convert.ToBoolean(autoDelete);

        if (table.TryGetValue("IgnoreTorrentsYoungerThan", out var ignoreYounger))
            torrent.IgnoreTorrentsYoungerThan = DurationParser.ParseToSeconds(ignoreYounger, 180);

        if (table.TryGetValue("MaximumETA", out var maxEta))
            torrent.MaximumETA = DurationParser.ParseToSeconds(maxEta);

        if (table.TryGetValue("MaximumDeletablePercentage", out var maxDeletablePct))
            torrent.MaximumDeletablePercentage = Convert.ToDouble(maxDeletablePct);

        if (table.TryGetValue("DoNotRemoveSlow", out var doNotRemoveSlow))
            torrent.DoNotRemoveSlow = Convert.ToBoolean(doNotRemoveSlow);
        if (table.TryGetValue("RespectAlternateSpeedLimits", out var respectAlternateSpeedLimits))
            torrent.RespectAlternateSpeedLimits = Convert.ToBoolean(respectAlternateSpeedLimits);
        if (table.TryGetValue("MetadataStallMinutes", out var metadataStallMinutes))
            torrent.MetadataStallMinutes = Convert.ToInt32(metadataStallMinutes);
        if (table.TryGetValue("ResetStallOnDownloadProgress", out var resetStallOnDownloadProgress))
            torrent.ResetStallOnDownloadProgress = Convert.ToBoolean(resetStallOnDownloadProgress);

        if (table.TryGetValue("StalledDelay", out var stalledDelay))
            torrent.StalledDelay = DurationParser.ParseToMinutes(stalledDelay, 15);

        if (table.TryGetValue("StallCheckAvailability", out var checkAvailability))
            torrent.StallCheckAvailability = checkAvailability is bool enabled
                ? enabled : throw new FormatException("StallCheckAvailability must be a boolean.");
        if (table.TryGetValue("StallMinimumDownloadSpeed", out var minimumSpeed))
        {
            if (minimumSpeed is bool || !double.TryParse(Convert.ToString(minimumSpeed, System.Globalization.CultureInfo.InvariantCulture),
                    System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var speed)
                || !double.IsFinite(speed) || speed < 0)
                throw new FormatException("StallMinimumDownloadSpeed must be a finite, nonnegative number.");
            torrent.StallMinimumDownloadSpeed = speed;
        }

        if (table.TryGetValue("ReSearchStalled", out var reSearchStalled))
            torrent.ReSearchStalled = Convert.ToBoolean(reSearchStalled);

        // Some configs (e.g. Lidarr) place these directly on Torrent rather than Torrent.SeedingMode
        if (table.TryGetValue("RemoveDeadTrackers", out var removeDeadTrackers))
            torrent.RemoveDeadTrackers = Convert.ToBoolean(removeDeadTrackers);

        if (table.TryGetValue("RemoveTrackerWithMessage", out var removeMsgs) && removeMsgs is TomlArray removeMsgArray)
            torrent.RemoveTrackerWithMessage = removeMsgArray.Select(x => x?.ToString() ?? "").ToList();

        // Parse [[Arr.Torrent.Trackers]] array-of-tables (TomlTableArray from [[...]] or TomlArray from programmatic)
        if (table.TryGetValue("Trackers", out var trackersObj))
            torrent.Trackers = GetTrackerTables(trackersObj).Select(t => ParseTrackerConfig(t)).Where(t => t != null).ToList()!;

        // Parse SeedingMode section
        if (table.TryGetValue("SeedingMode", out var seedingModeObj) && seedingModeObj is TomlTable seedingModeTable)
        {
            torrent.SeedingMode = ParseSeedingModeConfig(seedingModeTable);
        }

        return torrent;
    }

    private SeedingModeConfig ParseSeedingModeConfig(TomlTable table)
    {
        var seeding = new SeedingModeConfig();

        if (table.TryGetValue("DownloadRateLimitPerTorrent", out var downloadLimit))
            seeding.DownloadRateLimitPerTorrent = Convert.ToInt32(downloadLimit);

        if (table.TryGetValue("UploadRateLimitPerTorrent", out var uploadLimit))
            seeding.UploadRateLimitPerTorrent = Convert.ToInt32(uploadLimit);

        if (table.TryGetValue("MaxUploadRatio", out var maxRatio))
            seeding.MaxUploadRatio = Convert.ToDouble(maxRatio);

        if (table.TryGetValue("MaxSeedingTime", out var maxTime))
            seeding.MaxSeedingTime = DurationParser.ParseToSeconds(maxTime);

        if (table.TryGetValue("RemoveTorrent", out var removeTorrent))
            seeding.RemoveTorrent = Convert.ToInt32(removeTorrent);

        if (table.TryGetValue("RemoveDeadTrackers", out var removeDeadTrackers))
            seeding.RemoveDeadTrackers = Convert.ToBoolean(removeDeadTrackers);

        if (table.TryGetValue("RemoveTrackerWithMessage", out var removeMessages) && removeMessages is TomlArray msgArray)
            seeding.RemoveTrackerWithMessage = msgArray.Select(x => x?.ToString() ?? "").ToList();

        // HnR settings are now tracker-only (removed from SeedingMode in v5.9.1)
        // These fields are still parsed for backwards compatibility with old configs

        return seeding;
    }

    private SearchConfig ParseSearchConfig(TomlTable table, string arrType)
    {
        var search = new SearchConfig();

        if (table.TryGetValue("SearchMissing", out var searchMissing))
            search.SearchMissing = Convert.ToBoolean(searchMissing);

        if (table.TryGetValue("AlsoSearchSpecials", out var searchSpecials))
            search.AlsoSearchSpecials = Convert.ToBoolean(searchSpecials);

        if (table.TryGetValue("Unmonitored", out var unmonitored))
            search.Unmonitored = Convert.ToBoolean(unmonitored);

        if (table.TryGetValue("SearchLimit", out var searchLimit))
            search.SearchLimit = Convert.ToInt32(searchLimit);
        if (table.TryGetValue("RecentGrabCooldownMinutes", out var grabCooldown))
            search.RecentGrabCooldownMinutes = Convert.ToInt32(grabCooldown);
        if (table.TryGetValue("ActiveDownloadCeiling", out var activeDownloadCeiling))
            search.ActiveDownloadCeiling = Convert.ToInt32(activeDownloadCeiling);

        if (table.TryGetValue("IncludeTags", out var includeTags) && includeTags is TomlArray included)
            search.IncludeTags = included.Select(x => x?.ToString() ?? "").ToList();
        if (table.TryGetValue("ExcludeTags", out var excludeTags) && excludeTags is TomlArray excluded)
            search.ExcludeTags = excluded.Select(x => x?.ToString() ?? "").ToList();
        if (table.TryGetValue("UnsuccessfulSearchRestMinutes", out var restMinutes))
            search.UnsuccessfulSearchRestMinutes = Convert.ToInt32(restMinutes);
        if (table.TryGetValue("RequireRadarrAvailability", out var availability))
            search.RequireRadarrAvailability = Convert.ToBoolean(availability);
        if (table.TryGetValue("QuietHoursEnabled", out var quietEnabled)) search.QuietHoursEnabled = Convert.ToBoolean(quietEnabled);
        if (table.TryGetValue("QuietHoursStart", out var quietStart)) search.QuietHoursStart = quietStart.ToString() ?? "";
        if (table.TryGetValue("QuietHoursEnd", out var quietEnd)) search.QuietHoursEnd = quietEnd.ToString() ?? "";
        if (table.TryGetValue("QuietHoursTimeZone", out var quietZone)) search.QuietHoursTimeZone = quietZone.ToString() ?? "";

        if (table.TryGetValue("SearchByYear", out var searchByYear))
            search.SearchByYear = Convert.ToBoolean(searchByYear);

        if (table.TryGetValue("SearchInReverse", out var searchInReverse))
            search.SearchInReverse = Convert.ToBoolean(searchInReverse);

        if (table.TryGetValue("SearchRequestsEvery", out var searchRequestsEvery))
            search.SearchRequestsEvery = DurationParser.ParseToSeconds(searchRequestsEvery, 300);

        if (table.TryGetValue("DoUpgradeSearch", out var doUpgradeSearch))
            search.DoUpgradeSearch = Convert.ToBoolean(doUpgradeSearch);

        if (table.TryGetValue("QualityUnmetSearch", out var qualityUnmetSearch))
            search.QualityUnmetSearch = Convert.ToBoolean(qualityUnmetSearch);

        if (table.TryGetValue("CustomFormatUnmetSearch", out var customFormatUnmetSearch))
            search.CustomFormatUnmetSearch = Convert.ToBoolean(customFormatUnmetSearch);

        if (table.TryGetValue("ForceMinimumCustomFormat", out var forceMinCustomFormat))
            search.ForceMinimumCustomFormat = Convert.ToBoolean(forceMinCustomFormat);

        if (table.TryGetValue("SearchAgainOnSearchCompletion", out var searchAgainOnCompletion))
            search.SearchAgainOnSearchCompletion = Convert.ToBoolean(searchAgainOnCompletion);

        if (table.TryGetValue("UseTempForMissing", out var useTempForMissing))
            search.UseTempForMissing = Convert.ToBoolean(useTempForMissing);

        if (table.TryGetValue("KeepTempProfile", out var keepTempProfile))
            search.KeepTempProfile = Convert.ToBoolean(keepTempProfile);

        if (table.TryGetValue("QualityProfileMappings", out var profileMappings) && profileMappings is TomlTable mappingsTable)
        {
            search.QualityProfileMappings = new Dictionary<string, string>();
            foreach (var mapping in mappingsTable)
            {
                search.QualityProfileMappings[mapping.Key] = mapping.Value?.ToString() ?? "";
            }
        }

        if (table.TryGetValue("ForceResetTempProfiles", out var forceResetTempProfiles))
            search.ForceResetTempProfiles = Convert.ToBoolean(forceResetTempProfiles);

        if (table.TryGetValue("TempProfileResetTimeoutMinutes", out var tempProfileResetTimeout))
            search.TempProfileResetTimeoutMinutes = DurationParser.ParseToMinutes(tempProfileResetTimeout, 0);

        if (table.TryGetValue("ProfileSwitchRetryAttempts", out var profileSwitchRetryAttempts))
            search.ProfileSwitchRetryAttempts = Convert.ToInt32(profileSwitchRetryAttempts);

        if (table.TryGetValue("MainQualityProfile", out var mainProfiles) && mainProfiles is TomlArray mainArray)
            search.MainQualityProfile = mainArray.Select(x => x?.ToString() ?? "").ToList();

        if (table.TryGetValue("TempQualityProfile", out var tempProfiles) && tempProfiles is TomlArray tempArray)
            search.TempQualityProfile = tempArray.Select(x => x?.ToString() ?? "").ToList();

        // Sonarr-specific options
        if (arrType == "sonarr")
        {
            if (table.TryGetValue("SearchBySeries", out var searchBySeries))
                search.SearchBySeries = searchBySeries?.ToString() ?? "smart";

            if (table.TryGetValue("PrioritizeTodaysReleases", out var prioritizeTodaysReleases))
                search.PrioritizeTodaysReleases = Convert.ToBoolean(prioritizeTodaysReleases);
        }

        // Parse Ombi section
        if (table.TryGetValue("Ombi", out var ombiObj) && ombiObj is TomlTable ombiTable)
        {
            search.Ombi = ParseOmbiConfig(ombiTable);
        }

        // Parse Overseerr section
        if (table.TryGetValue("Overseerr", out var overseerrObj) && overseerrObj is TomlTable overseerrTable)
        {
            search.Overseerr = ParseOverseerrConfig(overseerrTable);
        }

        return search;
    }

    private OmbiConfig ParseOmbiConfig(TomlTable table)
    {
        var ombi = new OmbiConfig();

        if (table.TryGetValue("SearchOmbiRequests", out var searchOmbiRequests))
            ombi.SearchOmbiRequests = Convert.ToBoolean(searchOmbiRequests);

        if (table.TryGetValue("OmbiURI", out var ombiUri))
            ombi.OmbiURI = ombiUri?.ToString() ?? "";

        if (table.TryGetValue("OmbiAPIKey", out var ombiApiKey))
            ombi.OmbiAPIKey = ombiApiKey?.ToString() ?? "";

        if (table.TryGetValue("ApprovedOnly", out var approvedOnly))
            ombi.ApprovedOnly = Convert.ToBoolean(approvedOnly);

        if (table.TryGetValue("SkipTLSVerify", out var skipTls))
            ombi.SkipTLSVerify = Convert.ToBoolean(skipTls);

        return ombi;
    }

    private OverseerrConfig ParseOverseerrConfig(TomlTable table)
    {
        var overseerr = new OverseerrConfig();

        if (table.TryGetValue("SearchOverseerrRequests", out var searchOverseerrRequests))
            overseerr.SearchOverseerrRequests = Convert.ToBoolean(searchOverseerrRequests);

        if (table.TryGetValue("OverseerrURI", out var overseerrUri))
            overseerr.OverseerrURI = overseerrUri?.ToString() ?? "";

        if (table.TryGetValue("OverseerrAPIKey", out var overseerrApiKey))
            overseerr.OverseerrAPIKey = overseerrApiKey?.ToString() ?? "";

        if (table.TryGetValue("ApprovedOnly", out var approvedOnly))
            overseerr.ApprovedOnly = Convert.ToBoolean(approvedOnly);

        if (table.TryGetValue("Is4K", out var is4K))
            overseerr.Is4K = Convert.ToBoolean(is4K);

        if (table.TryGetValue("SkipTLSVerify", out var skipTls))
            overseerr.SkipTLSVerify = Convert.ToBoolean(skipTls);

        return overseerr;
    }

    /// <summary>
    /// Load configuration, creating a default if not found
    /// </summary>
    public (TorrentarrConfig Config, bool CreatedDefault) LoadOrCreate()
    {
        if (!File.Exists(_configPath))
        {
            SaveDefaultConfig();
            return (Load(), true);
        }

        return (Load(), false);
    }

    private static Version ReadConfigVersion(TomlTable root) =>
        ParseConfigVersion(root.TryGetValue("Settings", out var value) && value is TomlTable settings
            && settings.TryGetValue("ConfigVersion", out var version) ? version?.ToString() : null);

    internal static Version ParseConfigVersion(string? value) =>
        Version.TryParse(value?.Split('-', '+')[0], out var version) ? version : new Version(0, 0, 1);

    /// <summary>
    /// Validates config version against expected. Used for GET /web/config warning and optional migration.
    /// </summary>
    /// <returns>(isValid, message, currentVersion). isValid is true if current &lt;= expected; message is set when mismatch (newer) or "migration_needed" (older).</returns>
    public static (bool IsValid, string? Message, string CurrentVersion) ValidateConfigVersion(TorrentarrConfig config)
    {
        var currentStr = config.Settings?.ConfigVersion ?? "0.0.1";
        var current = ParseConfigVersion(currentStr);
        var expected = ExpectedSchemaVersion;

        if (current == expected)
            return (true, null, currentStr);
        if (current < expected)
            return (true, "migration_needed", currentStr);
        return (false,
            $"Config version mismatch: found {currentStr}, expected {ExpectedConfigVersion}. Your config may have been created with a newer version and may not work correctly. Please update Torrentarr or restore a compatible config backup.",
            currentStr);
    }

    /// <summary>
    /// Generate default configuration matching qBitrr's gen_config.py
    /// </summary>
    public static TorrentarrConfig GenerateDefaultConfig()
    {
        return new TorrentarrConfig
        {
            Settings = new SettingsConfig
            {
                ConfigVersion = ExpectedConfigVersion,
                ConsoleLevel = "INFO",
                Logging = true,
                NoInternetSleepTimer = 15,
                LoopSleepTimer = 5,
                SearchLoopDelay = -1,
                FailedCategory = "failed",
                RecheckCategory = "recheck",
                Tagless = false,
                IgnoreTorrentsYoungerThan = 180,
                PingURLS = new List<string> { "one.one.one.one", "dns.google.com" },
                FFprobeAutoUpdate = true,
                AutoUpdateEnabled = false,
                AutoUpdateCron = "0 3 * * 0",
                AutoRestartProcesses = true,
                MaxProcessRestarts = 5,
                ProcessRestartWindow = 300,
                ProcessRestartDelay = 5
            },
            // QBit is intentionally omitted from default config — user adds it via WebUI
            // New installs: auth required, local login opt-in (qBitrr LocalAuthEnabled=false).
            WebUI = new WebUIConfig
            {
                Host = "0.0.0.0",
                Port = 6969,
                Token = "",
                AuthDisabled = false,
                BehindHttpsProxy = false,
                UrlBase = "",
                LocalAuthEnabled = false,
                AllowInsecureExposure = false,
                AllowInsecureTokenQuery = false,
                OIDCEnabled = false,
                Username = "",
                PasswordHash = "",
                LiveArr = true,
                Theme = "System",
                ViewDensity = "Comfortable"
            },
            ArrInstances = GenerateDefaultArrInstances()
        };
    }

    private static Dictionary<string, ArrInstanceConfig> GenerateDefaultArrInstances()
    {
        // Return empty dictionary on fresh install.
        // Users add Arr instances (Sonarr-TV, Radarr-1080, etc.) via the WebUI
        // or by editing config.toml manually.
        return new Dictionary<string, ArrInstanceConfig>();
    }

    /// <summary>
    /// Save configuration to TOML file
    /// </summary>
    public void SaveConfig(TorrentarrConfig config, string? path = null)
        => SaveConfigCore(config, path, rawDefaults: false);

    public bool TrySaveConfigIfUnchanged(TorrentarrConfig config, string persistedContent)
        => SaveConfigCore(config, null, rawDefaults: false, persistedContent);

    // Default generation writes model defaults, never environment-projected runtime state.
    public void SaveDefaultConfig() => SaveConfigCore(GenerateDefaultConfig(), null, rawDefaults: true);

    private bool SaveConfigCore(TorrentarrConfig config, string? path, bool rawDefaults, string? expectedContent = null)
    {
        var filePath = Path.GetFullPath(path ?? _configPath);
        using var mutation = ConfigMutationGuard.EnterPublication(filePath);
        var existing = File.Exists(filePath) ? File.ReadAllText(filePath) : null;
        if (expectedContent != null && existing != expectedContent) return false;
        if (existing != null) EnsureSupportedForWrite(TomlSerializer.Deserialize<TomlTable>(existing)!);
        var toml = rawDefaults ? GenerateTomlContent(config, rawDefaults: true) : SerializeConfig(config);
        TomlSerializer.Deserialize<TomlTable>(toml);
        // Coordinated writers hold the publication lease; detect direct file edits before replacement too.
        if (expectedContent != null && (!File.Exists(filePath) || File.ReadAllText(filePath) != expectedContent)) return false;
        ConfigMutationGuard.WriteAtomic(filePath, toml);
        return true;
    }

    // Token bootstrap updates only the actual persisted token, never the effective configuration.
    public string PersistGeneratedApiToken(string token)
    {
        var filePath = Path.GetFullPath(_configPath);
        using var mutation = ConfigMutationGuard.EnterPublication(filePath);
        var content = File.ReadAllText(filePath);
        var actual = TomlSerializer.Deserialize<TomlTable>(content)!;
        EnsureSupportedForWrite(actual);
        RestoreInterleavedTrackerRows(content, actual);
        if (!actual.TryGetValue("WebUI", out var value)) actual["WebUI"] = value = new TomlTable();
        if (value is not TomlTable webui) throw new InvalidDataException("WebUI must be a table.");
        if (webui.TryGetValue("Token", out var existing) && !string.IsNullOrEmpty(existing?.ToString()))
            return existing.ToString()!;
        webui["Token"] = token;
        ConfigMutationGuard.WriteAtomic(filePath, TomlSerializer.Serialize(actual));
        return token;
    }

    private static void EnsureSupportedForWrite(TomlTable existing)
    {
        ReadCanonicalTorrentClients(existing);
        if (ReadConfigVersion(existing) > ExpectedSchemaVersion)
            throw new InvalidOperationException($"This config was created by a newer Torrentarr build. Upgrade Torrentarr before saving it (supported schema {ExpectedConfigVersion}).");
    }

    public string SerializeConfig(TorrentarrConfig config)
    {
        if (ConfigValidationHelper.ArrIdentityError(config) is { } identityError)
            throw new InvalidDataException(identityError);
        if (ConfigValidationHelper.SpecialCategoryCollisionError(config) is { } specialError)
            throw new InvalidDataException(specialError);
        if (ConfigValidationHelper.DuplicateTorrentClientIdError(config) is { } duplicateClientId)
            throw new InvalidDataException(duplicateClientId);
        if (ObsoleteClientEnvironmentError(config) is { } obsoleteEnvironmentError)
            throw new InvalidDataException(obsoleteEnvironmentError);
        if (LegacyStorageEnvironmentSaveError() is { } storageEnvironmentError)
            throw new InvalidDataException(storageEnvironmentError);
        var toml = GenerateTomlContent(MaintenanceSimplificationMigration.Normalize(config));
        var proposed = TomlSerializer.Deserialize<TomlTable>(toml)!;
        var overrides = ApplyGlobalEnvironmentOverrides(new TorrentarrConfig());
        foreach (var name in config.ArrInstances.Keys)
        {
            var modes = new TomlTable();
            if (SearchOnlyOverride()) modes[nameof(ArrInstanceConfig.SearchOnly)] = true;
            if (ProcessingOnlyOverride()) modes[nameof(ArrInstanceConfig.ProcessingOnly)] = true;
            overrides[name] = modes;
        }
        if (!overrides.Values.OfType<TomlTable>().Any(table => table.Count > 0)) return toml;

        // Preserve the full tracker inventory if the TOML parser drops interleaved rows.
        RestoreInterleavedTrackerRows(toml, proposed);
        var previous = File.Exists(_configPath) ? TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(_configPath))! : new TomlTable();
        foreach (var (section, value) in overrides)
        {
            var fields = (TomlTable)value;
            if (fields.Count == 0) continue;
            var candidate = (TomlTable)proposed[section];
            var prior = previous.FirstOrDefault(pair => pair.Key.Equals(section, StringComparison.OrdinalIgnoreCase)).Value as TomlTable;
            if (prior == null && config.ArrInstances.ContainsKey(section))
                throw new InvalidDataException($"Remove the Arr runtime mode environment overrides and reload before creating '{section}' so its configured mode can be preserved.");
            foreach (var (field, effective) in fields)
            {
                if (!candidate.TryGetValue(field, out var supplied) || !SameValue(supplied, effective))
                    throw new InvalidDataException($"Setting '{section}.{field}' is controlled by an environment override. Remove the override and reload before editing it.");
                if (prior != null && prior.TryGetValue(field, out var original)) candidate[field] = original;
                else candidate.Remove(field);
            }
        }
        return TomlSerializer.Serialize(proposed);

        static bool SameValue(object? a, object? b) => a is TomlArray aa && b is TomlArray bb
            ? aa.SequenceEqual(bb) : Equals(a, b);
    }

    private string SerializeTorrentClients(TorrentarrConfig config)
    {
        var current = File.Exists(_configPath) ? TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(_configPath))! : new TomlTable();
        var persisted = ReadCanonicalTorrentClients(current) ?? new TomlTable();
        var oldClients = current.Where(pair => pair.Key.Equals("qBit", StringComparison.OrdinalIgnoreCase)
            || pair.Key.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase));
        var priorIds = persisted.Keys.Concat(oldClients.Select(pair => pair.Key)).ToArray();
        foreach (var id in priorIds)
            if (config.GetTorrentClient(id) == null && HasClientEnvironmentOverrides(id))
                throw new InvalidDataException($"Remove the environment overrides for torrent client '{id}' before removing or renaming it.");
        if (config.TorrentClients.Count == 0) return "";

        var canonical = new TorrentClientConfigDocument { TorrentClient = config.TorrentClients };
        var document = TomlSerializer.Deserialize<TomlTable>(TomlSerializer.Serialize(canonical))!;
        var clients = (TomlTable)document["TorrentClient"];
        // Client API snapshots contain the effective configuration. Keep on-disk settings
        // independent from environment values, and reject edits to currently overridden fields.
        // This also prevents a partially persisted endpoint/credential set on restart.
        var environmentById = clients.Keys.Concat(priorIds).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, ReadClientEnvironmentOverrides, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, value) in clients)
        {
            if (value is not TomlTable client) continue;
            var previous = persisted.FirstOrDefault(pair => pair.Key.Equals(id, StringComparison.OrdinalIgnoreCase)).Value as TomlTable
                ?? oldClients.FirstOrDefault(pair => pair.Key.Equals(id, StringComparison.OrdinalIgnoreCase)).Value as TomlTable;
            var overrides = environmentById[id];
            if (previous == null && overrides.Count > 0)
            {
                // A new ID has no on-disk values to restore; even matching overrides cannot prove the intended persisted settings.
                if (SearchOnlyOverride())
                    throw new InvalidDataException($"Remove the search-only environment override and reload before creating torrent client '{id}' so its configured enablement can be preserved.");
                throw new InvalidDataException($"Remove the environment overrides for torrent client '{id}' and reload before creating it so its configured settings can be preserved.");
            }
            foreach (var (field, effective) in overrides)
            {
                if (!client.TryGetValue(field, out var proposed) || !Equals(proposed, effective))
                    throw new InvalidDataException($"Torrent client '{id}' setting '{field}' is controlled by an environment override. Remove the override and reload before editing it.");
                if (previous != null && previous.TryGetValue(field, out var original))
                    client[field] = field switch
                    {
                        "Port" => Convert.ToInt64(original),
                        "Disabled" or "AutoResume" => Convert.ToBoolean(original),
                        _ => original.ToString() ?? ""
                    };
                else
                    client.Remove(field);
            }
            foreach (var field in new[] { "Password", "UserName" })
            {
                if (overrides.ContainsKey(field) || !client.TryGetValue(field, out var credential)) continue;
                // An environment credential copied from another client must not be written into a new scope.
                if (environmentById.Values.Any(other => other.TryGetValue(field, out var secret) && Equals(secret, credential))
                    && !(previous != null && previous.TryGetValue(field, out var existing) && Equals(existing, credential)))
                    throw new InvalidDataException($"Torrent client '{id}' setting '{field}' matches another client's environment credential. Configure credentials explicitly for this client before saving.");
            }
        }
        MaintenanceSimplificationMigration.Migrate(document);
        return TomlSerializer.Serialize(document);
    }

    private string GenerateTomlContent(TorrentarrConfig config, bool rawDefaults = false)
    {
        var sb = new System.Text.StringBuilder();

        sb.AppendLine("# This is a config file for Torrentarr");
        sb.AppendLine("# Make sure to change all entries of \"CHANGE_ME\"");
        sb.AppendLine();

        // Settings section
        sb.AppendLine("[Settings]");
        sb.AppendLine($"ConfigVersion = \"{EscapeTomlString(config.Settings.ConfigVersion)}\"");
        sb.AppendLine($"ConsoleLevel = \"{EscapeTomlString(config.Settings.ConsoleLevel)}\"");
        sb.AppendLine($"Logging = {config.Settings.Logging.ToString().ToLower()}");
        sb.AppendLine($"NoInternetSleepTimer = {config.Settings.NoInternetSleepTimer}");
        sb.AppendLine($"LoopSleepTimer = {config.Settings.LoopSleepTimer}");
        sb.AppendLine($"SearchLoopDelay = {config.Settings.SearchLoopDelay}");
        sb.AppendLine($"FailedCategory = \"{EscapeTomlString(config.Settings.FailedCategory)}\"");
        sb.AppendLine($"RecheckCategory = \"{EscapeTomlString(config.Settings.RecheckCategory)}\"");
        sb.AppendLine($"Tagless = {config.Settings.Tagless.ToString().ToLower()}");
        sb.AppendLine($"IgnoreTorrentsYoungerThan = {config.Settings.IgnoreTorrentsYoungerThan}");
        sb.AppendLine($"PingURLS = [{string.Join(", ", config.Settings.PingURLS.Select(u => $"\"{EscapeTomlString(u)}\""))}]");
        sb.AppendLine($"FFprobeAutoUpdate = {config.Settings.FFprobeAutoUpdate.ToString().ToLower()}");
        sb.AppendLine($"AutoUpdateEnabled = {config.Settings.AutoUpdateEnabled.ToString().ToLower()}");
        sb.AppendLine($"AutoUpdateCron = \"{EscapeTomlString(config.Settings.AutoUpdateCron)}\"");
        if (config.Settings.SharedFileFilters.Count > 0)
            sb.AppendLine($"SharedFileFilters = [{string.Join(", ", config.Settings.SharedFileFilters.Select(item => "{ Name = \"" + EscapeTomlString(item.Name) + "\", Source = \"" + EscapeTomlString(item.Source) + "\" }"))}]");
        sb.AppendLine($"HistoryRetentionDays = {config.Settings.HistoryRetentionDays}");
        if (config.Settings.IssueAlertsEnabled) sb.AppendLine("IssueAlertsEnabled = true");
        if (!string.IsNullOrEmpty(config.Settings.IssueAlertsSecretUrl))
            sb.AppendLine($"IssueAlertsSecretUrl = \"{EscapeTomlString(config.Settings.IssueAlertsSecretUrl)}\"");
        if (config.Settings.IssueAlertTypes.Count > 0)
            sb.AppendLine($"IssueAlertTypes = [{string.Join(", ", config.Settings.IssueAlertTypes.Select(type => $"\"{EscapeTomlString(type)}\""))}]");
        sb.AppendLine($"AutoUpdateChannel = \"{EscapeTomlString(config.Settings.AutoUpdateChannel)}\"");
        sb.AppendLine($"AutoRestartProcesses = {config.Settings.AutoRestartProcesses.ToString().ToLower()}");
        sb.AppendLine($"MaxProcessRestarts = {config.Settings.MaxProcessRestarts}");
        sb.AppendLine($"ProcessRestartWindow = {config.Settings.ProcessRestartWindow}");
        sb.AppendLine($"ProcessRestartDelay = {config.Settings.ProcessRestartDelay}");
        sb.AppendLine();

        if (config.Settings.TrackerRules?.Count > 0 || config.Settings.CategorySeedingRules?.Count > 0)
        {
            var minima = new TomlTable();
            static TomlTableArray Rows<T>(IEnumerable<T> rules)
            {
                var rows = new TomlTableArray();
                foreach (var rule in rules) rows.Add(TomlSerializer.Deserialize<TomlTable>(TomlSerializer.Serialize(rule))!);
                return rows;
            }
            if (config.Settings.TrackerRules?.Count > 0)
                minima["TrackerRules"] = Rows(config.Settings.TrackerRules);
            if (config.Settings.CategorySeedingRules?.Count > 0)
                minima["CategorySeedingRules"] = Rows(config.Settings.CategorySeedingRules);
            // Prefix array headings so the compatibility rules remain within Settings.
            foreach (var line in TomlSerializer.Serialize(minima).Trim().Split('\n'))
                sb.AppendLine(line.StartsWith("[[") ? "[[Settings." + line[2..] : line);
            sb.AppendLine();
        }

        // WebUI section
        sb.AppendLine("[WebUI]");
        sb.AppendLine($"Host = \"{EscapeTomlString(config.WebUI.Host)}\"");
        sb.AppendLine($"Port = {config.WebUI.Port}");
        sb.AppendLine($"Token = \"{EscapeTomlString(config.WebUI.Token)}\"");
        sb.AppendLine($"BehindHttpsProxy = {config.WebUI.BehindHttpsProxy.ToString().ToLower()}");
        sb.AppendLine($"UrlBase = \"{EscapeTomlString(config.WebUI.UrlBase)}\"");
        sb.AppendLine($"AuthDisabled = {config.WebUI.AuthDisabled.ToString().ToLower()}");
        sb.AppendLine($"LocalAuthEnabled = {config.WebUI.LocalAuthEnabled.ToString().ToLower()}");
        if (config.WebUI.AllowInsecureExposure.HasValue)
            sb.AppendLine($"AllowInsecureExposure = {config.WebUI.AllowInsecureExposure.Value.ToString().ToLower()}");
        if (config.WebUI.AllowInsecureTokenQuery.HasValue)
            sb.AppendLine($"AllowInsecureTokenQuery = {config.WebUI.AllowInsecureTokenQuery.Value.ToString().ToLower()}");
        sb.AppendLine($"OIDCEnabled = {config.WebUI.OIDCEnabled.ToString().ToLower()}");
        sb.AppendLine($"Username = \"{EscapeTomlString(config.WebUI.Username)}\"");
        sb.AppendLine($"PasswordHash = \"{EscapeTomlString(config.WebUI.PasswordHash)}\"");
        sb.AppendLine($"LiveArr = {config.WebUI.LiveArr.ToString().ToLower()}");
        sb.AppendLine($"Theme = \"{EscapeTomlString(config.WebUI.Theme)}\"");
        sb.AppendLine($"ViewDensity = \"{EscapeTomlString(config.WebUI.ViewDensity)}\"");
        sb.AppendLine($"CorsAllowedOrigins = [{string.Join(", ", config.WebUI.CorsAllowedOrigins.Select(origin => $"\"{EscapeTomlString(origin)}\""))}]");
        if (config.WebUI.OIDC != null)
        {
            var o = config.WebUI.OIDC;
            sb.AppendLine();
            sb.AppendLine("[WebUI.OIDC]");
            sb.AppendLine($"Authority = \"{EscapeTomlString(o.Authority)}\"");
            sb.AppendLine($"ClientId = \"{EscapeTomlString(o.ClientId)}\"");
            sb.AppendLine($"ClientSecret = \"{EscapeTomlString(o.ClientSecret)}\"");
            sb.AppendLine($"Scopes = \"{EscapeTomlString(o.Scopes)}\"");
            sb.AppendLine($"CallbackPath = \"{EscapeTomlString(o.CallbackPath)}\"");
            sb.AppendLine($"AdminClaimType = \"{EscapeTomlString(o.AdminClaimType)}\"");
            sb.AppendLine($"AdminClaimValue = \"{EscapeTomlString(o.AdminClaimValue)}\"");
            sb.AppendLine($"RequireHttpsMetadata = {o.RequireHttpsMetadata.ToString().ToLower()}");
        }
        sb.AppendLine();

        var clientToml = rawDefaults
            ? config.TorrentClients.Count == 0 ? "" : TomlSerializer.Serialize(new TorrentClientConfigDocument { TorrentClient = config.TorrentClients })
            : SerializeTorrentClients(config);
        if (clientToml.Length > 0)
        {
            sb.AppendLine(clientToml.Trim());
            sb.AppendLine();
        }

        // Arr instances
        foreach (var kvp in config.ArrInstances)
        {
            var instance = kvp.Value;
            var arrType = ArrSectionHelper.ArrTypeFromSectionName(kvp.Key)!;
            sb.AppendLine($"[{kvp.Key}]");
            sb.AppendLine($"Managed = {instance.Managed.ToString().ToLower()}");
            sb.AppendLine($"SearchOnly = {instance.SearchOnly.ToString().ToLowerInvariant()}");
            sb.AppendLine($"ProcessingOnly = {instance.ProcessingOnly.ToString().ToLowerInvariant()}");
            sb.AppendLine($"URI = \"{EscapeTomlString(instance.URI)}\"");
            sb.AppendLine($"APIKey = \"{EscapeTomlString(instance.APIKey)}\"");
            sb.AppendLine($"SkipTLSVerify = {instance.SkipTLSVerify.ToString().ToLower()}");
            sb.AppendLine($"Category = \"{EscapeTomlString(instance.Category)}\"");
            if (instance.MatchSubcategories.HasValue)
                sb.AppendLine($"MatchSubcategories = {instance.MatchSubcategories.Value.ToString().ToLower()}");
            sb.AppendLine($"ReSearch = {instance.ReSearch.ToString().ToLower()}");
            if (!string.IsNullOrWhiteSpace(instance.ImportMode))
                sb.AppendLine($"importMode = \"{EscapeTomlString(instance.ImportMode)}\"");
            sb.AppendLine($"RssSyncTimer = {instance.RssSyncTimer}");
            sb.AppendLine($"RefreshDownloadsTimer = {instance.RefreshDownloadsTimer}");
            sb.AppendLine($"{ArrBlocklistRules.FormatKey} = 1");
            if (instance.ArrErrorCodesToBlocklist.Count == 0
                && ArrBlocklistRules.RecommendedUpgradeRule(ArrSectionHelper.ArrTypeFromSectionName(kvp.Key)) is { } upgradeRule)
                sb.AppendLine($"# Optional ArrErrorCodesToBlocklist entry: \"{upgradeRule}\"");
            sb.AppendLine($"ArrErrorCodesToBlocklist = [{string.Join(", ", instance.ArrErrorCodesToBlocklist.Select(e => $"\"{EscapeTomlString(e)}\""))}]");
            sb.AppendLine();

            // Torrent section
            sb.AppendLine($"[{kvp.Key}.Torrent]");
            sb.AppendLine($"CaseSensitiveMatches = {instance.Torrent.CaseSensitiveMatches.ToString().ToLower()}");
            if (instance.Torrent.SharedFileFilters.Count > 0)
                sb.AppendLine($"SharedFileFilters = [{string.Join(", ", instance.Torrent.SharedFileFilters.Select(QuoteTomlPattern))}]");
            if (instance.Torrent.FailedTorrentAction != FailedTorrentRouting.Existing)
                sb.AppendLine($"FailedTorrentAction = \"{EscapeTomlString(instance.Torrent.FailedTorrentAction)}\"");
            if (instance.Torrent.FailedTorrentDestinations.Count > 0)
                sb.AppendLine($"FailedTorrentDestinations = [{string.Join(", ", instance.Torrent.FailedTorrentDestinations.Select(route => "{ Client = \"" + EscapeTomlString(route.Client) + "\", Category = \"" + EscapeTomlString(route.Category) + "\" }"))}]");
            if (instance.Torrent.RescueBlockedImports) sb.AppendLine("RescueBlockedImports = true");
            if (instance.Torrent.RequireImportConfirmationBeforeRemoval) sb.AppendLine("RequireImportConfirmationBeforeRemoval = true");
            sb.AppendLine($"FolderExclusionRegex = [{string.Join(", ", instance.Torrent.FolderExclusionRegex.Select(QuoteTomlPattern))}]");
            sb.AppendLine($"FileNameExclusionRegex = [{string.Join(", ", instance.Torrent.FileNameExclusionRegex.Select(QuoteTomlPattern))}]");
            // Use TOML literal strings (single-quoted) for file extensions so backslashes
            // in patterns like '\.r[0-9]{2}' are preserved verbatim without escape processing.
            sb.AppendLine($"FileExtensionAllowlist = [{string.Join(", ", instance.Torrent.FileExtensionAllowlist.Select(QuoteTomlPattern))}]");
            sb.AppendLine($"AutoDelete = {instance.Torrent.AutoDelete.ToString().ToLower()}");
            sb.AppendLine($"IgnoreTorrentsYoungerThan = {instance.Torrent.IgnoreTorrentsYoungerThan}");
            sb.AppendLine($"MaximumETA = {instance.Torrent.MaximumETA}");
            sb.AppendLine(FormattableString.Invariant($"MaximumDeletablePercentage = {instance.Torrent.MaximumDeletablePercentage}"));
            sb.AppendLine($"DoNotRemoveSlow = {instance.Torrent.DoNotRemoveSlow.ToString().ToLower()}");
            if (instance.Torrent.RespectAlternateSpeedLimits) sb.AppendLine("RespectAlternateSpeedLimits = true");
            if (instance.Torrent.MetadataStallMinutes != 0) sb.AppendLine($"MetadataStallMinutes = {instance.Torrent.MetadataStallMinutes}");
            if (instance.Torrent.ResetStallOnDownloadProgress) sb.AppendLine("ResetStallOnDownloadProgress = true");
            sb.AppendLine($"StalledDelay = {instance.Torrent.StalledDelay}");
            sb.AppendLine($"StallCheckAvailability = {instance.Torrent.StallCheckAvailability.ToString().ToLowerInvariant()}");
            sb.AppendLine(FormattableString.Invariant($"StallMinimumDownloadSpeed = {instance.Torrent.StallMinimumDownloadSpeed}"));
            sb.AppendLine($"ReSearchStalled = {instance.Torrent.ReSearchStalled.ToString().ToLower()}");
            sb.AppendLine();

            // Torrent.SeedingMode section
            var sm = instance.Torrent.SeedingMode ?? new SeedingModeConfig();
            var removeDead = sm.RemoveDeadTrackers ?? instance.Torrent.RemoveDeadTrackers;
            var removeMessages = sm.RemoveTrackerWithMessage ?? instance.Torrent.RemoveTrackerWithMessage;
            sb.AppendLine($"[{kvp.Key}.Torrent.SeedingMode]");
            sb.AppendLine($"DownloadRateLimitPerTorrent = {sm.DownloadRateLimitPerTorrent}");
            sb.AppendLine($"UploadRateLimitPerTorrent = {sm.UploadRateLimitPerTorrent}");
            sb.AppendLine(FormattableString.Invariant($"MaxUploadRatio = {sm.MaxUploadRatio}"));
            sb.AppendLine($"MaxSeedingTime = {sm.MaxSeedingTime}");
            if (sm.RemoveTorrent.HasValue) sb.AppendLine($"RemoveTorrent = {sm.RemoveTorrent}");
            if (removeDead.HasValue) sb.AppendLine($"RemoveDeadTrackers = {removeDead.Value.ToString().ToLowerInvariant()}");
            if (removeMessages != null) sb.AppendLine($"RemoveTrackerWithMessage = [{string.Join(", ", removeMessages.Select(m => $"\"{EscapeTomlString(m)}\""))}]");
            // HnR settings are now tracker-only (removed from SeedingMode in v5.9.1)
            sb.AppendLine();

            // EntrySearch section
            sb.AppendLine($"[{kvp.Key}.EntrySearch]");
            sb.AppendLine($"SearchMissing = {instance.Search.SearchMissing.ToString().ToLower()}");
            if (arrType == "sonarr")
            {
                sb.AppendLine($"AlsoSearchSpecials = {instance.Search.AlsoSearchSpecials.ToString().ToLower()}");
            }
            sb.AppendLine($"Unmonitored = {instance.Search.Unmonitored.ToString().ToLower()}");
            sb.AppendLine($"SearchLimit = {instance.Search.SearchLimit}");
            if (instance.Search.RecentGrabCooldownMinutes != 0)
                sb.AppendLine($"RecentGrabCooldownMinutes = {instance.Search.RecentGrabCooldownMinutes}");
            if (instance.Search.ActiveDownloadCeiling != 0)
                sb.AppendLine($"ActiveDownloadCeiling = {instance.Search.ActiveDownloadCeiling}");
            if (instance.Search.IncludeTags.Count > 0)
                sb.AppendLine($"IncludeTags = [{string.Join(", ", instance.Search.IncludeTags.Select(tag => "\"" + EscapeTomlString(tag) + "\""))}]");
            if (instance.Search.ExcludeTags.Count > 0)
                sb.AppendLine($"ExcludeTags = [{string.Join(", ", instance.Search.ExcludeTags.Select(tag => "\"" + EscapeTomlString(tag) + "\""))}]");
            if (instance.Search.UnsuccessfulSearchRestMinutes > 0)
                sb.AppendLine($"UnsuccessfulSearchRestMinutes = {instance.Search.UnsuccessfulSearchRestMinutes}");
            if (instance.Search.RequireRadarrAvailability) sb.AppendLine("RequireRadarrAvailability = true");
            if (instance.Search.QuietHoursEnabled) sb.AppendLine("QuietHoursEnabled = true");
            sb.AppendLine($"QuietHoursStart = \"{EscapeTomlString(instance.Search.QuietHoursStart)}\"");
            sb.AppendLine($"QuietHoursEnd = \"{EscapeTomlString(instance.Search.QuietHoursEnd)}\"");
            sb.AppendLine($"QuietHoursTimeZone = \"{EscapeTomlString(instance.Search.QuietHoursTimeZone)}\"");
            if (ArrSectionHelper.SupportsSearchByYear(arrType))
            {
                sb.AppendLine($"SearchByYear = {instance.Search.SearchByYear.ToString().ToLower()}");
            }
            sb.AppendLine($"SearchInReverse = {instance.Search.SearchInReverse.ToString().ToLower()}");
            sb.AppendLine($"SearchRequestsEvery = {instance.Search.SearchRequestsEvery}");
            sb.AppendLine($"DoUpgradeSearch = {instance.Search.DoUpgradeSearch.ToString().ToLower()}");
            sb.AppendLine($"QualityUnmetSearch = {instance.Search.QualityUnmetSearch.ToString().ToLower()}");
            sb.AppendLine($"CustomFormatUnmetSearch = {instance.Search.CustomFormatUnmetSearch.ToString().ToLower()}");
            sb.AppendLine($"ForceMinimumCustomFormat = {instance.Search.ForceMinimumCustomFormat.ToString().ToLower()}");
            sb.AppendLine($"SearchAgainOnSearchCompletion = {instance.Search.SearchAgainOnSearchCompletion.ToString().ToLower()}");
            sb.AppendLine($"UseTempForMissing = {instance.Search.UseTempForMissing.ToString().ToLower()}");
            sb.AppendLine($"KeepTempProfile = {instance.Search.KeepTempProfile.ToString().ToLower()}");
            // Unequal or ambiguous legacy list entries require review, including when startup persists an API token.
            if (instance.Search.MainQualityProfile.Count > 0 || instance.Search.TempQualityProfile.Count > 0)
            {
                sb.AppendLine($"MainQualityProfile = [{string.Join(", ", instance.Search.MainQualityProfile.Select(value => $"\"{EscapeTomlString(value)}\""))}]");
                sb.AppendLine($"TempQualityProfile = [{string.Join(", ", instance.Search.TempQualityProfile.Select(value => $"\"{EscapeTomlString(value)}\""))}]");
            }
            // Keep empty mappings so startup does not migrate again and replace the original backup.
            sb.AppendLine($"QualityProfileMappings = {{{string.Join(", ", instance.Search.QualityProfileMappings.Select(m => $"\"{EscapeTomlString(m.Key)}\" = \"{EscapeTomlString(m.Value)}\""))}}}");
            sb.AppendLine($"ForceResetTempProfiles = {instance.Search.ForceResetTempProfiles.ToString().ToLower()}");
            sb.AppendLine($"TempProfileResetTimeoutMinutes = {instance.Search.TempProfileResetTimeoutMinutes}");
            sb.AppendLine($"ProfileSwitchRetryAttempts = {instance.Search.ProfileSwitchRetryAttempts}");
            if (arrType == "sonarr")
            {
                sb.AppendLine($"SearchBySeries = \"{instance.Search.SearchBySeries}\"");
                sb.AppendLine($"PrioritizeTodaysReleases = {instance.Search.PrioritizeTodaysReleases.ToString().ToLower()}");
            }

            // Ombi section (not for Lidarr/Readarr)
            if (ArrSectionHelper.SupportsRequestIntegration(arrType))
            {
                var ombi = instance.Search.Ombi ?? new OmbiConfig();
                sb.AppendLine();
                sb.AppendLine($"[{kvp.Key}.EntrySearch.Ombi]");
                sb.AppendLine($"SearchOmbiRequests = {ombi.SearchOmbiRequests.ToString().ToLower()}");
                sb.AppendLine($"OmbiURI = \"{EscapeTomlString(string.IsNullOrEmpty(ombi.OmbiURI) ? "CHANGE_ME" : ombi.OmbiURI)}\"");
                sb.AppendLine($"OmbiAPIKey = \"{EscapeTomlString(string.IsNullOrEmpty(ombi.OmbiAPIKey) ? "CHANGE_ME" : ombi.OmbiAPIKey)}\"");
                sb.AppendLine($"ApprovedOnly = {ombi.ApprovedOnly.ToString().ToLower()}");
                sb.AppendLine($"SkipTLSVerify = {ombi.SkipTLSVerify.ToString().ToLower()}");

                var overseerr = instance.Search.Overseerr ?? new OverseerrConfig();
                sb.AppendLine();
                sb.AppendLine($"[{kvp.Key}.EntrySearch.Overseerr]");
                sb.AppendLine($"SearchOverseerrRequests = {overseerr.SearchOverseerrRequests.ToString().ToLower()}");
                sb.AppendLine($"OverseerrURI = \"{EscapeTomlString(string.IsNullOrEmpty(overseerr.OverseerrURI) ? "CHANGE_ME" : overseerr.OverseerrURI)}\"");
                sb.AppendLine($"OverseerrAPIKey = \"{EscapeTomlString(string.IsNullOrEmpty(overseerr.OverseerrAPIKey) ? "CHANGE_ME" : overseerr.OverseerrAPIKey)}\"");
                sb.AppendLine($"ApprovedOnly = {overseerr.ApprovedOnly.ToString().ToLower()}");
                sb.AppendLine($"Is4K = {overseerr.Is4K.ToString().ToLower()}");
                sb.AppendLine($"SkipTLSVerify = {overseerr.SkipTLSVerify.ToString().ToLower()}");
            }

            sb.AppendLine();
        }

        var trackers = config.Trackers.Concat(TrackerRules.ImportNested(config)).ToList();
        if (trackers.Count > 0)
        {
            var serialized = TomlSerializer.Serialize(new TrackerConfigDocument { Trackers = trackers });
            var table = TomlSerializer.Deserialize<TomlTable>(serialized)!;
            RestoreInterleavedTrackerRows(serialized, table);
            sb.AppendLine((NormalizeTrackerAliases(table) ? TomlSerializer.Serialize(table) : serialized).Trim());
        }

        return sb.ToString();
    }

    /// <summary>
    /// Keep sparse protection overrides inline without changing the following TOML section.
    /// </summary>
    private static string ProtectionInline(ProtectionOverrideConfig protection)
    {
        var obj = Newtonsoft.Json.Linq.JObject.FromObject(protection);
        return "{ " + string.Join(", ", obj.Properties().Where(p => p.Value.Type != Newtonsoft.Json.Linq.JTokenType.Null)
            .Select(p => p.Name + " = " + (p.Value.Type == Newtonsoft.Json.Linq.JTokenType.String
                ? "\"" + EscapeTomlString(p.Value.ToString()) + "\""
                : p.Value.ToString(Newtonsoft.Json.Formatting.None)))) + " }";
    }

    /// <summary>
    /// Escape special characters for TOML string values
    /// </summary>
    private static string QuoteTomlPattern(string value) =>
        value.Contains('\'') || value.Any(char.IsControl) ? $"\"{EscapeTomlString(value)}\"" : $"'{value}'";

    private static string EscapeTomlString(string value)
    {
        var quoted = Newtonsoft.Json.JsonConvert.ToString(value);
        return quoted[1..^1].Replace("\u007f", "\\u007f", StringComparison.Ordinal);
    }
}
