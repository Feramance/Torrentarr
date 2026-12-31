using Torrentarr.Infrastructure.Logging;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Core;
using Serilog.Events;

// Parse command line arguments
var instanceName = args.Contains("--instance") && args.Length > Array.IndexOf(args, "--instance") + 1
    ? args[Array.IndexOf(args, "--instance") + 1]
    : "Unknown";
if (!ArrSectionHelper.IsValidSectionName(instanceName))
{
    Console.Error.WriteLine("A valid Arr instance name is required.");
    return 1;
}
var statusPath = args.Contains("--status-path") && args.Length > Array.IndexOf(args, "--status-path") + 1
    ? args[Array.IndexOf(args, "--status-path") + 1]
    : null;
var parentPid = args.Contains("--parent-pid") && args.Length > Array.IndexOf(args, "--parent-pid") + 1
    && int.TryParse(args[Array.IndexOf(args, "--parent-pid") + 1], out var parsedParentPid) ? parsedParentPid : 0;
var runtimeMetrics = new WorkerRuntimeMetrics();
using var heartbeatChanged = new SemaphoreSlim(0, 1);

// Data directory: aligned with resolved config path (see ConfigurationLoader.GetDataDirectoryPath)
var basePath = ConfigurationLoader.GetDataDirectoryPath();
var logsPath = Path.Combine(basePath, "logs");
var dbPath = Path.Combine(basePath, "torrentarr.db");
ConfigMutationGuard.EnableProcessCoordination(ConfigurationLoader.GetDefaultConfigPath());
if (File.Exists(ConfigurationLoader.GetDefaultConfigPath() + ".rename.json"))
    throw new InvalidOperationException("Start Host or standalone WebUI to recover the pending instance rename before running workers.");
Directory.CreateDirectory(basePath);
Directory.CreateDirectory(logsPath);

// Mutable level switch — lets log level be changed at runtime via file
var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);

// Configure Serilog - write to .config/logs/ with process metadata enrichment
var fileSink = new ServiceLogSink(logsPath, "Worker", waitForConfiguration: true);
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.ControlledBy(levelSwitch)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ProcessType", "Worker")
    .Enrich.WithProperty("ProcessInstance", instanceName)
    .Enrich.WithProperty("ProcessId", Environment.ProcessId)
    .Enrich.WithProperty("MachineName", Environment.MachineName)
    .WriteTo.Sink(fileSink)
    .WriteTo.Console(new ServiceLogFormatter(colour: true))
    .CreateLogger();

// Monitor for log level changes via file
var logLevelFilePath = Path.Combine(logsPath, $"worker-{instanceName}.loglevel");
var logWatcherCts = new CancellationTokenSource();
var logWatcherTask = Task.Run(async () =>
{
    while (!logWatcherCts.Token.IsCancellationRequested)
    {
        try
        {
            if (File.Exists(logLevelFilePath))
            {
                var level = await File.ReadAllTextAsync(logLevelFilePath, logWatcherCts.Token);
                level = level.Trim().ToUpperInvariant();
                var newLevel = LiveConfigurationRuntime.ParseLevel(level);
                levelSwitch.MinimumLevel = newLevel;
                Log.Information("Log level changed to {Level} via file", level);
                File.Delete(logLevelFilePath);
            }
        }
        catch (OperationCanceledException)
        {
            break;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Log level watcher encountered an error");
        }
        try { await Task.Delay(TimeSpan.FromSeconds(5), logWatcherCts.Token); }
        catch (OperationCanceledException) { break; }
    }
}, logWatcherCts.Token);

using var monitorCts = new CancellationTokenSource();
var monitorTasks = new List<Task>();
try
{
    if (statusPath != null)
        monitorTasks.Add(Task.Run(async () =>
        {
            try
            {
                while (!monitorCts.IsCancellationRequested)
                {
                    try
                    {
                        var directory = Path.GetDirectoryName(statusPath);
                        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                        await File.WriteAllTextAsync(statusPath + ".tmp", System.Text.Json.JsonSerializer.Serialize(
                            runtimeMetrics.Snapshot(runtimeMetrics.InstanceName ?? instanceName), WorkerHeartbeat.JsonOptions), monitorCts.Token);
                        File.Move(statusPath + ".tmp", statusPath, true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Warning(ex, "Unable to write worker status for {Instance}", instanceName);
                    }
                    await heartbeatChanged.WaitAsync(TimeSpan.FromSeconds(5), monitorCts.Token);
                }
            }
            catch (OperationCanceledException) when (monitorCts.IsCancellationRequested) { }
        }));
    Log.Information("Torrentarr Worker starting for instance: {Instance}", instanceName);

    // Load configuration
    var configLoader = new ConfigurationLoader();
    TorrentarrConfig? config = null;
    long startingRevision = 0;

    try
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var startupRead = ConfigMutationGuard.EnterProcessing(configLoader.ConfigPath);
                var activePath = Path.Combine(basePath, "active-config.json");
                var snapshot = File.Exists(activePath)
                    ? Newtonsoft.Json.JsonConvert.DeserializeObject<ConfigurationSnapshot>(File.ReadAllText(activePath)) : null;
                startingRevision = snapshot?.Revision ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                config = statusPath != null && snapshot != null ? snapshot.Config : configLoader.Load();
                if (statusPath == null && ArrIdentityPersistence.RestorePublishedSpelling(config, configLoader.ConfigPath) is { } spellingError)
                    throw new InvalidDataException(spellingError);
                break;
            }
            catch (ConfigurationBusyException) when (attempt < 39)
            {
                await Task.Delay(250, monitorCts.Token);
            }
        }
        fileSink.AttachConfiguration(config);
        runtimeMetrics.HistorySource = name => config.ArrInstances.GetValueOrDefault(name);
        levelSwitch.MinimumLevel = LiveConfigurationRuntime.ParseLevel(config.Settings.ConsoleLevel);
        Log.Information("Configuration loaded successfully");
    }
    catch (FileNotFoundException ex)
    {
        Log.Error("Configuration file not found: {Message}", ex.Message);
        return 1;
    }

    // Verify this instance exists in configuration
    if (!config.ArrInstances.TryGetValue(instanceName, out var instanceConfig))
    {
        Log.Error("Arr instance {Instance} not found in configuration", instanceName);
        return 1;
    }

    Log.Information("Worker configured for {Type} instance at {URI}",
        instanceConfig.Type, instanceConfig.URI);

    // Create host builder
    var builder = Host.CreateApplicationBuilder(args);

    builder.Services.AddSerilog();
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton<OperationalIssueReporter>();
    builder.Services.AddSingleton<IOperationalIssueReporter>(sp => sp.GetRequiredService<OperationalIssueReporter>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperationalIssueReporter>());
    builder.Services.AddSingleton<SharedFileFilterService>();
    // The host (or standalone WebUI) owns refresh; workers read the shared durable generation.
    builder.Services.AddSingleton(instanceConfig);
    builder.Services.AddSingleton(levelSwitch);
    builder.Services.AddSingleton<ConfigReloader>(sp => new ConfigReloader(
        sp.GetRequiredService<ILogger<ConfigReloader>>(), config, new ConfigurationLoader(), worker: true, scopes: sp.GetRequiredService<IServiceScopeFactory>()));
    builder.Services.AddSingleton<IConfigReloader>(sp => sp.GetRequiredService<ConfigReloader>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ConfigReloader>());
    builder.Services.AddSingleton(runtimeMetrics);
    builder.Services.AddSingleton(new WorkerContext
    {
        InstanceName = instanceName,
        StartingRevision = startingRevision,
        LaunchCategory = Environment.GetEnvironmentVariable(WorkerHeartbeat.LaunchCategoryVariable)
    });

    // Add database context - use same dbPath as defined at startup
    builder.Services.AddDbContext<TorrentarrDbContext>((services, options) =>
    {
        options.UseSqlite($"Data Source={dbPath}");
        options.ConfigureSqliteFailureLogging(services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(SqliteFailureLogging).FullName!));
    });

    // Add services
    builder.Services.AddSingleton<QBittorrentConnectionManager>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<QBittorrentConnectionManager>());
    builder.Services.AddSingleton<ITorrentClientFactory, QBittorrentTorrentClientFactory>();
    builder.Services.AddSingleton<ITorrentClientRegistry>(sp => sp.GetRequiredService<QBittorrentConnectionManager>());
    builder.Services.AddSingleton<ITorrentCacheService>(sp => new DbTorrentCacheService(sp.GetRequiredService<IServiceScopeFactory>(), config,
        sp.GetRequiredService<ILogger<DbTorrentCacheService>>(), "worker:" + instanceName));
    builder.Services.AddSingleton<IMediaValidationService, MediaValidationService>();
    builder.Services.AddScoped<ITorrentProcessor, TorrentProcessor>();
    builder.Services.AddScoped<ArrSyncService>();
    builder.Services.AddSingleton<SearchSubmissionTiming>();
    builder.Services.AddSingleton<LidarrProfileTransitions>();
    builder.Services.AddScoped<ISearchExecutor, SearchExecutor>();
    builder.Services.AddScoped<QualityProfileSwitcherService>();
    builder.Services.AddScoped<IArrMediaService, ArrMediaService>();
    builder.Services.AddScoped<ISeedingService, SeedingService>();
    builder.Services.AddScoped<IArrImportService, ArrImportService>();
    builder.Services.AddScoped<QBitCategoryEnsureService>();
    builder.Services.AddSingleton<IConnectivityService, ConnectivityService>();
    builder.Services.AddSingleton<IPathMappingService, PathMappingService>();
    builder.Services.AddSingleton<ITorrentInventoryService, TorrentInventoryService>();
    builder.Services.AddSingleton<ISafeDeletionService, SafeDeletionService>();
    builder.Services.AddSingleton<SearchYearCursor>();
    builder.Services.AddSingleton<StalledUploadTracker>();
    builder.Services.AddSingleton<DownloadStallTracker>();

    builder.Services.AddHostedService<ArrWorkerService>();

    using var host = builder.Build();
    using (var scope = host.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        LegacyClientIdentityGuard.EnsureSafe(db, config);
        ArrIdentityPersistence.EnsureSafe(db, config);
    }
    TorrentCommandProcessLease.Start(basePath, Environment.GetEnvironmentVariable(WorkerHeartbeat.LaunchOwnerVariable));
    runtimeMetrics.PendingIssues = () => host.Services.GetRequiredService<IOperationalIssueReporter>().Pending;

    await ArrWorkerService.LoadSearchActivityAsync(host.Services, instanceName, runtimeMetrics, Log.Logger, monitorCts.Token);
    var liveConfig = host.Services.GetRequiredService<IConfigReloader>();
    liveConfig.ConfigReloaded += (_, args) =>
    {
        if (args.Success)
        {
            levelSwitch.MinimumLevel = LiveConfigurationRuntime.ParseLevel(config.GetLatestConsoleLevel());
            Interlocked.Exchange(ref runtimeMetrics.LoadedConfigRevision, args.Revision);
            try { heartbeatChanged.Release(); } catch (SemaphoreFullException) { }
        }
    };
    var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
    using var stoppingRegistration = lifetime.ApplicationStopping.Register(monitorCts.Cancel);
    using var input = new StreamReader(Console.OpenStandardInput());
    monitorTasks.Add(Task.Run(async () =>
    {
        try
        {
            while (Console.IsInputRedirected && !monitorCts.IsCancellationRequested)
            {
                var command = (await input.ReadLineAsync(monitorCts.Token))?.Trim();
                if (command == null) break;
                if (command.Equals("shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    lifetime.StopApplication();
                    break;
                }
                if (command.Equals("config-reload", StringComparison.OrdinalIgnoreCase))
                {
                    liveConfig.ReloadConfig();
                    continue;
                }
                if (command.StartsWith("reconnect:", StringComparison.OrdinalIgnoreCase))
                {
                    var clientId = command["reconnect:".Length..];
                    await host.Services.GetRequiredService<QBittorrentConnectionManager>()
                        .InvalidateAuthenticationFailureAsync(clientId, monitorCts.Token);
                }
            }
        }
        catch (OperationCanceledException) when (monitorCts.IsCancellationRequested) { }
    }));
    monitorTasks.Add(Task.Run(async () =>
    {
        try
        {
            while (parentPid > 0 && !monitorCts.IsCancellationRequested)
            {
                try
                {
                    using var parent = System.Diagnostics.Process.GetProcessById(parentPid);
                    if (parent.HasExited) { lifetime.StopApplication(); break; }
                }
                catch (ArgumentException) { lifetime.StopApplication(); break; }
                await Task.Delay(TimeSpan.FromSeconds(5), monitorCts.Token);
            }
        }
        catch (OperationCanceledException) when (monitorCts.IsCancellationRequested) { }
    }));

    await host.RunAsync();

    logWatcherCts.Cancel();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Worker terminated unexpectedly");
    return 1;
}
finally
{
    monitorCts.Cancel();
    logWatcherCts.Cancel();
    await Task.WhenAll(monitorTasks.Append(logWatcherTask));
    logWatcherCts.Dispose();
    await Log.CloseAndFlushAsync();
}

class WorkerContext
{
    private string _name = "";
    private readonly AsyncLocal<string?> _operationName = new();
    public IConfigReloader? Reloader { get; set; }
    public long StartingRevision { get; init; }
    public string? LaunchCategory { get; init; }
    public string InstanceName { get => _operationName.Value ?? Reloader?.ResolveInstanceName(_name, StartingRevision) ?? _name; set => _name = value; }
    public IDisposable BeginOperation()
    {
        var previous = _operationName.Value;
        var previousContext = Torrentarr.Core.InstanceContext.Current;
        _operationName.Value = InstanceName;
        Torrentarr.Core.InstanceContext.Current = _operationName.Value;
        var logScope = Serilog.Context.LogContext.PushProperty("ProcessInstance", _operationName.Value);
        return new NameScope(() =>
        {
            logScope.Dispose();
            Torrentarr.Core.InstanceContext.Current = previousContext;
            _operationName.Value = previous;
        });
    }
    private sealed class NameScope(Action release) : IDisposable { public void Dispose() => release(); }
}

/// <summary>
/// Background service that processes torrents for an Arr instance
/// </summary>
class ArrWorkerService : BackgroundService
{
    private readonly ILogger<ArrWorkerService> _logger;
    private readonly TorrentarrConfig _config;
    private ArrInstanceConfig _instanceConfig => _config.ArrInstances.GetValueOrDefault(_context.InstanceName) ?? new() { Managed = false };
    private readonly IConfigReloader? _reloader;
    private long _initializedRevision;
    private readonly WorkerContext _context;
    private readonly string _launchCategory;
    private bool MatchesLaunchCategory => CategoryPathHelper.CategoryEquals(_launchCategory, _instanceConfig.Category);
    private readonly IServiceProvider _serviceProvider;
    private readonly QBittorrentConnectionManager _qbitManager;
    private readonly IConnectivityService _connectivityService;
    private readonly SearchYearCursor _yearCursor;
    private readonly WorkerRuntimeMetrics _runtimeMetrics;
    private DateTime _lastRssSync = DateTime.MinValue;
    private DateTime _lastRefreshDownloads = DateTime.MinValue;
    private volatile bool _initialized;
    private bool _qbitSetupComplete;

    private int _consecutiveErrors = 0;
    private DateTime _lastErrorTime = DateTime.MinValue;
    private int _consecutiveSearchErrors = 0;
    private DateTime _lastSearchErrorTime = DateTime.MinValue;
    private readonly List<TimeSpan> _backoffDelays = new()
    {
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(20),
        TimeSpan.FromMinutes(30)
    };

    public ArrWorkerService(
        ILogger<ArrWorkerService> logger,
        TorrentarrConfig config,
        ArrInstanceConfig instanceConfig,
        WorkerContext context,
        IServiceProvider serviceProvider,
        QBittorrentConnectionManager qbitManager,
        IConnectivityService connectivityService,
        SearchYearCursor yearCursor,
        WorkerRuntimeMetrics runtimeMetrics)
    {
        _logger = logger;
        _config = config;
        _reloader = serviceProvider.GetService<IConfigReloader>();
        _context = context;
        _launchCategory = CategoryPathHelper.NormalizeCategory(context.LaunchCategory ?? instanceConfig.Category);
        _context.Reloader = _reloader;
        _serviceProvider = serviceProvider;
        _qbitManager = qbitManager;
        _connectivityService = connectivityService;
        _yearCursor = yearCursor;
        _runtimeMetrics = runtimeMetrics;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Arr Worker for {Instance} starting", _context.InstanceName);
        _logger.LogInformation("Type: {Type}, URI: {URI}, Category: {Category}",
            _instanceConfig.Type, _instanceConfig.URI, _instanceConfig.Category);

        using var initialization = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        initialization.CancelAfter(WorkerLoopProgress.CycleTimeout);
        try
        {
            using var configuration = _config.BeginOperation(_context.InstanceName);
            using var identity = _context.BeginOperation();
            if (!MatchesLaunchCategory) throw new ConfigurationBusyException("Waiting for category handoff.");
            if (!_instanceConfig.SearchOnly)
                await _qbitManager.EnsureAllConnectedAsync(_config.GetAllTorrentClients(), initialization.Token);
            RequireCurrentConfiguration();
            await InitializeAsync(initialization.Token);
            _initialized = true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (ConfigurationBusyException)
        {
            _logger.LogDebug("Worker initialization deferred while waiting for current configuration");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Worker initialization failed; continuing into the processing loop");
        }

        try { await Task.WhenAll(RunTorrentLoopAsync(stoppingToken), RunSearchLoopAsync(stoppingToken), RunQueueDepthLoopAsync(stoppingToken), RunLidarrMetadataLoopAsync(stoppingToken)); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunLidarrMetadataLoopAsync(CancellationToken ct)
    {
        if (!_instanceConfig.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase)) return;
        var interval = TimeSpan.FromMinutes(5);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(interval, Clock, ct);
            var result = await RefreshLidarrMetadataWithProgressAsync(ct);
            interval = LidarrMetadataRetryInterval(result.Recovered, result.Pending);
        }
    }

    internal static TimeSpan LidarrMetadataRetryInterval(int recovered, int pending)
        => recovered > 0 && pending > 0 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5);

    internal async Task<bool> RefreshLidarrMetadataAsync(CancellationToken ct)
        => (await RefreshLidarrMetadataWithProgressAsync(ct)).Verified;

    private async Task<(bool Verified, int Recovered, int Pending)> RefreshLidarrMetadataWithProgressAsync(CancellationToken ct)
    {
        // Catalog/search can occupy its worker for minutes. Reconcile held metadata in a fresh
        // scope independently; the catalog generation and row CAS still authorize every repair.
        try
        {
            using var configuration = _config.BeginOperation(_context.InstanceName);
            using var identity = _context.BeginOperation();
            if (!_instanceConfig.Managed || !_instanceConfig.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase)
                || !MatchesLaunchCategory || string.IsNullOrWhiteSpace(_instanceConfig.URI) || _instanceConfig.URI == "CHANGE_ME") return (false, 0, 0);
            using var scope = _serviceProvider.CreateScope();
            var result = await scope.ServiceProvider.GetRequiredService<ArrSyncService>()
                .RecoverLidarrFileMetadataWithEvidenceAsync(_context.InstanceName, ct);
            return (result.Verified, result.Recovered, result.Pending);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (false, 0, 0); }
        catch (Exception ex)
        {
            _logger.LogDebug("Lidarr metadata recovery deferred ({ErrorType}); existing evidence retained", ex.GetType().Name);
            return (false, 0, 0);
        }
    }

    private async Task RunQueueDepthLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), Clock);
        do { await RefreshQueueDepthAsync(ct); }
        while (await timer.WaitForNextTickAsync(ct));
    }

    internal async Task RefreshQueueDepthAsync(CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var identity = _context.BeginOperation();
        var revision = _config.Revision;
        var settings = _instanceConfig;
        if (!settings.Managed || revision != _config.LatestRevision
            || string.IsNullOrWhiteSpace(settings.URI) || settings.URI == "CHANGE_ME")
        {
            _runtimeMetrics.RecordQueueDepth(null, revision);
            return;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10), Clock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            int? count = settings.Type.ToLowerInvariant() switch
            {
                "radarr" => await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.RadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
                    async client => (await client.GetQueueAsync(pageSize: 1, ct: timeout.Token)).TotalRecords),
                "sonarr" => await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.SonarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
                    async client => (await client.GetQueueAsync(pageSize: 1, ct: timeout.Token)).TotalRecords),
                "lidarr" => await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.LidarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
                    async client => (await client.GetQueueAsync(pageSize: 1, ct: timeout.Token)).TotalRecords),
                "readarr" => await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.ReadarrClient(settings.URI, settings.APIKey, settings.SkipTLSVerify),
                    async client => (await client.GetQueueAsync(pageSize: 1, ct: timeout.Token)).TotalRecords),
                _ => null
            };
            timeout.Token.ThrowIfCancellationRequested();
            _runtimeMetrics.RecordQueueDepth(revision == _config.LatestRevision ? count : null, revision);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _runtimeMetrics.RecordQueueDepth(null, revision);
            _logger.LogDebug(ex, "Unable to read Arr queue depth for {Instance}", _context.InstanceName);
        }
    }

    private static async Task<TResult> UseClientAsync<T, TResult>(T client, Func<T, Task<TResult>> action) where T : IDisposable
    {
        using (client) return await action(client);
    }

    private async Task RunTorrentLoopAsync(CancellationToken cancellationToken)
    {
        var scans = new TorrentScanSchedule(Clock);
        var recoveryRestored = false;
        var scannedConnectionRevision = _qbitManager.ConnectionRevision;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var configuration = _config.BeginOperation(_context.InstanceName);
            using var identity = _context.BeginOperation();
            _runtimeMetrics.InstanceName = _context.InstanceName;
            using var history = WorkerHistory.Begin(_serviceProvider.GetRequiredService<IServiceScopeFactory>(), _logger,
                _context.InstanceName, "torrent", _instanceConfig);
            using var logScope = _logger.BeginScope(new Dictionary<string, object>
            {
                ["ProcessInstance"] = _context.InstanceName,
                ["Operation"] = "TorrentCycle",
                ["CycleId"] = Guid.NewGuid().ToString("N")
            });
            if (!_instanceConfig.Managed || string.IsNullOrWhiteSpace(_instanceConfig.URI) || _instanceConfig.URI == "CHANGE_ME")
            {
                await SleepLoopAsync("Torrent", "Disabled", TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            if (!MatchesLaunchCategory)
            {
                await SleepLoopAsync("Torrent", "Waiting for category handoff", TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            if (!_instanceConfig.SearchOnly && ConfigValidationHelper.IsConflictingSpecialCategory(_config, CategoryPathHelper.NormalizeCategory(_instanceConfig.Category)))
            {
                await SleepLoopAsync("Torrent", "Category configuration conflict", TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            var intervals = TorrentScanSchedule.Intervals(_config);
            var due = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var deferredOnly = false;
            var fullRecovery = false;
            var cycleStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var outcome = "cancelled";
            var connectionRevision = _qbitManager.ConnectionRevision;
            _logger.LogInformation("Torrent cycle started for {Instance}; configurationRevision={Revision}", _context.InstanceName, _config.Revision);
            using var cycle = _config.BeginCycle(cancellationToken, WorkerLoopProgress.CycleTimeout);
            _runtimeMetrics.Torrent = new("Running", DateTimeOffset.UtcNow, LastSuccess: _runtimeMetrics.Torrent.LastSuccess);
            try
            {
                if (!_instanceConfig.SearchOnly && !await _connectivityService.IsConnectedAsync(cycle.Token))
                {
                    outcome = "waiting for connectivity";
                    await SleepLoopAsync("Torrent", "Waiting for connectivity", TimeSpan.FromSeconds(_config.Settings.NoInternetSleepTimer), cancellationToken);
                    continue;
                }
                using var processing = ConfigMutationGuard.EnterProcessing();
                RequireCurrentConfiguration();
                cycle.Token.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref _runtimeMetrics.TorrentRevision, _config.Revision);
                if (_instanceConfig.SearchOnly)
                {
                    // RSS sync and refresh-download commands use the configured Arr only.
                    await RunPeriodicCommandsAsync(cycle.Token);
                    // Reporter admission is best-effort; retry this exact idempotent retirement each cycle.
                    await ObserveLoopAsync("torrent", true, cycle.Token, resolution: "Torrent processing disabled by search-only mode");
                    processing.Dispose();
                    _consecutiveErrors = 0;
                    outcome = "search only";
                    scans.CompleteRecovery(full: true);
                    scans.Reset();
                    await SleepLoopAsync("Torrent", "Search only", PeriodicCommandDelay(scans.Delay), cancellationToken);
                    continue;
                }
                await _qbitManager.EnsureAllConnectedAsync(_config.GetAllTorrentClients(), cycle.Token);
                connectionRevision = _qbitManager.ConnectionRevision;
                if (!_initialized || _initializedRevision != _config.GetComponentRevision(_context.InstanceName))
                {
                    _qbitSetupComplete = false;
                    _serviceProvider.GetRequiredService<StalledUploadTracker>().Clear();
                    if (!_initialized) await InitializeAsync(cycle.Token);
                    else _qbitSetupComplete = await EnsureQBitSetupAsync(cycle.Token);
                    _initialized = true;
                    _initializedRevision = _config.GetComponentRevision(_context.InstanceName);
                }
                else if (!_qbitSetupComplete)
                {
                    _qbitSetupComplete = await EnsureQBitSetupAsync(cycle.Token);
                }
                if (!recoveryRestored)
                {
                    using var recoveryScope = _serviceProvider.CreateScope();
                    if (await recoveryScope.ServiceProvider.GetRequiredService<ITorrentProcessor>()
                        .HasUnresolvedProcessingFailureAsync(_instanceConfig.Category, cycle.Token))
                        scans.RequireFullRecovery();
                    recoveryRestored = true;
                }
                var backoffDelay = GetBackoffDelay();
                var revision = _config.GetComponentRevision(_context.InstanceName);
                if (backoffDelay > TimeSpan.Zero)
                {
                    due = scans.TakeDeferredDue(intervals, revision);
                    if (due.Count == 0)
                    {
                        processing.Dispose();
                        outcome = "backoff";
                        var delay = scans.DeferredDelay is { } retry && retry < backoffDelay ? retry : backoffDelay;
                        await SleepLoopAsync("Torrent", "Backoff", delay, cancellationToken);
                        continue;
                    }
                    deferredOnly = true;
                }
                else
                {
                    // A real registry revision still resets the ordinary scan, not the expedited subset.
                    if (connectionRevision != scannedConnectionRevision) scans.Reset();
                    scannedConnectionRevision = connectionRevision;
                    due = scans.TakeDue(intervals, revision, out fullRecovery);
                }
                var recovering = scans.RecoveryPending;
                if (due.Count > 0) await ProcessTorrentsAsync(cycle.Token, due, deferredOnly, recovering, fullRecovery);
                else await RunPeriodicCommandsAsync(cycle.Token);
                if (!deferredOnly && due.Count > 0)
                {
                    if (!recovering || fullRecovery)
                    {
                        _consecutiveErrors = 0;
                        _runtimeMetrics.Torrent = _runtimeMetrics.Torrent with { LastSuccess = DateTimeOffset.UtcNow };
                        await ObserveLoopAsync("torrent", true, cycle.Token);
                    }
                    if (recovering) scans.CompleteRecovery(fullRecovery);
                }
                outcome = deferredOnly || recovering && !fullRecovery ? "deferred client retry" : due.Count > 0 ? "success" : "idle";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (cycle.ConfigurationChanged.IsCancellationRequested)
            {
                outcome = "configuration changed";
                if (deferredOnly) scans.RetryDeferred(due, due);
                else if (scans.RecoveryPending) scans.RequireFullRecovery();
                continue;
            }
            catch (TorrentProcessingUnavailableException ex)
            {
                outcome = "waiting for torrent client";
                var reportUnavailable = !deferredOnly && !scans.RecoveryPending;
                scans.RetryDeferred((ex.UnavailableClientIds ?? due).Concat(ex.DeferredClientIds?.AsEnumerable() ?? []), due);
                scans.Complete(due, intervals);
                if (!deferredOnly) scans.AwaitRecoveryTargets();
                _logger.LogInformation("Torrent processing deferred for {Instance}: {Reason}", _context.InstanceName, ex.Message);
                if (reportUnavailable) await ObserveLoopAsync("torrent", false, cancellationToken);
                await SleepLoopAsync("Torrent", "Waiting for client", TimeSpan.FromSeconds(5), cancellationToken, connectionRevision);
                continue;
            }
            catch (TorrentProcessingDeferredException ex)
            {
                outcome = "processing deferred";
                scans.RetryDeferred(ex, due);
                if (!deferredOnly) scans.AwaitRecoveryTargets();
                _logger.LogDebug("Torrent cycle deferred for incomplete client processing; retrying with fresh inventory");
            }
            catch (ConfigurationBusyException)
            {
                outcome = "configuration pending";
                if (deferredOnly) scans.RetryDeferred(due, due);
                else if (scans.RecoveryPending) scans.RequireFullRecovery();
                _logger.LogDebug("Torrent cycle deferred: configuration changed before processing could start");
            }
            catch (Exception ex)
            {
                if (scans.RecoveryPending && !fullRecovery && ex is TorrentProcessingMixedException mixed)
                    scans.RetryDeferred(mixed.UnavailableClientIds.Concat(TorrentProcessingDeferredException.ClientIdsFrom(ex)), due);
                else scans.RetryDeferred(ex, due);
                scans.RequireFullRecovery();
                outcome = cycle.IsCancellationRequested ? "timed out" : "failed";
                _runtimeMetrics.Torrent = new(cycle.IsCancellationRequested ? "Timed out" : "Error", DateTimeOffset.UtcNow, LastSuccess: _runtimeMetrics.Torrent.LastSuccess);
                _logger.LogError(TorrentProcessingDeferredException.ActualFailure(ex), "Error processing torrents for {Instance}", _context.InstanceName);
                await ObserveLoopAsync("torrent", false, cancellationToken);
                HandleProcessingError();
            }
            finally
            {
                _logger.LogInformation("Torrent cycle ended for {Instance}: outcome={Outcome}; elapsed={ElapsedMs:F1}ms", _context.InstanceName, outcome,
                    System.Diagnostics.Stopwatch.GetElapsedTime(cycleStart).TotalMilliseconds);
            }
            Interlocked.Exchange(ref _runtimeMetrics.TorrentRevision, _config.Revision);
            scans.Complete(due, intervals);
            if (deferredOnly || outcome is "failed" or "timed out" || outcome == "deferred client retry" && due.Count > 0 && scans.FullRecoveryRequired)
                continue; // Re-enter backoff or verify the whole category after targeted recovery.
            var remaining = PeriodicCommandDelay(scans.Delay);
            if (remaining > TimeSpan.Zero)
                await SleepLoopAsync("Torrent", "Sleeping", remaining, cancellationToken, connectionRevision);
        }
    }

    private readonly record struct DispatchRecovery(bool Verified, bool RepresentedSonarrHolds = false);

    private sealed class SearchCycleEvidence
    {
        public SearchPhase Attempting = SearchPhase.Preparation;
        public SearchPhase Verified;
        public SearchPhase Failed;
        public SearchPhase Deferred;
        public SearchDispatchFailureBinding? DispatchFailure;
        public Func<SearchPhase, Task>? OnVerified;
        public async Task FinishAsync(bool verified = true)
        {
            var completed = Attempting;
            if (verified) Verified |= completed;
            else Deferred |= completed;
            Attempting = SearchPhase.None;
            if (verified && completed != SearchPhase.None && OnVerified != null) await OnVerified(completed);
        }
        public Task FinishDispatchAsync(SearchResult result, DispatchRecovery recovery = default)
        {
            if (result.Errors.Count > 0)
            {
                Failed |= Attempting;
                if (result.Errors.Count == 1) DispatchFailure = result.SearchDispatchFailure;
            }
            // A held receipt or mere budget/capacity deferral is not a verified recovery.
            return FinishAsync(result.Errors.Count == 0 && !result.CapacityUnavailable && (!result.BudgetExhausted || recovery.Verified)
                && (result.HeldSubmissions == 0 || recovery.RepresentedSonarrHolds)
                && (result.LoopCompleted || result.ItemsSearched > 0 || result.SearchesTriggered > 0));
        }
    }

    private static bool SearchPassDrained(SearchResult result) => result is
    { LoopCompleted: true, BudgetExhausted: false, CapacityUnavailable: false, Errors.Count: 0 };

    private SearchPhase _pendingSearchFailures;
    private SearchPhase _retiredSearchFailures;
    private bool _searchFailuresLoaded;
    private DateTime? _searchFailureObservedAt;
    private DateTime? _searchRecoveryVerificationStartedAt;
    private string? _searchRecoveryScope;
    private string? _searchObservationKey;
    private bool _searchHealthOnly;

    private SearchPhase EnabledSearchPhases()
    {
        var cfg = _instanceConfig;
        var phases = SearchPhase.Preparation | SearchPhase.Catalog;
        if (cfg.ReSearch) phases |= SearchPhase.RetryQueue;
        if (cfg.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase)) phases |= SearchPhase.Metadata;
        if (cfg.ProcessingOnly) return phases;
        var search = cfg.Search;
        if (search.SearchMissing && (cfg.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
            || cfg.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase))) phases |= SearchPhase.Requests;
        if (search.SearchMissing && !search.DoUpgradeSearch) phases |= SearchPhase.Missing;
        if (search.DoUpgradeSearch || search.QualityUnmetSearch || search.CustomFormatUnmetSearch) phases |= SearchPhase.Upgrade;
        if ((phases & (SearchPhase.Missing | SearchPhase.Upgrade)) != 0)
        {
            phases |= SearchPhase.Finalization;
            if (search.SearchAgainOnSearchCompletion) phases |= SearchPhase.Reset;
        }
        return phases;
    }

    private static string[] SearchOperations(SearchPhase phases) => Enum.GetValues<SearchPhase>()
        .Where(phase => phase != SearchPhase.None && (phases & phase) != 0).Select(phase => phase.ToString()).ToArray();

    private SearchPhase ReadSearchOperations(IssueEvidence? evidence)
    {
        var phases = SearchPhase.None;
        if (evidence?.Operations is not { Length: > 0 } operations) return EnabledSearchPhases();
        foreach (var operation in operations)
        {
            if (!Enum.TryParse<SearchPhase>(operation, out var phase) || phase == SearchPhase.None
                || !Enum.IsDefined(phase) || phase.ToString() != operation)
                return EnabledSearchPhases();
            phases |= phase;
        }
        return phases;
    }

    private async Task<Torrentarr.Infrastructure.Database.Models.OperationalIssue?> LoadSearchFailuresAsync(CancellationToken ct)
    {
        _searchFailuresLoaded = false;
        var currentScope = SearchRecoveryEvidence.Scope(_instanceConfig);
        if (_searchRecoveryScope != currentScope)
        {
            _searchRecoveryScope = currentScope;
            _searchObservationKey = null;
            _searchFailureObservedAt = null;
            _searchRecoveryVerificationStartedAt = null;
            _pendingSearchFailures = _retiredSearchFailures = SearchPhase.None;
            _searchHealthOnly = false;
        }
        var previousObservation = _searchFailureObservedAt;
        void Observe(DateTime observedAt, IssueEvidence? evidence)
        {
            if (previousObservation.HasValue && observedAt <= previousObservation.Value) return;
            _pendingSearchFailures |= ReadSearchOperations(evidence);
            _searchRecoveryVerificationStartedAt = null;
            _searchHealthOnly = false;
            if (!_searchFailureObservedAt.HasValue || observedAt > _searchFailureObservedAt.Value)
                _searchFailureObservedAt = observedAt;
        }
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var issues = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == "worker.search"
            && issue.ResolvedAt == null && issue.ClientInstance == "" && issue.SubjectType == "loop" && issue.SubjectId == "search").ToArrayAsync(ct);
        var failures = issues.Where(issue => issue.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (failures is [var authoritative] && authoritative.LastObserved >= previousObservation.GetValueOrDefault())
        {
            var key = SearchRecoveryEvidence.FailureIdentity(authoritative);
            if (_searchObservationKey != key)
            {
                _searchObservationKey = key;
                previousObservation = null;
                _pendingSearchFailures = _retiredSearchFailures = SearchPhase.None;
                _searchRecoveryVerificationStartedAt = null;
                _searchHealthOnly = false;
            }
        }
        foreach (var issue in failures)
            Observe(issue.LastObserved, issue.TryReadVerificationEvidence(out var evidence) ? evidence : null);
        // A report may still be queued for SQLite when the worker restarts its loop.
        var reporter = _serviceProvider.GetService<IOperationalIssueReporter>();
        if (reporter != null && _instanceConfig.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase))
            await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
            {
                await SonarrSearchHolds.ObserveOutstandingAsync(db, _config, _context.InstanceName, _instanceConfig, reporter, token);
                return true;
            }, ct);
        foreach (var issue in reporter?.Pending ?? [])
            if (!issue.Resolved && issue.Report is { Code: "worker.search", ClientInstance: "", SubjectType: "loop", SubjectId: "search" }
                && issue.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase))
                Observe(issue.ObservedAt, issue.Report.Evidence);
        _searchFailuresLoaded = true;
        if (failures.Length == 0 && _searchObservationKey != null && _pendingSearchFailures == SearchPhase.None
            && !(reporter?.Pending ?? []).Any(update => !update.Resolved && update.Report.Code == "worker.search"
                && update.Report.ClientInstance == "" && update.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)))
        {
            _searchObservationKey = null;
            _searchFailureObservedAt = _searchRecoveryVerificationStartedAt = null;
            _searchHealthOnly = false;
        }
        if (failures is not [var failure] || failure.LastObserved != _searchFailureObservedAt
            || (reporter?.Pending ?? []).Any(update => !update.Resolved && update.Report.Code == "worker.search"
                && update.Report.ClientInstance == "" && update.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)
                && update.ObservedAt >= failure.LastObserved)) return null;
        if (!failure.TryReadVerificationEvidence(out var original)) return failure;
        SearchRecoveryEvidence.State? restored = null;
        if (await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
        {
            var proof = await SearchRecoveryEvidence.ReadAsync(db, _context.InstanceName, failure, _instanceConfig, token);
            var expected = ReadSearchOperations(original);
            if (proof == null || ((SearchPhase)proof.Verified & ~expected) != SearchPhase.None
                || proof.CurrentHealthOnly && original?.SearchDispatchFailure != null) return false;
            restored = proof;
            return true;
        }, ct) && restored != null && _config.IsOperationCurrent() && MatchesLaunchCategory)
        {
            _pendingSearchFailures &= ~(SearchPhase)restored.Verified;
            _searchRecoveryVerificationStartedAt ??= new DateTime(restored.VerificationStartedTicks, DateTimeKind.Utc);
            _searchHealthOnly |= restored.CurrentHealthOnly;
        }
        return failure;
    }

    private async Task PersistVerifiedPhaseAsync(Torrentarr.Infrastructure.Database.Models.OperationalIssue? failure,
        SearchPhase phase, DateTime cycleStarted, CancellationToken ct)
    {
        if (failure == null || (_pendingSearchFailures & phase) == 0
            || !failure.TryReadVerificationEvidence(out var original) || (ReadSearchOperations(original) & phase) == 0
            || !_config.IsOperationCurrent() || !MatchesLaunchCategory || failure.LastObserved != _searchFailureObservedAt
            || cycleStarted <= failure.LastObserved) return;
        using var scope = _serviceProvider.CreateScope();
        await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var state = SearchRecoveryEvidence.For(failure, _instanceConfig, (int)phase,
                _searchRecoveryVerificationStartedAt ?? cycleStarted, _searchHealthOnly && phase is SearchPhase.Missing or SearchPhase.Upgrade);
            await SearchRecoveryEvidence.WriteAsync(db, _context.InstanceName, failure, state, token);
            return true;
        }, ct);
    }

    private async Task PersistPartialSearchRecoveryAsync(Torrentarr.Infrastructure.Database.Models.OperationalIssue? failure,
        CancellationToken ct)
    {
        if (failure == null || _searchRecoveryVerificationStartedAt is not { } started
            || !failure.TryReadVerificationEvidence(out var original) || !_config.IsOperationCurrent() || !MatchesLaunchCategory
            || failure.LastObserved != _searchFailureObservedAt) return;
        var verified = ReadSearchOperations(original) & ~(_pendingSearchFailures | _retiredSearchFailures);
        if (verified == SearchPhase.None) return;
        using var scope = _serviceProvider.CreateScope();
        await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var state = SearchRecoveryEvidence.For(failure, _instanceConfig, (int)verified, started, _searchHealthOnly);
            await SearchRecoveryEvidence.WriteAsync(db, _context.InstanceName, failure, state, token);
            return true;
        }, ct);
    }

    private async Task<SearchDispatchFailureBinding?> ReadAuthoritativeDispatchFailureAsync(IServiceProvider services,
        SearchPhase phase, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent() || !MatchesLaunchCategory || _pendingSearchFailures != phase
            || phase is not (SearchPhase.Missing or SearchPhase.Upgrade) || _searchFailureObservedAt is not { } failedAt) return null;
        var reporter = services.GetService<IOperationalIssueReporter>();
        bool PendingWorkerFailure() => (reporter?.Pending ?? []).Any(i => i.Report is
        { Code: "worker.search", ClientInstance: "", SubjectType: "loop", SubjectId: "search" }
            && i.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase));
        if (PendingWorkerFailure()) return null;
        var db = services.GetRequiredService<TorrentarrDbContext>();
        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "worker.search"
            && i.ClientInstance == "" && i.SubjectType == "loop" && i.SubjectId == "search" && i.ResolvedAt == null).ToArrayAsync(ct);
        var failures = rows.Where(i => i.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!_config.IsOperationCurrent() || !MatchesLaunchCategory || PendingWorkerFailure()
            || failures.Length != 1 || failures[0].LastObserved != failedAt
            || !failures[0].TryReadVerificationEvidence(out var evidence)
            || evidence is not { Operations.Length: 1, SearchDispatchFailure: { } binding }
            || evidence.Operations[0] != phase.ToString() || string.IsNullOrEmpty(binding.SubjectId) || binding.AttemptId == Guid.Empty
            || binding.EndpointBinding != SearchDispatchFailureBinding.Bind(_instanceConfig, binding.AttemptId)) return null;
        return binding;
    }

    private async Task<bool> CanRebindDispatchFailureAsync(SearchCycleEvidence evidence, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent() || !MatchesLaunchCategory || !_searchFailuresLoaded || evidence.Attempting != SearchPhase.None
            || evidence.Failed is not (SearchPhase.Missing or SearchPhase.Upgrade) || evidence.DispatchFailure is not { } next
            || string.IsNullOrEmpty(next.SubjectId) || next.AttemptId == Guid.Empty
            || next.EndpointBinding != SearchDispatchFailureBinding.Bind(_instanceConfig, next.AttemptId)) return false;
        if (_pendingSearchFailures == SearchPhase.None) return true;
        if (_pendingSearchFailures != evidence.Failed) return false;
        using var scope = _serviceProvider.CreateScope();
        return await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
        {
            // Preserve a repeated exact claim, not an earlier unrelated, unread, or unbound failure.
            var prior = await ReadAuthoritativeDispatchFailureAsync(scope.ServiceProvider, evidence.Failed, token);
            return prior != null && prior.SubjectId == next.SubjectId && prior.AttemptId != next.AttemptId
                && _config.IsOperationCurrent() && MatchesLaunchCategory
                && next.EndpointBinding == SearchDispatchFailureBinding.Bind(_instanceConfig, next.AttemptId);
        }, ct);
    }

    private async Task<bool> ReadOptionalSearchProofAsync(IServiceProvider services, Func<CancellationToken, Task<bool>> read, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var db = services.GetRequiredService<TorrentarrDbContext>();
            var timeout = db.Database.IsRelational() ? db.Database.GetCommandTimeout() : null;
            var connection = db.Database.IsSqlite() ? (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection() : null;
            var defaultTimeout = connection?.DefaultTimeout;
            try
            {
                // Optional proof must not prolong or fail a completed dispatch under SQLite contention.
                if (db.Database.IsRelational()) db.Database.SetCommandTimeout(1);
                if (connection != null) connection.DefaultTimeout = 1;
                var verified = await read(deadline.Token);
                ct.ThrowIfCancellationRequested();
                return verified && !deadline.IsCancellationRequested;
            }
            finally
            {
                if (connection != null && defaultTimeout.HasValue) connection.DefaultTimeout = defaultTimeout.Value;
                if (db.Database.IsRelational()) db.Database.SetCommandTimeout(timeout);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogDebug("Optional search recovery evidence unavailable; recovery remains unverified: {Reason}", DiagnosticText.Error(ex));
            return false;
        }
    }

    private async Task<DispatchRecovery> VerifyBoundedDispatchRecoveryAsync(IServiceProvider services, SearchPhase phase,
        SearchResult result, CancellationToken ct)
    {
        var sonarr = _instanceConfig.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase);
        if ((!result.BudgetExhausted && result.HeldSubmissions == 0) || result.CapacityUnavailable || result.Errors.Count != 0
            || result.HeldSubmissions != 0 && !sonarr
            || result.SearchesTriggered <= 0 || result.ItemsSearched <= 0 || (_pendingSearchFailures & phase) == 0
            || phase is not (SearchPhase.Missing or SearchPhase.Upgrade) || _searchFailureObservedAt == null) return default;
        var healthOnly = false;
        var representedHolds = false;
        var recovered = await ReadOptionalSearchProofAsync(services, async token =>
        {
            var binding = await ReadAuthoritativeDispatchFailureAsync(services, phase, token);
            var db = services.GetRequiredService<TorrentarrDbContext>();
            var issues = db.OperationalIssues.AsNoTracking().Where(i => i.ClientInstance == "");

            // A fresh accepted command with committed progress for the exact failed subject and scope
            // is proof. Neither a generic recovered item report nor an unrelated accepted command is.
            var currentScope = SearchDispatchFailureBinding.Bind(_instanceConfig, Guid.Empty);
            if (binding != null)
            {
                if (result.HeldSubmissions != 0 || !result.AcceptedDispatches.Any(dispatch => dispatch.SubjectId == binding.SubjectId
                    && dispatch.EndpointBinding == currentScope)) return false;
            }
            else
            {
                // A fresh accepted ordinary search verifies current worker health, not an old
                // command outcome. A Sonarr hold is not a worker health failure once
                // it is independently visible and a disjoint fresh dispatch committed.
                if (sonarr && !await SonarrSearchHolds.OutstandingClaimsRepresentedAsync(db, _instanceConfig, token, result.HeldSubmissions > 0)
                    || !result.AcceptedDispatches.Any(dispatch => dispatch.FreshDispatch && !string.IsNullOrEmpty(dispatch.SubjectId)
                        && dispatch.EndpointBinding == currentScope)) return false;
                var failures = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == "worker.search" && i.ClientInstance == ""
                    && i.SubjectType == "loop" && i.SubjectId == "search" && i.ResolvedAt == null).ToArrayAsync(token);
                var own = failures.Where(i => i.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (own is not [var failure] || failure.LastObserved != _searchFailureObservedAt
                    || !failure.TryReadVerificationEvidence(out var prior) || prior is not { Operations.Length: > 0, SearchDispatchFailure: null }
                    || !prior.Operations.Contains(phase.ToString(), StringComparer.Ordinal)
                    || prior.Operations.Any(operation => !Enum.TryParse<SearchPhase>(operation, out var value)
                        || value == SearchPhase.None || !Enum.IsDefined(value) || value.ToString() != operation)
                    || (services.GetService<IOperationalIssueReporter>()?.Pending ?? []).Any(update => !update.Resolved
                        && update.Report.Code == "worker.search" && update.Report.ClientInstance == ""
                        && update.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase))) return false;
                healthOnly = true;
                representedHolds = sonarr && result.HeldSubmissions > 0;
            }
            static bool ItemFailure(string code) => code is "search.submission" or "search.progress" or "search.capacity";
            if ((services.GetService<IOperationalIssueReporter>()?.Pending ?? []).Any(i => !i.Resolved
                && i.Report.ArrInstance.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase)
                && i.Report.ClientInstance == "" && ItemFailure(i.Report.Code))) return false;
            var activeInstances = await issues.Where(i => i.ResolvedAt == null
                    && (i.Code == "search.submission" || i.Code == "search.progress" || i.Code == "search.capacity"))
                .Select(i => i.ArrInstance).Distinct().ToArrayAsync(token);
            // Legacy issue tables may use binary collation; use the same identity as the worker failure and pending reports.
            return _config.IsOperationCurrent() && MatchesLaunchCategory
                && !activeInstances.Any(name => name.Equals(_context.InstanceName, StringComparison.OrdinalIgnoreCase));
        }, ct);
        if (recovered && healthOnly) _searchHealthOnly = true;
        return new(recovered, recovered && healthOnly && representedHolds);
    }

    private async Task RunSearchLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var configuration = _config.BeginOperation(_context.InstanceName);
            using var identity = _context.BeginOperation();
            _runtimeMetrics.InstanceName = _context.InstanceName;
            using var history = WorkerHistory.Begin(_serviceProvider.GetRequiredService<IServiceScopeFactory>(), _logger,
                _context.InstanceName, "search", _instanceConfig);
            using var logScope = _logger.BeginScope(new Dictionary<string, object>
            {
                ["ProcessInstance"] = _context.InstanceName,
                ["Operation"] = "SearchCycle",
                ["CycleId"] = Guid.NewGuid().ToString("N")
            });
            if (!_instanceConfig.Managed || string.IsNullOrWhiteSpace(_instanceConfig.URI) || _instanceConfig.URI == "CHANGE_ME")
            {
                await SleepLoopAsync("Search", "Disabled", TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            if (!MatchesLaunchCategory)
            {
                await SleepLoopAsync("Search", "Waiting for category handoff", TimeSpan.FromSeconds(2), cancellationToken);
                continue;
            }
            var cycleStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var outcome = "cancelled";
            _searchFailuresLoaded = false;
            var evidence = new SearchCycleEvidence();
            var verificationStartedAt = DateTime.UtcNow;
            _logger.LogInformation("Search cycle started for {Instance}; configurationRevision={Revision}", _context.InstanceName, _config.Revision);
            using var cycle = _config.BeginCycle(cancellationToken, WorkerLoopProgress.CycleTimeout);
            _runtimeMetrics.Search = new("Running", DateTimeOffset.UtcNow, LastSuccess: _runtimeMetrics.Search.LastSuccess);
            try
            {
                if (!_instanceConfig.SearchOnly && !_initialized)
                {
                    outcome = "initializing";
                    await SleepLoopAsync("Search", "Initializing", TimeSpan.FromSeconds(2), cancellationToken);
                    continue;
                }
                // The local Arr and per-operation capacity checks decide search-only work.
                if (!_instanceConfig.SearchOnly && !await _connectivityService.IsConnectedAsync(cycle.Token))
                {
                    outcome = "waiting for connectivity";
                    await SleepLoopAsync("Search", "Waiting for connectivity", TimeSpan.FromSeconds(_config.Settings.NoInternetSleepTimer), cancellationToken);
                    continue;
                }
                var backoffDelay = GetSearchBackoffDelay();
                if (backoffDelay > TimeSpan.Zero)
                {
                    outcome = "backoff";
                    await SleepLoopAsync("Search", "Backoff", backoffDelay, cancellationToken);
                    continue;
                }
                using var processing = ConfigMutationGuard.EnterProcessing();
                RequireCurrentConfiguration();
                cycle.Token.ThrowIfCancellationRequested();
                Interlocked.Exchange(ref _runtimeMetrics.SearchRevision, _config.Revision);
                // Search-only workers bypass torrent initialization; recover a deferred startup here instead.
                if (_instanceConfig.SearchOnly && !_initialized)
                {
                    await InitializeAsync(cycle.Token);
                    RequireCurrentConfiguration();
                    cycle.Token.ThrowIfCancellationRequested();
                    _initialized = true;
                }
                var observedFailure = await LoadSearchFailuresAsync(cycle.Token);
                if (observedFailure != null)
                    evidence.OnVerified = phase => PersistVerifiedPhaseAsync(observedFailure, phase, verificationStartedAt, cycle.Token);
                var enabledPhases = EnabledSearchPhases();
                _pendingSearchFailures |= _retiredSearchFailures & enabledPhases;
                _retiredSearchFailures &= ~enabledPhases;
                var result = await ProcessSearchAsync(cycle.Token, DateTimeOffset.UtcNow + WorkerLoopProgress.CycleTimeout - System.Diagnostics.Stopwatch.GetElapsedTime(cycleStart), evidence);
                cycle.Token.ThrowIfCancellationRequested();
                if (!_config.IsOperationCurrent() || !MatchesLaunchCategory)
                    throw new ConfigurationBusyException("Configuration changed before search recovery could be verified.");
                var priorFailures = _pendingSearchFailures;
                var disabled = priorFailures & ~EnabledSearchPhases();
                _retiredSearchFailures |= disabled;
                _pendingSearchFailures &= ~(evidence.Verified | disabled);
                if ((priorFailures & (evidence.Verified | disabled)) != SearchPhase.None)
                    _searchRecoveryVerificationStartedAt ??= verificationStartedAt;
                if (result?.Errors.Count > 0)
                    throw new IOException($"Search cycle partially failed: {string.Join("; ", result.Errors)}");
                await PersistPartialSearchRecoveryAsync(observedFailure, cycle.Token);
                if (observedFailure != null && _pendingSearchFailures == SearchPhase.None && _searchRecoveryVerificationStartedAt is { } proofAt
                    && proofAt <= observedFailure.LastObserved)
                {
                    _pendingSearchFailures = ReadSearchOperations(observedFailure.TryReadVerificationEvidence(out var prior) ? prior : null);
                    _searchRecoveryVerificationStartedAt = null;
                    _searchHealthOnly = false;
                }
                var completedWork = (evidence.Verified & (~SearchPhase.Preparation | priorFailures)) != SearchPhase.None;
                var clean = evidence.Deferred == SearchPhase.None && result?.CapacityUnavailable != true && result?.BudgetExhausted != true
                    && (result == null || result.HeldSubmissions == 0);
                if (_pendingSearchFailures != SearchPhase.None)
                    outcome = "awaiting verified search recovery";
                else if (priorFailures != SearchPhase.None || observedFailure != null && _searchRecoveryVerificationStartedAt.HasValue || completedWork && clean)
                {
                    outcome = clean ? "success" : "deferred";
                    _consecutiveSearchErrors = 0;
                    if (completedWork && clean)
                        _runtimeMetrics.Search = _runtimeMetrics.Search with { LastSuccess = DateTimeOffset.UtcNow };
                    var resolution = _searchHealthOnly ? "Current search phases verified; historical submission outcome not inferred"
                        : _retiredSearchFailures != SearchPhase.None ? "Failed search phases verified or disabled by current configuration" : null;
                    var verifiedAt = _searchRecoveryVerificationStartedAt ?? verificationStartedAt;
                    var resolved = false;
                    if (observedFailure != null && _searchRecoveryVerificationStartedAt.HasValue)
                    {
                        var exact = new OperationalIssueVersion(observedFailure.Id, observedFailure.ArrInstance,
                            observedFailure.LastObserved, observedFailure.Occurrences, observedFailure.EvidenceJson);
                        var reporter = _serviceProvider.GetService<IOperationalIssueReporter>();
                        resolved = reporter != null && await reporter.TryResolveExactVerifiedAsync(LoopIssue("search"), exact, verifiedAt,
                            resolution ?? "Verified recovery", cycle.Token);
                    }
                    else if (!_searchHealthOnly && (_searchObservationKey == null || !_searchRecoveryVerificationStartedAt.HasValue))
                    {
                        await ObserveLoopAsync("search", true, cycle.Token, resolution: resolution, verificationStartedAt: verifiedAt);
                        resolved = true;
                    }
                    if (resolved)
                    {
                        _searchRecoveryVerificationStartedAt = null;
                        _retiredSearchFailures = SearchPhase.None;
                        _searchHealthOnly = false;
                        if (observedFailure != null) { _searchFailureObservedAt = null; _searchObservationKey = null; }
                    }
                    else outcome = "awaiting verified search recovery";
                }
                else outcome = clean ? "idle" : "deferred";
                if (result?.CapacityUnavailable == true)
                {
                    outcome = "waiting for search capacity";
                    HandleSearchError();
                    continue;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) when (cycle.ConfigurationChanged.IsCancellationRequested)
            {
                outcome = "configuration changed";
                continue;
            }
            catch (ConfigurationBusyException)
            {
                outcome = "configuration pending";
                _logger.LogDebug("Search cycle deferred: configuration changed before processing could start");
            }
            catch (Exception ex)
            {
                _searchRecoveryVerificationStartedAt = null;
                _searchHealthOnly = false;
                // Do not bind a new dispatch error over an earlier unresolved or unread failure.
                var canBind = await CanRebindDispatchFailureAsync(evidence, cancellationToken);
                // Do not overwrite an unread prior failure with a narrower phase claim.
                if (!_searchFailuresLoaded) _pendingSearchFailures |= EnabledSearchPhases();
                if (_config.IsOperationCurrent())
                {
                    _retiredSearchFailures |= _pendingSearchFailures & ~EnabledSearchPhases();
                    _pendingSearchFailures &= EnabledSearchPhases() & ~evidence.Verified;
                }
                _pendingSearchFailures |= evidence.Failed | (evidence.Attempting != SearchPhase.None
                    ? evidence.Attempting : evidence.Failed == SearchPhase.None ? SearchPhase.Preparation : SearchPhase.None);
                outcome = cycle.IsCancellationRequested ? "timed out" : "failed";
                _runtimeMetrics.Search = new(cycle.IsCancellationRequested ? "Timed out" : "Error", DateTimeOffset.UtcNow, LastSuccess: _runtimeMetrics.Search.LastSuccess);
                _logger.LogError(ex, "Error searching for {Instance}", _context.InstanceName);
                await ObserveLoopAsync("search", false, cancellationToken, ex, operations: SearchOperations(_pendingSearchFailures),
                    dispatchFailure: canBind && _config.IsOperationCurrent() && MatchesLaunchCategory && _pendingSearchFailures == evidence.Failed
                        ? evidence.DispatchFailure : null);
                HandleSearchError();
            }
            finally
            {
                _logger.LogInformation("Search cycle ended for {Instance}: outcome={Outcome}; elapsed={ElapsedMs:F1}ms", _context.InstanceName, outcome,
                    System.Diagnostics.Stopwatch.GetElapsedTime(cycleStart).TotalMilliseconds);
            }
            Interlocked.Exchange(ref _runtimeMetrics.SearchRevision, _config.Revision);
            var remaining = SearchLoopDelay;
            if (remaining > TimeSpan.Zero)
                await SleepLoopAsync("Search", "Sleeping", remaining, cancellationToken);
        }
    }

    private void RequireCurrentConfiguration()
    {
        // A rename may have completed while this cycle was awaiting connectivity.
        if ((_reloader != null && !_reloader.ReloadConfig()) || !_config.IsOperationCurrent() || !MatchesLaunchCategory)
            throw new ConfigurationBusyException("Configuration changed before processing started.");
    }

    private async Task SleepLoopAsync(string loop, string phase, TimeSpan delay, CancellationToken ct, long? connectionRevision = null)
    {
        var now = DateTimeOffset.UtcNow;
        _logger.LogInformation("{Loop} loop for {Instance}: {Phase}, waiting {Seconds:F1}s; nextWakeAt={WakeAt:O}", loop, _context.InstanceName, phase, delay.TotalSeconds, now + delay);
        if (loop == "Torrent") _runtimeMetrics.Torrent = new(phase, now, now + delay, _runtimeMetrics.Torrent.LastSuccess);
        else _runtimeMetrics.Search = new(phase, now, now + delay, _runtimeMetrics.Search.LastSuccess);
        if (loop == "Torrent") Interlocked.Exchange(ref _runtimeMetrics.TorrentRevision, _config.Revision);
        else Interlocked.Exchange(ref _runtimeMetrics.SearchRevision, _config.Revision);
        if (loop != "Torrent" || phase != "Sleeping" || _instanceConfig.SearchOnly)
        {
            if (_reloader != null) await _reloader.WaitForChangeAsync(_config.Revision, delay, ct);
            else await Task.Delay(delay, Clock, ct);
            return;
        }
        var recoveryRevision = connectionRevision ?? _qbitManager.ConnectionRevision;
        var sleepUntil = Clock.GetUtcNow() + delay;
        do
        {
            var remaining = sleepUntil - Clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero) break;
            if (_qbitManager.ConnectionRevision != recoveryRevision) break;
            var wait = remaining > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : remaining;
            if (_reloader != null) await _reloader.WaitForChangeAsync(_config.Revision, wait, ct);
            else await Task.Delay(wait, Clock, ct);
            if (_config.Revision != _config.LatestRevision || _qbitManager.ConnectionRevision != recoveryRevision) break;
        } while (Clock.GetUtcNow() < sleepUntil);
    }

    private TimeSpan GetBackoffDelay() => RemainingBackoff(ref _consecutiveErrors, _lastErrorTime);

    private TimeSpan RemainingBackoff(ref int consecutiveErrors, DateTime lastErrorTime)
    {
        if (consecutiveErrors == 0) return TimeSpan.Zero;
        var target = _backoffDelays[Math.Min(consecutiveErrors - 1, _backoffDelays.Count - 1)];
        var remaining = target - (Clock.GetUtcNow().UtcDateTime - lastErrorTime);
        if (remaining > TimeSpan.Zero) return remaining;
        // A quiet interval begins after the actual backoff, not while retries are still withheld.
        if (remaining < -TimeSpan.FromMinutes(5)) consecutiveErrors = 0;
        return TimeSpan.Zero;
    }

    private void HandleProcessingError()
    {
        _consecutiveErrors++;
        _lastErrorTime = Clock.GetUtcNow().UtcDateTime;
        _logger.LogWarning("Processing error #{Count}, next backoff delay will be approximately {Delay}",
            _consecutiveErrors, _backoffDelays[Math.Min(_consecutiveErrors - 1, _backoffDelays.Count - 1)]);
    }

    private TimeSpan GetSearchBackoffDelay() => RemainingBackoff(ref _consecutiveSearchErrors, _lastSearchErrorTime);

    private void HandleSearchError()
    {
        _consecutiveSearchErrors++;
        _lastSearchErrorTime = Clock.GetUtcNow().UtcDateTime;
        _logger.LogWarning("Search error #{Count}, next backoff delay will be approximately {Delay}",
            _consecutiveSearchErrors, _backoffDelays[Math.Min(_consecutiveSearchErrors - 1, _backoffDelays.Count - 1)]);
    }

    private OperationalIssueReport LoopIssue(string loop) => new("worker." + loop, "system", "Worker " + loop + " cycle failed",
        "This loop could not complete its work; the worker will retry with backoff.", "Inspect worker logs and Arr/client connectivity.",
        ArrInstance: _context.InstanceName, SubjectType: "loop", SubjectId: loop, Target: "processes");

    private Task ObserveLoopAsync(string loop, bool healthy, CancellationToken ct, Exception? error = null, string? resolution = null,
        string[]? operations = null, DateTime? verificationStartedAt = null, SearchDispatchFailureBinding? dispatchFailure = null)
    {
        var reporter = _serviceProvider.GetService<IOperationalIssueReporter>();
        if (reporter == null) return Task.CompletedTask;
        var issue = LoopIssue(loop);
        if (error != null)
            issue = issue.WithFailure(DatabaseFailureDiagnostics.FromException(error, "Arr", loop)).WithEvidence(DiagnosticText.Error(error));
        if (operations != null)
            issue = issue with { Evidence = (issue.Evidence ?? new()) with { Operations = operations, SearchDispatchFailure = dispatchFailure } };
        if (!healthy) return reporter.ReportAsync(issue, ct);
        return verificationStartedAt.HasValue ? reporter.ResolveVerifiedAsync(issue, verificationStartedAt.Value, resolution ?? "Verified recovery", ct)
            : resolution == null ? reporter.ResolveAsync(issue, ct)
            : reporter.ResolveVerifiedAsync(issue, DateTime.UtcNow, resolution, ct);
    }

    private readonly Dictionary<string, (int Total, int Downloading, int Seeding, DateTimeOffset ObservedAt)> _torrentCounts = new(StringComparer.OrdinalIgnoreCase);

    internal async Task ProcessTorrentsAsync(CancellationToken cancellationToken, IReadOnlySet<string>? clientIds = null, bool deferredOnly = false, bool recovering = false, bool fullRecovery = false)
    {
        _logger.LogTrace("Processing torrents for {Instance}", _context.InstanceName);

        // Create a scope for scoped services (DbContext, TorrentProcessor, etc.)
        using var scope = _serviceProvider.CreateScope();
        var torrentProcessor = scope.ServiceProvider.GetRequiredService<ITorrentProcessor>();
        var cacheService = scope.ServiceProvider.GetRequiredService<ITorrentCacheService>();

        // NOTE: Free space management and special categories (failed, recheck) are handled
        // GLOBALLY by the Host orchestrator - not per-worker. This matches qBitrr's design where:
        // - FreeSpaceManager runs ONCE per qBittorrent instance, handling ALL categories
        // - PlaceHolderArr handles special categories globally

        // Clean expired cache entries
        cacheService.CleanExpired();
        if (!deferredOnly)
        {
            try
            {
                await RunPeriodicCommandsAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Periodic Arr command failed; continuing torrent processing for {Instance}", _context.InstanceName);
            }
        }

        // A fresh configured Arr rejection takes precedence over futile manual import.
        if (!_instanceConfig.SearchOnly)
        {
            using (var queueScope = _serviceProvider.CreateScope())
                if (queueScope.ServiceProvider.GetService<ArrSyncService>() is { } sync)
                    await sync.SyncQueueForTorrentCycleAsync(_context.InstanceName, clientIds, cancellationToken);
            if (clientIds == null) await torrentProcessor.ProcessTorrentsAsync(_instanceConfig.Category, cancellationToken);
            else if (fullRecovery) await torrentProcessor.ProcessRecoveryTorrentsAsync(_instanceConfig.Category, clientIds, cancellationToken);
            else if (deferredOnly || recovering) await torrentProcessor.ProcessDeferredTorrentsAsync(_instanceConfig.Category, clientIds, cancellationToken);
            else await torrentProcessor.ProcessTorrentsAsync(_instanceConfig.Category, clientIds, cancellationToken);
        }

        try
        {
            var configured = _config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled && !string.IsNullOrWhiteSpace(pair.Value.Host) && pair.Value.Host != "CHANGE_ME").Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in _torrentCounts.Keys.Where(id => !configured.Contains(id)).ToList()) _torrentCounts.Remove(id);
            var clients = _qbitManager.GetAllClients();
            foreach (var id in configured.Where(id => clientIds == null || clientIds.Contains(id)))
            {
                if (!clients.TryGetValue(id, out var client)) throw new IOException($"Client {id} is unavailable.");
                var torrents = await client.GetTorrentsAsync(cancellationToken: cancellationToken);
                var total = 0;
                var downloading = 0;
                var seeding = 0;
                foreach (var torrent in torrents)
                {
                    torrent.QBitInstanceName = id;
                    if (!CategoryRoutingHelper.MatchesArrProcessingRoute(_config, _instanceConfig, torrent)) continue;
                    total++;
                    if (TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)) downloading++;
                    if (torrent.IsSeeding) seeding++;
                }
                _torrentCounts[id] = (total, downloading, seeding, DateTimeOffset.UtcNow);
            }
            if (configured.Any(id => !_torrentCounts.ContainsKey(id))) throw new IOException("Awaiting a complete client inventory.");
            _runtimeMetrics.CategoryCount = _torrentCounts.Values.Sum(value => value.Total);
            _runtimeMetrics.DownloadingCount = _torrentCounts.Values.Sum(value => value.Downloading);
            _runtimeMetrics.SeedingCount = _torrentCounts.Values.Sum(value => value.Seeding);
            _runtimeMetrics.ObservedAt = _torrentCounts.Count > 0 ? _torrentCounts.Values.Min(value => value.ObservedAt) : DateTimeOffset.UtcNow;
            _runtimeMetrics.ObservationError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _runtimeMetrics.ObservationError = "Unable to refresh torrent activity; showing the last successful observation.";
            _logger.LogDebug(ex, "Unable to update process metrics for {Instance}", _context.InstanceName);
        }

    }

    internal Task ProcessSearchAsync(CancellationToken cancellationToken)
        => ProcessSearchAsync(cancellationToken, null);

    internal Task<SearchResult?> ProcessSearchAsync(CancellationToken cancellationToken, DateTimeOffset? deadline)
        => ProcessSearchAsync(cancellationToken, deadline, new SearchCycleEvidence());

    private async Task<SearchResult?> ProcessSearchAsync(CancellationToken cancellationToken, DateTimeOffset? deadline, SearchCycleEvidence evidence)
    {
        using var scope = _serviceProvider.CreateScope();
        var yearDb = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var searchLoopCompleted = _yearCursor.ObserveScope(yearDb, _context.InstanceName, _instanceConfig);
        _lastSearchTime = _yearCursor.LastStarted(yearDb, _context.InstanceName) ?? DateTime.MinValue;
        var syncService = scope.ServiceProvider.GetRequiredService<ArrSyncService>();
        var arrMediaService = scope.ServiceProvider.GetRequiredService<IArrMediaService>();
        if (!_instanceConfig.Search.UseTempForMissing || _instanceConfig.Search.TempProfileResetTimeoutMinutes > 0)
        {
            try
            {
                await scope.ServiceProvider.GetRequiredService<QualityProfileSwitcherService>()
                    .RestoreTimedOutProfilesAsync(_context.InstanceName, _instanceConfig, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to restore timed-out temporary profiles for {Instance}; continuing search", _context.InstanceName);
            }
        }

        var capacityUnavailable = false;
        using (var configuration = _config.BeginOperation())
        {
            var retryConfig = _instanceConfig;
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            // A failed catalog refresh or an empty candidate set can prevent the usual command read.
            if (await db.OperationalIssues.AsNoTracking().AnyAsync(i => i.ArrInstance == _context.InstanceName
                && i.Code == "search.capacity" && i.ResolvedAt == null, cancellationToken))
            {
                var executor = scope.ServiceProvider.GetRequiredService<ISearchExecutor>();
                using var probe = _config.BeginCycle(cancellationToken, TimeSpan.FromSeconds(30));
                try { await executor.GetActiveCommandCountAsync(_context.InstanceName, probe.Token); }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested && _config.IsOperationCurrent())
                {
                    _logger.LogDebug(ex, "Search capacity remains unavailable for {Instance}", _context.InstanceName);
                    capacityUnavailable = true;
                }
            }
            await evidence.FinishAsync(!capacityUnavailable);
            if (!capacityUnavailable && retryConfig.ReSearch
                && (retryConfig.SearchOnly || !ConfigValidationHelper.IsConflictingSpecialCategory(_config, CategoryPathHelper.NormalizeCategory(retryConfig.Category))))
            {
                evidence.Attempting = SearchPhase.RetryQueue;
                var retry = await SonarrRetryQueue.ExecuteWithEvidenceAsync(db,
                    scope.ServiceProvider.GetRequiredService<ISearchExecutor>(), _context.InstanceName, _logger, cancellationToken,
                    retryConfig, scope.ServiceProvider.GetService<IOperationalIssueReporter>(), deadline);
                capacityUnavailable = retry.CapacityUnavailable;
                await evidence.FinishAsync(retry.Verified);
            }
        }
        if (CatalogSyncDue)
        {
            evidence.Attempting = SearchPhase.Catalog;
            var catalog = await syncService.SyncWithEvidenceAsync(_context.InstanceName, cancellationToken);
            var catalogVerified = catalog.Verified;
            await evidence.FinishAsync(catalogVerified);
            if (catalog.CompleteSonarrInventory && _instanceConfig.Type.Equals("sonarr", StringComparison.OrdinalIgnoreCase))
                await ReadOptionalSearchProofAsync(scope.ServiceProvider, async token =>
                {
                    await SonarrSearchHolds.ReconcileAcceptedProgressAsync(yearDb, _config, _context.InstanceName, _instanceConfig, _logger, token);
                    return true;
                }, cancellationToken);
            _lastCatalogSync = Clock.GetUtcNow();
            _catalogRevision = _config.GetComponentRevision(_context.InstanceName);
        }
        if ((_pendingSearchFailures & SearchPhase.Metadata) != 0 && _instanceConfig.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase))
        {
            evidence.Attempting = SearchPhase.Metadata;
            await evidence.FinishAsync(await syncService.HasVerifiedLidarrFileMetadataAsync(_context.InstanceName, cancellationToken));
        }
        if (capacityUnavailable) return new SearchResult { CapacityUnavailable = true };
        if (!_instanceConfig.SearchOnly && ConfigValidationHelper.IsConflictingSpecialCategory(_config, CategoryPathHelper.NormalizeCategory(_instanceConfig.Category))) return null;
        if ((EnabledSearchPhases() & SearchPhase.Requests) != 0 && SearchDispatchDue)
        {
            evidence.Attempting = SearchPhase.Requests;
            await evidence.FinishAsync(await syncService.MarkRequestsAsync(_context.InstanceName, cancellationToken));
        }

        SearchResult? searchResult = null;
        var additiveUpgrade = !_instanceConfig.Search.DoUpgradeSearch
            && (_instanceConfig.Search.QualityUnmetSearch || _instanceConfig.Search.CustomFormatUnmetSearch);
        if (!_instanceConfig.ProcessingOnly && ShouldRunSearch())
        {
            if (!_config.IsOperationCurrent() || !MatchesLaunchCategory)
                throw new ConfigurationBusyException("Configuration changed before search admission.");
            cancellationToken.ThrowIfCancellationRequested();
            _yearCursor.MarkStarted(yearDb, _context.InstanceName, _lastSearchTime);
            // Catalog and request reconciliation are committed before paced dispatch. Do not retain
            // their tracked entities for the rest of the search cycle. A failed operation may still
            // have pending changes; keep those in the original context rather than discarding them.
            var searchDb = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            if (!searchDb.ChangeTracker.HasChanges()) searchDb.ChangeTracker.Clear();
            if (searchLoopCompleted && _instanceConfig.Search.SearchAgainOnSearchCompletion)
            {
                evidence.Attempting = SearchPhase.Reset;
                await using var reset = yearDb.Database.IsRelational()
                    ? await yearDb.Database.BeginTransactionAsync(cancellationToken) : null;
                if (!_yearCursor.ObserveScope(yearDb, _context.InstanceName, _instanceConfig))
                    throw new ConfigurationBusyException("Search pass completion changed before reset.");
                await ResetSearchedFlagsAsync(yearDb, cancellationToken);
                _yearCursor.ClearCompletion(yearDb, _context.InstanceName);
                if (reset != null) await reset.CommitAsync(cancellationToken);
                await evidence.FinishAsync();
            }

            // §2.7: DoUpgradeSearch is exclusive — when active, skip missing-media search
            if (_instanceConfig.Search.DoUpgradeSearch)
            {
                _logger.LogInformation("Searching for quality upgrades (exclusive) in {Instance}", _context.InstanceName);
                evidence.Attempting = SearchPhase.Upgrade;
                searchResult = await (deadline.HasValue
                        ? arrMediaService.SearchQualityUpgradesAsync(_instanceConfig.Category, deadline, cancellationToken)
                        : arrMediaService.SearchQualityUpgradesAsync(_instanceConfig.Category, cancellationToken));
                await evidence.FinishDispatchAsync(searchResult, await VerifyBoundedDispatchRecoveryAsync(scope.ServiceProvider, evidence.Attempting, searchResult, cancellationToken));
            }
            else
            {
                // The checkpoint is progress, not permission to skip newly eligible missing media.
                if (_instanceConfig.Search.SearchMissing)
                {
                    _logger.LogInformation("Searching for missing media in {Instance}", _context.InstanceName);
                    evidence.Attempting = SearchPhase.Missing;
                    searchResult = await (deadline.HasValue
                        ? arrMediaService.SearchMissingMediaAsync(_instanceConfig.Category, deadline, cancellationToken)
                        : arrMediaService.SearchMissingMediaAsync(_instanceConfig.Category, cancellationToken));
                    await evidence.FinishDispatchAsync(searchResult, await VerifyBoundedDispatchRecoveryAsync(scope.ServiceProvider, evidence.Attempting, searchResult, cancellationToken));
                    if (additiveUpgrade)
                    {
                        if (!_config.IsOperationCurrent() || !MatchesLaunchCategory)
                            throw new ConfigurationBusyException("Configuration changed before search phase completion.");
                        evidence.Attempting = SearchPhase.Missing;
                        _yearCursor.RecordMissingPhase(yearDb, _context.InstanceName, SearchPassDrained(searchResult));
                        evidence.Attempting = SearchPhase.None;
                    }
                    if (searchResult.SearchesTriggered > 0)
                        _logger.LogInformation("Triggered {Count} searches for missing media", searchResult.SearchesTriggered);
                }

                // QualityUnmetSearch / CustomFormatUnmetSearch are always additive
                if (searchResult?.BudgetExhausted != true && searchResult?.CapacityUnavailable != true
                    && (searchResult is null or { Errors.Count: 0 })
                    && (_instanceConfig.Search.QualityUnmetSearch || _instanceConfig.Search.CustomFormatUnmetSearch))
                {
                    evidence.Attempting = SearchPhase.Upgrade;
                    var upgradeResult = await (deadline.HasValue
                        ? arrMediaService.SearchQualityUpgradesAsync(_instanceConfig.Category, deadline, cancellationToken)
                        : arrMediaService.SearchQualityUpgradesAsync(_instanceConfig.Category, cancellationToken));
                    await evidence.FinishDispatchAsync(upgradeResult, await VerifyBoundedDispatchRecoveryAsync(scope.ServiceProvider, evidence.Attempting, upgradeResult, cancellationToken));
                    if (searchResult == null)
                        searchResult = upgradeResult;
                    else
                    {
                        searchResult.SearchesTriggered += upgradeResult.SearchesTriggered;
                        searchResult.ItemsSearched += upgradeResult.ItemsSearched;
                        searchResult.SearchedIds.AddRange(upgradeResult.SearchedIds);
                        searchResult.Errors.AddRange(upgradeResult.Errors);
                        searchResult.BudgetExhausted |= upgradeResult.BudgetExhausted;
                        searchResult.CapacityUnavailable |= upgradeResult.CapacityUnavailable;
                        searchResult.HeldSubmissions += upgradeResult.HeldSubmissions;
                        searchResult.CandidateRejected |= upgradeResult.CandidateRejected;
                        searchResult.LoopCompleted &= upgradeResult.LoopCompleted;
                    }
                    if (upgradeResult.SearchesTriggered > 0)
                        _logger.LogInformation("Triggered {Count} searches for quality upgrades", upgradeResult.SearchesTriggered);
                }
            }
        }
        else if (_instanceConfig.ProcessingOnly)
            _logger.LogInformation("Search skipped for {Instance}: ProcessingOnly is enabled", _context.InstanceName);

        if (searchResult != null)
        {
            evidence.Attempting = SearchPhase.Finalization;
            var completedPass = SearchPassDrained(searchResult) && (!additiveUpgrade || !_instanceConfig.Search.SearchMissing
                || _yearCursor.MissingPhaseCompleted(yearDb, _context.InstanceName));
            if (completedPass)
            {
                if (!_config.IsOperationCurrent() || !MatchesLaunchCategory)
                    throw new ConfigurationBusyException("Configuration changed before search pass completion.");
                _yearCursor.CompletePass(yearDb, _context.InstanceName, SearchYearCursor.ShouldFilter(_instanceConfig));
            }
            // A partial pass cannot verify a previously failed cursor completion write.
            await evidence.FinishAsync(completedPass || (_pendingSearchFailures & SearchPhase.Finalization) == 0);
        }
        _runtimeMetrics.RecordSearch(searchResult);
        if (searchResult != null)
        {
            try
            {
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                var activity = await db.SearchActivity.FindAsync([_context.InstanceName], cancellationToken);
                if (activity == null)
                {
                    activity = new Torrentarr.Infrastructure.Database.Models.SearchActivity { Category = _context.InstanceName };
                    db.SearchActivity.Add(activity);
                }
                activity.Summary = _runtimeMetrics.SearchSummary!;
                activity.Timestamp = _runtimeMetrics.SearchTimestamp!;
                await db.SaveChangesWithRetryAsync(_logger, cancellationToken: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogWarning(ex, "Unable to persist search activity for {Instance}", _context.InstanceName); }
        }
        return searchResult;
    }

    internal static async Task LoadSearchActivityAsync(IServiceProvider services, string instance, WorkerRuntimeMetrics metrics, Serilog.ILogger logger, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var activity = await db.SearchActivity.FindAsync([instance], ct);
            metrics.SearchSummary = activity?.Summary;
            metrics.SearchTimestamp = activity?.Timestamp;
            metrics.MetricType = activity == null ? null : "search";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { logger.Warning(ex, "Unable to restore search activity for {Instance}", instance); }
    }

    private async Task ResetSearchedFlagsAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        switch (_instanceConfig.Type.ToLowerInvariant())
        {
            case "radarr":
                await db.Movies.Where(x => x.ArrInstance == _context.InstanceName && x.Searched)
                    .ExecuteUpdateWithRetryAsync(s => s.SetProperty(x => x.Searched, false).SetProperty(x => x.Upgrade, false), _logger, ct);
                break;
            case "sonarr":
                await db.Episodes.Where(x => x.ArrInstance == _context.InstanceName && x.Searched)
                    .ExecuteUpdateWithRetryAsync(s => s.SetProperty(x => x.Searched, false).SetProperty(x => x.Upgrade, false), _logger, ct);
                await db.Series.Where(x => x.ArrInstance == _context.InstanceName && x.Searched)
                    .ExecuteUpdateWithRetryAsync(s => s.SetProperty(x => x.Searched, false).SetProperty(x => x.Upgrade, false), _logger, ct);
                break;
            case "lidarr":
                await db.Albums.Where(x => x.ArrInstance == _context.InstanceName && x.Searched)
                    .ExecuteUpdateWithRetryAsync(s => s.SetProperty(x => x.Searched, false).SetProperty(x => x.Upgrade, false), _logger, ct);
                break;
            case "readarr":
                await db.Books.Where(x => x.ArrInstance == _context.InstanceName && x.Searched)
                    .ExecuteUpdateWithRetryAsync(s => s.SetProperty(x => x.Searched, false).SetProperty(x => x.Upgrade, false), _logger, ct);
                break;
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!_instanceConfig.SearchOnly)
            _qbitSetupComplete = await EnsureQBitSetupAsync(cancellationToken);
        if (!_instanceConfig.Search.UseTempForMissing || _instanceConfig.Search.ForceResetTempProfiles)
        {
            using var scope = _serviceProvider.CreateScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<QualityProfileSwitcherService>()
                    .ForceResetAllTempProfilesAsync(_context.InstanceName, _instanceConfig, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "ForceResetTempProfiles failed for {Instance}; continuing worker startup", _context.InstanceName);
            }
        }
    }

    private async Task<bool> EnsureQBitSetupAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var ensure = scope.ServiceProvider.GetRequiredService<QBitCategoryEnsureService>();
        var categoriesReady = await ensure.EnsureCategoryOnAllInstancesAsync(_instanceConfig.Category, cancellationToken);
        if (!categoriesReady)
            _logger.LogWarning("Category setup failed on one or more qBittorrent instances; continuing with available clients");
        var tagsReady = true;
        if (scope.ServiceProvider.GetRequiredService<ISeedingService>() is SeedingService seeding)
        {
            tagsReady = await seeding.EnsureAllTrackerTagsExistAsync(cancellationToken);
            if (!tagsReady)
                _logger.LogWarning("Tracker tag setup failed on one or more qBittorrent instances; continuing with available clients");
        }

        var allConfiguredClientsConnected = _config.GetAllTorrentClients()
            .Where(q => !q.Value.Disabled && q.Value.Host != "CHANGE_ME")
            .All(q => _qbitManager.IsConnected(q.Key));
        return categoriesReady && tagsReady && allConfiguredClientsConnected;
    }

    internal TimeSpan PeriodicCommandDelay(TimeSpan scanDelay)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        foreach (var (minutes, last) in new[] {
            (_instanceConfig.RssSyncTimer, _lastRssSync),
            (_instanceConfig.Type.Equals("lidarr", StringComparison.OrdinalIgnoreCase) ? 0 : _instanceConfig.RefreshDownloadsTimer, _lastRefreshDownloads) })
        {
            if (minutes <= 0) continue;
            var dueIn = last.AddMinutes(minutes) - now;
            if (dueIn < TimeSpan.FromSeconds(5)) dueIn = TimeSpan.FromSeconds(5);
            if (dueIn < scanDelay) scanDelay = dueIn;
        }
        return scanDelay;
    }

    internal async Task RunPeriodicCommandsAsync(CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow().UtcDateTime;
        if (_instanceConfig.RssSyncTimer > 0 && now - _lastRssSync >= TimeSpan.FromMinutes(_instanceConfig.RssSyncTimer))
        {
            try
            {
                switch (_instanceConfig.Type.ToLowerInvariant())
                {
                    case "radarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.RadarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RssSyncAsync(cancellationToken)); break;
                    case "sonarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.SonarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RssSyncAsync(cancellationToken)); break;
                    case "lidarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.LidarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RssSyncAsync(cancellationToken)); break;
                    case "readarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.ReadarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RssSyncAsync(cancellationToken)); break;
                }
                // Even a returned null may be an unconfirmed accepted command.
                _lastRssSync = Clock.GetUtcNow().UtcDateTime;
            }
            catch (Exception ex) when (HttpRetryHelper.IsMutationNotDispatched(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug("RSS sync deferred before dispatch for {Instance}; still due", _context.InstanceName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _lastRssSync = Clock.GetUtcNow().UtcDateTime; // Dispatch may already have occurred; do not immediately replay the tick.
                throw;
            }
            catch (Exception ex)
            {
                _lastRssSync = Clock.GetUtcNow().UtcDateTime;
                _logger.LogWarning(ex, "RSS sync failed for {Instance}; next attempt at the configured interval", _context.InstanceName);
            }
        }
        if (_instanceConfig.RefreshDownloadsTimer > 0
            && !string.Equals(_instanceConfig.Type, "lidarr", StringComparison.OrdinalIgnoreCase)
            && now - _lastRefreshDownloads >= TimeSpan.FromMinutes(_instanceConfig.RefreshDownloadsTimer))
        {
            try
            {
                switch (_instanceConfig.Type.ToLowerInvariant())
                {
                    case "radarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.RadarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RefreshMonitoredDownloadsAsync(cancellationToken)); break;
                    case "sonarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.SonarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RefreshMonitoredDownloadsAsync(cancellationToken)); break;
                    case "readarr": await UseClientAsync(new Torrentarr.Infrastructure.ApiClients.Arr.ReadarrClient(_instanceConfig.URI, _instanceConfig.APIKey, _instanceConfig.SkipTLSVerify), client => client.RefreshMonitoredDownloadsAsync(cancellationToken)); break;
                }
                _lastRefreshDownloads = Clock.GetUtcNow().UtcDateTime;
            }
            catch (Exception ex) when (HttpRetryHelper.IsMutationNotDispatched(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogDebug("Download refresh deferred before dispatch for {Instance}; still due", _context.InstanceName);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _lastRefreshDownloads = Clock.GetUtcNow().UtcDateTime;
                throw;
            }
            catch (Exception ex)
            {
                _lastRefreshDownloads = Clock.GetUtcNow().UtcDateTime;
                _logger.LogWarning(ex, "Download refresh failed for {Instance}; next attempt at the configured interval", _context.InstanceName);
            }
        }
    }

    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private DateTimeOffset? _lastCatalogSync;
    private long _catalogRevision;
    internal bool CatalogSyncDue => !_lastCatalogSync.HasValue || _catalogRevision != _config.GetComponentRevision(_context.InstanceName)
        || Clock.GetUtcNow() - _lastCatalogSync.Value >= TimeSpan.FromSeconds(Math.Max(0, _config.Settings.LoopSleepTimer));
    internal int SearchTickSeconds => Math.Max(5, _instanceConfig.Search.SearchRequestsEvery);
    internal TimeSpan SearchLoopDelay
    {
        get
        {
            var now = Clock.GetUtcNow();
            var search = _lastSearchTime.AddSeconds(SearchTickSeconds) - now.UtcDateTime;
            var catalog = (_lastCatalogSync ?? now).AddSeconds(Math.Max(0, _config.Settings.LoopSleepTimer)) - now;
            if (search <= TimeSpan.Zero) search = TimeSpan.FromSeconds(5);
            if (catalog <= TimeSpan.Zero) catalog = TimeSpan.FromSeconds(5);
            return search < catalog ? search : catalog;
        }
    }

    private DateTime _lastSearchTime = DateTime.MinValue;
    private bool SearchDispatchDue => Clock.GetUtcNow().UtcDateTime - _lastSearchTime
        >= TimeSpan.FromSeconds(Math.Max(5, _instanceConfig.Search.SearchRequestsEvery));

    internal bool ShouldRunSearch()
    {
        var search = _instanceConfig.Search;
        if (!search.SearchMissing && !search.DoUpgradeSearch && !search.QualityUnmetSearch && !search.CustomFormatUnmetSearch)
        {
            _logger.LogInformation("Search skipped for {Instance}: all search modes are disabled", _context.InstanceName);
            return false;
        }

        var searchInterval = TimeSpan.FromSeconds(Math.Max(5, _instanceConfig.Search.SearchRequestsEvery));

        if (Clock.GetUtcNow().UtcDateTime - _lastSearchTime >= searchInterval)
        {
            _lastSearchTime = Clock.GetUtcNow().UtcDateTime;
            return true;
        }

        _logger.LogInformation("Search deferred for {Instance}: SearchRequestsEvery interval ({Seconds}s) has not elapsed", _context.InstanceName, searchInterval.TotalSeconds);
        return false;
    }
}

sealed class WorkerRuntimeMetrics
{
    public Func<IReadOnlyList<PendingOperationalIssue>> PendingIssues { get; set; } = () => [];
    public string? InstanceName { get; set; }
    public Func<string, ArrInstanceConfig?> HistorySource { get; set; } = _ => null;
    public long TorrentRevision;
    public long SearchRevision;
    public long LoadedConfigRevision;
    private WorkerLoopProgress _torrent = new("Initializing", DateTimeOffset.UtcNow);
    private WorkerLoopProgress _search = new("Initializing", DateTimeOffset.UtcNow);
    public WorkerLoopProgress Torrent { get => Volatile.Read(ref _torrent); set => Volatile.Write(ref _torrent, value); }
    public WorkerLoopProgress Search { get => Volatile.Read(ref _search); set => Volatile.Write(ref _search, value); }
    private sealed record QueueDepthObservation(long Revision, int Count);
    private QueueDepthObservation? _queueDepth;

    public void RecordQueueDepth(int? count, long revision) =>
        Volatile.Write(ref _queueDepth, count is { } value ? new QueueDepthObservation(revision, value) : null);

    public WorkerHeartbeat Snapshot(string instance)
    {
        var revision = Math.Min(Interlocked.Read(ref TorrentRevision), Interlocked.Read(ref SearchRevision));
        var queueDepth = Volatile.Read(ref _queueDepth);
        var historySource = HistorySource(instance);
        return new()
        {
            PendingIssues = PendingIssues(),
            Instance = instance,
            Pid = Environment.ProcessId,
            LaunchOwner = Environment.GetEnvironmentVariable(WorkerHeartbeat.LaunchOwnerVariable),
            Heartbeat = DateTimeOffset.UtcNow,
            RestartRequested = false,
            ConfigRevision = revision,
            LoadedConfigRevision = Interlocked.Read(ref LoadedConfigRevision),
            SearchesTriggered = SearchesTriggered,
            ItemsSearched = ItemsSearched,
            DownloadingCount = DownloadingCount,
            SeedingCount = SeedingCount,
            ObservedAt = ObservedAt,
            ObservationError = ObservationError,
            SearchSummary = SearchSummary,
            SearchTimestamp = SearchTimestamp,
            QueueCount = queueDepth?.Revision == revision ? queueDepth.Count : null,
            CategoryCount = CategoryCount,
            MetricType = MetricType,
            Torrent = WorkerHistory.Describe(instance, "torrent", Torrent, historySource),
            Search = WorkerHistory.Describe(instance, "search", Search, historySource)
        };
    }

    public void RecordSearch(SearchResult? result)
    {
        if (result == null) return;
        SearchesTriggered = result.SearchesTriggered;
        ItemsSearched = result.ItemsSearched;
        SearchSummary = $"{result.SearchesTriggered} searches triggered ({result.ItemsSearched} items)";
        SearchTimestamp = DateTimeOffset.UtcNow.ToString("O");
        MetricType = "search";
    }

    public int? SearchesTriggered { get; set; }
    public int? ItemsSearched { get; set; }
    public int? DownloadingCount { get; set; }
    public int? SeedingCount { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public string? ObservationError { get; set; }
    public string? SearchSummary { get; set; }
    public string? SearchTimestamp { get; set; }
    public int? CategoryCount { get; set; }
    public string? MetricType { get; set; }
}
