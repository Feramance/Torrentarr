using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public sealed class ScheduledArrBlocklistClearService(
    TorrentarrConfig config,
    IServiceScopeFactory scopes,
    IConfigReloader reloader,
    ILogger<ScheduledArrBlocklistClearService> logger) : BackgroundService
{
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var revision = config.LatestRevision;
                await RunDueAsync(DateTimeOffset.UtcNow, stoppingToken, waitForExecution: false);
                var now = DateTimeOffset.UtcNow;
                var delay = TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute);
                await reloader.WaitForChangeAsync(revision, delay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            Task[] pending;
            lock (_running) pending = _running.Values.ToArray();
            await Task.WhenAll(pending);
        }
    }

    internal async Task RunDueAsync(DateTimeOffset now, CancellationToken ct = default, bool waitForExecution = true)
    {
        var utc = now.UtcDateTime;
        var minute = new DateTimeOffset(utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMinute)), TimeSpan.Zero);
        long revision;
        List<(string Instance, string Target)> due;
        using (config.BeginOperation())
        {
            revision = config.Revision;
            due = config.ArrInstances.Where(pair => IsDue(pair.Value, minute))
                .Select(pair => (pair.Key, TargetKey(pair.Value))).ToList();
        }

        var admitted = new List<Task>();
        lock (_running)
        {
            foreach (var target in _running.Where(pair => pair.Value.IsCompleted).Select(pair => pair.Key).ToArray())
                _running.Remove(target);

            foreach (var (instance, target) in due)
            {
                if (_running.ContainsKey(target)) continue;
                var task = Task.Run(() => RunAsync(instance, target, minute, revision, ct));
                _running.Add(target, task);
                admitted.Add(task);
            }
        }
        if (waitForExecution) await Task.WhenAll(admitted);
    }

    private static bool IsDue(ArrInstanceConfig arr, DateTimeOffset minute) =>
        arr.Managed && arr.ClearBlocklistEnabled
        && arr.Type is "radarr" or "sonarr" or "lidarr" or "readarr"
        && !string.IsNullOrWhiteSpace(arr.URI) && arr.URI != "CHANGE_ME"
        && !string.IsNullOrWhiteSpace(arr.APIKey) && arr.APIKey != "CHANGE_ME"
        && CronSchedule.IsValid(arr.ClearBlocklistCron) && CronSchedule.Matches(arr.ClearBlocklistCron, minute.UtcDateTime);

    // The blocklist belongs to the remote Arr server, even if it is configured under multiple names.
    private static string TargetKey(ArrInstanceConfig arr) => $"arr-blocklist-clear|{arr.Type}|{ArrActivityTracking.ServerKey(arr)}";

    private async Task RunAsync(string instance, string target, DateTimeOffset minute, long revision, CancellationToken ct)
    {
        var completed = 0;
        var claimed = false;
        var name = DiagnosticText.Safe(instance);
        try
        {
            using var operation = config.BeginOperation();
            if (config.Revision != revision || !config.ArrInstances.TryGetValue(instance, out var arr) || !IsDue(arr, minute)) return;
            using var cycle = config.BeginCycle(ct);
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            claimed = await SqliteWriteRetry.RunAsync(db, "claim scheduled blocklist clear", token =>
            {
                using var admission = ConfigMutationGuard.EnterActionAdmission(token);
                using var transaction = db.Database.BeginTransaction();
                var claim = minute.ToString("O");
                if (string.CompareOrdinal(MaintenancePersistence.Read<ScanCursor>(db, target).Position, claim) >= 0)
                    return Task.FromResult(false);
                MaintenancePersistence.Write(db, target, new ScanCursor { Position = claim });
                transaction.Commit();
                return Task.FromResult(true);
            }, cycle.Token, logger, instance: instance);
            if (!claimed) return;

            logger.LogInformation("Clearing scheduled Arr blocklist for {Instance}", name);
            using var client = new ArrBlocklistClient(arr);
            var ids = await client.GetIdsAsync(cycle.Token);
            foreach (var batch in ids.Chunk(ArrBlocklistClient.BatchSize))
            {
                cycle.Token.ThrowIfCancellationRequested();
                if (!config.IsOperationCurrent())
                    throw new ConfigurationBusyException("Configuration changed before the blocklist clear could continue.");
                await client.DeleteBatchAsync(batch, cycle.Token);
                completed += batch.Length;
            }
            logger.LogInformation("Scheduled Arr blocklist clear for {Instance} completed: {Count} entries removed", name, completed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (claimed) logger.LogInformation("Scheduled Arr blocklist clear for {Instance} stopped after {Count} confirmed entries", name, completed);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Scheduled Arr blocklist clear for {Instance} interrupted after {Count} confirmed entries: {Error}",
                name, completed, DiagnosticText.Error(ex));
        }
    }
}
