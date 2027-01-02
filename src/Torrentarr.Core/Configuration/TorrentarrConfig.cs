using System.Collections.Generic;
using Newtonsoft.Json;
using Tomlyn.Serialization;
using System.Text.Json.Serialization;

namespace Torrentarr.Core.Configuration;

/// <summary>
/// Root configuration model matching qBitrr config.toml structure
/// </summary>
public class TorrentarrConfig
{
    internal HashSet<string>? MonitoredPolicyCategoriesCache { get => Current.Categories; set => Current.Categories = value; }
    internal object MonitoredPolicyCategoriesCacheLock => Current.CacheLock;
    private sealed record State(SettingsConfig Settings,
        Dictionary<string, TorrentClientInstanceConfig> TorrentClients, WebUIConfig WebUI,
        Dictionary<string, ArrInstanceConfig> ArrInstances, List<ScopedTrackerConfig> Trackers, long Revision)
    {
        public HashSet<string>? Categories;
        public object CacheLock { get; } = new();
        public CancellationTokenSource Superseded { get; } = new();
        public Dictionary<string, ComponentState> Components { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private State _state = new(new(), new(), new(), new(), new(), 0);
    private sealed record ComponentState(long Revision, CancellationTokenSource Invalidated);
    private sealed record OperationState(State Snapshot, string? Component, ComponentState Version);
    private readonly AsyncLocal<OperationState?> _operation = new();
    private readonly object _operationGate = new();
    private string? _publicationPath;

    // Only the real publisher/worker transport binds a configuration to a shared snapshot.
    public void BindPublicationPath(string path) => Volatile.Write(ref _publicationPath, Path.GetFullPath(path));
    private State Current => _operation.Value?.Snapshot ?? Volatile.Read(ref _state);
    public SettingsConfig Settings { get => Current.Settings; set => _state = _state with { Settings = value }; }
    public Dictionary<string, TorrentClientInstanceConfig> TorrentClients { get => Current.TorrentClients; set => _state = _state with { TorrentClients = value }; }
    public WebUIConfig WebUI { get => Current.WebUI; set => _state = _state with { WebUI = value }; }
    public Dictionary<string, ArrInstanceConfig> ArrInstances { get => Current.ArrInstances; set => _state = _state with { ArrInstances = value }; }
    public List<ScopedTrackerConfig> Trackers { get => Current.Trackers; set => _state = _state with { Trackers = value }; }
    public List<ArrInstanceConfig> Arrs => ArrInstances.Values.ToList();
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore, TomlIgnore]
    public long Revision => Current.Revision;
    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore, TomlIgnore]
    public long LatestRevision => Volatile.Read(ref _state).Revision;
    public CancellationToken GetConfigurationChangedToken() => _operation.Value?.Version.Invalidated.Token ?? Current.Superseded.Token;

    public bool IsOperationCurrent()
    {
        var operation = _operation.Value;
        return operation == null || (!operation.Version.Invalidated.IsCancellationRequested
            && operation.Version.Revision == VersionFor(Volatile.Read(ref _state), operation.Component).Revision);
    }

    public long GetComponentRevision(string component) => VersionFor(Current, component).Revision;

    public long GetLatestComponentRevision(string component) => VersionFor(Volatile.Read(ref _state), component).Revision;

    private static ComponentState VersionFor(State state, string? component) =>
        component != null && state.Components.TryGetValue(component, out var version)
            ? version : new(state.Revision, state.Superseded);

    [Newtonsoft.Json.JsonIgnore, System.Text.Json.Serialization.JsonIgnore, TomlIgnore]
    public WebUIConfig LatestWebUI => Volatile.Read(ref _state).WebUI;

    public IReadOnlyDictionary<string, ArrInstanceConfig> GetLatestArrInstances() => Volatile.Read(ref _state).ArrInstances;
    public SettingsConfig GetLatestSettings() => Volatile.Read(ref _state).Settings;

    public bool IsSettingsCurrent(SettingsConfig settings) => ReferenceEquals(Volatile.Read(ref _state).Settings, settings);

    public bool GetLatestFileLogging() => Volatile.Read(ref _state).Settings.Logging;

    public string GetLatestConsoleLevel() => Volatile.Read(ref _state).Settings.ConsoleLevel;

    public TorrentClientInstanceConfig? GetLatestTorrentClient(string name)
    {
        var state = Volatile.Read(ref _state);
        foreach (var (id, client) in state.TorrentClients)
            if (string.Equals(id, name, StringComparison.OrdinalIgnoreCase)) return client;
        return null;
    }

    // Shared automation does not depend on per-Arr search pacing or presentation settings.
    public IDisposable BeginAutomationOperation() => BeginOperation(string.Empty);

    public void Apply(TorrentarrConfig source, long revision,
        IReadOnlyDictionary<string, ConfigurationComponentRevision>? components = null)
    {
        lock (_operationGate)
        {
            var previous = Volatile.Read(ref _state);
            var next = new State(source.Settings, source.TorrentClients,
                source.WebUI, source.ArrInstances, source.Trackers, revision);
            if (components != null)
                foreach (var (name, version) in components)
                    next.Components[name] = previous.Components.TryGetValue(name, out var old) && old.Revision == version.Revision
                        ? old : new(version.Revision, new CancellationTokenSource());

            Interlocked.Exchange(ref _state, next);
            _ = previous.Superseded.CancelAsync();
            foreach (var (name, old) in previous.Components)
                if (!next.Components.TryGetValue(name, out var current) || !ReferenceEquals(old, current))
                    _ = old.Invalidated.CancelAsync();
        }
    }

    public IDisposable BeginOperation() => BeginOperation(null);

    public IDisposable BeginOperation(string? component)
    {
        // Nested operations keep the caller's snapshot and admission scope.
        if (_operation.Value != null) return new Operation(() => { });
        var snapshot = Volatile.Read(ref _state);
        var version = VersionFor(snapshot, component);
        if (component != null && !snapshot.Components.ContainsKey(component)) component = null;
        _operation.Value = new(snapshot, component, version);
        var path = Volatile.Read(ref _publicationPath);
        var admission = path == null ? null : ConfigMutationGuard.BeginActionScope(path, snapshot.Revision,
            component, version.Revision, version.Invalidated.Token);
        return new Operation(() =>
        {
            admission?.Dispose();
            _operation.Value = null;
        });
    }
    // A cycle belongs to the current operation snapshot. Only the admission
    // token is invalidated on reload; an already-dispatched request keeps its deadline.
    public ConfigurationCycle BeginCycle(CancellationToken stoppingToken, TimeSpan? timeout = null) =>
        new(stoppingToken, GetConfigurationChangedToken(), timeout);

    public sealed class ConfigurationCycle : IDisposable
    {
        private readonly CancellationTokenSource _processing;
        private readonly IDisposable _dispatch;
        public CancellationTokenSource Lifetime { get; }
        public CancellationToken ConfigurationChanged { get; }
        public CancellationToken Token => _processing.Token;
        public bool IsCancellationRequested => _processing.IsCancellationRequested;

        internal ConfigurationCycle(CancellationToken stoppingToken, CancellationToken configurationChanged, TimeSpan? timeout)
        {
            ConfigurationChanged = configurationChanged;
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(ConfigMutationGuard.DispatchedActionToken(stoppingToken));
            if (timeout.HasValue) Lifetime.CancelAfter(timeout.Value);
            _processing = CancellationTokenSource.CreateLinkedTokenSource(Lifetime.Token, configurationChanged, stoppingToken);
            _dispatch = ConfigMutationGuard.PreserveDispatchedActions(_processing.Token, Lifetime.Token, timeout);
        }

        public void Dispose()
        {
            _dispatch.Dispose();
            _processing.Dispose();
            Lifetime.Dispose();
        }
    }

    private sealed class Operation(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

}

public sealed class SharedFileFilterDefinition
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
}

public class SettingsConfig
{
    public int HistoryRetentionDays { get; set; } = 30;
    public string ConfigVersion { get; set; } = ConfigurationLoader.ExpectedConfigVersion;
    public string ConsoleLevel { get; set; } = "INFO";
    public bool Logging { get; set; } = true;
    public int NoInternetSleepTimer { get; set; } = 15;
    public int LoopSleepTimer { get; set; } = 5;
    public int SearchLoopDelay { get; set; } = -1;
    public string FailedCategory { get; set; } = "failed";
    public string RecheckCategory { get; set; } = "recheck";
    public bool Tagless { get; set; } = false;
    public int IgnoreTorrentsYoungerThan { get; set; } = 180;
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> PingURLS { get; set; } = new() { "one.one.one.one", "dns.google.com" };
    public bool FFprobeAutoUpdate { get; set; } = true;
    public bool AutoUpdateEnabled { get; set; } = false;
    public string AutoUpdateCron { get; set; } = "0 3 * * 0";
    public List<SharedFileFilterDefinition> SharedFileFilters { get; set; } = [];
    public bool IssueAlertsEnabled { get; set; }
    public string IssueAlertsSecretUrl { get; set; } = "";
    public List<string> IssueAlertTypes { get; set; } = [];
    /// <summary>Release channel: latest, stable, or nightly.</summary>
    public string AutoUpdateChannel { get; set; } = "latest";
    public bool AutoRestartProcesses { get; set; } = true;
    public int MaxProcessRestarts { get; set; } = 5;
    public int ProcessRestartWindow { get; set; } = 300;
    public int ProcessRestartDelay { get; set; } = 5;
    public List<CategorySeedingRule>? CategorySeedingRules { get; set; }
    public List<TrackerRule>? TrackerRules { get; set; }
    public string ImportMode { get; set; } = "Auto";
}

public class CategorySeedingRule
{
    public string Category { get; set; } = "";
    public int MinimumSeedingTime { get; set; }
    public double MinimumRatio { get; set; }
}

public class TrackerRule
{
    public string TrackerUrl { get; set; } = "";
    public int MinimumSeedingTime { get; set; }
    public double MinimumRatio { get; set; }
    public int Priority { get; set; }
}

public class TorrentClientInstanceConfig
{
    public string Type { get; set; } = "qbittorrent";
    public bool Disabled { get; set; }
    public string Host { get; set; } = "CHANGE_ME";
    public int Port { get; set; } = 8080;
    public string UserName { get; set; } = "CHANGE_ME";
    public string Password { get; set; } = "CHANGE_ME";
    public string AuthMode { get; set; } = "legacy";
    public string APIKey { get; set; } = "";
    /// <summary>When true, do not verify TLS certificates for this qBittorrent WebUI (self-signed certs).</summary>
    public bool SkipTLSVerify { get; set; }
    public bool TrackerRecoveryEnabled { get; set; } = true;
    public bool AutoResume { get; set; } = true;
    [Newtonsoft.Json.JsonConverter(typeof(TorrentScanIntervalJsonConverter))]
    public int TorrentScanIntervalSeconds { get; set; } = 30;
    public List<FreeSpaceMonitorConfig> FreeSpace { get; set; } = new();
    public string? DownloadPath { get; set; }
    public List<string> ManagedCategories { get; set; } = new();
    public bool MatchSubcategories { get; set; }
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    public List<TrackerConfig> Trackers { get; set; } = new();
    public CategorySeedingConfig CategorySeeding { get; set; } = new();
    public MigrationNoticeDocument Migration { get; set; } = new();
    public MaintenanceConfig Maintenance { get; set; } = new();

    internal TorrentClientInstanceConfig WithMaintenance(MaintenanceConfig maintenance)
    {
        var copy = (TorrentClientInstanceConfig)MemberwiseClone();
        copy.Maintenance = maintenance;
        return copy;
    }
}

public class FreeSpaceMonitorConfig
{
    public string Path { get; set; } = "";
    public bool Enabled { get; set; }
    public string Limit { get; set; } = "10G";
}

public class MigrationNoticeDocument
{
    public List<string> Notices { get; set; } = [];

    [TomlIgnore]
    public bool EnvironmentDownloadPathFailed { get; set; }
}

public class MaintenanceConfig
{
    public Dictionary<string, MaintenanceOperationPolicy> Operations { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    internal bool HasLegacyEnablement => Orphans.Enabled || Hardlinks.Enabled || Unregistered.Enabled
        || Repair.Enabled || AutomaticManagement.Enabled || ErrorRecovery.Enabled;

    internal MaintenanceConfig WithOperations(Dictionary<string, MaintenanceOperationPolicy> operations)
    {
        var copy = (MaintenanceConfig)MemberwiseClone();
        copy.Operations = operations;
        copy.Orphans = Orphans.WithoutLegacyEnablement();
        copy.Hardlinks = Hardlinks.WithoutLegacyEnablement();
        copy.Unregistered = Unregistered.WithoutLegacyEnablement();
        copy.Repair = Repair.WithoutLegacyEnablement();
        copy.AutomaticManagement = AutomaticManagement.WithoutLegacyEnablement();
        copy.ErrorRecovery = ErrorRecovery.WithoutLegacyEnablement();
        return copy;
    }

    public ErrorRecoveryConfig ErrorRecovery { get; set; } = new();
    public bool Enabled { get; set; }
    [TomlIgnore]
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Armed { get; set; }
    public string Scope { get; set; } = "managed";
    public string Schedule { get; set; } = "*/15 * * * *";
    public int PlanTtlMinutes { get; set; } = 30;
    public int MinimumTorrentAgeMinutes { get; set; } = 10;
    public List<string> ExplicitCategories { get; set; } = new();
    public List<string> ExcludedCategories { get; set; } = new();
    public List<string> ExcludedTags { get; set; } = new();
    public List<PathMappingConfig> PathMappings { get; set; } = new();
    public RecycleBinConfig RecycleBin { get; set; } = new();
    public OrphanMaintenanceConfig Orphans { get; set; } = new();
    public HardlinkMaintenanceConfig Hardlinks { get; set; } = new();
    public UnregisteredMaintenanceConfig Unregistered { get; set; } = new();
    public RepairMaintenanceConfig Repair { get; set; } = new();
    public AutomaticManagementConfig AutomaticManagement { get; set; } = new();
    public List<CategoryMappingConfig> CategoryMappings { get; set; } = new();
    public List<CategoryTransitionConfig> CategoryTransitions { get; set; } = new();
    public List<TrackerAssignmentConfig> TrackerAssignments { get; set; } = new();
}

public class PathMappingConfig
{
    public string ClientPath { get; set; } = "";
    public string LocalPath { get; set; } = "";
}

public class RecycleBinConfig
{
    public bool RetentionEnabled { get; set; } = true;
    public int MaxFilesDeletedPerRun { get; set; } = 100;
    public bool Enabled { get; set; }
    public string Path { get; set; } = "";
    public int RetentionDays { get; set; } = 30;
    public int MaxTorrentMovesPerRun { get; set; } = 10;
    public bool SplitByClient { get; set; } = true;
    public bool SplitByCategory { get; set; }
    public string ResumeDataPath { get; set; } = "";
}

public class OrphanMaintenanceConfig
{
    public List<string> ScanRoots { get; set; } = new();
    public int MaxInspectedFilesPerRun { get; set; } = 10000;
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public int MinimumAgeMinutes { get; set; } = 1440;
    public int MaxFilesPerRun { get; set; } = 10;
    public List<string> ExcludePatterns { get; set; } = new();

    internal OrphanMaintenanceConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (OrphanMaintenanceConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public class HardlinkMaintenanceConfig
{
    public bool RemoveClearedTag { get; set; }
    public int MaxInspectedTorrentsPerRun { get; set; } = 1000;
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public string Tag { get; set; } = "noHL";
    public bool CountLinksInsideRoot { get; set; }
    public List<string> LibraryRoots { get; set; } = [];
    public List<string> IgnoredRoots { get; set; } = [];
    public int MaxInspectedEntriesPerRun { get; set; } = 10000;
    public List<string> Categories { get; set; } = new();
    public List<string> ExcludedTags { get; set; } = new();

    internal HardlinkMaintenanceConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (HardlinkMaintenanceConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public class UnregisteredMaintenanceConfig
{
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public int GraceMinutes { get; set; } = 10;
    public int MaxPerTrackerPerRun { get; set; } = 10;
    public bool CompletedOnly { get; set; }
    public bool ParkIncomplete { get; set; }
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> Messages { get; set; } = new()
    {
        "unregistered torrent", "torrent not registered", "torrent not found", "torrent not authorized",
        "torrent has been deleted", "torrent does not exist", "info hash is not authorized", "torrent is not authorized"
    };

    internal UnregisteredMaintenanceConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (UnregisteredMaintenanceConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public class RepairMaintenanceConfig
{
    public bool ResumeCompleted { get; set; } = true;
    public bool RecheckIncomplete { get; set; } = true;
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public int MaxPerRun { get; set; } = 10;

    internal RepairMaintenanceConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (RepairMaintenanceConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public class AutomaticManagementConfig
{
    public bool RemoveClearedTrackerErrorTag { get; set; }
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Enabled { get; set; }
    public List<string> IgnoredTags { get; set; } = new();
    public string PrivateTag { get; set; } = "";
    public string TrackerErrorTag { get; set; } = "issue";

    internal AutomaticManagementConfig WithoutLegacyEnablement()
    {
        if (!Enabled) return this;
        var copy = (AutomaticManagementConfig)MemberwiseClone();
        copy.Enabled = false;
        return copy;
    }
}

public class CategoryMappingConfig
{
    public string ClientPath { get; set; } = "";
    public string Category { get; set; } = "";
}

public class CategoryTransitionConfig
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public int DelayMinutes { get; set; }
}

public class TrackerAssignmentConfig
{
    public string TrackerContains { get; set; } = "";
    public string Category { get; set; } = "";
    public List<string> Tags { get; set; } = new();
}

public class CategorySeedingConfig
{
    public ProtectionOverrideConfig? Protection { get; set; }
    public int MinimumReportedSeeders { get; set; }
    public int MinimumUploadInactivitySeconds { get; set; }
    public int DownloadRateLimitPerTorrent { get; set; } = -1;
    public int UploadRateLimitPerTorrent { get; set; } = -1;
    public double MaxUploadRatio { get; set; } = -1;
    public int MaxSeedingTime { get; set; } = -1;
    public int? RemoveTorrent { get; set; }
    public int StalledDelay { get; set; } = -1;
    public int IgnoreTorrentsYoungerThan { get; set; } = 180;
    public List<CategorySeedingCategoryOverride> Categories { get; set; } = new();
}

public class CategorySeedingCategoryOverride
{
    public ProtectionOverrideConfig? Protection { get; set; }
    public int? MinimumReportedSeeders { get; set; }
    public int? MinimumUploadInactivitySeconds { get; set; }
    public string Name { get; set; } = "";
    public int? DownloadRateLimitPerTorrent { get; set; }
    public int? UploadRateLimitPerTorrent { get; set; }
    public double? MaxUploadRatio { get; set; }
    public int? MaxSeedingTime { get; set; }
    public int? RemoveTorrent { get; set; }
    public int? StalledDelay { get; set; }
    public int? IgnoreTorrentsYoungerThan { get; set; }
}

public class TrackerConfig
{
    public ProtectionOverrideConfig? Protection { get; set; }
    public string? Name { get; set; }
    [TomlPropertyName("URI")]
    public string Uri { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public int Priority { get; set; }
    public bool SortTorrents { get; set; }
    public double? MaxUploadRatio { get; set; }
    public int? MaxSeedingTime { get; set; }
    public int? RemoveTorrent { get; set; }
    public int? DownloadRateLimit { get; set; }
    public int? UploadRateLimit { get; set; }
    public int? MaxETA { get; set; }
    public bool? SuperSeedMode { get; set; }
    public bool RemoveIfExists { get; set; }
    public bool AddTrackerIfMissing { get; set; }
    public List<string> AddTags { get; set; } = new();
}

public class WebUIConfig
{
    public string Host { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 6969;
    public string Token { get; set; } = "";
    public bool AuthDisabled { get; set; }
    public bool BehindHttpsProxy { get; set; }
    public string UrlBase { get; set; } = "";
    public bool LocalAuthEnabled { get; set; }
    /// <summary>
    /// When AuthDisabled and Host is non-loopback, must be true to acknowledge unauthenticated exposure.
    /// Null means the key was omitted (legacy warn-only).
    /// </summary>
    public bool? AllowInsecureExposure { get; set; }
    /// <summary>
    /// When false, GET <c>?token=</c> is ignored. Null (omitted) defaults to true for legacy configs.
    /// </summary>
    public bool? AllowInsecureTokenQuery { get; set; }
    public bool AllowsInsecureTokenQuery => AllowInsecureTokenQuery ?? true;
    public bool OIDCEnabled { get; set; }
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool LiveArr { get; set; } = true;
    public string Theme { get; set; } = "System";
    public string ViewDensity { get; set; } = "Comfortable";
    public List<string> CorsAllowedOrigins { get; set; } = new();
    public OIDCConfig? OIDC { get; set; }
}

public class OIDCConfig
{
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public string Scopes { get; set; } = "openid profile";
    public string AdminClaimType { get; set; } = "";
    public string AdminClaimValue { get; set; } = "";
    public string CallbackPath { get; set; } = "/signin-oidc";
    public bool RequireHttpsMetadata { get; set; } = true;
}

public class ArrInstanceConfig
{
    public string URI { get; set; } = "";
    public string APIKey { get; set; } = "";
    /// <summary>When true, do not verify TLS for this Servarr API. Does not affect Overseerr/Ombi.</summary>
    public bool SkipTLSVerify { get; set; }
    public bool Managed { get; set; } = true;
    public string Category { get; set; } = "";
    public string Type { get; set; } = ""; // radarr, sonarr, lidarr, readarr
    public bool SearchOnly { get; set; } = false;
    public bool ProcessingOnly { get; set; } = false;
    /// <summary>Override qBit <c>MatchSubcategories</c> for this Arr instance; null inherits from qBit.</summary>
    public bool? MatchSubcategories { get; set; }
    public bool ReSearch { get; set; } = true;
    public string? ImportMode { get; set; }
    public int RssSyncTimer { get; set; } = 1;
    public int RefreshDownloadsTimer { get; set; } = 1;
    public List<string> ArrErrorCodesToBlocklist { get; set; } = new();
    public TorrentConfig Torrent { get; set; } = new();
    [JsonProperty("EntrySearch")]
    public SearchConfig Search { get; set; } = new();
    public CategorySeedingConfig? SeedingMode { get; set; }
}

public class TorrentConfig
{
    public string FailedTorrentAction { get; set; } = FailedTorrentRouting.Existing;
    public List<FailedTorrentDestination> FailedTorrentDestinations { get; set; } = [];
    public bool RescueBlockedImports { get; set; }
    public bool RequireImportConfirmationBeforeRemoval { get; set; }
    public List<string> SharedFileFilters { get; set; } = [];
    public bool CaseSensitiveMatches { get; set; }
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> FolderExclusionRegex { get; set; } = new() { @"\bextras?\b", @"\bfeaturettes?\b", @"\bsamples?\b", @"\bscreens?\b" };
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> FileNameExclusionRegex { get; set; } = new() { @"\bsample\b", @"brarbg.com\b", @"\btrailer\b" };
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public List<string> FileExtensionAllowlist { get; set; } = new() { ".mp4", ".mkv", ".sub", ".ass", ".srt", ".!qB", ".parts" };
    public bool AutoDelete { get; set; }
    public int IgnoreTorrentsYoungerThan { get; set; } = 180;
    public int MaximumETA { get; set; } = -1;
    public double MaximumDeletablePercentage { get; set; } = 0.99;
    public bool DoNotRemoveSlow { get; set; } = true;
    public bool RespectAlternateSpeedLimits { get; set; }
    public int MetadataStallMinutes { get; set; }
    public bool ResetStallOnDownloadProgress { get; set; }
    public int StalledDelay { get; set; } = 15;
    public bool StallCheckAvailability { get; set; } = true;
    public double StallMinimumDownloadSpeed { get; set; }
    public bool ReSearchStalled { get; set; }
    public bool? RemoveDeadTrackers { get; set; }
    public List<string>? RemoveTrackerWithMessage { get; set; }
    [TomlIgnore(Condition = Tomlyn.TomlIgnoreCondition.WhenWriting)]
    public List<TrackerConfig> Trackers { get; set; } = new();
    public SeedingModeConfig? SeedingMode { get; set; }
}

public class SeedingModeConfig
{
    public int DownloadRateLimitPerTorrent { get; set; } = -1;
    public int UploadRateLimitPerTorrent { get; set; } = -1;
    public double MaxUploadRatio { get; set; } = -1;
    public int MaxSeedingTime { get; set; } = -1;
    public int? RemoveTorrent { get; set; }
    public bool? RemoveDeadTrackers { get; set; }
    public List<string>? RemoveTrackerWithMessage { get; set; }
    public static IReadOnlyList<string> DefaultTrackerMessages { get; } = new List<string>
    {
        "skipping tracker announce (unreachable)",
        "No such host is known",
        "unsupported URL protocol",
        "info hash is not authorized with this tracker"
    };
}

public class SearchConfig
{
    public bool SearchMissing { get; set; } = true;
    public bool AlsoSearchSpecials { get; set; }
    public bool Unmonitored { get; set; }
    public int SearchLimit { get; set; } = 5;
    public int RecentGrabCooldownMinutes { get; set; }
    public int ActiveDownloadCeiling { get; set; }
    public List<string> IncludeTags { get; set; } = [];
    public List<string> ExcludeTags { get; set; } = [];
    public int UnsuccessfulSearchRestMinutes { get; set; }
    public bool RequireRadarrAvailability { get; set; }
    public bool QuietHoursEnabled { get; set; }
    public string QuietHoursStart { get; set; } = "22:00";
    public string QuietHoursEnd { get; set; } = "07:00";
    public string QuietHoursTimeZone { get; set; } = "Etc/UTC";
    public bool SearchByYear { get; set; } = true;
    public bool SearchInReverse { get; set; }
    public int SearchRequestsEvery { get; set; } = 300;
    public bool DoUpgradeSearch { get; set; }
    public bool QualityUnmetSearch { get; set; }
    public bool CustomFormatUnmetSearch { get; set; }
    public bool ForceMinimumCustomFormat { get; set; }
    public bool SearchAgainOnSearchCompletion { get; set; } = true;
    public bool UseTempForMissing { get; set; }
    public bool KeepTempProfile { get; set; }
    public Dictionary<string, string> QualityProfileMappings { get; set; } = new();
    public bool ForceResetTempProfiles { get; set; }
    public int TempProfileResetTimeoutMinutes { get; set; }
    public int ProfileSwitchRetryAttempts { get; set; } = 3;
    public List<string> MainQualityProfile { get; set; } = new();
    public List<string> TempQualityProfile { get; set; } = new();
    private string _searchBySeries = "smart";
    public string SearchBySeries
    {
        get => _searchBySeries;
        set => _searchBySeries = (value ?? "smart").Trim().Trim('"').ToLowerInvariant() switch
        {
            "true" => "series",
            "false" => "episode",
            var mode => mode
        };
    }
    public bool PrioritizeTodaysReleases { get; set; } = true;
    public OmbiConfig? Ombi { get; set; }
    public OverseerrConfig? Overseerr { get; set; }
}

public class OmbiConfig
{
    public bool SearchOmbiRequests { get; set; }
    public string OmbiURI { get; set; } = "";
    public string OmbiAPIKey { get; set; } = "";
    public bool ApprovedOnly { get; set; } = true;
    /// <summary>When true, do not verify TLS for Ombi HTTPS calls only.</summary>
    public bool SkipTLSVerify { get; set; }
}

public class OverseerrConfig
{
    public bool SearchOverseerrRequests { get; set; }
    public string OverseerrURI { get; set; } = "";
    public string OverseerrAPIKey { get; set; } = "";
    public bool ApprovedOnly { get; set; } = true;
    public bool Is4K { get; set; } = false;
    /// <summary>When true, do not verify TLS for Overseerr HTTPS calls only.</summary>
    public bool SkipTLSVerify { get; set; }
}
