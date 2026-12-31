using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Torrentarr.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Owns one OS worker process per Arr instance; WebUI stays in the host process.</summary>
public sealed class WorkerProcessSupervisor : BackgroundService, IProcessOrchestrator, IHostedLifecycleService
{
    private readonly TorrentarrConfig _config;
    private readonly ILogger<WorkerProcessSupervisor> _logger;
    private readonly IConfigReloader? _reloader;
    private readonly IServiceScopeFactory? _scopes;
    private readonly QBitCategoryWorkerManager? _categoryWorkers;
    private readonly Dictionary<Process, long> _processRevisions = new();
    private readonly Dictionary<Process, string> _processCategories = new();
    private readonly Dictionary<string, Process> _processes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<DateTime>> _restartTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _pendingRetries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _retryTasks = new();
    private readonly ConcurrentQueue<(string Instance, string Owner, long ExitedAt)> _deferredReceiptRecovery = new();
    private readonly Func<string, ProcessStartInfo> _startInfo;
    private volatile bool _stopping;
    private volatile bool _hostStopping; // Published before waiting for lifecycle; unlike an updater pause, this is terminal.
    private bool IsStopping => _stopping || _hostStopping;
    private readonly Dictionary<Process, string> _dispatchOwners = new();
    private readonly HashSet<Task> _recoveryTasks = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly Dictionary<Process, (DateTimeOffset WrittenAt, long SeenAt)> _heartbeatReads = new();
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private readonly Dictionary<string, WorkerHeartbeat> _lastObservations = new(StringComparer.OrdinalIgnoreCase);
    private long _lastReconciledRevision = -1;
    private readonly Dictionary<string, (int? ExitCode, string Error)> _lastFailures = new(StringComparer.OrdinalIgnoreCase);
    // A failed launch or exhausted retry allowance must not be bypassed by another config reconciliation.
    private readonly Dictionary<string, long> _attemptedLaunchRevisions = new(StringComparer.OrdinalIgnoreCase);

    public WorkerProcessSupervisor(TorrentarrConfig config, ILogger<WorkerProcessSupervisor> logger,
        IConfigReloader? reloader = null, IServiceScopeFactory? scopes = null, QBitCategoryWorkerManager? categoryWorkers = null)
        : this(config, logger, name => ResolveWorkerStartInfo(name), reloader, scopes, categoryWorkers) { }

    internal WorkerProcessSupervisor(TorrentarrConfig config, ILogger<WorkerProcessSupervisor> logger,
        Func<string, ProcessStartInfo> startInfo, IConfigReloader? reloader = null,
        IServiceScopeFactory? scopes = null, QBitCategoryWorkerManager? categoryWorkers = null)
    {
        _config = config;
        _logger = logger;
        _reloader = reloader;
        _scopes = scopes;
        _categoryWorkers = categoryWorkers;
        _startInfo = startInfo;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        stoppingToken.ThrowIfCancellationRequested();
        await StartWorkersAsync(stoppingToken);
        var notifiedRevision = _reloader?.Revision ?? 0;
        var nextMonitor = DateTimeOffset.MinValue;
        var receiptRecovery = Task.CompletedTask;
        try
        {
            while (!stoppingToken.IsCancellationRequested && !_hostStopping)
            {
                var revision = _reloader?.Revision ?? 0;
                if (revision != notifiedRevision)
                {
                    await NotifyWorkersAsync("config-reload", stoppingToken);
                    notifiedRevision = revision;
                }

                if (DateTimeOffset.UtcNow >= nextMonitor)
                {
                    await MonitorWorkersAsync(stoppingToken);
                    await StopRemovedWorkersAsync(stoppingToken);
                    // One bounded retry per monitor pass, off the worker lifecycle path.
                    lock (_gate)
                        if (!IsStopping && receiptRecovery.IsCompleted && _deferredReceiptRecovery.TryDequeue(out var deferred))
                            receiptRecovery = TrackRecovery(deferred.Instance, deferred.Owner, deferred.ExitedAt);
                    nextMonitor = DateTimeOffset.UtcNow.AddSeconds(5);
                }
                else if (_reloader?.GetStatus()?.State == "pending")
                {
                    // Delivery acknowledgement does not require the full health/restart pass.
                    await GetProcessStatusAsync();
                }

                var delay = nextMonitor - DateTimeOffset.UtcNow;
                if (delay <= TimeSpan.Zero) continue;
                if (_reloader != null)
                {
                    if (_reloader.GetStatus()?.State == "pending" && delay > TimeSpan.FromSeconds(1))
                        delay = TimeSpan.FromSeconds(1);
                    await _reloader.WaitForChangeAsync(revision, delay, stoppingToken);
                }
                else await Task.Delay(delay, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }

    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    // Give workers their grace period before unrelated hosted services consume the host shutdown budget.
    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => StopWorkersAsync(cancellationToken, terminal: true);
    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await StopWorkersAsync(cancellationToken, terminal: true);
        await base.StopAsync(cancellationToken);
        Task[] inFlight;
        lock (_gate) inFlight = _recoveryTasks.ToArray();
        await Task.WhenAll(inFlight).WaitAsync(cancellationToken);
        while (_deferredReceiptRecovery.TryDequeue(out var deferred))
            await RecoverExitedWorkerCommandsAsync(deferred.Instance, deferred.Owner, deferred.ExitedAt, cancellationToken, deferBusy: false);
    }

    private async Task StartWorkersAsync(CancellationToken ct, bool resume = false)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            if (_hostStopping) return;
            if (resume) _stopping = false;
            foreach (var name in _config.GetLatestArrInstances().Keys.ToArray())
            {
                if (_hostStopping) return;
                ct.ThrowIfCancellationRequested();
                StartWorker(name);
            }
        }
        finally { _lifecycle.Release(); }
    }

    Task IProcessOrchestrator.StartAsync(CancellationToken cancellationToken) => StartWorkersAsync(cancellationToken, resume: true);

    async Task IProcessOrchestrator.StopAsync(CancellationToken cancellationToken) => await StopWorkersAsync(cancellationToken);

    private async Task StopWorkersAsync(CancellationToken cancellationToken, bool terminal = false)
    {
        if (terminal) _hostStopping = true;
        await _lifecycle.WaitAsync(CancellationToken.None);
        try
        {
            string[] names;
            Task[] retries;
            lock (_gate)
            {
                _stopping = true;
                foreach (var retry in _pendingRetries.Values) retry.Cancel();
                _pendingRetries.Clear();
                retries = _retryTasks.ToArray();
                names = _processes.Keys.ToArray();
            }
            await Task.WhenAll(names.Select(name => StopWorkerAsync(name, cancellationToken)));
            await Task.WhenAll(retries);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<bool> StopWorkerAsync(string instanceName, CancellationToken cancellationToken, Process? expected = null)
    {
        Process? process;
        lock (_gate)
        {
            if (expected != null && (!_processes.TryGetValue(instanceName, out var current) || !ReferenceEquals(current, expected))) return false;
            CancelRetry(instanceName);
            _processes.TryGetValue(instanceName, out process);
            if (process == null) _statusFiles.Remove(instanceName);
        }
        if (process == null) return false;
        var confirmed = false;
        try
        {
            if (!process.HasExited)
            {
                await process.StandardInput.WriteLineAsync("shutdown");
                await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or TimeoutException or Win32Exception)
        {
            if (!process.HasExited)
            {
                _logger.LogWarning("Worker {Instance} did not stop gracefully; terminating it", instanceName);
                try { process.Kill(true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            // Keep the process and its owner tracked until exit is proven, even if termination fails.
            lock (_gate) confirmed = RemoveExitedWorker(instanceName, process);
        }
        if (!confirmed) throw new InvalidOperationException($"Worker {instanceName} exit could not be confirmed.");
        return true;
    }

    // Called with _gate held. An inaccessible or still-running process is never discarded.
    private bool RemoveExitedWorker(string name, Process process)
    {
        try { if (!process.HasExited) return false; }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            _logger.LogWarning(ex, "Worker {Instance} exit could not be verified", name);
            return false;
        }
        _processes.Remove(name);
        _processRevisions.Remove(process);
        _processCategories.Remove(process);
        _statusFiles.Remove(name);
        ConfirmExit(name, process, DateTime.UtcNow.Ticks);
        process.Dispose();
        return true;
    }

    private void CancelRetry(string name)
    {
        if (_pendingRetries.Remove(name, out var retry)) retry.Cancel();
    }

    public async Task RestartProcessAsync(string processName, CancellationToken cancellationToken = default)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try { await RestartWorkerUnderLifecycleAsync(processName, cancellationToken); }
        finally { _lifecycle.Release(); }
    }

    private void EnsureRestartAvailable()
    {
        if (_hostStopping) throw new ConfigurationBusyException("Host shutdown is in progress; worker restart deferred.", transient: true);
        if (_stopping) throw new ConfigurationBusyException("Workers are suspended; restart deferred.", transient: true);
    }

    private async Task RestartWorkerUnderLifecycleAsync(string name, CancellationToken ct)
    {
        EnsureRestartAvailable();
        await StopWorkerAsync(name, ct);
        EnsureRestartAvailable();
        if (!ct.IsCancellationRequested) StartWorker(name);
        EnsureRestartAvailable();
    }

    /// <summary>
    /// Notify running Arr workers to clear one client's cached authentication rejection.
    /// Work continues uninterrupted; each worker reconnects on its next normal cycle.
    /// </summary>
    public async Task<(int Notified, IReadOnlyList<string> Failed)> NotifyClientReconnectAsync(
        string clientId, CancellationToken ct = default) => await NotifyWorkersAsync($"reconnect:{clientId}", ct);

    private async Task<(int Notified, IReadOnlyList<string> Failed)> NotifyWorkersAsync(string command, CancellationToken ct)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            KeyValuePair<string, Process>[] running;
            lock (_gate) running = _processes.ToArray();
            var failed = new List<string>();
            var notified = 0;
            foreach (var (name, process) in running)
            {
                try
                {
                    if (process.HasExited) continue;
                    if (_hostStopping) { failed.Add(name); continue; }
                    await process.StandardInput.WriteLineAsync(command.AsMemory(), ct);
                    await process.StandardInput.FlushAsync(ct);
                    notified++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
                {
                    failed.Add(name);
                    _logger.LogWarning("Unable to send control command to worker {Instance} ({ErrorType})",
                        name, ex.GetType().Name);
                }
            }
            return (notified, failed);
        }
        finally { _lifecycle.Release(); }
    }

    public async Task RestartAllWorkersAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            EnsureRestartAvailable();
            string[] running;
            lock (_gate) running = _processes.Keys.Concat(_pendingRetries.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var name in running)
            {
                EnsureRestartAvailable();
                if (!_config.GetLatestArrInstances().TryGetValue(name, out var current) || !IsEligible(current))
                    await StopWorkerAsync(name, CancellationToken.None);
            }
            foreach (var name in _config.GetLatestArrInstances().Keys.ToArray())
            {
                EnsureRestartAvailable();
                if (_config.GetLatestArrInstances().TryGetValue(name, out var config) && IsEligible(config))
                    await RestartWorkerUnderLifecycleAsync(name, CancellationToken.None);
            }
            EnsureRestartAvailable();
        }
        finally { _lifecycle.Release(); }
    }

    private readonly Dictionary<string, string> _statusFiles = new(StringComparer.OrdinalIgnoreCase);
    public async Task<bool> ReconcileConfigurationAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            if (_hostStopping) return false;
            var revision = _config.LatestRevision;
            if (_lastReconciledRevision != revision)
            {
                var snapshotPath = Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "active-config.json");
                var snapshot = File.Exists(snapshotPath)
                    ? Newtonsoft.Json.JsonConvert.DeserializeObject<ConfigurationSnapshot>(File.ReadAllText(snapshotPath)) : null;
                lock (_gate)
                {
                    foreach (var rename in snapshot?.RenameHistory ?? [])
                        if (_processes.TryGetValue(rename.From, out var process)
                            && rename.Revision > _processRevisions.GetValueOrDefault(process) && rename.Revision <= revision)
                        {
                            _processes.Remove(rename.From);
                            _processes[rename.To] = process;
                            if (_attemptedLaunchRevisions.Remove(rename.From, out var previousRevision))
                                _attemptedLaunchRevisions[rename.To] = previousRevision;
                            var statusPath = _statusFiles.GetValueOrDefault(rename.From, StatusPath(rename.From));
                            _statusFiles.Remove(rename.From);
                            _statusFiles[rename.To] = statusPath;
                        }
                    if (snapshot != null)
                        foreach (var process in _processes.Values) _processRevisions[process] = revision;
                }
                _lastReconciledRevision = revision;
            }
            // Check desired state every pass. Only launch once per revision; retries belong to ScheduleRetry.
            await StopRemovedWorkersAsync(ct, ownsLifecycle: true);
            if (_hostStopping) return false;
            lock (_gate)
                foreach (var name in _attemptedLaunchRevisions.Keys.Where(n => !_config.GetLatestArrInstances().ContainsKey(n)).ToArray())
                    _attemptedLaunchRevisions.Remove(name);
            var handoffsReady = true;
            foreach (var name in _config.GetLatestArrInstances().Keys.ToArray())
            {
                if (_hostStopping) return false;
                ct.ThrowIfCancellationRequested();
                if (!StartWorker(name, onlyUnattempted: true)) handoffsReady = false;
            }
            return handoffsReady && !_hostStopping;
        }
        finally { _lifecycle.Release(); }
    }

    internal async Task StopRemovedWorkersAsync(CancellationToken ct, bool ownsLifecycle = false)
    {
        if (!ownsLifecycle) await _lifecycle.WaitAsync(ct);
        try
        {
            string[] removed;
            lock (_gate) removed = _processes.Keys.Concat(_pendingRetries.Keys)
                .Where(n => !_config.GetLatestArrInstances().TryGetValue(n, out var desired) || !IsEligible(desired)
                    || CategoryChanged(n, desired))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var name in removed)
            {
                if (_hostStopping) return;
                ct.ThrowIfCancellationRequested();
                var stillConfigured = _config.GetLatestArrInstances().TryGetValue(name, out var desired);
                Process? process;
                lock (_gate)
                {
                    if (stillConfigured && IsEligible(desired!) && !CategoryChanged(name, desired!)) continue;
                    _processes.TryGetValue(name, out process);
                }
                // Preserve the rename-ack window for a deleted name until revision reconciliation
                // has examined rename history. A disabled worker, however, must stop immediately.
                if (process == null || stillConfigured || ownsLifecycle
                    || ReadProcessStatus(name, process).ConfigRevision >= _config.LatestRevision)
                    await StopWorkerAsync(name, ct);
            }
        }
        finally { if (!ownsLifecycle) _lifecycle.Release(); }
    }

    // Called with _gate held. Keep the launch category until the process has exited,
    // even if the worker has loaded a newer configuration or renamed its instance.
    private bool CategoryChanged(string name, ArrInstanceConfig desired) => _processes.TryGetValue(name, out var process)
        && (!_processCategories.TryGetValue(process, out var category) || !CategoryPathHelper.CategoryEquals(category, desired.Category));

    internal bool HasActiveCategory(string category)
    {
        lock (_gate) return HasActiveCategoryLocked(category);
    }

    private bool HasActiveCategoryLocked(string category, string? exceptInstance = null)
    {
        var normalized = CategoryPathHelper.NormalizeCategory(category);
        if (normalized.Length == 0) return false;
        foreach (var (name, process) in _processes)
        {
            if (string.Equals(name, exceptInstance, StringComparison.OrdinalIgnoreCase)) continue;
            if (_processCategories.TryGetValue(process, out var launched)
                && !CategoryPathHelper.CategoryEquals(launched, normalized)
                && !CategoryPathHelper.IsSubcategoryOf(launched, normalized)
                && !CategoryPathHelper.IsSubcategoryOf(normalized, launched)) continue;
            try { if (!process.HasExited) return true; }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { return true; }
        }
        return false;
    }

    private bool CategoryLaunchBlocked(string instanceName, string category) =>
        HasActiveCategoryLocked(category, instanceName) || _categoryWorkers?.HasActiveCategory(category) == true;

    public IReadOnlyList<PendingOperationalIssue> GetPendingIssues()
    {
        var pending = new List<PendingOperationalIssue>();
        lock (_gate)
            foreach (var (name, process) in _processes)
                try
                {
                    var heartbeat = JsonSerializer.Deserialize<WorkerHeartbeat>(File.ReadAllText(_statusFiles.GetValueOrDefault(name, StatusPath(name))), WorkerHeartbeat.JsonOptions);
                    if (heartbeat != null && !process.HasExited
                        && (heartbeat with { Instance = name }).Matches(name, process.Id, process.StartTime.ToUniversalTime(), _dispatchOwners.GetValueOrDefault(process)))
                        pending.AddRange(heartbeat.PendingIssues.Take(100));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or Win32Exception) { }
        return pending;
    }

    public Task<Dictionary<string, ProcessStatus>> GetProcessStatusAsync()
    {
        var result = new Dictionary<string, ProcessStatus>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var (name, process) in _processes)
                result[name] = ReadProcessStatus(name, process);
            foreach (var (name, config) in _config.ArrInstances)
                if (IsEligible(config) && !result.ContainsKey(name))
                    result[name] = StoppedStatus(name, _pendingRetries.ContainsKey(name) ? "Backoff" : "Stopped");
        }
        lock (_gate)
            foreach (var (name, state) in result)
                if (_lastFailures.TryGetValue(name, out var failure))
                { state.LastExitCode = failure.ExitCode; state.LastFailure = failure.Error; }
        return Task.FromResult(result);
    }

    private ProcessStatus StoppedStatus(string name, string status)
    {
        var observation = _lastObservations.GetValueOrDefault(name);
        return new ProcessStatus
        {
            Name = name,
            Kind = "worker",
            IsAlive = false,
            Status = status,
            SearchesTriggered = observation?.SearchesTriggered,
            ItemsSearched = observation?.ItemsSearched,
            SearchSummary = observation?.SearchSummary,
            SearchTimestamp = observation?.SearchTimestamp,
            CategoryCount = observation?.CategoryCount,
            DownloadingCount = observation?.DownloadingCount,
            SeedingCount = observation?.SeedingCount,
            QueueCount = observation?.QueueCount,
            ObservedAt = observation?.ObservedAt,
            MetricType = observation?.MetricType,
            ObservationError = observation == null ? "Awaiting a worker observation." : "Worker is stopped; showing its last successful observation."
        };
    }

    private ProcessStatus ReadProcessStatus(string name, Process process)
    {
        try
        {
            if (process.HasExited) return StoppedStatus(name, "Stopped");
            var started = process.StartTime.ToUniversalTime();
            var now = Clock.GetUtcNow();
            var owner = _dispatchOwners.GetValueOrDefault(process);
            WorkerHeartbeat? heartbeat = null;
            try
            {
                heartbeat = JsonSerializer.Deserialize<WorkerHeartbeat>(File.ReadAllText(_statusFiles.GetValueOrDefault(name, StatusPath(name))), WorkerHeartbeat.JsonOptions);
                if (heartbeat != null && _statusFiles.ContainsKey(name)) heartbeat = heartbeat with { Instance = name };
                if (heartbeat == null || !heartbeat.Matches(name, process.Id, started, owner)) heartbeat = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            if (heartbeat != null)
            {
                _lastObservations[name] = heartbeat;
                if (!_heartbeatReads.TryGetValue(process, out var previousRead) || previousRead.WrittenAt != heartbeat.Heartbeat)
                    _heartbeatReads[process] = (heartbeat.Heartbeat, Clock.GetTimestamp());
                _reloader?.Acknowledge("worker:" + name, heartbeat.LoadedConfigRevision > 0 ? heartbeat.LoadedConfigRevision : heartbeat.ConfigRevision);
            }
            var observed = heartbeat ?? (_lastObservations.TryGetValue(name, out var previous) && previous.Matches(name, process.Id, started, owner) ? previous : null);
            // A missed read is not a dead process. An unchanged file does not reset the grace period.
            var alive = !process.HasExited && (_heartbeatReads.TryGetValue(process, out var read)
                ? Clock.GetElapsedTime(read.SeenAt) < TimeSpan.FromSeconds(15) && observed?.IsStalled(now) != true
                : now - started < WorkerLoopProgress.CycleTimeout);
            return new ProcessStatus
            {
                Name = name,
                Kind = "worker",
                ProcessId = process.HasExited ? null : process.Id,
                IsAlive = alive,
                LastHeartbeat = heartbeat?.Heartbeat.UtcDateTime,
                RestartRequested = heartbeat?.RestartRequested ?? false,
                ConfigRevision = heartbeat?.ConfigRevision ?? 0,
                SearchesTriggered = observed?.SearchesTriggered,
                ItemsSearched = observed?.ItemsSearched,
                DownloadingCount = observed?.DownloadingCount,
                SeedingCount = observed?.SeedingCount,
                ObservedAt = observed?.ObservedAt,
                ObservationError = heartbeat == null ? "Worker observation is unavailable; retaining the last successful metrics." : heartbeat.ObservationError,
                SearchSummary = observed?.SearchSummary,
                SearchTimestamp = observed?.SearchTimestamp,
                QueueCount = observed?.QueueCount,
                CategoryCount = observed?.CategoryCount,
                MetricType = observed?.MetricType,
                Torrent = heartbeat?.Torrent,
                Search = heartbeat?.Search,
                Status = !alive ? "Timed out" : heartbeat?.DescribeProgress() ?? "Initializing"
            };
        }
        // The child can exit between HasExited and reading OS process metadata.
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return new ProcessStatus { Name = name, Kind = "worker", IsAlive = false, Status = "Stopped" };
        }
    }

    // False means a prior category owner still holds the handoff; retry without marking a launch attempt.
    private bool StartWorker(string instanceName, bool onlyUnattempted = false)
    {
        lock (_gate)
        {
            if (IsStopping || !_config.GetLatestArrInstances().TryGetValue(instanceName, out var config) || !IsEligible(config)) return true;
            if (CategoryLaunchBlocked(instanceName, config.Category)) return false;
            if (onlyUnattempted && (_attemptedLaunchRevisions.GetValueOrDefault(instanceName, -1) == _config.LatestRevision
                || _pendingRetries.ContainsKey(instanceName))) return true;
            if (_processes.TryGetValue(instanceName, out var existing) && !RemoveExitedWorker(instanceName, existing)) return true;
            _attemptedLaunchRevisions[instanceName] = _config.LatestRevision;
            Process? process = null;
            try
            {
                _statusFiles.Remove(instanceName);
                var startInfo = _startInfo(instanceName);
                var statusArgument = startInfo.ArgumentList.IndexOf("--status-path") + 1;
                if (statusArgument > 0)
                {
                    var path = startInfo.ArgumentList[statusArgument];
                    if (_statusFiles.Values.Contains(path, StringComparer.OrdinalIgnoreCase))
                        path = Path.Combine(Path.GetDirectoryName(path)!, $"{instanceName}-{Guid.NewGuid():N}.json");
                    startInfo.ArgumentList[statusArgument] = path;
                    _statusFiles[instanceName] = path;
                }
                var dispatchOwner = Guid.NewGuid().ToString("N");
                startInfo.Environment[TorrentStateCommands.WorkerOwnerVariable] = dispatchOwner;
                // Start-info preparation may have outlasted the configuration that requested the launch.
                if (IsStopping || !_config.GetLatestArrInstances().TryGetValue(instanceName, out var latest) || !IsEligible(latest))
                {
                    _statusFiles.Remove(instanceName);
                    return true;
                }
                if (CategoryLaunchBlocked(instanceName, latest.Category))
                {
                    _statusFiles.Remove(instanceName);
                    _attemptedLaunchRevisions.Remove(instanceName);
                    return false;
                }
                var launchRevision = _config.LatestRevision;
                var launchCategory = CategoryPathHelper.NormalizeCategory(latest.Category);
                startInfo.Environment[WorkerHeartbeat.LaunchCategoryVariable] = launchCategory;
                _attemptedLaunchRevisions[instanceName] = launchRevision;
                process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned no process");
                var child = process;
                _dispatchOwners[process] = dispatchOwner;
                _processes[instanceName] = process;
                _processRevisions[process] = launchRevision;
                _processCategories[process] = launchCategory;
                process.Exited += (_, _) =>
                {
                    var exitedAt = DateTime.UtcNow.Ticks;
                    _ = Task.Run(() => WorkerExitedAsync(instanceName, child, exitedAt));
                };
                _lastFailures.Remove(instanceName);
                process.EnableRaisingEvents = true;
                _logger.LogInformation("Worker launched for {Instance}: pid={Pid}; configurationRevision={Revision}; heartbeatPath={HeartbeatPath}", instanceName, process.Id, launchRevision, _statusFiles.GetValueOrDefault(instanceName, StatusPath(instanceName)));
            }
            catch (Exception ex)
            {
                if (process != null)
                {
                    try
                    {
                        if (!process.HasExited) process.Kill(true);
                        process.WaitForExit(10_000);
                    }
                    catch (Exception cleanupError) { _logger.LogWarning(cleanupError, "Unable to terminate failed worker launch for {Instance}", instanceName); }
                    finally { RemoveExitedWorker(instanceName, process); }
                }
                _lastFailures[instanceName] = (null, DiagnosticText.Error(ex));
                _logger.LogError("Unable to start worker for {Instance}: {Error}", instanceName, _lastFailures[instanceName].Error);
                if (!_processes.ContainsKey(instanceName)) ScheduleRetry(instanceName);
            }
            return true;
        }
    }

    private void ConfirmExit(string instance, Process process, long exitedAt)
    {
        lock (_gate)
        {
            _heartbeatReads.Remove(process);
            if (_dispatchOwners.Remove(process, out var owner))
                TrackRecovery(instance, owner, exitedAt);
        }
    }

    private Task TrackRecovery(string instance, string owner, long exitedAt)
    {
        var task = Task.Run(() => RecoverExitedWorkerCommandsAsync(instance, owner, exitedAt, CancellationToken.None));
        _recoveryTasks.Add(task);
        _ = task.ContinueWith(completed =>
        {
            lock (_gate) _recoveryTasks.Remove(completed);
        }, TaskScheduler.Default);
        return task;
    }

    private async Task RecoverExitedWorkerCommandsAsync(string instance, string owner, long exitObservedAt, CancellationToken ct,
        bool deferBusy = true)
    {
        if (_scopes == null || ct.IsCancellationRequested) return;
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            await SqliteWriteRetry.RunAsync(db, "recover exited worker dispatches",
                async token => await TorrentStateCommands.MarkExitedWorkerCommandsUncertainAsync(db, owner, exitObservedAt, token)
                    + await SearchPredispatchOwnership.MarkRecoverableAsync(db, owner, token)
                            + await SharedStorageGuard.MarkExitedProjectionClaimsUncertainAsync(db, owner, exitObservedAt, token),
                ct, _logger, instance: instance);
        }
        catch (SqliteWriteBusyException) when (deferBusy && !ct.IsCancellationRequested)
        {
            // A reversible worker stop pauses retries, but must not discard confirmed exits.
            _deferredReceiptRecovery.Enqueue((instance, owner, exitObservedAt));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to recover dispatch evidence for exited worker {Instance}", instance);
        }
    }

    private async Task WorkerExitedAsync(string name, Process process, long exitedAt)
    {
        await _lifecycle.WaitAsync();
        try
        {
            lock (_gate)
            {
                name = _processes.FirstOrDefault(p => ReferenceEquals(p.Value, process)).Key ?? name;
                ConfirmExit(name, process, exitedAt);
                if (!_processes.TryGetValue(name, out var current) || !ReferenceEquals(current, process)) return;
                _processes.Remove(name);
                _processRevisions.Remove(process);
                _processCategories.Remove(process);
                _statusFiles.Remove(name);
                try
                {
                    _lastFailures[name] = (process.ExitCode, $"Worker process exited with code {process.ExitCode}.");
                    _logger.LogWarning("Worker {Instance} exited with code {Code}", name, process.ExitCode);
                }
                finally { process.Dispose(); }
                ScheduleRetry(name);
            }
        }
        finally { _lifecycle.Release(); }
    }

    private List<DateTime> RecentRestarts(string name)
    {
        if (!_restartTimes.TryGetValue(name, out var times)) _restartTimes[name] = times = new();
        times.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromSeconds(_config.GetLatestSettings().ProcessRestartWindow));
        return times;
    }

    private void ScheduleRetry(string name)
    {
        var settings = _config.GetLatestSettings();
        if (IsStopping || !settings.AutoRestartProcesses || _pendingRetries.ContainsKey(name)) return;
        if (!_config.GetLatestArrInstances().TryGetValue(name, out var config) || !IsEligible(config)) return;
        var times = RecentRestarts(name);
        if (times.Count >= settings.MaxProcessRestarts)
        {
            _logger.LogWarning("Restart limit reached for {Instance}", name);
            return;
        }
        var count = times.Count;
        var delay = TimeSpan.FromSeconds(Math.Clamp(settings.ProcessRestartDelay * Math.Pow(1.5, count), 0, 1800));
        _logger.LogInformation("Worker restart scheduled for {Instance}: recentRestarts={Restarts}/{Limit}; delay={Delay:F1}s; nextAttempt={NextAttempt:O}", name, count, settings.MaxProcessRestarts, delay.TotalSeconds, DateTimeOffset.UtcNow + delay);
        var retry = new CancellationTokenSource();
        _pendingRetries[name] = retry;
        var task = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, retry.Token);
                await _lifecycle.WaitAsync(retry.Token);
                try
                {
                    lock (_gate)
                    {
                        if (retry.IsCancellationRequested || IsStopping
                            || !_pendingRetries.TryGetValue(name, out var current) || !ReferenceEquals(current, retry)) return;
                        _pendingRetries.Remove(name);
                        var latest = _config.GetLatestSettings();
                        if (!latest.AutoRestartProcesses || !_config.GetLatestArrInstances().TryGetValue(name, out var cfg) || !IsEligible(cfg)
                            || _processes.ContainsKey(name)) return;
                        var recent = RecentRestarts(name);
                        if (recent.Count >= latest.MaxProcessRestarts) return;
                        recent.Add(DateTime.UtcNow);
                        StartWorker(name);
                    }
                }
                finally { _lifecycle.Release(); }
            }
            catch (OperationCanceledException) when (retry.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogError(ex, "Unable to restart worker {Instance}", name); }
            finally
            {
                lock (_gate)
                {
                    if (_pendingRetries.TryGetValue(name, out var current) && ReferenceEquals(current, retry)) _pendingRetries.Remove(name);
                    retry.Dispose();
                }
            }
        });
        _retryTasks.Add(task);
        _ = task.ContinueWith(_ => { lock (_gate) _retryTasks.Remove(task); }, TaskScheduler.Default);
    }

    internal async Task MonitorWorkersAsync(CancellationToken ct = default)
    {
        await _lifecycle.WaitAsync(ct);
        try
        {
            if (_hostStopping) return;
            KeyValuePair<string, Process>[] unhealthy;
            lock (_gate)
                unhealthy = _processes.Where(p => !p.Value.HasExited)
                    .Where(p => { var status = ReadProcessStatus(p.Key, p.Value); return !status.IsAlive || status.RestartRequested; })
                    .ToArray();
            foreach (var (name, process) in unhealthy)
            {
                if (_hostStopping) return;
                _logger.LogWarning("Worker {Instance} timed out or requested a restart; requesting graceful shutdown", name);
                if (!await StopWorkerAsync(name, ct, process)) continue;
                lock (_gate)
                {
                    _lastFailures[name] = (null, "Worker timed out or requested a restart.");
                    ScheduleRetry(name);
                }
            }
        }
        finally { _lifecycle.Release(); }
    }

    internal static ProcessStartInfo ResolveWorkerStartInfo(string instanceName, string? baseDirectory = null)
    {
        var (executable, dll) = ResolveWorkerLaunch(Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH"),
            baseDirectory ?? AppContext.BaseDirectory);
        return Build(executable, instanceName, dll);
    }

    internal static (string Executable, string? Dll) ResolveWorkerLaunch(string? configured, string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return (configured, null);

        var releaseName = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
            Architecture.Arm64 => "osx-arm64",
            _ when OperatingSystem.IsWindows() => "windows-x64.exe",
            _ when OperatingSystem.IsMacOS() => "osx-x64",
            _ => "linux-x64"
        };
        var releasedWorker = Path.Combine(baseDir, $"torrentarr-workers-{releaseName}");
        if (File.Exists(releasedWorker)) return (releasedWorker, null);
        var executable = Path.Combine(baseDir, OperatingSystem.IsWindows() ? "Torrentarr.Workers.exe" : "Torrentarr.Workers");
        var dll = Path.Combine(baseDir, "Torrentarr.Workers.dll");
        // A source project reference copies the apphost but can omit its DLL.
        if (File.Exists(executable) && (File.Exists(dll) || !File.Exists(Path.Combine(baseDir, "Torrentarr.Workers.runtimeconfig.json"))))
            return (executable, null);
        if (File.Exists(dll)) return ("dotnet", dll);
        var configuration = new DirectoryInfo(baseDir).Parent?.Name == "Release" ? "Release" : "Debug";
        var devDll = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "Torrentarr.Workers", "bin", configuration, "net10.0", "Torrentarr.Workers.dll"));
        return File.Exists(devDll) ? ("dotnet", devDll) : ("Torrentarr.Workers", null);
    }

    private static ProcessStartInfo Build(string executable, string instance, string? dll = null)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = Directory.GetCurrentDirectory(), UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = false, RedirectStandardError = false };
        info.Environment["TORRENTARR_CONFIG"] = Path.GetFullPath(ConfigurationLoader.GetDefaultConfigPath());
        if (dll != null) info.ArgumentList.Add(dll);
        info.ArgumentList.Add("--instance");
        info.ArgumentList.Add(instance);
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        info.ArgumentList.Add("--status-path");
        info.ArgumentList.Add(StatusPath(instance));
        return info;
    }

    private static string StatusPath(string instance)
    {
        if (!ArrSectionHelper.IsValidSectionName(instance))
            throw new InvalidDataException("Unsafe Arr instance name for worker status.");
        return Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "workers", instance + ".json");
    }

    private static bool IsEligible(ArrInstanceConfig config) =>
        config.Managed && !string.IsNullOrWhiteSpace(config.URI) && config.URI != "CHANGE_ME";
}
