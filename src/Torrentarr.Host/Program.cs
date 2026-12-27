using Torrentarr.Infrastructure.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Host;
using Torrentarr.Infrastructure.Endpoints;
using Torrentarr.Infrastructure.Services;
using Torrentarr.Host.Sinks;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System.Security.Cryptography;

// Informational commands exit before configuration, logging or ownership initialization.
var cmdArgs = Environment.GetCommandLineArgs().Skip(1).ToList();
var firstArg = cmdArgs.Count > 0 ? cmdArgs[0].Trim().ToLowerInvariant() : "";

// Online backup reads the database without taking ownership of the running Host's configuration.
if (firstArg == "--backup-database")
{
    if (cmdArgs.Count > 2)
    {
        Console.Error.WriteLine("Usage: Torrentarr.Host --backup-database [destination]");
        return 2;
    }
    var data = ConfigurationLoader.GetDataDirectoryPath();
    var destination = cmdArgs.Count == 2 ? cmdArgs[1] : Path.Combine(data, "backups", $"torrentarr.db.{DateTime.UtcNow:yyyyMMdd}");
    using var logging = LoggerFactory.Create(builder => builder.AddSimpleConsole());
    return await DatabaseHealthService.BackupFileAsync(Path.Combine(data, "torrentarr.db"), destination,
        logging.CreateLogger("Torrentarr.Backup")) ? 0 : 1;
}

if (firstArg is "--sonarr-search-holds" or "--radarr-search-holds" or "--other-arr-search-holds")
{
    var radarr = firstArg == "--radarr-search-holds";
    var other = firstArg == "--other-arr-search-holds";
    var source = radarr ? "Radarr" : other ? "Lidarr/Readarr" : "Sonarr";
    var release = Guid.Empty;
    if (cmdArgs.Count != 1 && (cmdArgs.Count != 3 || cmdArgs[1] != "--release" ||
        !Guid.TryParse(cmdArgs[2], out release) || release == Guid.Empty))
    {
        Console.Error.WriteLine($"Usage: Torrentarr.Host {firstArg} [--release HOLD_ID]");
        return 2;
    }
    try
    {
        var path = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "torrentarr.db");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine("No Torrentarr database found in the selected data directory.");
            return 1;
        }
        var mode = release == Guid.Empty ? Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly : Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite;
        var configPath = ConfigurationLoader.GetDefaultConfigPath();
        using var ownership = HostConfigOwnership.Acquire(configPath);
        using var mutation = release == Guid.Empty ? null : ConfigMutationGuard.EnterMutation(configPath);
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Mode = mode }.ToString()).Options);
        if (release != Guid.Empty)
        {
            if (!(radarr ? await RadarrSearchReceipt.ReleaseOfflineAsync(db, release)
                         : other ? await OtherArrSearchReceipt.ReleaseOfflineAsync(db, release)
                         : await SonarrSearchHolds.ReleaseOfflineAsync(db, release)))
            {
                Console.Error.WriteLine($"No unique matching {source} search hold found; nothing changed.");
                return 1;
            }
            Console.WriteLine("Hold released. No search was sent.");
            return 0;
        }
        if (radarr)
        {
            foreach (var hold in await RadarrSearchReceipt.ListOfflineAsync(db))
                Console.WriteLine($"{hold.Id:D} {DiagnosticText.Safe(hold.Instance)} movie {hold.MovieId}");
            return 0;
        }
        if (other)
        {
            foreach (var hold in await OtherArrSearchReceipt.ListOfflineAsync(db))
                Console.WriteLine($"{hold.Id:D} {DiagnosticText.Safe(hold.Instance)} {hold.Command} {hold.MediaId}");
            return 0;
        }
        foreach (var hold in await SonarrSearchHolds.ListAsync(db))
        {
            var scope = hold.Command switch
            {
                "SeriesSearch" => $"series {hold.Series}",
                "SeasonSearch" => $"series {hold.Series} season {hold.Season}",
                _ => $"episodes {string.Join(",", hold.Episodes)}"
            };
            if (hold.EndpointWide) scope += " (blocks all searches on this endpoint)";
            Console.WriteLine($"{hold.Id:D} {hold.Created:O} {DiagnosticText.Safe(hold.Instance)} {scope}");
        }
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"{source} search holds unavailable: {DiagnosticText.Error(ex)}");
        return 1;
    }
}

if (firstArg == "--healthcheck" && cmdArgs.Count == 1)
{
    try
    {
        var web = new ConfigurationLoader().Load(persistMigrations: false).WebUI;
        var address = System.Net.IPAddress.Parse(web.Host);
        if (address.Equals(System.Net.IPAddress.Any)) address = System.Net.IPAddress.Loopback;
        if (address.Equals(System.Net.IPAddress.IPv6Any)) address = System.Net.IPAddress.IPv6Loopback;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        using var response = await http.GetAsync(new UriBuilder("http", address.ToString(), web.Port, "/health").Uri);
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Health check failed ({ex.GetType().Name}).");
        return 1;
    }
}

if (firstArg is "--help" or "-h" or "--version" or "-v" or "--source" or "-s" or "--license" or "-l")
{
    if (cmdArgs.Count != 1)
    {
        Console.Error.WriteLine("Informational commands do not accept additional arguments.");
        return 1;
    }
    if (firstArg is "--help" or "-h")
    {
        Console.WriteLine("Usage: Torrentarr.Host [option]");
        Console.WriteLine("  --help, -h           Show this help and exit.");
        Console.WriteLine("  --version, -v        Show version and exit.");
        Console.WriteLine("  --source, -s         Show source URL and exit.");
        Console.WriteLine("  --license, -l        Show license and exit.");
        Console.WriteLine("  --gen-config, -gc    Generate default configuration.");
        Console.WriteLine("  --repair-database    Checkpoint the database WAL and check integrity.");
        Console.WriteLine("  --backup-database [destination]  Back up the database.");
        Console.WriteLine("  --radarr-search-holds [--release HOLD_ID]  List or release an unresolved Radarr search offline.");
        Console.WriteLine("  --sonarr-search-holds [--release HOLD_ID]  List or release an unresolved Sonarr search offline.");
        return 0;
    }
    // --version / -v: print version and exit (qBitrr parity)
    if (firstArg is "--version" or "-v")
    {
        Console.WriteLine($"Torrentarr {UpdateService.GetCurrentVersion()}");
        return 0;
    }

    // --license / -l: print license and exit (qBitrr parity)
    if (firstArg is "--license" or "-l")
    {
        Console.WriteLine("Torrentarr is licensed under the MIT License.");
        Console.WriteLine("Copyright (c) 2024-2026 Torrentarr contributors.");
        Console.WriteLine("See https://github.com/Feramance/Torrentarr/blob/master/LICENSE for the full text.");
        return 0;
    }

    // --source / -s: print source code URL and exit (qBitrr parity)
    if (firstArg is "--source" or "-s")
    {
        Console.WriteLine("https://github.com/Feramance/Torrentarr");
        return 0;
    }

}

// Data directory: aligned with resolved config path (see ConfigurationLoader.GetDataDirectoryPath)
var basePath = ConfigurationLoader.GetDataDirectoryPath();
var logsPath = Path.Combine(basePath, "logs");
var dbPath = Path.Combine(basePath, "torrentarr.db");

// Mutable level switch — lets /web/loglevel and /api/loglevel change the level at runtime
var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);

// Create custom sink for per-worker log files
var workerSink = new WorkerLogEventSink(logsPath, waitForConfiguration: true);

// Configure Serilog - write to .config/logs/ (same path as API reads from) with process metadata enrichment
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.ControlledBy(levelSwitch)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.WithProperty("ProcessType", "Host")
    .Enrich.WithProperty("ProcessId", Environment.ProcessId)
    .Enrich.WithProperty("MachineName", Environment.MachineName)
    .WriteTo.Sink(workerSink)
    .WriteTo.Console(new ServiceLogFormatter(colour: true))
    .CreateLogger();

try
{
    Directory.CreateDirectory(logsPath);
    Log.Information("Torrentarr starting...");

    // TestServer clones share a fixture config; the existing test override never applies in production.
    using var ownership = ConfigurationLoader.TestConfigPathOverride != null
        ? null : HostConfigOwnership.Acquire(ConfigurationLoader.GetDefaultConfigPath());
    var pendingUpdate = UpdateService.RecoverUpdateOnStartup();
    await InstanceRenamePersistence.RecoverAsync(ConfigurationLoader.GetDefaultConfigPath(), dbPath);

    // Load configuration
    var configLoader = new ConfigurationLoader();
    TorrentarrConfig config;
    bool createdDefault;

    try
    {
        (config, createdDefault) = configLoader.LoadOrCreate();
        if (ArrIdentityPersistence.RestorePublishedSpelling(config, configLoader.ConfigPath) is { } spellingError)
            throw new InvalidDataException(spellingError);
        workerSink.AttachConfiguration(config);

        if (createdDefault)
            Log.Information("Created default configuration at: {Path}", ConfigurationLoader.GetDefaultConfigPath());

        // Ensure API token exists so /api/* is never unprotected
        if (string.IsNullOrEmpty(config.WebUI.Token))
        {
            var tokenBytes = new byte[32];
            RandomNumberGenerator.Fill(tokenBytes);
            config.WebUI.Token = Convert.ToBase64String(tokenBytes);
            if (ConfigurationLoader.ValidateConfigVersion(config).IsValid)
            {
                config.WebUI.Token = configLoader.PersistGeneratedApiToken(config.WebUI.Token);
                Log.Information("Generated and persisted API token (Token was empty)");
            }
            else Log.Warning("Generated an in-memory API token because the config schema is newer than this build");
        }

        Log.Information("Configuration loaded from {Path}", ConfigurationLoader.GetDefaultConfigPath());
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Failed to load configuration");
        return 1;
    }

    var insecureExposure = ConfigValidationHelper.WebUIListenerError(config.WebUI);
    if (insecureExposure != null)
    {
        Log.Fatal(insecureExposure);
        return 1;
    }
    if (config.WebUI.AuthDisabled && ConfigValidationHelper.IsNonLoopbackBindHost(config.WebUI.Host)
        && config.WebUI.AllowInsecureExposure is null)
    {
        Log.Warning(
            "WebUI.AllowInsecureExposure is unset (legacy config). All API and WebUI actions are available without credentials on {Host}. Set AllowInsecureExposure = true to acknowledge this, bind Host to 127.0.0.1 or ::1, or set AuthDisabled = false.",
            config.WebUI.Host);
    }

    if (config.Settings.ConsoleLevel != null)
    {
        levelSwitch.MinimumLevel = LiveConfigurationRuntime.ParseLevel(config.Settings.ConsoleLevel);
        Log.Information("Log level set to {Level} from config ConsoleLevel", levelSwitch.MinimumLevel);
    }

    if (!config.GetAllTorrentClients().Values.Any(q => q.Host != "CHANGE_ME" &&
            (q.AuthMode == "api-key" || (q.UserName != "CHANGE_ME" && q.Password != "CHANGE_ME"))))
    {
        Log.Warning("qBittorrent is not configured. Please configure via WebUI at http://localhost:{Port}", config.WebUI.Port);
        Log.Warning("Or edit the config file at: {Path}", ConfigurationLoader.GetDefaultConfigPath());
    }

    var managedInstances = config.ArrInstances.Where(x => x.Value.Managed && x.Value.URI != "CHANGE_ME").ToList();
    if (managedInstances.Count == 0)
        Log.Warning("No Arr instances configured. Configure via WebUI or edit config.toml");
    else
        Log.Information("Managing {Count} Arr instances: {Instances}",
            managedInstances.Count, string.Join(", ", managedInstances.Select(x => x.Key)));

    // Build ASP.NET Core WebApplication
    var builder = WebApplication.CreateBuilder(args);
    builder.Host.UseSerilog();
    TrustedProxyConfiguration.Configure(builder.Services);

    // Register LoggingLevelSwitch so endpoints can change log level at runtime
    builder.Services.AddSingleton(levelSwitch);
    builder.Services.AddSingleton(config);
    builder.Services.AddSingleton(configLoader);
    builder.Services.AddSingleton<DatabaseRestartCoordinator>();
    builder.Services.AddHostedService<DatabaseRestartWatchdogService>();
    builder.Services.AddSingleton<ITorrentClientFactory, QBittorrentTorrentClientFactory>();
    builder.Services.AddSingleton<QBittorrentConnectionManager>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<QBittorrentConnectionManager>());
    builder.Services.AddSingleton<ITorrentClientRegistry>(sp => sp.GetRequiredService<QBittorrentConnectionManager>());
    builder.Services.AddHostedService<TransferHistoryCollector>();
    builder.Services.AddHostedService<ArrActivityCollector>();
    builder.Services.AddSingleton<IPathMappingService, PathMappingService>();
    builder.Services.AddSingleton<IHardlinkInspector, HardlinkInspector>();
    builder.Services.AddSingleton<ITorrentInventoryService, TorrentInventoryService>();
    builder.Services.AddSingleton<ISafeDeletionService, SafeDeletionService>();
    builder.Services.AddSingleton<TorrentAutomationService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<TorrentAutomationService>());
    builder.Services.AddSingleton<MaintenanceCoordinator>();
    builder.Services.AddSingleton<IMaintenanceCoordinator>(sp => sp.GetRequiredService<MaintenanceCoordinator>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<MaintenanceCoordinator>());
    builder.Services.AddSingleton<ProcessStateManager>();
    builder.Services.AddSingleton<IConnectivityService, ConnectivityService>();
    // Arr workers run out-of-process so a worker crash cannot take down WebUI.
    builder.Services.AddSingleton<WorkerProcessSupervisor>();
    builder.Services.AddSingleton<IProcessOrchestrator>(sp => sp.GetRequiredService<WorkerProcessSupervisor>());
    builder.Services.AddSingleton<SearchYearCursor>();
    builder.Services.AddSingleton<StalledUploadTracker>();
    builder.Services.AddSingleton<DownloadStallTracker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<WorkerProcessSupervisor>());
    builder.Services.AddHostedService<ProcessOrchestratorService>();
    builder.Services.AddHostedService<LegacyTagMigrationService>();
    // Scoped services (one per request / scope)
    builder.Services.AddScoped<ArrSyncService>();
    builder.Services.AddScoped<IArrImportService, ArrImportService>();
    builder.Services.AddScoped<ISeedingService, SeedingService>();
    builder.Services.AddSingleton<StatisticsEvents>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<StatisticsEvents>());
    builder.Services.AddSingleton<TorrentStatisticsSnapshots>();
    builder.Services.AddSingleton<FreeSpaceObservations>();
    builder.Services.AddScoped<IFreeSpaceService, FreeSpaceService>();
    builder.Services.AddSingleton<IMediaValidationService, MediaValidationService>();
    builder.Services.AddScoped<ITorrentProcessor, TorrentProcessor>();
    builder.Services.AddScoped<IArrMediaService, ArrMediaService>();
    builder.Services.AddSingleton<SearchSubmissionTiming>();
    builder.Services.AddSingleton<SonarrSearchHolds.ReleaseRetries>();
    builder.Services.AddScoped<ISearchExecutor, SearchExecutor>();
    builder.Services.AddScoped<QualityProfileSwitcherService>();
    builder.Services.AddSingleton<ITorrentCacheService, TorrentCacheService>();
    builder.Services.AddSingleton<IImportPathTracker, ImportPathTracker>();
    builder.Services.AddScoped<IDatabaseHealthService, DatabaseHealthService>();
    builder.Services.AddScoped<QBitCategoryEnsureService>();
    builder.Services.AddSingleton<QBitCategoryWorkerManager>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<QBitCategoryWorkerManager>());
    builder.Services.AddHostedService<PeriodicWalCheckpointService>();
    builder.Services.AddSingleton<ConfigReloader>();
    builder.Services.AddSingleton<IConfigReloader>(sp => sp.GetRequiredService<ConfigReloader>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ConfigReloader>());
    builder.Services.AddHostedService<LiveConfigurationRuntime>();
    builder.Services.AddSingleton<BackgroundOperation<List<TagMigrationResult>>>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BackgroundOperation<List<TagMigrationResult>>>());
    builder.Services.AddSingleton<BackgroundOperation<ConfigurationRenameResult>>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BackgroundOperation<ConfigurationRenameResult>>());
    // §6.10 / §1.8: update check + auto-update
    builder.Services.AddSingleton<UpdateService>();
    builder.Services.AddHostedService<AutoUpdateBackgroundService>();
    builder.Services.AddHostedService<FfprobeAutoUpdateService>();

    builder.Services.AddSingleton<IPasswordHasher, BCryptPasswordHasher>();
    builder.Services.AddSingleton<OperationalIssueReporter>();
    builder.Services.AddSingleton<IOperationalIssueReporter>(sp => sp.GetRequiredService<OperationalIssueReporter>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperationalIssueReporter>());
    builder.Services.AddSingleton<SharedFileFilterService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<SharedFileFilterService>());
    builder.Services.AddSingleton<OperationalIssueMonitor>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperationalIssueMonitor>());
    builder.Services.AddHostedService<IssueAlertDispatcher>();
    builder.Services.AddHttpClient();
    builder.Services.AddHttpClient("ArrOpen").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddHttpClient("ArrOpenSkipTls").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    });
    builder.Services.AddScoped<CatalogRollupService>();
    builder.Services.AddScoped<ArrThumbnailService>();

    builder.Services.AddWebUIAuthentication(config, basePath);

    builder.Services.ConfigureHttpJsonOptions(options =>
        options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "Torrentarr API",
            Version = "v1",
            Description = "API for qBittorrent + Arr automation (qBitrr C# port)"
        });
        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            In = ParameterLocation.Header,
            Description = "API token (WebUI.Token). Use for /api/* endpoints. Use the Authorize button to set."
        });
        c.AddSecurityRequirement(document => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("Bearer", document)] = []
        });
    });

    builder.Services.AddCors();
    builder.Services.AddSingleton<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider, LiveCorsPolicyProvider>();

    // Database - paths already defined at top of file
    builder.Services.AddDbContext<TorrentarrDbContext>(options =>
    {
        options.UseSqlite($"Data Source={dbPath}");
        if (builder.Environment.IsDevelopment())
            options.EnableSensitiveDataLogging();
    });

    var liveWeb = new LiveWebConfiguration(builder.WebHost, config.WebUI);

    var app = builder.Build();
    app.MapGet("/web/config/status", (IConfigReloader reloader) => Results.Ok(reloader.GetStatus()));
    app.MapGet("/api/config/status", (IConfigReloader reloader) => Results.Ok(reloader.GetStatus()));
    if (ownership != null) app.Lifetime.ApplicationStopped.Register(ownership.Dispose);

    // Prefer physical files for development, with the embedded SPA as the standalone fallback.
    app.Environment.WebRootFileProvider = EmbeddedWebAssets.Create(
        app.Environment,
        typeof(Program).Assembly);

    app.Services.WatchWebUIAuthentication();
    liveWeb.Attach(app, config);
    app.UseForwardedHeaders();
    app.UseMiddleware<Torrentarr.Infrastructure.Logging.RequestDiagnosticsMiddleware>();
    app.UseRouting();
    app.UseConfigMutationGuard(ConfigurationLoader.GetDefaultConfigPath());

    // First-run hint: Host wwwroot is build output; API still works without the SPA bundle.
    var webRoot = app.Environment.WebRootFileProvider;
    if (webRoot != null)
    {
        var indexFile = webRoot.GetFileInfo("index.html");
        if (!indexFile.Exists)
        {
            Log.Warning(
                "Web UI bundle was not found in the physical or embedded web root. Run ./build.sh or build webui for the full SPA.");
        }
    }

    // --gen-config / -gc: write default config and exit (qBitrr parity). Run after Build() so WebApplicationFactory gets an IHost.
    if (cmdArgs.Count == 1 && (firstArg == "--gen-config" || firstArg == "-gc"))
    {
        var configPath = ConfigurationLoader.GetDefaultConfigPath();
        var loader = new ConfigurationLoader(configPath);
        loader.SaveDefaultConfig();
        Console.WriteLine($"Generated default configuration at: {configPath}");
        return 0;
    }
    // --repair-database: run WAL checkpoint + integrity check and exit (qBitrr parity).
    if (cmdArgs.Count == 1 && firstArg == "--repair-database")
    {
        if (!File.Exists(dbPath))
        {
            Console.Error.WriteLine($"Database not found: {dbPath}");
            return 1;
        }
        var connStr = $"Data Source={dbPath}";
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(connStr);
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        string result;
        using (var cmd2 = conn.CreateCommand())
        {
            cmd2.CommandText = "PRAGMA integrity_check;";
            result = (cmd2.ExecuteScalar() as string) ?? "unknown";
        }
        Console.WriteLine($"Integrity check: {result}");
        return result.Equals("ok", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        db.ConfigureWalMode();
        // Manual migrations for columns added after initial release (existing DBs skip EnsureCreated)
        ManualSqliteMigrations.Apply(db);
        LegacyClientIdentityGuard.EnsureSafe(db, config);
        ArrIdentityPersistence.EnsureSafe(db, config);
        if (ownership != null)
        {
            TorrentCommandProcessOwner.Start(basePath);
            await TorrentCommandProcessOwner.RecoverExitedAsync(db);
            await SearchPredispatchOwnership.RecoverStartupPredispatchAsync(db, ConfigurationLoader.GetDefaultConfigPath(), basePath);
        }
    }

    app.UseSwagger();
    app.UseSwaggerUI();

    app.UseCors("WebUI");

    // Security headers
    app.Use(async (context, next) =>
    {
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        await next(context);
    });

    // Static files — add cache-busting headers for the service worker
    // Relative build assets resolve identically for every SPA alias and URL base.
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value;
        if (HttpMethods.IsGet(context.Request.Method) && path is "/" or "/ui" or "/ui/" or "/index.html" or "/static/index.html")
        {
            var index = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
            if (index.Exists)
            {
                using var reader = new StreamReader(index.CreateReadStream());
                var html = await reader.ReadToEndAsync(context.RequestAborted);
                var prefix = System.Net.WebUtility.HtmlEncode(string.IsNullOrEmpty(context.Request.PathBase.Value) ? UrlBaseHelper.NormalizeUrlBase(config.WebUI.UrlBase) : context.Request.PathBase.Value);
                context.Response.ContentType = "text/html";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.WriteAsync(html.Replace("<head>", $"<head><base href=\"{prefix}/\">"), context.RequestAborted);
                return;
            }
        }
        await next(context);
    });

    app.UseDefaultFiles();
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.Equals("/sw.js", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["Expires"] = "0";
        }
        await next(context);
    });
    app.UseStaticFiles();

    app.UseAuthentication();
    app.UseArrCatalogDbSafe();

    app.UseWebUIAccessControl();

    app.UseConfigPublication(ConfigurationLoader.GetDefaultConfigPath());

    static bool MetaForceAllowed(HttpContext ctx, TorrentarrConfig cfg)
    {
        if (ctx.User?.Identity?.IsAuthenticated == true)
            return true;
        var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (authHeader?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true
            && !string.IsNullOrEmpty(cfg.WebUI.Token)
            && WebUIAuthHelpers.TokenEquals(authHeader["Bearer ".Length..], cfg.WebUI.Token))
            return true;
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return MetaForceRateLimiter.TryAcquire($"meta-force:{ip}");
    }

    app.MapOperationalIssueEndpoints("/web");
    app.MapTorrentTagMigrationEndpoints("/web");
    app.MapConfigurationRenameEndpoints("/web");
    app.MapOperationalIssueEndpoints("/api");
    app.MapTorrentTagMigrationEndpoints("/api");
    app.MapConfigurationRenameEndpoints("/api");
    app.MapArrRejectionRuleEndpoints("/web");
    app.MapArrRejectionRuleEndpoints("/api");
    app.MapIssueAlertTest("/web");
    app.MapIssueAlertTest("/api");
    app.MapStatisticsEndpoints();
    app.MapTransferHistory();
    app.MapArrActivity();
    app.MapSearchDecisions("/web");
    app.MapWorkerHistory("/web");
    app.MapSharedFileFilters("/web");
    app.MapFailedTorrentDestinations("/web");
    app.MapSearchDecisions("/api");
    app.MapWorkerHistory("/api");
    app.MapSharedFileFilters("/api");
    app.MapFailedTorrentDestinations("/api");
    app.MapArrCatalogEndpoints();
    app.MapLidarrCatalogEndpoints();
    app.MapRadarrMoviesEndpoints();

    // Home redirect: / → /ui
    app.MapGet("/", () => Results.Redirect(UrlBaseHelper.WithUrlBase(UrlBaseHelper.NormalizeUrlBase(config.WebUI.UrlBase), "/ui")));

    // Health check
    app.MapGet("/health", () => Results.Ok(new
    {
        status = "healthy",
        service = "torrentarr",
        timestamp = DateTime.UtcNow
    }));

    // qBitrr parity: curated OpenAPI + Swagger UI aliases
    app.MapGet("/api/openapi.json", (HttpContext ctx) => CuratedOpenApiDocument.ServeJson(ctx));
    app.MapGet("/web/openapi.json", (HttpContext ctx) => CuratedOpenApiDocument.ServeJson(ctx));
    app.MapGet("/api/docs", () => CuratedOpenApiDocument.RedirectToSwagger("/api/openapi.json"));
    app.MapGet("/web/docs", () => CuratedOpenApiDocument.RedirectToSwagger("/web/openapi.json"));

    foreach (var prefix in new[] { "/api", "/web" })
    {
        app.MapGet(prefix + "/torrent-clients", (QBittorrentConnectionManager manager, TorrentarrConfig cfg) =>
            Results.Ok(TorrentClientApiBuilder.Clients(cfg, manager).ToList()));
        app.MapTorrentMaintenanceEndpoints(prefix);
        app.MapPost(prefix + "/torrent-clients/{id}/reconnect", async (string id, TorrentarrConfig cfg,
            QBittorrentConnectionManager manager, WorkerProcessSupervisor workers, CancellationToken ct) =>
        {
            if (cfg.GetTorrentClient(id) is not { } client)
                return Results.NotFound(new { error = "Unknown torrent client." });
            if (client.Disabled || string.IsNullOrWhiteSpace(client.Host) || client.Host == "CHANGE_ME")
                return Results.Conflict(new { error = "Torrent client is disabled or has no configured endpoint." });
            var connected = await manager.ForceReconnectAsync(id, client, ct);
            // Notify workers even when the Host's attempt fails transiently: their independent
            // cached credential rejections would otherwise outlive the Host's recovery.
            var (notified, failed) = await workers.NotifyClientReconnectAsync(id, ct);
            if (connected)
            {
                return failed.Count == 0
                    ? Results.Ok(new { id, connected = true, workersNotified = notified })
                    : Results.Json(new
                    {
                        id,
                        connected = true,
                        workersNotified = notified,
                        error = $"Connected in Host, but could not notify workers: {string.Join(", ", failed)}."
                    }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            var error = manager.GetConnectionErrors().GetValueOrDefault(id, "Connection unavailable.");
            return Results.Json(new { id, connected = false, error, workersNotified = notified, workersNotNotified = failed },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        });

    }

    // ==================== /web/* endpoints ====================

    // Web Meta — fetches latest release from GitHub and compares with current version
    // §6.10: GET /web/meta — version info + update state + auth flags (MetaResponse-compatible)
    app.MapGet("/web/meta", async (HttpContext ctx, UpdateService updater, TorrentarrConfig cfg, IHostApplicationLifetime lifetime, int? force) =>
    {
        var forceRefresh = force.GetValueOrDefault() != 0;
        if (forceRefresh && !MetaForceAllowed(ctx, cfg))
            return Results.Json(new { error = "rate_limited", message = "Too many force refresh requests" }, statusCode: 429);
        if (forceRefresh) await updater.CheckForUpdateAsync(forceRefresh: true, ctx.RequestAborted);
        else updater.QueueUpdateCheck(lifetime.ApplicationStopping);
        return Results.Ok(updater.BuildMetaResponse(cfg.WebUI));
    });

    // Web Status — matches TypeScript StatusResponse (no extra webui field)
    var statusHandler = async (TorrentarrConfig cfg, QBittorrentConnectionManager manager, IProcessOrchestrator workers) =>
        Results.Ok(new
        {
            qbitInstances = TorrentClientApiBuilder.Status(cfg, manager),
            arrs = TorrentClientApiBuilder.ArrStatus(cfg, await workers.GetProcessStatusAsync()).ToList(),
            workerSupervisionSupported = true,
            ready = true
        });
    app.MapGet("/web/status", statusHandler);

    // Web Qbit Categories — full QbitCategory shape
    // Only returns categories that are configured to be monitored:
    //   • cfg.QBit.ManagedCategories  (qBit-managed)
    //   • each Arr instance's Category (Arr-managed)
    // The "instance" field is always the qBit instance name (never the Arr instance name)
    // so that ProcessesView can match categories to the correct qBit process card.
    var categoriesHandler = async (ITorrentClientRegistry registry, TorrentarrConfig cfg, TorrentStatisticsSnapshots snapshots, CancellationToken ct) =>
    {
        var categories = await TorrentClientApiBuilder.CategoriesAsync(cfg, registry, ct: ct, snapshots: snapshots);
        return Results.Ok(new { categories, ready = true, observations = snapshots.Describe(cfg, registry) });
    };
    app.MapGet("/web/qbit/categories", categoriesHandler);

    // Web Processes — host tasks and real worker heartbeats; clients use /web/status.
    var processesHandler = async (ProcessStateManager stateMgr, TorrentarrConfig cfg, WorkerProcessSupervisor workers, TorrentarrDbContext db) =>
    {
        var lastActions = await WorkerHistory.LastActionsAsync(db, cfg.ArrInstances);
        var processes = stateMgr.GetAll().Select(s => new
        {
            category = s.Category,
            name = s.Name,
            kind = s.Kind,
            pid = s.Pid,
            alive = s.Alive,
            rebuilding = s.Rebuilding,
            searchesTriggered = s.SearchesTriggered,
            itemsSearched = s.ItemsSearched,
            downloadingCount = s.DownloadingCount,
            seedingCount = s.SeedingCount,
            observedAt = s.ObservedAt,
            observationError = s.ObservationError,
            pausedLastPass = s.PausedLastPass,
            resumedLastPass = s.ResumedLastPass,
            handledLastPass = s.HandledLastPass,
            monitoredCategoryCount = s.MonitoredCategoryCount,
            searchSummary = s.SearchSummary,
            searchTimestamp = s.SearchTimestamp,
            queueCount = s.QueueCount,
            categoryCount = s.CategoryCount,
            metricType = s.MetricType,
            freeSpacePaused = s.MetricType == "free-space" ? s.CategoryCount : null,
            restartable = false,
            status = s.Status
        }).ToList<object>();

        foreach (var status in (await workers.GetProcessStatusAsync()).Values)
            processes.Add(new { category = cfg.ArrInstances.GetValueOrDefault(status.Name)?.Category ?? status.Name, name = status.Name, kind = status.Kind, pid = status.ProcessId, alive = status.IsAlive, rebuilding = false, searchesTriggered = status.SearchesTriggered, itemsSearched = status.ItemsSearched, downloadingCount = status.DownloadingCount, seedingCount = status.SeedingCount, observedAt = status.ObservedAt, observationError = status.ObservationError, pausedLastPass = status.PausedLastPass, resumedLastPass = status.ResumedLastPass, handledLastPass = status.HandledLastPass, searchSummary = status.SearchSummary, searchTimestamp = status.SearchTimestamp, queueCount = status.QueueCount, categoryCount = status.CategoryCount, metricType = status.MetricType, status = status.Status ?? (status.IsAlive ? "Running" : "Stopped"), restartKey = status.Name, restartable = true, torrent = WorkerHistory.RestoreLast(status.Torrent, status.IsAlive, status.Name, "torrent", lastActions, status.ConfigRevision >= cfg.Revision), search = WorkerHistory.RestoreLast(status.Search, status.IsAlive, status.Name, "search", lastActions, status.ConfigRevision >= cfg.Revision) });

        return Results.Ok(new { processes });
    };
    app.MapGet("/web/processes", processesHandler);

    // Web Restart Process — stops and restarts the named instance worker (kind is advisory; one loop per Arr)
    var restartProcessHandler = async (string category, string kind, TorrentarrConfig cfg, IProcessOrchestrator workerMgr) =>
    {
        var kindNorm = (kind ?? "").Trim().ToLowerInvariant();
        if (kindNorm != "search" && kindNorm != "torrent" && kindNorm != "category" && kindNorm != "arr" && kindNorm != "worker")
            return Results.BadRequest(new { error = "kind must be search, torrent, category, arr, or worker" });

        var instanceName = ArrCatalogIdentity.ResolveInstance(cfg.ArrInstances, category).Key;
        if (instanceName != null)
            await workerMgr.RestartProcessAsync(instanceName);
        return Results.Ok(new { status = "restarted", restarted = instanceName != null ? new[] { instanceName } : Array.Empty<string>() });
    };
    app.MapPost("/web/processes/{category}/{kind}/restart", restartProcessHandler);

    // Web Restart All Processes
    var restartAllHandler = async (TorrentarrConfig cfg, WorkerProcessSupervisor workerMgr) =>
    {
        await workerMgr.RestartAllWorkersAsync();
        return Results.Ok(new { status = "restarted", restarted = cfg.ArrInstances.Keys.ToArray() });
    };
    app.MapPost("/web/processes/restart_all", restartAllHandler);

    // Web Arr Rebuild — same shape as RestartResponse
    app.MapPost("/web/arr/rebuild", restartAllHandler);

    // Web Log Level — actually changes the Serilog level at runtime
    var logLevelHandler = (LoggerConfigurationRequest req, LoggingLevelSwitch ls, TorrentarrConfig cfg) =>
    {
        if (ArrSectionHelper.ValidateSectionNames(cfg.ArrInstances.Keys) is { } nameError)
            return Results.BadRequest(new { error = nameError });
        ls.MinimumLevel = LiveConfigurationRuntime.ParseLevel(req.Level);
        foreach (var instanceName in cfg.ArrInstances.Keys)
            File.WriteAllText(Path.Combine(logsPath, $"worker-{instanceName}.loglevel"), ls.MinimumLevel.ToString());
        return Results.Ok(new { success = true, level = ls.MinimumLevel.ToString() });
    };
    app.MapPost("/web/loglevel", logLevelHandler);

    // Web Logs List — returns name, size, and last-modified for each .log file
    app.MapGet("/web/logs", () =>
    {
        var files = new List<object>();
        if (Directory.Exists(logsPath))
        {
            foreach (var file in LogFileApi.ListFiles(logsPath))
            {
                var fi = new FileInfo(file);
                files.Add(new { name = fi.Name, size = fi.Length, modified = fi.LastWriteTimeUtc.ToString("o") });
            }
        }
        return Results.Ok(new { files });
    });

    // Web Log Tail — last 1000 lines, plain text so frontend res.text() gets unquoted content
    app.MapGet("/web/logs/{name}", async (string name, HttpRequest request) =>
    {
        if (request.Query["format"] == "json")
            return await LogFileApi.TailFromRequestAsync(logsPath, name, request, request.HttpContext.RequestAborted);

        if (!LogFileApi.IsValidLogFileName(name))
            return Results.BadRequest(new { error = "Invalid log file name" });
        var logFile = Path.Combine(logsPath, name);
        if (!File.Exists(logFile))
            return Results.NotFound(new { error = "Log file not found" });

        var content = await TailLogFileAsync(logFile, 1000);
        return Results.Text(content, "text/plain");
    });

    // Web Log Download
    var logDownloadHandler = async (string name, HttpContext context) =>
    {
        if (!LogFileApi.IsValidLogFileName(name))
            return Results.BadRequest(new { error = "Invalid log file name" });
        var logFile = Path.Combine(logsPath, name);
        try
        {
            var snapshot = await LogFileApi.CreateDownloadSnapshotAsync(logFile, context.RequestAborted);
            return Results.File(snapshot, "text/plain", name);
        }
        catch (FileNotFoundException) { return Results.NotFound(); }
        catch (DirectoryNotFoundException) { return Results.NotFound(); }
    };
    app.MapGet("/web/logs/{name}/download", logDownloadHandler);

    var logSearchHandler = (string name, HttpRequest request) =>
    {
        if (!LogFileApi.IsValidLogFileName(name))
            return Results.BadRequest(new { error = "Invalid log file name" });
        return LogFileApi.SearchFromRequest(logsPath, name, request);
    };
    app.MapGet("/web/logs/{name}/search", logSearchHandler);

    var logStreamHandler = async (string name, HttpContext ctx) =>
    {
        if (!LogFileApi.IsValidLogFileName(name))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsJsonAsync(new { error = "Invalid log file name" });
            return;
        }
        await LogFileApi.StreamAsync(ctx, logsPath, name, ctx.RequestAborted);
    };
    app.MapGet("/web/logs/{name}/stream", logStreamHandler);

    app.MapGet("/web/config/schema", () => Results.Ok(ConfigSchemaBuilder.Build()));

    app.MapQbitOverviewEndpoints();

    // Web Arr List
    var arrListHandler = async (TorrentarrConfig cfg, CatalogRollupService rollups) =>
    {
        var arr = cfg.ArrInstances.Select(kvp => new
        {
            category = kvp.Value.Category,
            name = kvp.Key,
            type = kvp.Value.Type,
            alive = kvp.Value.URI != "CHANGE_ME"
        }).ToList();

        var (radarr, sonarr, lidarr, readarr) = await rollups.GetAggregatedTypeCountsAsync(cfg);
        var counts = new
        {
            radarr = new { available = radarr.Available, monitored = radarr.Monitored, missing = radarr.Missing },
            sonarr = new { available = sonarr.Available, monitored = sonarr.Monitored, missing = sonarr.Missing },
            lidarr = new { available = lidarr.Available, monitored = lidarr.Monitored, missing = lidarr.Missing },
            readarr = new { available = readarr.Available, monitored = readarr.Monitored, missing = readarr.Missing }
        };

        return Results.Ok(new { arr, ready = true, counts });
    };
    app.MapGet("/web/arr", arrListHandler);

    // Web Arr Restart
    var arrRestartHandler = async (string section, TorrentarrConfig cfg, IProcessOrchestrator workerMgr) =>
    {
        var instanceName = ArrCatalogIdentity.ResolveInstance(cfg.ArrInstances, section).Key;
        if (instanceName != null)
            await workerMgr.RestartProcessAsync(instanceName);
        return Results.Ok(new { success = instanceName != null, message = instanceName != null ? $"Restarted {instanceName}" : $"No worker found for category '{section}'" });
    };
    app.MapPost("/web/arr/{section}/restart", arrRestartHandler);

    // Web Config Get — return a FLAT structure matching Python qBitrr's config format.
    // ConfigView.tsx expects all sections at the top level (e.g. "Radarr-1080", "qBit"),
    // NOT nested under "ArrInstances" / "QBit". Keys use PascalCase to match field paths.
    app.MapGet("/web/config", (TorrentarrConfig cfg) =>
    {
        using var snapshot = cfg.BeginOperation();
        var flat = new Dictionary<string, object?>();
        flat["Settings"] = cfg.Settings;
        flat["WebUI"] = cfg.WebUI;
        flat["TorrentClient"] = cfg.TorrentClients;
        flat["Trackers"] = cfg.Trackers;
        foreach (var (key, arr) in cfg.ArrInstances)
            flat[key] = arr;

        var jsonSettings = new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver(),
            NullValueHandling = Newtonsoft.Json.NullValueHandling.Include,
        };
        // Serialize then redact sensitive keys (API keys, passwords, tokens) before sending to frontend
        var jObj = Newtonsoft.Json.Linq.JObject.FromObject(flat, Newtonsoft.Json.JsonSerializer.Create(jsonSettings));
        var redacted = WebUIAuthHelpers.RedactConfigResponse(ConfigReferencePresentation.Canonicalize(cfg, jObj));

        // Config version mismatch warning (qBitrr parity): return { config, warning } so frontend can show toast
        var validation = ConfigurationLoader.ValidateConfigVersion(cfg);
        if (!validation.IsValid && validation.Message != null)
            return Results.Json(new { config = redacted, warning = new { type = "config_version_mismatch", message = validation.Message, currentVersion = validation.CurrentVersion } });

        return Results.Content(redacted.ToString(Newtonsoft.Json.Formatting.None), "application/json");
    });

    // Web Config Update — frontend sends { changes: { "Section.Key": value, ... } } (dotted keys).
    // ConfigView.tsx flatten()s the hierarchical config into dotted paths before sending only the
    // changed keys.  We apply those changes onto the current in-memory config and save.
    Delegate saveConfig = async (HttpRequest request, TorrentarrConfig cfg, ConfigurationLoader loader, TorrentarrDbContext db, IServiceProvider services, IServiceScopeFactory scopes, BackgroundOperation<ConfigurationRenameResult> jobs) =>
    {
        try
        {
            var payload = await request.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            if (!payload.TryGetProperty("changes", out var changesEl))
                return Results.BadRequest(new { error = "Missing 'changes' field" });

            var changesObj = Newtonsoft.Json.Linq.JObject.Parse(changesEl.GetRawText());
            if (UnifiedProtectionMigration.RemovedInputError(changesObj) is { } removedError)
                return Results.BadRequest(new { error = removedError });
            var renames = payload.TryGetProperty("renames", out var renamesEl)
                ? Newtonsoft.Json.Linq.JObject.Parse(renamesEl.GetRawText()) : null;
            if (ConfigurationLoader.LegacyStorageEnvironmentSaveError() is { } storageEnvError)
                return Results.BadRequest(new { error = storageEnvError });
            ConfigRenameHelper.PreserveSecrets(cfg, changesObj, renames);
            if (ConfigValidationHelper.NormalizeTorrentClientChanges(cfg, changesObj) is { } clientPathError)
                return Results.BadRequest(new { error = clientPathError });
            var (updatedConfig, applyError) = ApplyDottedConfigChanges(cfg, changesObj);
            if (applyError != null)
                return applyError;
            if (updatedConfig == null)
                return Results.BadRequest(new { error = "Invalid config payload" });

            TrackerRules.NormalizeNested(updatedConfig);
            ArrBlocklistRules.Normalize(updatedConfig);
            InstanceRenamePersistence.Validate(cfg, updatedConfig, renames);
            ConfigRenameHelper.PreserveRedactedSecrets(cfg, updatedConfig, renames);
            TrackerRules.RenameReferences(cfg, updatedConfig, renames);
            FailedTorrentRouting.RenameReferences(cfg, updatedConfig, renames);
            var (valid, validationError) = ConfigValidationHelper.ValidateAll(updatedConfig);
            if (!valid)
                return Results.BadRequest(new { error = validationError });

            if (payload.TryGetProperty("keepFreeSpaceProtectionOff", out var keepOff) &&
                StorageConfigMigration.KeepFreeSpaceProtectionOff(updatedConfig, keepOff.GetString() ?? "",
                    changesObj.Properties().Where(p => p.Value is Newtonsoft.Json.Linq.JArray).Select(p => p.Name)) is { } migrationError)
                return Results.BadRequest(new { error = migrationError });

            if (renames?.HasValues == true)
            {
                var passwordError = WebUIAuthHelpers.ValidatePasswordHashForConfigApiSave(cfg, updatedConfig);
                if (passwordError != null) return Results.Json(new { error = passwordError }, statusCode: 403);
                var validation = services.GetRequiredService<IConfigReloader>().Validate(updatedConfig);
                if (!validation.Ok) return Results.BadRequest(new { error = validation.Error });
                return ConfigurationRenameEndpoints.Queue(loader, cfg, updatedConfig, renames, scopes, jobs, request.PathBase + (request.Path.StartsWithSegments("/api") ? "/api" : "/web"));
            }
            return await SaveAndRespondConfigUpdate(cfg, updatedConfig, loader, db, services);
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    };
    app.MapPost("/web/config", saveConfig);
    app.MapPost("/api/config", saveConfig);

    // §6.10: POST /web/update — trigger binary download + in-place apply
    var updateHandler = async (UpdateService updater, IHostApplicationLifetime lifetime) =>
    {
        if (updater.ApplyState.InProgress)
            return Results.Ok(new { success = false, message = "Update already in progress" });

        // Ensure we have a fresh check before applying
        await updater.CheckForUpdateAsync();
        await updater.ApplyUpdateAsync(lifetime);
        if (!updater.ApplyState.InProgress && updater.ApplyState.LastResult == "error")
            return Results.Ok(new { success = false, message = updater.ApplyState.LastError });
        return Results.Ok(new { success = true, message = "Update started — application will restart when complete" });
    };
    app.MapPost("/web/update", updateHandler);

    // §6.10: GET /web/download-update — return download URL/name/size for the latest binary
    var updateDownloadHandler = async (UpdateService updater) =>
    {
        await updater.CheckForUpdateAsync();
        var meta = updater.BuildMetaResponse();
        // Reflect to extract binary fields from the anonymous type
        var t = meta.GetType();
        return Results.Ok(new
        {
            download_url = (string?)t.GetProperty("binary_download_url")?.GetValue(meta),
            download_name = (string?)t.GetProperty("binary_download_name")?.GetValue(meta),
            download_size = (long?)t.GetProperty("binary_download_size")?.GetValue(meta),
            worker_download_url = (string?)t.GetProperty("worker_download_url")?.GetValue(meta),
            worker_download_name = (string?)t.GetProperty("worker_download_name")?.GetValue(meta),
            error = (string?)t.GetProperty("binary_download_error")?.GetValue(meta)
        });
    };
    app.MapGet("/web/download-update", updateDownloadHandler);

    // Web Test Arr Connection (no auth — frontend uses this directly)
    app.MapPost("/web/arr/test-connection", (TestConnectionRequest req, TorrentarrConfig cfg) =>
        HandleTestConnection(req, cfg));

    // Web Torrents Distribution — count media items per qBit category per Arr instance
    var torrentDistributionHandler = async (TorrentarrConfig cfg, TorrentarrDbContext db) =>
    {
        var distribution = new Dictionary<string, Dictionary<string, int>>();
        foreach (var (name, instanceCfg) in cfg.ArrInstances)
        {
            if (string.IsNullOrEmpty(instanceCfg.Category)) continue;
            if (!distribution.ContainsKey(instanceCfg.Category))
                distribution[instanceCfg.Category] = new Dictionary<string, int>();
            var count = instanceCfg.Type.ToLowerInvariant() switch
            {
                "radarr" => await db.Movies.CountAsync(m => m.ArrInstance == name),
                "sonarr" => await db.Episodes.CountAsync(e => e.ArrInstance == name),
                "lidarr" => await db.Tracks.CountAsync(t => t.ArrInstance == name),
                "readarr" => await db.Books.CountAsync(b => b.ArrInstance == name),
                _ => 0
            };
            distribution[instanceCfg.Category][name] = count;
        }
        return Results.Ok(new { distribution });
    };
    app.MapGet("/web/torrents/distribution", torrentDistributionHandler);

    app.MapWebUIAuthentication();

    // Local login: username + password → session cookie
    app.MapPost("/web/login", async (HttpContext ctx, IPasswordHasher hasher) =>
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString();
        if (ip != null && !LoginRateLimiter.TryAcquire(ip))
            return Results.Json(new { error = "Too many login attempts. Try again later." }, statusCode: 429);

        var body = await ctx.Request.ReadFromJsonAsync<LoginRequest>();
        if (body == null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
            return Results.BadRequest(new { error = "Username and password required" });

        return await WebUIAuthentication.SignInLocalAsync(ctx, body.Username, body.Password, hasher);
    });

    // Set password (first-time or reset): hash and write to config. Allowed when PasswordHash is empty or via setup token.
    app.MapPost("/web/auth/set-password", async (HttpContext ctx, TorrentarrConfig cfg, ConfigurationLoader loader, IPasswordHasher hasher) =>
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString();
        if (ip != null && !SetPasswordRateLimiter.TryAcquire(ip))
            return Results.Json(new { error = "Too many set-password attempts. Try again later." }, statusCode: 429);

        var body = await ctx.Request.ReadFromJsonAsync<SetPasswordRequest>();
        if (body == null || string.IsNullOrWhiteSpace(body.Username) || string.IsNullOrWhiteSpace(body.Password))
            return Results.BadRequest(new { error = "Username and password required" });
        if (body.Password.Length < 8)
            return Results.BadRequest(new { error = "Password must be at least 8 characters" });

        if (!await WebUIAuthentication.IsPasswordChangeAuthorizedAsync(ctx, cfg, body.SetupToken))
        {
            var firstTime = string.IsNullOrEmpty(cfg.WebUI.PasswordHash);
            return Results.Json(new
            {
                error = firstTime
                    ? "Setup token required. Use TORRENTARR_SETUP_TOKEN or the WebUI.Token value from config.toml."
                    : "Set password not allowed"
            }, statusCode: 403);
        }

        return WebUIAuthentication.SaveLocalPassword(ctx, cfg, loader, body.Username, body.Password, hasher);
    });

    // Web Qbit Categories (api mirror — same logic as /web/qbit/categories, token-protected)
    app.MapGet("/api/qbit/categories", categoriesHandler);

    // ==================== /api/* endpoints (Bearer token protected via middleware) ====================

    app.MapGet("/api/meta", async (HttpContext ctx, UpdateService updater, TorrentarrConfig cfg, IHostApplicationLifetime lifetime, int? force) =>
    {
        var forceRefresh = force.GetValueOrDefault() != 0;
        if (forceRefresh && !MetaForceAllowed(ctx, cfg))
            return Results.Json(new { error = "rate_limited", message = "Too many force refresh requests" }, statusCode: 429);
        if (forceRefresh) await updater.CheckForUpdateAsync(forceRefresh: true, ctx.RequestAborted);
        else updater.QueueUpdateCheck(lifetime.ApplicationStopping);
        return Results.Ok(updater.BuildMetaResponse());
    });

    app.MapGet("/api/status", statusHandler);

    app.MapGet("/api/processes", processesHandler);

    app.MapPost("/api/processes/{category}/{kind}/restart", restartProcessHandler);

    app.MapPost("/api/processes/restart_all", restartAllHandler);

    app.MapPost("/api/arr/rebuild", restartAllHandler);

    app.MapPost("/api/loglevel", logLevelHandler);

    app.MapGet("/api/logs", () =>
    {
        var files = new List<string>();
        if (Directory.Exists(logsPath))
        {
            foreach (var file in LogFileApi.ListFiles(logsPath))
                files.Add(Path.GetFileName(file));
        }
        return Results.Ok(new { files });
    });

    app.MapGet("/api/logs/{name}", async (string name, HttpRequest request) =>
    {
        if (request.Query["format"] == "json")
            return await LogFileApi.TailFromRequestAsync(logsPath, name, request, request.HttpContext.RequestAborted);

        if (!LogFileApi.IsValidLogFileName(name))
            return Results.BadRequest(new { error = "Invalid log file name" });
        var logFile = Path.Combine(logsPath, name);
        if (!File.Exists(logFile))
            return Results.NotFound(new { error = "Log file not found" });
        var lines = await File.ReadAllLinesAsync(logFile);
        return Results.Text(string.Join("\n", lines.TakeLast(500)), "text/plain");
    });

    app.MapGet("/api/logs/{name}/download", logDownloadHandler);

    app.MapGet("/api/logs/{name}/search", logSearchHandler);

    app.MapGet("/api/logs/{name}/stream", logStreamHandler);

    app.MapGet("/api/config/schema", () => Results.Ok(ConfigSchemaBuilder.Build()));

    app.MapGet("/api/arr", arrListHandler);

    app.MapPost("/api/arr/{section}/restart", arrRestartHandler);

    app.MapGet("/api/config", (TorrentarrConfig cfg) =>
    {
        using var snapshot = cfg.BeginOperation();
        var token = Newtonsoft.Json.Linq.JObject.FromObject(cfg);
        return Results.Content(WebUIAuthHelpers.RedactConfigResponse(ConfigReferencePresentation.Canonicalize(cfg, token, flat: false)).ToString(Newtonsoft.Json.Formatting.None), "application/json");
    });

    app.MapPost("/api/update", updateHandler);

    app.MapGet("/api/download-update", updateDownloadHandler);

    app.MapPost("/api/arr/test-connection", (TestConnectionRequest req, TorrentarrConfig cfg) =>
        HandleTestConnection(req, cfg));

    app.MapGet("/api/torrents/distribution", torrentDistributionHandler);

    // SPA fallback
    app.MapFallbackToFile("index.html");

    Log.Information("Torrentarr WebUI starting on http://localhost:{Port}", config.WebUI.Port);
    Log.Information("Access the WebUI at: http://localhost:{Port}", config.WebUI.Port);

    if (pendingUpdate != null)
        app.Lifetime.ApplicationStarted.Register(() => _ = app.Services.GetRequiredService<UpdateService>()
            .ConfirmAfterStartupAsync(pendingUpdate, app.Services.GetRequiredService<WorkerProcessSupervisor>(), app.Lifetime.ApplicationStopping));
    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

return 0;

// ── Log file helpers ──────────────────────────────────────────────────────

/// <summary>
/// Reads the last <paramref name="maxLines"/> lines from a log file efficiently,
/// using FileShare.ReadWrite so Serilog's active write lock is never contested.
/// Uses a seek heuristic to avoid loading the entire file for large files.
/// </summary>
static async Task<string> TailLogFileAsync(string path, int maxLines)
{
    await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    if (fs.Length == 0) return string.Empty;

    // Heuristic: assume ~200 bytes per log line on average.
    // Seek to an estimated position from the end and read forward from there.
    const long bytesPerLineEstimate = 200;
    var seekPos = Math.Max(0, fs.Length - maxLines * bytesPerLineEstimate);
    fs.Seek(seekPos, SeekOrigin.Begin);

    using var reader = new StreamReader(fs, System.Text.Encoding.UTF8,
        detectEncodingFromByteOrderMarks: false, bufferSize: 65536, leaveOpen: true);

    // If we landed in the middle of a line, discard the partial first line.
    if (seekPos > 0) _ = await reader.ReadLineAsync();

    var lines = new List<string>(maxLines + 1);
    string? line;
    while ((line = await reader.ReadLineAsync()) != null)
        lines.Add(line);

    if (lines.Count >= maxLines)
        return string.Join("\n", lines.TakeLast(maxLines));

    // Heuristic undershot — not enough lines captured; fall back to full read.
    fs.Seek(0, SeekOrigin.Begin);
    reader.DiscardBufferedData();
    lines.Clear();
    while ((line = await reader.ReadLineAsync()) != null)
        lines.Add(line);

    return string.Join("\n", lines.TakeLast(maxLines));
}

/// <summary>
/// Shared handler for both /web/arr/test-connection and /api/arr/test-connection.
/// Supports instanceKey for redacted API key lookups and includes retry logic for quality profiles.
/// Always returns 200 so the frontend doesn't treat Arr errors as WebUI auth failures.
/// </summary>
static async Task<IResult> HandleTestConnection(TestConnectionRequest req, TorrentarrConfig cfg)
{
    try
    {
        var uri = req.Uri;
        var apiKey = req.ApiKey;
        var skipTlsVerify = req.SkipTlsVerify;
        if (ArrConnectionTestCredentials.Resolve(cfg, req.InstanceKey, req.ArrType,
                ref uri, ref apiKey, ref skipTlsVerify) is { } credentialError)
            return Results.Ok(new { success = false, message = credentialError });
        var skipTls = skipTlsVerify ?? false;

        if (string.IsNullOrEmpty(req.ArrType) || string.IsNullOrEmpty(uri) || string.IsNullOrEmpty(apiKey))
            return Results.Ok(new { success = false, message = "Missing required fields: arrType, uri, or apiKey" });

        // Validate URI scheme
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsedUri) ||
            (parsedUri.Scheme != "http" && parsedUri.Scheme != "https"))
            return Results.Ok(new { success = false, message = "URI must use http or https scheme" });

        // Create the appropriate Arr client and fetch system info + quality profiles
        SystemInfo? systemInfo;
        var profiles = new List<QualityProfile>();
        var arrType = req.ArrType.ToLowerInvariant();

        IDisposable client;
        Func<Task<SystemInfo>> getSystemInfo;
        Func<Task<List<QualityProfile>>> getProfiles;

        switch (arrType)
        {
            case "radarr":
                var radarr = new Torrentarr.Infrastructure.ApiClients.Arr.RadarrClient(uri, apiKey, skipTls);
                client = radarr;
                getSystemInfo = () => radarr.GetSystemInfoAsync();
                getProfiles = () => radarr.GetQualityProfilesAsync();
                break;
            case "sonarr":
                var sonarr = new Torrentarr.Infrastructure.ApiClients.Arr.SonarrClient(uri, apiKey, skipTls);
                client = sonarr;
                getSystemInfo = () => sonarr.GetSystemInfoAsync();
                getProfiles = () => sonarr.GetQualityProfilesAsync();
                break;
            case "lidarr":
                var lidarr = new Torrentarr.Infrastructure.ApiClients.Arr.LidarrClient(uri, apiKey, skipTls);
                client = lidarr;
                getSystemInfo = () => lidarr.GetSystemInfoAsync();
                getProfiles = () => lidarr.GetQualityProfilesAsync();
                break;
            case "readarr":
                var readarr = new Torrentarr.Infrastructure.ApiClients.Arr.ReadarrClient(uri, apiKey, skipTls);
                client = readarr;
                getSystemInfo = () => readarr.GetSystemInfoAsync();
                getProfiles = () => readarr.GetQualityProfilesAsync();
                break;
            default:
                return Results.BadRequest(new { error = $"Invalid arrType: {req.ArrType}" });
        }

        using var ownedClient = client;
        systemInfo = await getSystemInfo();
        if (string.IsNullOrWhiteSpace(systemInfo?.Version))
            return Results.Ok(new { success = false, message = "Connection test failed" });

        Log.Information("Arr connection test succeeded for {ArrType} at {Uri}: version {Version}",
            req.ArrType, uri, systemInfo.Version);

        // Fetch quality profiles with retry logic for transient errors
        const int maxRetries = 3;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            try
            {
                profiles = await getProfiles();
                break;
            }
            catch (Exception) when (attempt < maxRetries)
            {
                await Task.Delay(1000);
            }
        }

        return Results.Ok(new
        {
            success = true,
            message = $"Connected to {req.ArrType} {systemInfo.Version}",
            systemInfo = new { version = systemInfo.Version, branch = (string?)null },
            qualityProfiles = profiles.Select(p => new { id = p.Id, name = p.Name })
        });
    }
    catch (Exception ex)
    {
        // Return 200 with success: false so the frontend doesn't treat Arr errors as WebUI auth failure
        var errorMsg = ex.Message;
        string message;
        if (errorMsg.Contains("401") || errorMsg.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            message = "Unauthorized: Invalid API key";
        else if (errorMsg.Contains("404"))
            message = $"Not found: Check URI";
        else if (errorMsg.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
                 errorMsg.Contains("No connection could be made", StringComparison.OrdinalIgnoreCase))
            message = $"Connection refused: Cannot reach server";
        else
            message = "Connection test failed";

        return Results.Ok(new { success = false, message });
    }
}

static Newtonsoft.Json.JsonSerializerSettings CreateConfigMergeSerializerSettings() => new()
{
    ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver(),
    NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore,
    ObjectCreationHandling = Newtonsoft.Json.ObjectCreationHandling.Replace,
};

/// <summary>
/// Apply dotted-key config changes onto the current in-memory config snapshot.
/// Used by POST /web/config and POST /api/config when a <c>changes</c> object is supplied.
/// </summary>
static (TorrentarrConfig? updatedConfig, IResult? error) ApplyDottedConfigChanges(
    TorrentarrConfig cfg,
    Newtonsoft.Json.Linq.JObject changesObj)
{
    var version = ConfigurationLoader.ValidateConfigVersion(cfg);
    if (!version.IsValid)
        return (null, Results.Conflict(new { error = version.Message }));
    if (ConfigValidationHelper.ArrSectionChangesError(changesObj.Properties().Select(prop => prop.Name)) is { } nameError)
        return (null, Results.BadRequest(new { error = nameError }));

    var serializer = Newtonsoft.Json.JsonSerializer.Create(CreateConfigMergeSerializerSettings());

    var currentObj = new Newtonsoft.Json.Linq.JObject();
    currentObj["Settings"] = Newtonsoft.Json.Linq.JObject.FromObject(cfg.Settings, serializer);
    currentObj["WebUI"] = Newtonsoft.Json.Linq.JObject.FromObject(cfg.WebUI, serializer);
    currentObj["Trackers"] = Newtonsoft.Json.Linq.JArray.FromObject(cfg.Trackers, serializer);
    currentObj["TorrentClient"] = Newtonsoft.Json.Linq.JObject.FromObject(cfg.TorrentClients, serializer);
    foreach (var (key, arr) in cfg.ArrInstances)
        currentObj[key] = Newtonsoft.Json.Linq.JObject.FromObject(arr, serializer);

    // Mark all inherited credentials as redacted before merging explicit input.
    WebUIAuthHelpers.RedactConfigResponse(currentObj);
    foreach (var change in changesObj.Properties())
    {
        if (string.Equals(change.Name, "Settings.ConfigVersion", StringComparison.OrdinalIgnoreCase)
            || string.Equals(change.Name, "Settings", StringComparison.OrdinalIgnoreCase)
                && change.Value is Newtonsoft.Json.Linq.JObject settingsChange
                && settingsChange.Property("ConfigVersion", StringComparison.OrdinalIgnoreCase) != null)
            return (null, Results.Json(new { error = "Cannot modify protected configuration key: Settings.ConfigVersion" }, statusCode: 403));

        var passwordHashError = WebUIAuthHelpers.RejectPasswordHashConfigChange(
            change.Name,
            change.Value.Type == Newtonsoft.Json.Linq.JTokenType.String ? change.Value.ToString() : change.Value.ToString());
        if (passwordHashError != null)
            return (null, Results.Json(new { error = passwordHashError }, statusCode: 403));

        var parts = change.Name.Split('.');
        var rawSectionKey = parts[0];
        if (rawSectionKey.Equals("qBit", StringComparison.OrdinalIgnoreCase) || rawSectionKey.StartsWith("qBit-", StringComparison.OrdinalIgnoreCase))
            return (null, Results.BadRequest(new { error = "Use TorrentClient.<id> configuration paths; root qBit sections can only be migrated from TOML." }));
        var sectionKey = currentObj.Properties()
            .FirstOrDefault(p => p.Name.Equals(rawSectionKey, StringComparison.OrdinalIgnoreCase))?.Name
            ?? rawSectionKey;
        if (change.Value.Type == Newtonsoft.Json.Linq.JTokenType.Null)
        {
            if (parts.Length == 1)
                currentObj.Remove(sectionKey);
            else if (currentObj[sectionKey] is Newtonsoft.Json.Linq.JObject sect)
                DeleteNestedToken(sect, parts, 1);
        }
        else if (parts.Length == 1)
        {
            currentObj[sectionKey] = change.Value;
        }
        else
        {
            if (currentObj[sectionKey] is not Newtonsoft.Json.Linq.JObject sect)
            {
                sect = new Newtonsoft.Json.Linq.JObject();
                currentObj[sectionKey] = sect;
            }
            SetNestedToken(sect, parts, 1, change.Value);
        }
    }

    foreach (var emptyProp in currentObj.Properties().ToList())
    {
        if (emptyProp.Value is Newtonsoft.Json.Linq.JObject emptyObj && !emptyObj.Properties().Any())
            currentObj.Remove(emptyProp.Name);
    }

    var updatedConfig = new TorrentarrConfig { Trackers = TrackerRules.ReadJson(currentObj["Trackers"]) };
    if (currentObj["Settings"] is Newtonsoft.Json.Linq.JObject settingsObj)
        updatedConfig.Settings = settingsObj.ToObject<SettingsConfig>(serializer) ?? new SettingsConfig();
    updatedConfig.Settings.ConfigVersion = cfg.Settings.ConfigVersion;
    if (currentObj["WebUI"] is Newtonsoft.Json.Linq.JObject webuiObj)
        updatedConfig.WebUI = webuiObj.ToObject<WebUIConfig>(serializer) ?? new WebUIConfig();
    if (currentObj["TorrentClient"] is Newtonsoft.Json.Linq.JObject torrentClientObj)
        updatedConfig.TorrentClients = torrentClientObj.ToObject<Dictionary<string, TorrentClientInstanceConfig>>(serializer)
            ?? new Dictionary<string, TorrentClientInstanceConfig>();

    foreach (var prop in currentObj.Properties())
    {
        if (prop.Name.Equals("TorrentClient", StringComparison.OrdinalIgnoreCase)) continue;
        if (prop.Value is not Newtonsoft.Json.Linq.JObject sectionObj) continue;
        var arrType = ArrSectionHelper.ArrTypeFromSectionName(prop.Name);
        if (arrType != null)
        {
            var arrConfig = sectionObj.ToObject<ArrInstanceConfig>(serializer) ?? new ArrInstanceConfig();
            if (string.IsNullOrEmpty(arrConfig.Type))
                arrConfig.Type = arrType;
            updatedConfig.ArrInstances[prop.Name] = arrConfig;
        }
    }

    if (ConfigValidationHelper.NormalizeArrIdentities(updatedConfig) is { } identityError)
        return (null, Results.BadRequest(new { error = identityError }));
    return (updatedConfig, null);
}

static async Task<IResult> SaveAndRespondConfigUpdate(
    TorrentarrConfig cfg,
    TorrentarrConfig updatedConfig,
    ConfigurationLoader loader,
    TorrentarrDbContext? db = null, IServiceProvider? services = null)
{
    var passwordHashError = WebUIAuthHelpers.ValidatePasswordHashForConfigApiSave(cfg, updatedConfig);
    if (passwordHashError != null)
        return Results.Json(new { error = passwordHashError }, statusCode: 403);

    var (reloadType, affectedInstancesList) = DetermineReloadType(cfg, updatedConfig);
    var reloader = services?.GetService<IConfigReloader>();
    var validation = reloader?.Validate(updatedConfig) ?? ConfigValidationHelper.ValidateAll(updatedConfig);
    if (!validation.Ok) return Results.BadRequest(new { error = validation.Error });

    var applied = false;
    void Publish()
    {
        applied = reloader?.Apply(updatedConfig) ?? false;
        if (reloader == null) cfg.Apply(MaintenanceSimplificationMigration.Normalize(updatedConfig), cfg.Revision + 1);
    }
    if (db != null)
        await InstanceRenamePersistence.SaveAsync(cfg, updatedConfig, null, loader, db, suspend: () => Task.CompletedTask, publish: Publish);
    else { loader.SaveConfig(updatedConfig); Publish(); }
    services?.GetServices<IHostedService>().OfType<ProcessOrchestratorService>().FirstOrDefault()?.NotifyConfigurationChanged();
    var application = reloader?.GetStatus();
    var warning = applied ? null : application?.Error;
    reloadType = "live";

    return Results.Ok(new
    {
        status = "ok",
        configReloaded = application?.State == "applied",
        restartRequirements = Array.Empty<ConfigurationRestartRequirement>(),
        application,
        reloadType,
        affectedInstances = affectedInstancesList,
        warning
    });
}

/// <summary>
/// Recursively sets a value in a JObject following a dot-split path array starting at startIndex.
/// Creates intermediate JObjects as needed.
/// </summary>
static void SetNestedToken(Newtonsoft.Json.Linq.JObject obj, string[] parts, int startIndex, Newtonsoft.Json.Linq.JToken value)
{
    if (startIndex == parts.Length - 1)
    {
        obj[parts[startIndex]] = value;
        return;
    }
    if (obj[parts[startIndex]] is not Newtonsoft.Json.Linq.JObject next)
    {
        next = new Newtonsoft.Json.Linq.JObject();
        obj[parts[startIndex]] = next;
    }
    SetNestedToken(next, parts, startIndex + 1, value);
}

/// <summary>
/// Recursively deletes a key in a JObject following a dot-split path array starting at startIndex.
/// </summary>
static void DeleteNestedToken(Newtonsoft.Json.Linq.JObject obj, string[] parts, int startIndex)
{
    if (startIndex == parts.Length - 1)
    {
        obj.Remove(parts[startIndex]);
        return;
    }
    if (obj[parts[startIndex]] is Newtonsoft.Json.Linq.JObject next)
        DeleteNestedToken(next, parts, startIndex + 1);
}

/// <summary>
/// Determine the appropriate config reload type by comparing old vs new config.
/// Mirrors qBitrr's reload strategy: full > multi_arr/single_arr > webui > frontend > none.
/// </summary>
static (string reloadType, List<string> affectedInstances) DetermineReloadType(
    TorrentarrConfig oldCfg, TorrentarrConfig newCfg)
{
    var serialize = (object? o) => Newtonsoft.Json.JsonConvert.SerializeObject(o);

    // QBit instance changes → full reload (requires process restart)
    bool hasQBitChanges = serialize(oldCfg.TorrentClients) != serialize(newCfg.TorrentClients);

    // Settings changes → webui reload; the isolated workers need a restart to load them.
    bool hasSettingsChanges = serialize(oldCfg.Settings) != serialize(newCfg.Settings);

    // WebUI connection fields (host/port/token) → webui restart
    bool hasWebuiKeyChanges = oldCfg.WebUI.Host != newCfg.WebUI.Host
                           || oldCfg.WebUI.Port != newCfg.WebUI.Port
                           || oldCfg.WebUI.Token != newCfg.WebUI.Token;

    // Other WebUI fields (theme, density, grouping, liveArr) → frontend-only, no restart
    bool hasFrontendOnlyChanges = !hasWebuiKeyChanges
                               && serialize(oldCfg.WebUI) != serialize(newCfg.WebUI);

    // Per-Arr instance changes
    var oldArrKeys = oldCfg.ArrInstances.Keys.ToHashSet();
    var newArrKeys = newCfg.ArrInstances.Keys.ToHashSet();
    var affectedArr = new List<string>();
    foreach (var key in oldArrKeys.Union(newArrKeys))
    {
        var oldVal = oldCfg.ArrInstances.TryGetValue(key, out var ov) ? serialize(ov) : null;
        var newVal = newCfg.ArrInstances.TryGetValue(key, out var nv) ? serialize(nv) : null;
        if (oldVal != newVal) affectedArr.Add(key);
    }
    affectedArr.Sort();

    if (hasQBitChanges)
        return ("full", newCfg.ArrInstances.Keys.OrderBy(k => k).ToList());
    if (affectedArr.Count > 0)
        return (affectedArr.Count > 1 ? "multi_arr" : "single_arr", affectedArr);
    if (hasSettingsChanges || hasWebuiKeyChanges)
        return ("webui", []);
    if (hasFrontendOnlyChanges)
        return ("frontend", []);
    return ("none", []);
}

/// <summary>
/// Background service that orchestrates all processes.
/// </summary>
class ProcessOrchestratorService : BackgroundService
{
    private readonly ILogger<ProcessOrchestratorService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ProcessStateManager _stateManager;
    private readonly ISafeDeletionService _safeDeletion;
    private bool _qbitConfigured;
    private readonly IConfigReloader? _reloader;
    private readonly SemaphoreSlim _configurationChanged = new(0, 1);
    private long _automationRevision;
    private readonly Dictionary<string, (int? Failed, int? Recheck, bool FailedComplete, bool RecheckComplete)> _specialCategoryCounts = new(StringComparer.OrdinalIgnoreCase);
    private (string Failed, string Recheck, bool FailedConflict, bool RecheckConflict) _specialCategoryTargets = ("", "", false, false);
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    public ProcessOrchestratorService(
        ILogger<ProcessOrchestratorService> logger,
        TorrentarrConfig config,
        ITorrentClientRegistry qbitManager,
        IServiceScopeFactory scopeFactory,
        ProcessStateManager stateManager,
        ISafeDeletionService safeDeletion, IConfigReloader? reloader = null)
    {
        _reloader = reloader;
        if (_reloader != null) _reloader.ConfigReloaded += OnConfigurationChanged;
        _logger = logger;
        _config = config;
        _qbitManager = qbitManager;
        _scopeFactory = scopeFactory;
        _stateManager = stateManager;
        _safeDeletion = safeDeletion;
        _automationRevision = config.GetLatestComponentRevision(string.Empty);
        RefreshConfiguration();
    }

    private void OnConfigurationChanged(object? sender, ConfigReloadedEventArgs args)
    {
        if (!args.Success) return;
        var revision = _config.GetLatestComponentRevision(string.Empty);
        if (Interlocked.Exchange(ref _automationRevision, revision) != revision) NotifyConfigurationChanged();
    }

    public void NotifyConfigurationChanged()
    {
        // Coalesce saves while the current policy pass finishes.
        try { _configurationChanged.Release(); }
        catch (SemaphoreFullException) { }
    }

    private void RefreshConfiguration()
    {
        _qbitConfigured = _config.GetAllTorrentClients().Values.Any(q =>
            !q.Disabled && q.Host != "CHANGE_ME" &&
            (q.AuthMode == "api-key" || (q.UserName != "CHANGE_ME" && q.Password != "CHANGE_ME")));
        RefreshSpecialCategoryTargets();
    }

    private HashSet<string> ConfiguredSpecialClients() => _config.GetAllTorrentClients()
        .Where(pair => !pair.Value.Disabled && pair.Value.Host != "CHANGE_ME")
        .Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private void RefreshSpecialCategoryTargets()
    {
        var configured = ConfiguredSpecialClients();
        var retired = _specialCategoryCounts.Keys.Where(id => !configured.Contains(id)).ToArray();
        foreach (var id in retired) _specialCategoryCounts.Remove(id);
        var failedCategory = CategoryPathHelper.SpecialCategoryTarget(_config.Settings.FailedCategory);
        var recheckCategory = CategoryPathHelper.SpecialCategoryTarget(_config.Settings.RecheckCategory);
        var failedConflict = ConfigValidationHelper.IsConflictingSpecialCategory(_config, failedCategory);
        var recheckConflict = ConfigValidationHelper.IsConflictingSpecialCategory(_config, recheckCategory);
        var failedTargetChanged = _specialCategoryTargets.Failed != failedCategory || _specialCategoryTargets.FailedConflict != failedConflict;
        var recheckTargetChanged = _specialCategoryTargets.Recheck != recheckCategory || _specialCategoryTargets.RecheckConflict != recheckConflict;
        // A scope change is not a new successful inspection.
        if (retired.Length > 0 || configured.Any(id => !_specialCategoryCounts.ContainsKey(id)))
        {
            if (!failedTargetChanged) PublishSpecialCategory("Failed", failedCategory, failedConflict, configured, failed: true);
            if (!recheckTargetChanged) PublishSpecialCategory("Recheck", recheckCategory, recheckConflict, configured, failed: false);
        }
        if (!failedTargetChanged && !recheckTargetChanged) return;
        foreach (var id in _specialCategoryCounts.Keys.ToArray())
        {
            var old = _specialCategoryCounts[id];
            _specialCategoryCounts[id] = (failedTargetChanged ? null : old.Failed,
                recheckTargetChanged ? null : old.Recheck,
                !failedTargetChanged && old.FailedComplete, !recheckTargetChanged && old.RecheckComplete);
        }
        _specialCategoryTargets = (failedCategory, recheckCategory, failedConflict, recheckConflict);

        // Config changes take effect even if no torrent client is currently connected.
        void Invalidate(string name, string target, bool conflict)
        {
            _stateManager.Update(name, state =>
            {
                state.Category = target;
                state.CategoryCount = target.Length == 0 ? 0 : null;
                state.MonitoredCategoryCount = target.Length == 0 ? 0 : 1;
                state.HandledLastPass = null;
                state.ObservedAt = null;
                state.ObservationError = conflict ? SpecialCategoryConflictMessage : target.Length == 0 ? null : "Waiting for a fresh observation of the configured category.";
            });
        }
        if (failedTargetChanged) Invalidate("Failed", failedCategory, failedConflict);
        if (recheckTargetChanged) Invalidate("Recheck", recheckCategory, recheckConflict);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Process Orchestrator starting");

        try
        {
            if (!_qbitConfigured)
            {
                _logger.LogWarning("No qBittorrent instances configured - WebUI only mode");
            }
            else
            {
                var connected = await _qbitManager.EnsureAllConnectedAsync(_config.GetAllTorrentClients(), stoppingToken);
                if (connected == 0)
                    _logger.LogWarning("Failed to connect to any qBittorrent instance. WebUI is still available; will retry.");
            }

            var initialManaged = TorrentPolicyHelper.GetAllMonitoredPolicyCategories(_config);
            if (initialManaged.Count > 0)
                _logger.LogInformation("FreeSpace categories: {Categories}", string.Join(", ", initialManaged));

            _stateManager.Initialize("FreeSpaceManager", new ArrProcessState
            {
                Name = "FreeSpaceManager",
                Category = "FreeSpaceManager",
                Kind = "torrent",
                MetricType = "free-space",
                Alive = false,
                CategoryCount = null
            });

            // Special categories are initialized when torrent clients are configured.
            if (_qbitConfigured)
            {
                _stateManager.Initialize("Recheck", new ArrProcessState
                {
                    Name = "Recheck",
                    Category = _specialCategoryTargets.Recheck,
                    Kind = "category",
                    Alive = false,
                    CategoryCount = _specialCategoryTargets.Recheck.Length == 0 ? 0 : null,
                    ObservationError = _specialCategoryTargets.RecheckConflict ? SpecialCategoryConflictMessage : null,
                    MonitoredCategoryCount = _specialCategoryTargets.Recheck.Length == 0 ? 0 : 1
                });
                _stateManager.Initialize("Failed", new ArrProcessState
                {
                    Name = "Failed",
                    Category = _specialCategoryTargets.Failed,
                    Kind = "category",
                    Alive = false,
                    CategoryCount = _specialCategoryTargets.Failed.Length == 0 ? 0 : null,
                    ObservationError = _specialCategoryTargets.FailedConflict ? SpecialCategoryConflictMessage : null,
                    MonitoredCategoryCount = _specialCategoryTargets.Failed.Length == 0 ? 0 : 1
                });
            }

            var scans = new TorrentScanSchedule(Clock);
            var storageScans = new TorrentScanSchedule(Clock, StringComparer.Ordinal);
            var refresh = true;
            while (!stoppingToken.IsCancellationRequested)
            {
                var passRevision = _config.Revision;
                var connectionRevision = (_qbitManager as QBittorrentConnectionManager)?.ConnectionRevision;
                var intervals = new Dictionary<string, int>();
                var due = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var allocateStorage = false;
                try
                {
                    using var configuration = _config.BeginAutomationOperation();
                    passRevision = _config.Revision;
                    using var cycle = _config.BeginCycle(stoppingToken);
                    RefreshConfiguration();
                    intervals = TorrentScanSchedule.Intervals(_config);
                    var freeSpaceEnabled = TorrentPolicyHelper.EnableFreeSpace(_config);
                    if (!freeSpaceEnabled) _stateManager.Update("FreeSpaceManager", state => state.Alive = false);
                    if (_qbitConfigured)
                    {
                        await _qbitManager.EnsureAllConnectedAsync(_config.GetAllTorrentClients(), cycle.Token);
                        var latest = (_qbitManager as QBittorrentConnectionManager)?.ConnectionRevision;
                        if (refresh || latest != connectionRevision)
                        { scans.Reset(); storageScans.Reset(); refresh = true; }
                        connectionRevision = latest;
                        due = scans.TakeDue(intervals, _config.GetComponentRevision(string.Empty));
                        var managedCategories = TorrentPolicyHelper.GetAllMonitoredPolicyCategories(_config);
                        if (due.Count > 0) await ProcessSpecialCategoriesAsync(cycle.Token, due);
                        if (_qbitManager.IsConnected())
                        {
                            var sort = due.Count > 0 && TorrentPolicyHelper.EnableTrackerSort(_config);
                            if (managedCategories.Count > 0 && sort)
                                await ProcessTorrentPolicyAsync(managedCategories, due, cycle.Token);
                        }
                        allocateStorage = managedCategories.Count > 0 && freeSpaceEnabled;
                        if (allocateStorage ? refresh || storageScans.Delay <= TimeSpan.Zero : refresh || due.Count > 0)
                            await ProcessFreeSpaceManagerAsync(managedCategories, cycle.Token, storageScans);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (OperationCanceledException) when (passRevision != _config.LatestRevision)
                { refresh = true; continue; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in orchestrator loop");
                }
                scans.Complete(due, intervals);
                refresh = false;
                _reloader?.Acknowledge("torrent-policy", passRevision);
                var delay = scans.Delay;
                if (allocateStorage && storageScans.Delay < delay) delay = storageScans.Delay;
                if (delay <= TimeSpan.Zero) delay = TimeSpan.FromSeconds(5);
                var sleepUntil = Clock.GetUtcNow() + delay;
                while (sleepUntil > Clock.GetUtcNow())
                {
                    if ((_qbitManager as QBittorrentConnectionManager)?.ConnectionRevision != connectionRevision)
                    { refresh = true; break; }
                    delay = sleepUntil - Clock.GetUtcNow();
                    if (delay > TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);
                    if (delay <= TimeSpan.Zero) break;
                    if (await _configurationChanged.WaitAsync(delay, stoppingToken))
                    { refresh = true; break; }
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Orchestrator shutting down gracefully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in process orchestrator");
        }
    }

    private const string SpecialCategoryConflictMessage = "Configured category has conflicting processing roles; automatic actions are held.";

    private async Task ProcessSpecialCategoriesAsync(CancellationToken cancellationToken, IReadOnlySet<string> clientIds)
    {
        using var processing = ConfigMutationGuard.EnterProcessing();
        var configured = ConfiguredSpecialClients();
        RefreshSpecialCategoryTargets();
        var (failedCategory, recheckCategory, failedConflict, recheckConflict) = _specialCategoryTargets;
        var failedHandled = 0;
        var recheckHandled = 0;
        var due = clientIds.Where(configured.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A missing connection is not a successful observation; unscheduled clients keep their own last result.
        foreach (var id in due)
        {
            var previous = _specialCategoryCounts.GetValueOrDefault(id);
            _specialCategoryCounts[id] = (previous.Failed, previous.Recheck, false, false);
        }
        bool ConfigurationCurrent() => _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();
        foreach (var (instanceName, client) in _qbitManager.GetAllClients().Where(pair => due.Contains(pair.Key)))
        {
            bool SourceCurrent() => ReferenceEquals(_qbitManager.GetClient(instanceName), client);
            cancellationToken.ThrowIfCancellationRequested();
            if (!ConfigurationCurrent()) return;
            if (!SourceCurrent()) continue;
            try
            {
                using var recoveryScope = _scopeFactory.CreateScope();
                var recoveryDb = recoveryScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                var inventoryStartedAt = DateTimeOffset.MinValue;
                var allTorrents = await ReadObservedInventoryAsync(recoveryScope.ServiceProvider, instanceName, client, null,
                    () =>
                    {
                        inventoryStartedAt = DateTimeOffset.UtcNow;
                        return client.GetTorrentsAsync(cancellationToken: cancellationToken);
                    }, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (!ConfigurationCurrent()) return;
                if (!SourceCurrent()) continue;
                var failedTorrents = allTorrents.Where(t => !failedConflict && !t.IsAutomationExcluded() && CategoryPathHelper.MatchesSpecialCategory(t.Category, failedCategory)).ToList();
                var recheckTorrents = allTorrents.Where(t => !recheckConflict && !t.IsAutomationExcluded() && CategoryPathHelper.MatchesSpecialCategory(t.Category, recheckCategory)).ToList();
                _specialCategoryCounts[instanceName] = (failedConflict ? null : failedTorrents.Count, recheckConflict ? null : recheckTorrents.Count, false, false);
                var failedComplete = true;
                var recheckComplete = true;
                if (!recheckConflict)
                {
                    try { recheckComplete = MaintenanceRecovery.ObserveExplicitExits(recoveryDb, instanceName, allTorrents, recheckCategory, inventoryStartedAt, client); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        recheckComplete = false;
                        _logger.Log(ex is ConfigurationBusyException ? LogLevel.Debug : LogLevel.Error, ex,
                            "[{Instance}] Recheck receipt observation failed", instanceName);
                    }
                }
                foreach (var torrent in failedTorrents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ConfigurationCurrent()) return;
                    if (!SourceCurrent()) { failedComplete = false; break; }
                    try
                    {
                        // §2.13: Settings-level IgnoreTorrentsYoungerThan applies to failed/recheck
                        if (torrent.AddedOn > 0)
                        {
                            var addedAt = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).UtcDateTime;
                            if ((DateTime.UtcNow - addedAt).TotalSeconds < _config.Settings.IgnoreTorrentsYoungerThan)
                            {
                                _logger.LogTrace("[{Instance}] Skipping failed torrent too young: {Name} (age {Age:F0}s < {Threshold}s)",
                                    instanceName, torrent.Name,
                                    (DateTime.UtcNow - addedAt).TotalSeconds,
                                    _config.Settings.IgnoreTorrentsYoungerThan);
                                continue;
                            }
                        }
                        _logger.LogWarning("[{Instance}] Deleting failed torrent: {Name}", instanceName, torrent.Name);
                        torrent.ClientInstanceId = instanceName;
                        var deletion = await _safeDeletion.RemoveObservedTorrentAsync(torrent, TorrentRemovalIntent.SeedingLimit, cancellationToken);
                        if (deletion.Success) failedHandled++;
                        if (deletion.NativeDeletionFailed || deletion.ExecutionFailed || deletion.VerificationIncomplete || deletion.RemovalDecision?.InspectionError != null
                            || deletion.RemovalDecision?.Blockers.Any(b => b.Code is "database.timer-contention" or "removal.inspection-failed" or "config.pending") == true)
                            failedComplete = false;
                        if (!deletion.Success)
                            _logger.LogWarning("[{Instance}] Safe deletion skipped for {Name}: {Reason}", instanceName, torrent.Name, deletion.Error);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedComplete = false;
                        _logger.Log(ex is ConfigurationBusyException ? LogLevel.Debug : LogLevel.Error, ex,
                            "[{Instance}] Error processing failed torrent {Hash}", instanceName, torrent.Hash);
                    }
                }

                var counts = _specialCategoryCounts[instanceName];
                cancellationToken.ThrowIfCancellationRequested();
                if (!ConfigurationCurrent()) return;
                if (!SourceCurrent()) continue;
                _specialCategoryCounts[instanceName] = (counts.Failed, counts.Recheck, failedComplete, false);
                if (!recheckComplete) continue;
                foreach (var torrent in recheckTorrents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ConfigurationCurrent()) return;
                    if (!SourceCurrent()) { recheckComplete = false; break; }
                    try
                    {
                        // §2.13: Settings-level IgnoreTorrentsYoungerThan applies to failed/recheck
                        if (torrent.AddedOn > 0)
                        {
                            var addedAt = DateTimeOffset.FromUnixTimeSeconds(torrent.AddedOn).UtcDateTime;
                            if ((DateTime.UtcNow - addedAt).TotalSeconds < _config.Settings.IgnoreTorrentsYoungerThan)
                            {
                                _logger.LogTrace("[{Instance}] Skipping recheck torrent too young: {Name} (age {Age:F0}s < {Threshold}s)",
                                    instanceName, torrent.Name,
                                    (DateTime.UtcNow - addedAt).TotalSeconds,
                                    _config.Settings.IgnoreTorrentsYoungerThan);
                                continue;
                            }
                        }
                        torrent.ClientInstanceId = instanceName;
                        using var recheckScope = _scopeFactory.CreateScope();
                        var recheckDb = recheckScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                        var recheck = await MaintenanceRecovery.RequestWithResultAsync(recheckDb, _config, _qbitManager,
                            client, torrent, "ExplicitRecheck", new ErrorRecoveryConfig(), cancellationToken);
                        if (recheck.Success)
                        {
                            recheckHandled++;
                            _logger.LogInformation("[{Instance}] Requested recheck for torrent: {Name}", instanceName, torrent.Name);
                        }
                        else if (!recheck.Deferred || recheck.ExecutionFailed)
                        {
                            recheckComplete = false;
                            _logger.LogWarning("[{Instance}] Recheck was not confirmed for {Name}: {Reason}", instanceName, torrent.Name, recheck.Error);
                        }
                        else if (recheck.VerificationIncomplete || MaintenanceRecovery.Read(recheckDb, torrent, "ExplicitRecheck") is
                        { Stage: "rejected" or "unconfirmed" } or { Stage: "requested", DispatchConfirmed: not true })
                        {
                            // A retry hold is not recovery of a previously refused or unconfirmed native request.
                            recheckComplete = false;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        recheckComplete = false;
                        _logger.Log(ex is ConfigurationBusyException ? LogLevel.Debug : LogLevel.Error, ex,
                            "[{Instance}] Error processing recheck torrent {Hash}", instanceName, torrent.Hash);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (!ConfigurationCurrent()) return;
                var currentSource = SourceCurrent();
                _specialCategoryCounts[instanceName] = (counts.Failed, counts.Recheck,
                    currentSource && failedComplete, currentSource && recheckComplete);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Log(ex is ConfigurationBusyException ? LogLevel.Debug : LogLevel.Error, ex,
                    "[{Instance}] Error processing special categories", instanceName);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!ConfigurationCurrent()) return;
        PublishSpecialCategory("Failed", failedCategory, failedConflict, configured, failed: true, due.Count > 0 ? failedHandled : null);
        PublishSpecialCategory("Recheck", recheckCategory, recheckConflict, configured, failed: false, due.Count > 0 ? recheckHandled : null);
    }

    private void PublishSpecialCategory(string name, string category, bool conflict, IReadOnlySet<string> configured,
        bool failed, int? handled = null)
    {
        var complete = category.Length == 0 || configured.All(id => _specialCategoryCounts.TryGetValue(id, out var counts)
            && (failed ? counts.FailedComplete : counts.RecheckComplete));
        var observedCounts = _specialCategoryCounts.Values.Select(counts => failed ? counts.Failed : counts.Recheck).ToArray();
        _stateManager.Update(name, s =>
        {
            s.Category = category;
            s.CategoryCount = category.Length == 0 || configured.Count == 0 ? 0
                : observedCounts.Any(count => count.HasValue) ? observedCounts.Sum(count => count.GetValueOrDefault()) : null;
            s.MonitoredCategoryCount = category.Length == 0 ? 0 : 1;
            s.Alive = true;
            s.ObservationError = conflict ? SpecialCategoryConflictMessage : complete ? null : "Some client work could not be completed; retaining the last completed pass.";
            if (complete && !conflict && handled.HasValue) { s.HandledLastPass = handled; s.ObservedAt = DateTimeOffset.UtcNow; }
        });
    }

    private async Task ProcessTorrentPolicyAsync(HashSet<string> managedCategories, IReadOnlySet<string> clientIds, CancellationToken cancellationToken)
    {
        using var processing = ConfigMutationGuard.EnterProcessing();
        using var scope = _scopeFactory.CreateScope();
        var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
        var sync = await PreSortTrackerTagSyncAsync(seeding, managedCategories, clientIds, cancellationToken);
        var ready = clientIds.Where(id => !sync.DeferredClients.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ready.Count > 0) await SortManagedTorrentsByTrackerPriorityAsync(managedCategories, ready, cancellationToken);
        if (sync.Failures.Count > 0)
            _logger.LogError(new AggregateException("Some tracker synchronization work failed.", sync.Failures),
                "Tracker synchronization incomplete; affected clients were not reordered");
    }

    /// <summary>
    /// qBitrr <c>TorrentPolicyManager._sync_tracker_tags_before_sort</c>.
    /// </summary>
    private async Task<(HashSet<string> DeferredClients, List<Exception> Failures)> PreSortTrackerTagSyncAsync(
        ISeedingService seeding,
        HashSet<string> managedCategories,
        IReadOnlySet<string> clientIds, CancellationToken cancellationToken)
    {
        var deferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new List<Exception>();
        foreach (var (instanceName, client) in _qbitManager.GetAllClients().Where(pair => clientIds.Contains(pair.Key)))
        {
            if (_config.GetTorrentClient(instanceName) is not { Disabled: false }) continue;
            List<TorrentInfo>? fullInventory = null;
            foreach (var category in managedCategories)
            {
                if (CategoryOwnershipHelper.ResolveOwningCategory(_config, category, instanceName) != category) continue;
                List<TorrentInfo> torrents;
                try
                {
                    using var inventoryScope = _scopeFactory.CreateScope();
                    if (CategoryOwnershipHelper.PrefixMatchAllowedForOwner(_config, category, instanceName))
                        torrents = fullInventory ??= await ReadObservedInventoryAsync(inventoryScope.ServiceProvider, instanceName, client, null,
                            () => client.GetTorrentsAsync(cancellationToken: cancellationToken), cancellationToken);
                    else
                        torrents = await ReadObservedInventoryAsync(inventoryScope.ServiceProvider, instanceName, client, category,
                            () => client.GetTorrentsAsync(category, cancellationToken: cancellationToken), cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "[{Instance}] Pre-sort sync: skip category {Category}", instanceName, category);
                    continue;
                }

                async Task ScanTrackersAsync()
                {
                    foreach (var t in torrents)
                    {
                        if (t.IsAutomationExcluded()
                            || CategoryOwnershipHelper.ResolveOwningCategory(_config, t.Category, instanceName) != category) continue;
                        t.QBitInstanceName = instanceName;
                        TorrentInfo? current;
                        try
                        {
                            current = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, t, cancellationToken);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogDebug(ex, "[{Instance}] Pre-sort sync: target verification incomplete", instanceName);
                            continue;
                        }
                        if (current == null || CategoryOwnershipHelper.ResolveOwningCategory(_config, current.Category, instanceName) != category) continue;
                        try { await seeding.ApplyTrackerActionsForTorrentAsync(current, cancellationToken); }
                        catch (ConfigurationBusyException)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) throw;
                            deferred.Add(instanceName);
                            if (!ReferenceEquals(_qbitManager.GetClient(instanceName), client)) break;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            deferred.Add(instanceName);
                            failures.Add(ex);
                            _logger.LogWarning(ex, "[{Instance}] Pre-sort tracker synchronization failed for {Hash}", instanceName, t.Hash);
                        }
                    }
                }
                if (seeding is SeedingService trackedSeeding)
                    deferred.UnionWith(await trackedSeeding.CollectTrackerObservationsAsync(
                        CategoryOwnershipHelper.FindArrSectionForCategory(_config, category) ?? "", instanceName,
                        ScanTrackersAsync, cancellationToken));
                else
                    await ScanTrackersAsync();
            }
        }
        return (deferred, failures);
    }

    private async Task ProcessFreeSpaceManagerAsync(HashSet<string> managedCategories, CancellationToken cancellationToken, TorrentScanSchedule schedule)
    {
        using var processing = ConfigMutationGuard.EnterProcessing();
        using var scope = _scopeFactory.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<IFreeSpaceService>();
        var result = await manager.ProcessScheduledAsync(managedCategories, schedule, cancellationToken);
        _stateManager.Update("FreeSpaceManager", state =>
        {
            state.CategoryCount = result.MarkedCount;
            state.PausedLastPass = result.Paused;
            state.ResumedLastPass = result.Resumed;
            state.ObservedAt = DateTimeOffset.UtcNow;
            state.MetricType = "free-space";
            state.Alive = result.Available;
        });
    }

    private Task<List<TorrentInfo>> ReadObservedInventoryAsync(IServiceProvider services, string clientId, ITorrentClient client,
        string? category, Func<Task<List<TorrentInfo>>> read, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return AutomationInventoryObservation.ReadAsync(services.GetRequiredService<TorrentarrDbContext>(), _config, clientId, category, read,
            TimeProvider.System, ct, _logger, services.GetService<IOperationalIssueReporter>(), source: client);
    }

    internal static async Task<List<TorrentTracker>?> ReadTrackersForSortAsync(
        ITorrentClient client, string hash, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetTorrentTrackersAsync(hash, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // A proxy can also return 404. Only skip after a successful lookup confirms removal.
            var torrent = await client.GetTorrentAsync(hash, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (torrent == null) return null;
            throw;
        }
    }

    private bool IsManagedTrackerPolicyTarget(TorrentInfo torrent, string instanceName, HashSet<string> managedCategories)
        => !torrent.IsAutomationExcluded() && _config.GetTorrentClient(instanceName) is { Disabled: false }
            && CategoryOwnershipHelper.ResolveOwningCategory(_config, torrent.Category, instanceName) is { } owner
            && managedCategories.Contains(owner, StringComparer.Ordinal);

    private static int? SelectedTrackerSortPriority(TorrentInfo torrent, IEnumerable<TrackerConfig> rules, List<TorrentTracker> announces)
    {
        var tags = torrent.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return rules.Where(rule => rule.SortTorrents && (SeedingService.MatchesTracker(rule, announces)
            || rule.AddTags.Any(tag => tags.Contains(tag.Trim())))).Select(rule => (int?)rule.Priority).Max();
    }

    /// <summary>
    /// qBitrr <c>Arr._sort_torrents_by_tracker_priority</c> when <c>categories</c> is set (TorrentPolicyManager).
    /// </summary>
    private async Task SortManagedTorrentsByTrackerPriorityAsync(
        HashSet<string> managedCategories,
        IReadOnlySet<string> clientIds, CancellationToken cancellationToken)
    {
        foreach (var (instanceName, client) in _qbitManager.GetAllClients().Where(pair => clientIds.Contains(pair.Key)))
        {
            try
            {
                using var inventoryScope = _scopeFactory.CreateScope();
                var torrentList = await ReadObservedInventoryAsync(inventoryScope.ServiceProvider, instanceName, client, null,
                    async () =>
                    {
                        try { return await client.GetTorrentsAsync(category: null, "priority", cancellationToken); }
                        catch (Exception ex) when (ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogDebug(ex, "[{Instance}] SortTorrents: falling back to added_on sort", instanceName);
                            cancellationToken.ThrowIfCancellationRequested();
                            return await client.GetTorrentsAsync(category: null, "added_on", cancellationToken);
                        }
                    }, cancellationToken);

                torrentList = torrentList
                    .Where(t => IsManagedTrackerPolicyTarget(t, instanceName, managedCategories))
                    .ToList();
                foreach (var t in torrentList)
                    t.QBitInstanceName = instanceName;

                var sortPriorities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var torrent in torrentList)
                {
                    var rules = TrackerRules.ForTorrent(_config, torrent).Where(rule => rule.SortTorrents).ToList();
                    if (rules.Count == 0) continue;
                    var announces = await ReadTrackersForSortAsync(client, torrent.Hash, cancellationToken);
                    if (announces == null) continue;
                    if (SelectedTrackerSortPriority(torrent, rules, announces) is { } priority)
                        sortPriorities[torrent.Hash] = priority;
                }
                torrentList = torrentList.Where(torrent => sortPriorities.ContainsKey(torrent.Hash)).ToList();
                if (torrentList.Count <= 1) continue;

                var sortedTorrents = torrentList
                    .OrderBy(t => -sortPriorities.GetValueOrDefault(t.Hash, -100))
                    .ThenBy(t => -t.AddedOn)
                    .ThenBy(t => t.Name ?? "", StringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.Hash ?? "", StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var queueMembership = torrentList.ToDictionary(
                    t => t.Hash,
                    t => TorrentPolicyHelper.IsQueueSeedingForSort(t.State),
                    StringComparer.OrdinalIgnoreCase);

                var currentByPosition = torrentList
                    .Select(t => (t, key: TorrentPolicyHelper.TorrentQueuePositionSortKey(t)))
                    .OrderBy(x => x.key.InactiveQueueGroup)
                    .ThenBy(x => x.key.Nq)
                    .Select(x => x.t)
                    .ToList();

                var currentDownloadingOrder = currentByPosition
                    .Where(t => !queueMembership.GetValueOrDefault(t.Hash))
                    .Select(t => t.Hash)
                    .ToList();
                var currentSeedingOrder = currentByPosition
                    .Where(t => queueMembership.GetValueOrDefault(t.Hash))
                    .Select(t => t.Hash)
                    .ToList();

                var desiredDownloadingOrder = sortedTorrents
                    .Where(t => !queueMembership.GetValueOrDefault(t.Hash))
                    .Select(t => t.Hash)
                    .ToList();
                var desiredSeedingOrder = sortedTorrents
                    .Where(t => queueMembership.GetValueOrDefault(t.Hash))
                    .Select(t => t.Hash)
                    .ToList();

                if (currentDownloadingOrder.SequenceEqual(desiredDownloadingOrder)
                    && currentSeedingOrder.SequenceEqual(desiredSeedingOrder))
                    continue;

                foreach (var queueIsSeeding in new[] { true, false })
                {
                    var queueTorrents = sortedTorrents.Where(t => queueMembership.GetValueOrDefault(t.Hash) == queueIsSeeding).ToList();
                    foreach (var torrent in queueTorrents.AsEnumerable().Reverse())
                    {
                        using var verification = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        verification.CancelAfter(TimeSpan.FromSeconds(5));
                        TorrentInfo? current;
                        List<TorrentTracker>? announces;
                        try
                        {
                            announces = await ReadTrackersForSortAsync(client, torrent.Hash, verification.Token);
                            if (announces == null) continue;
                            current = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, client, torrent, verification.Token);
                            verification.Token.ThrowIfCancellationRequested();
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogDebug(ex, "[{Instance}] SortTorrents: target verification incomplete", instanceName);
                            continue;
                        }
                        if (current == null || !IsManagedTrackerPolicyTarget(current, instanceName, managedCategories)
                            || TorrentPolicyHelper.IsQueueSeedingForSort(current.State) != queueIsSeeding
                            || SelectedTrackerSortPriority(current, TrackerRules.ForTorrent(_config, current), announces) != sortPriorities[torrent.Hash]) continue;
                        await client.SetTopPriorityAsync(current.Hash, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[{Instance}] SortTorrents policy step failed", instanceName);
            }
        }
    }

}

// Request models for API endpoints
public record TestConnectionRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("arrType")] string ArrType,
    [property: System.Text.Json.Serialization.JsonPropertyName("uri")] string? Uri,
    [property: System.Text.Json.Serialization.JsonPropertyName("apiKey")] string? ApiKey,
    [property: System.Text.Json.Serialization.JsonPropertyName("instanceKey")] string? InstanceKey = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("skipTlsVerify")] bool? SkipTlsVerify = null);
public record LoggerConfigurationRequest(string Level);
public record LoginRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("username")] string? Username,
    [property: System.Text.Json.Serialization.JsonPropertyName("password")] string? Password);
public record SetPasswordRequest(
    [property: System.Text.Json.Serialization.JsonPropertyName("username")] string? Username,
    [property: System.Text.Json.Serialization.JsonPropertyName("password")] string? Password,
    [property: System.Text.Json.Serialization.JsonPropertyName("setupToken")] string? SetupToken = null);

// Make Program accessible to test projects (WebApplicationFactory<Program>)
public partial class Program { }
