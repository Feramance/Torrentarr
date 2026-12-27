using System.Collections.Concurrent;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Processes torrents in qBit <c>ManagedCategories</c> not owned by an Arr instance (qBitrr PlaceHolderArr parity).
/// </summary>
public class QBitCategoryWorkerManager : BackgroundService
{
    private readonly ILogger<QBitCategoryWorkerManager> _logger;
    private readonly TorrentarrConfig _config;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ProcessStateManager _stateManager;
    private readonly IConnectivityService _connectivityService;
    private readonly IConfigReloader? _reloader;
    private readonly Torrentarr.Core.Interfaces.ITorrentClientRegistry? _registry;

    private readonly ConcurrentDictionary<string, (Task Task, CancellationTokenSource Cts)> _workers =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly HashSet<Task> _deferredStops = [];

    private CancellationToken _appStopping = CancellationToken.None;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    public QBitCategoryWorkerManager(
        ILogger<QBitCategoryWorkerManager> logger,
        TorrentarrConfig config,
        IServiceScopeFactory scopeFactory,
        ProcessStateManager stateManager,
        IConnectivityService connectivityService, IConfigReloader? reloader = null, Torrentarr.Core.Interfaces.ITorrentClientRegistry? registry = null)
    {
        _logger = logger;
        _config = config;
        _reloader = reloader;
        _registry = registry;
        _scopeFactory = scopeFactory;
        _stateManager = stateManager;
        _connectivityService = connectivityService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _appStopping = stoppingToken;
        await SyncWorkersWithConfigAsync();

        if (_workers.IsEmpty)
            _logger.LogDebug("No qBit-only managed categories to process");
        else
            _logger.LogInformation("Started {Count} qBit-only category worker(s)", _workers.Count);
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }

        await WithLifecycleAsync(async () =>
        {
            foreach (var category in _workers.Keys.ToList()) await StopCategoryAsync(category);
        });
    }

    public Task RestartCategoryAsync(string category) => WithLifecycleAsync(() => RestartCategoryCoreAsync(category));

    private async Task RestartCategoryCoreAsync(string category)
    {
        if (_appStopping.IsCancellationRequested) return;
        if (_workers.ContainsKey(category))
        {
            _logger.LogInformation("Restarting qBit category worker for {Category}", category);
            _stateManager.Update($"qbit-{category}", s => { s.Alive = false; s.Rebuilding = true; });
            if (!await StopCategoryAsync(category)) return;
        }
        ReconcileCategory(category);
    }

    public Task RestartAllCategoriesAsync() => WithLifecycleAsync(async () =>
    {
        foreach (var category in _workers.Keys.ToList()) await RestartCategoryCoreAsync(category);
        await SyncWorkersWithConfigCoreAsync();
    });

    public Task SyncWorkersWithConfigAsync() => WithLifecycleAsync(SyncWorkersWithConfigCoreAsync);

    internal Task RetireObsoleteCategoriesAsync() => WithLifecycleAsync(async () =>
    {
        using var configuration = _config.BeginOperation();
        if (_config.IsOperationCurrent()) await RetireObsoleteCategoriesCoreAsync();
    });

    private async Task RetireObsoleteCategoriesCoreAsync()
    {
        foreach (var category in _workers.Keys.ToList())
        {
            if (!_config.IsOperationCurrent()) return;
            if (!IsQBitOnlyCategory(category)) await StopCategoryAsync(category);
        }
    }

    internal bool HasActiveCategory(string category) => _workers.Any(pair => !pair.Value.Task.IsCompleted
        && (CategoryPathHelper.CategoryEquals(pair.Key, category) || CategoryPathHelper.IsSubcategoryOf(pair.Key, category)
            || CategoryPathHelper.IsSubcategoryOf(category, pair.Key)));

    internal bool HasPendingCategoryHandoffs()
    {
        if (_appStopping.IsCancellationRequested) return false;
        var desired = CategoryOwnershipHelper.GetQBitOnlyManagedCategories(_config);
        return _workers.Any(pair => !pair.Value.Task.IsCompleted && !desired.Contains(pair.Key, StringComparer.Ordinal))
            || desired.Any(category => !_workers.TryGetValue(category, out var worker) || worker.Task.IsCompleted || HasActiveArrOwner(category));
    }

    private bool IsQBitOnlyCategory(string category) => CategoryOwnershipHelper.GetQBitOnlyManagedCategories(_config)
        .Contains(category, StringComparer.Ordinal);

    private bool OwnsCurrentCategory(string category) => _config.IsOperationCurrent()
        && IsQBitOnlyCategory(category) && !HasActiveArrOwner(category);

    private bool HasActiveArrOwner(string category)
    {
        using var scope = _scopeFactory.CreateScope();
        return scope.ServiceProvider.GetService<WorkerProcessSupervisor>()?.HasActiveCategory(category) == true;
    }

    private async Task WithLifecycleAsync(Func<Task> action)
    {
        await _lifecycle.WaitAsync();
        try { await action(); }
        finally { _lifecycle.Release(); }
    }

    private async Task SyncWorkersWithConfigCoreAsync()
    {
        using var configuration = _config.BeginOperation();
        if (!_config.IsOperationCurrent() || _appStopping.IsCancellationRequested) return;
        foreach (var (category, worker) in _workers.ToArray())
            RemoveCompletedWorker(category, worker);
        var desired = CategoryOwnershipHelper.GetQBitOnlyManagedCategories(_config).ToHashSet(StringComparer.Ordinal);

        await RetireObsoleteCategoriesCoreAsync();
        if (!_config.IsOperationCurrent()) return;
        foreach (var category in desired) StartCategoryWorker(category);
        if (!_config.IsOperationCurrent()) return;
        foreach (var state in _stateManager.GetAll())
            if (state.Kind == "category" && state.Name.StartsWith("qbit-", StringComparison.Ordinal)
                && !desired.Contains(state.Category) && !_workers.ContainsKey(state.Category))
                _stateManager.RemoveIfCurrent(state);
    }

    private void ReconcileCategory(string category)
    {
        if (_appStopping.IsCancellationRequested) return;
        if (IsQBitOnlyCategory(category))
            StartCategoryWorker(category);
        else if (_stateManager.GetState($"qbit-{category}") is { Kind: "category" } state)
            _stateManager.RemoveIfCurrent(state);
    }

    private void StartCategoryWorker(string category)
    {
        if (_appStopping.IsCancellationRequested || _workers.ContainsKey(category) || !_config.IsOperationCurrent()
            || !IsQBitOnlyCategory(category) || HasActiveArrOwner(category)) return;
        var stateName = $"qbit-{category}";
        if (_stateManager.GetState(stateName) == null)
            _stateManager.Initialize(stateName, new ArrProcessState
            {
                Name = stateName,
                Category = category,
                Kind = "category",
                MetricType = "category",
                Alive = false
            });
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_appStopping);
        // Register before the worker can admit work so the Arr launcher can see its ownership.
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task task;
        using (ExecutionContext.SuppressFlow())
            task = Task.Run(async () => { await registered.Task; await RunCategoryLoopAsync(category, stateName, cts.Token); }, CancellationToken.None);
        _workers[category] = (task, cts);
        registered.SetResult();
    }

    private bool RemoveCompletedWorker(string category, (Task Task, CancellationTokenSource Cts) worker)
    {
        if (!worker.Task.IsCompleted || !_workers.TryRemove(new KeyValuePair<string, (Task Task, CancellationTokenSource Cts)>(category, worker)))
            return false;
        _deferredStops.Remove(worker.Task);
        worker.Cts.Dispose();
        _stateManager.Update($"qbit-{category}", s => s.Alive = false);
        return true;
    }

    private async Task<bool> StopCategoryAsync(string category, bool strict = false)
    {
        if (!_workers.TryGetValue(category, out var worker)) return true;
        if (!strict && !_appStopping.IsCancellationRequested && _deferredStops.Contains(worker.Task) && !worker.Task.IsCompleted)
            return false;
        try { worker.Cts.Cancel(); }
        catch (AggregateException ex) { _logger.LogDebug(ex, "qBit category worker {Category} cancellation callback failed; waiting for exit", category); }
        try { await worker.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (OperationCanceledException) { }
        catch (TimeoutException)
        {
            if (!worker.Task.IsCompleted)
            {
                _logger.LogWarning("qBit category worker {Category} did not stop within 10s; replacement waits for its exit", category);
                ReconcileAfterStop(category, worker);
                if (strict) throw;
                return false;
            }
        }
        catch (Exception ex) { _logger.LogDebug(ex, "qBit category worker {Category} stop error", category); }
        return RemoveCompletedWorker(category, worker);
    }

    private void ReconcileAfterStop(string category, (Task Task, CancellationTokenSource Cts) worker)
    {
        // A canceled task may still finish a dispatched action. Keep its ownership
        // until its final state update has run, and use current config on true exit.
        if (!_deferredStops.Add(worker.Task)) return;
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                try { await worker.Task; }
                catch (Exception ex) { _logger.LogDebug(ex, "Category {Category} exited after deferred stop", category); }
                await WithLifecycleAsync(() =>
                {
                    if (RemoveCompletedWorker(category, worker)) ReconcileCategory(category);
                    return Task.CompletedTask;
                });
            });
    }

    public Task SuspendAsync() => WithLifecycleAsync(async () =>
    {
        try
        {
            foreach (var category in _workers.Keys.ToList()) await StopCategoryAsync(category, strict: true);
        }
        catch
        {
            await SyncWorkersWithConfigCoreAsync();
            throw;
        }
    });

    private Task WaitAsync(TimeSpan delay, CancellationToken ct) => _reloader?.WaitForChangeAsync(_config.Revision, delay, ct) ?? Task.Delay(delay, Clock, ct);

    private async Task RunCategoryLoopAsync(string category, string stateName, CancellationToken ct)
    {
        _stateManager.Update(stateName, s => { s.Alive = true; s.Rebuilding = false; });

        try
        {
            long initializedRevision = -1;
            var scans = new TorrentScanSchedule(Clock);
            var recoveryRestored = false;
            while (!ct.IsCancellationRequested)
            {
                using var configuration = _config.BeginAutomationOperation();
                if (!IsQBitOnlyCategory(category)) break;
                if (HasActiveArrOwner(category))
                {
                    _stateManager.Update(stateName, s => s.Status = "Waiting for category handoff...");
                    await WaitAsync(TimeSpan.FromSeconds(5), ct);
                    continue;
                }
                using var cycle = _config.BeginCycle(ct);
                var intervals = TorrentScanSchedule.Intervals(_config);
                var due = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var fullRecovery = false;
                var recheckFull = false;
                try
                {
                    var connected = await _connectivityService.IsConnectedAsync(cycle.Token);
                    if (!OwnsCurrentCategory(category)) continue;
                    cycle.Token.ThrowIfCancellationRequested();
                    if (!connected)
                    {
                        _stateManager.Update(stateName, s => s.Status = "Waiting for connectivity...");
                        await WaitAsync(TimeSpan.FromSeconds(_config.Settings.NoInternetSleepTimer), ct);
                        continue;
                    }

                    using var processing = ConfigMutationGuard.EnterProcessing();
                    if (!OwnsCurrentCategory(category)) continue;
                    cycle.Token.ThrowIfCancellationRequested();
                    if (initializedRevision != _config.GetComponentRevision(string.Empty))
                    {
                        using var initScope = _scopeFactory.CreateScope();
                        var ensure = initScope.ServiceProvider.GetRequiredService<QBitCategoryEnsureService>();
                        await ensure.EnsureCategoryOnAllInstancesAsync(category, cycle.Token);
                        if (!OwnsCurrentCategory(category)) continue;
                        cycle.Token.ThrowIfCancellationRequested();
                        await EnsureTrackerTagsAsync(initScope, cycle.Token);
                        initializedRevision = _config.GetComponentRevision(string.Empty);
                    }
                    if (!OwnsCurrentCategory(category)) continue;
                    cycle.Token.ThrowIfCancellationRequested();
                    _stateManager.Update(stateName, s => s.Status = "Processing torrents...");
                    using var scope = _scopeFactory.CreateScope();
                    var processor = scope.ServiceProvider.GetRequiredService<ITorrentProcessor>();
                    var pathTracker = scope.ServiceProvider.GetRequiredService<IImportPathTracker>();

                    if (!recoveryRestored)
                    {
                        if (await processor.HasUnresolvedProcessingFailureAsync(category, cycle.Token))
                            scans.RequireFullRecovery();
                        recoveryRestored = true;
                    }
                    due = scans.TakeDue(intervals, _config.GetComponentRevision(string.Empty), out fullRecovery);
                    if (due.Count > 0)
                    {
                        if (fullRecovery) await processor.ProcessRecoveryTorrentsAsync(category, due, cycle.Token);
                        else if (scans.RecoveryPending) await processor.ProcessDeferredTorrentsAsync(category, due, cycle.Token);
                        else await processor.ProcessTorrentsAsync(category, due, cycle.Token);
                        if (scans.RecoveryPending)
                        {
                            scans.CompleteRecovery(fullRecovery);
                            recheckFull = scans.FullRecoveryRequired;
                        }
                    }

                    ClientDownloadPaths.PruneCache(_config, pathTracker);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException) when (cycle.ConfigurationChanged.IsCancellationRequested)
                {
                    if (scans.RecoveryPending) scans.RequireFullRecovery();
                    continue;
                }
                catch (TorrentProcessingDeferredException ex)
                {
                    scans.RetryDeferred(ex, due);
                    if (scans.RecoveryPending) scans.AwaitRecoveryTargets();
                    _stateManager.Update(stateName, s => s.Status = "Waiting for current torrent client...");
                }
                catch (ConfigurationBusyException)
                {
                    if (scans.RecoveryPending) scans.RequireFullRecovery();
                }
                catch (TorrentProcessingUnavailableException ex)
                {
                    if (scans.RecoveryPending)
                    {
                        scans.RetryDeferred((ex.UnavailableClientIds ?? due).Concat(ex.DeferredClientIds?.AsEnumerable() ?? []), due);
                        scans.AwaitRecoveryTargets();
                    }
                    else scans.RetryDeferred(ex, due);
                    _stateManager.Update(stateName, s => s.Status = "Waiting for torrent client...");
                    _logger.LogInformation("Torrent processing deferred for {Category}: {Reason}", category, ex.Message);
                }
                catch (Exception ex)
                {
                    if (scans.RecoveryPending && !fullRecovery && ex is TorrentProcessingMixedException mixed)
                        scans.RetryDeferred(mixed.UnavailableClientIds.Concat(TorrentProcessingDeferredException.ClientIdsFrom(ex)), due);
                    else scans.RetryDeferred(ex, due);
                    scans.RequireFullRecovery(TimeSpan.FromSeconds(intervals.Values.DefaultIfEmpty(30).Max()));
                    recheckFull = false;
                    _logger.LogError(TorrentProcessingDeferredException.ActualFailure(ex), "Error in qBit category worker for {Category}", category);
                }

                scans.Complete(due, intervals);
                if (recheckFull) continue;
                var sleep = scans.Delay;
                var connectionRevision = (_registry as QBittorrentConnectionManager)?.ConnectionRevision;
                var until = Clock.GetUtcNow() + sleep;
                while (until > Clock.GetUtcNow())
                {
                    var remaining = until - Clock.GetUtcNow();
                    if (remaining > TimeSpan.FromSeconds(5)) remaining = TimeSpan.FromSeconds(5);
                    await WaitAsync(remaining, ct);
                    if (_config.Revision != _config.LatestRevision) break;
                    if ((_registry as QBittorrentConnectionManager)?.ConnectionRevision != connectionRevision)
                    { scans.Reset(); break; }
                }
            }
        }
        finally
        {
            _stateManager.Update(stateName, s => s.Alive = false);
        }
    }

    private async Task EnsureTrackerTagsAsync(IServiceScope scope, CancellationToken ct)
    {
        var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>();
        if (seeding is SeedingService concrete)
            await concrete.EnsureAllTrackerTagsExistAsync(ct);
    }
}
