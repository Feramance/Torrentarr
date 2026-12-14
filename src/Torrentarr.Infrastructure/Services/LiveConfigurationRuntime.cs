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
    private sealed class ClientActivationException(string message) : IOException(message) { }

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
        long loggingApplied = -1;
        Newtonsoft.Json.Linq.JToken? connectedSettings = null;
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
                        changed = config.GetConfigurationChangedToken();
                        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, changed);
                        if (Interlocked.Read(ref loggingApplied) != revision)
                        {
                            levelSwitch.MinimumLevel = ParseLevel(config.Settings.ConsoleLevel);
                            Interlocked.Exchange(ref loggingApplied, revision);
                        }
                        var desired = config.GetAllTorrentClients();
                        var connectionSettings = Newtonsoft.Json.Linq.JToken.FromObject(desired.ToDictionary(
                            p => p.Key, p => new { p.Value.Type, p.Value.Host, p.Value.Port, p.Value.UserName,
                                p.Value.Password, p.Value.APIKey, p.Value.AuthMode, p.Value.SkipTLSVerify, p.Value.Disabled },
                            StringComparer.OrdinalIgnoreCase));
                        var expected = desired.Values.Count(client => !client.Disabled && client.Host != "CHANGE_ME");
                        // Independent worker/category lifecycle work must not wait for client network probes.
                        if (services.GetService<WorkerProcessSupervisor>() is { } workers)
                            await workers.ReconcileConfigurationAsync(cycle.Token);
                        var desiredCategories = CategoryOwnershipHelper.GetQBitOnlyManagedCategories(config).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        if (services.GetService<QBitCategoryWorkerManager>() is { } categories
                            && (managedCategories == null || !managedCategories.SetEquals(desiredCategories)))
                        {
                            await categories.SyncWorkersWithConfigAsync();
                            managedCategories = desiredCategories;
                        }
                        var needsConnectionReconciliation = connectedSettings == null
                            || !Newtonsoft.Json.Linq.JToken.DeepEquals(connectedSettings, connectionSettings);
                        var connected = expected;
                        if (needsConnectionReconciliation)
                        {
                            // Retire changed endpoints before attempting any network connection.
                            await clients.ReconcileAsync(desired, connect: false, ct: cycle.Token);
                            connected = await clients.ReconcileAsync(desired, ct: cycle.Token);
                        }
                        cycle.Token.ThrowIfCancellationRequested();
                        if (connected < expected)
                        {
                            var unavailable = desired.Where(pair => !pair.Value.Disabled && pair.Value.Host != "CHANGE_ME"
                                && !clients.IsConnected(pair.Key)).Select(pair => pair.Key).ToArray();
                            var failures = (clients as QBittorrentConnectionManager)?.GetConnectionErrors();
                            var detail = string.Join("; ", unavailable.Select(id =>
                                $"{id}: {(failures != null && failures.TryGetValue(id, out var error) ? error : "client not connected")}"));
                            throw new ClientActivationException($"Configuration revision {revision}: {expected - connected} of {expected} enabled torrent clients unavailable. {detail}");
                        }
                        connectedSettings = connectionSettings;
                        reloader.Acknowledge("runtime", revision);
                        applied = revision;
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
                        reloader.Acknowledge("runtime", revision, ex is ClientActivationException
                            ? ex.Message
                            : $"Configuration revision {revision}: runtime update failed ({ex.GetType().Name}). Inspect server logs.");
                        if (changed.IsCancellationRequested) continue;
                        using var retry = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, changed);
                        try { await Task.Delay(TimeSpan.FromSeconds(5), retry.Token); }
                        catch (OperationCanceledException) when (changed.IsCancellationRequested && !stoppingToken.IsCancellationRequested) { }
                        continue;
                    }
                }
                await reloader.WaitForChangeAsync(applied, TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { reloader.ConfigReloaded -= UpdateLogging; }
    }
}
