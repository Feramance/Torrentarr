using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public sealed class LiveConfigurationRuntime(TorrentarrConfig config, IConfigReloader reloader,
    ITorrentClientRegistry clients, IServiceProvider services, LoggingLevelSwitch levelSwitch,
    ILogger<LiveConfigurationRuntime> logger) : BackgroundService
{
    private sealed class RuntimeActivationException(string message) : IOException(message) { }

    public static LogEventLevel ParseLevel(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "TRACE" or "VERBOSE" => LogEventLevel.Verbose,
        "DEBUG" => LogEventLevel.Debug,
        "WARN" or "WARNING" => LogEventLevel.Warning,
        "ERROR" => LogEventLevel.Error,
        "CRITICAL" or "FATAL" => LogEventLevel.Fatal,
        _ => LogEventLevel.Information
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long applied = -1;
        // The standalone UI observes a database; it must not retire another Host's
        // current allocator or worker-session evidence in a shared data directory.
        var ownsWorkerState = services.GetService<IProcessOrchestrator>() != null;
        var cachePrunePending = ownsWorkerState;
        string[] retainedWorkerCacheKeys = [];
        long retainedWorkerCacheRevision = -1;
        long loggingApplied = -1;
        HashSet<string>? managedCategories = null;
        void UpdateLogging(object? sender, ConfigReloadedEventArgs args)
        {
            if (!args.Success) return;
            levelSwitch.MinimumLevel = ParseLevel(config.GetLatestConsoleLevel());
            Interlocked.Exchange(ref loggingApplied, args.Revision);
        }
        reloader.ConfigReloaded += UpdateLogging;
        (long Revision, string ErrorType, string Message)? lastFailure = null;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var revision = reloader.Revision;
                if (revision != applied)
                {
                    var changed = config.GetConfigurationChangedToken();
                    try
                    {
                        using var operation = config.BeginOperation();
                        using var cycle = config.BeginCycle(stoppingToken);
                        changed = cycle.ConfigurationChanged;
                        if (Interlocked.Read(ref loggingApplied) != revision)
                        {
                            levelSwitch.MinimumLevel = ParseLevel(config.Settings.ConsoleLevel);
                            Interlocked.Exchange(ref loggingApplied, revision);
                        }
                        services.GetService<TorrentStatisticsSnapshots>()?.Reconcile(config);
                        if (ownsWorkerState && services.GetService<FreeSpaceObservations>() is { } storageObservations)
                        {
                            using var scope = services.CreateScope();
                            if (scope.ServiceProvider.GetService<Torrentarr.Infrastructure.Database.TorrentarrDbContext>() is { } storageDb)
                                await storageObservations.ReconcileAsync(storageDb, config, cycle.Token);
                        }
                        var desired = config.GetAllTorrentClients();
                        var expected = desired.Values.Count(client => !client.Disabled && client.Host != "CHANGE_ME");
                        // Retire old owners before starting either kind of replacement.
                        var categories = services.GetService<QBitCategoryWorkerManager>();
                        if (categories != null) await categories.RetireObsoleteCategoriesAsync();
                        var arrHandoffsReady = services.GetService<WorkerProcessSupervisor>() is not { } workers
                            || await workers.ReconcileConfigurationAsync(cycle.Token);
                        var desiredCategories = CategoryOwnershipHelper.GetQBitOnlyManagedCategories(config).ToHashSet(StringComparer.Ordinal);
                        var categoryHandoffPending = false;
                        if (categories != null && (managedCategories == null || !managedCategories.SetEquals(desiredCategories)
                            || categories.HasPendingCategoryHandoffs()))
                        {
                            await categories.SyncWorkersWithConfigAsync();
                            categoryHandoffPending = categories.HasPendingCategoryHandoffs();
                            if (!categoryHandoffPending) managedCategories = desiredCategories;
                        }
                        var connected = clients is QBittorrentConnectionManager manager
                            ? await manager.ReconcileConfigurationAsync(desired, cycle.Token)
                            : await clients.ReconcileAsync(desired, ct: cycle.Token);
                        cycle.Token.ThrowIfCancellationRequested();
                        if (connected < expected)
                        {
                            var unavailable = desired.Where(pair => !pair.Value.Disabled && pair.Value.Host != "CHANGE_ME"
                                && !clients.IsConnected(pair.Key)).Select(pair => pair.Key).ToArray();
                            var failures = (clients as QBittorrentConnectionManager)?.GetConnectionErrors();
                            var detail = string.Join("; ", unavailable.Select(id =>
                                $"{id}: {(failures != null && failures.TryGetValue(id, out var error) ? error : "client not connected")}"));
                            throw new RuntimeActivationException($"Configuration revision {revision}: {expected - connected} of {expected} enabled torrent clients unavailable. {detail}");
                        }
                        if (!arrHandoffsReady || categoryHandoffPending)
                            throw new RuntimeActivationException($"Configuration revision {revision}: waiting for a previous category worker to exit before enabling its replacement; retrying automatically.");
                        // Use the successfully applied snapshot, not a future accepted revision
                        // whose workers may not yet have handed off.
                        if (ownsWorkerState)
                        {
                            retainedWorkerCacheKeys = WorkerRuntimeCachePruning.RetainedKeys(config.ArrInstances);
                            retainedWorkerCacheRevision = config.Revision;
                        }
                        reloader.Acknowledge("runtime", revision);
                        applied = revision;
                        cachePrunePending = ownsWorkerState;
                        lastFailure = null;
                    }
                    catch (OperationCanceledException) when (changed.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                    { continue; }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        var failure = (Revision: revision, ErrorType: ex.GetType().Name, Message: ex.Message);
                        if (lastFailure != failure)
                        {
                            // Do not log raw HTTP exceptions; they may contain URL query credentials.
                            logger.LogWarning("Configuration runtime update failed at revision {Revision} ({ErrorType}); inspect component status",
                                revision, ex.GetType().Name);
                            lastFailure = failure;
                        }
                        reloader.Acknowledge("runtime", revision, ex is RuntimeActivationException
                            ? ex.Message
                            : $"Configuration revision {revision}: runtime update failed ({ex.GetType().Name}). Inspect server logs.");
                        if (changed.IsCancellationRequested) continue;
                        using var retry = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, changed);
                        try { await Task.Delay(TimeSpan.FromSeconds(5), retry.Token); }
                        catch (OperationCanceledException) when (changed.IsCancellationRequested && !stoppingToken.IsCancellationRequested) { }
                        continue;
                    }
                }
                // Optional cache cleanup must not prevent acknowledging a valid configuration.
                // Retried on the normal runtime poll if SQLite was temporarily unavailable.
                if (cachePrunePending && applied == reloader.Revision)
                {
                    try
                    {
                        using var operation = config.BeginOperation();
                        using var processing = ConfigMutationGuard.EnterProcessing();
                        using var admission = ConfigMutationGuard.EnterActionAdmission(stoppingToken);
                        if (config.Revision == retainedWorkerCacheRevision && config.IsOperationCurrent() && applied == reloader.Revision)
                        {
                            using var scope = services.CreateScope();
                            cachePrunePending = scope.ServiceProvider.GetService<Torrentarr.Infrastructure.Database.TorrentarrDbContext>() is { } cacheDb
                                && !await WorkerRuntimeCachePruning.PruneRetiredAsync(cacheDb, retainedWorkerCacheKeys, logger, stoppingToken);
                        }
                    }
                    catch (Exception ex) when (ex is ConfigurationBusyException or IOException or UnauthorizedAccessException)
                    {
                        logger.LogDebug("Retired worker cache pruning deferred ({ErrorType}); normal reconciliation continues", ex.GetType().Name);
                    }
                }
                await reloader.WaitForChangeAsync(applied, TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { reloader.ConfigReloaded -= UpdateLogging; }
    }
}
