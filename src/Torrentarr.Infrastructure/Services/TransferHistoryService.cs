using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public sealed record TransferBucket(DateTimeOffset Timestamp, double? DownloadRate, double? UploadRate, int Samples, int ExpectedSamples);
public sealed record TransferSeries(string Instance, List<TransferBucket> Points);
public sealed record TransferHistoryResponse(string Range, int BucketMinutes, DateTimeOffset GeneratedAt, List<TransferSeries> Series);

/// <summary>Transfer observations follow each client scan interval; persisted history uses minute buckets.</summary>
public sealed class TransferHistoryCollector(
    IServiceScopeFactory scopes, TorrentarrConfig config, ITorrentClientRegistry registry,
    ILogger<TransferHistoryCollector> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<string, (string Binding, DateTimeOffset At)> _lastAttempt = new(StringComparer.OrdinalIgnoreCase);
    private long _lastPruneMinute = long.MinValue;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        do
        {
            try { await CollectAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (ConfigurationBusyException) { logger.LogDebug("Transfer history collection deferred while waiting for current configuration"); }
            catch (Exception ex) { logger.LogWarning(ex, "Transfer history collection failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task CollectAsync(CancellationToken ct)
    {
        using var configuration = config.BeginOperation();
        var now = Clock.GetUtcNow();
        var minute = now.ToUnixTimeSeconds() / 60;
        var clients = config.GetAllTorrentClients();
        foreach (var name in _lastAttempt.Keys)
            if (!clients.TryGetValue(name, out var settings) || settings.Disabled) _lastAttempt.TryRemove(name, out _);
        var due = new List<(string Name, ITorrentClient Client, string Binding)>();
        foreach (var (name, settings) in clients.ToArray())
        {
            if (settings.Disabled || registry.GetClient(name) is not { } client) continue;
            var binding = TransferHistoryApi.EndpointBinding(settings);
            if (_lastAttempt.TryGetValue(name, out var last) && last.Binding == binding
                && (settings.TorrentScanIntervalSeconds >= 60
                    ? last.At.ToUnixTimeSeconds() / 60 == minute
                    : now - last.At < TimeSpan.FromSeconds(Math.Max(1, settings.TorrentScanIntervalSeconds)))) continue;
            due.Add((name, client, binding));
        }

        var samples = new ConcurrentQueue<(TransferSample Sample, ITorrentClient Client)>();
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (entry, cancellationToken) =>
            {
                try
                {
                    var started = Clock.GetUtcNow();
                    _lastAttempt[entry.Name] = (entry.Binding, started);
                    var requestMinute = started.ToUnixTimeSeconds() / 60;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var transfer = await entry.Client.GetTransferInfoAsync(timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    if (transfer == null || transfer.DownloadSpeed < 0 || transfer.UploadSpeed < 0) return;
                    samples.Enqueue((new TransferSample
                    {
                        ClientInstance = entry.Name,
                        EndpointBinding = entry.Binding,
                        Minute = requestMinute,
                        DownloadRate = transfer.DownloadSpeed,
                        UploadRate = transfer.UploadSpeed
                    }, entry.Client));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { logger.LogDebug(ex, "Transfer history unavailable for {Client}", entry.Name); }
            });

        // Do not publish observations collected under a name that was renamed in flight.
        if (!config.IsOperationCurrent()) return;
        ct.ThrowIfCancellationRequested();
        var pruneDue = _lastPruneMinute == long.MinValue || minute - _lastPruneMinute >= 60;
        if (samples.IsEmpty && !pruneDue) return;
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        if (!config.IsOperationCurrent()) return;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        ClientIdentityQuery.Prepare(db);
        foreach (var (sample, client) in samples)
        {
            if (!ReferenceEquals(registry.GetClient(sample.ClientInstance), client)
                || config.GetLatestTorrentClient(sample.ClientInstance) is not { Disabled: false } settings
                || TransferHistoryApi.EndpointBinding(settings) != sample.EndpointBinding) continue;
            if (!await db.TransferSamples.AnyAsync(s => s.EndpointBinding == sample.EndpointBinding && s.Minute == sample.Minute
                && ClientIdentityQuery.Matches(s.ClientInstance, sample.ClientInstance), ct))
                db.TransferSamples.Add(sample);
        }
        await db.SaveChangesAsync(ct);
        if (pruneDue)
        {
            var oldestMinute = minute / TransferHistoryApi.WeekBucketMinutes * TransferHistoryApi.WeekBucketMinutes - TransferHistoryApi.WeekMinutes;
            await db.TransferSamples.Where(s => s.Minute < oldestMinute).ExecuteDeleteAsync(ct);
            _lastPruneMinute = minute;
        }
    }
}

public static class TransferHistoryApi
{
    internal const int WeekBucketMinutes = 30;
    internal const int WeekMinutes = 7 * 24 * 60;

    internal static string EndpointBinding(TorrentClientInstanceConfig settings) => TagAssignmentCommands.Scope(
        System.Text.Json.JsonSerializer.Serialize(new { settings.Type, settings.Host, settings.Port }));

    public static void MapTransferHistory(this IEndpointRouteBuilder app)
    {
        app.MapGet("/web/statistics/catalog", async (string kind, string? instance,
            TorrentarrConfig config, CatalogRollupService rollups, TorrentarrDbContext db, CancellationToken ct) =>
        {
            if (kind is not ("radarr" or "sonarr" or "lidarr" or "readarr"))
                return Results.BadRequest(new { error = "Unknown catalog kind" });
            var keys = config.ArrInstances.Where(a => a.Value.Type == kind &&
                (string.IsNullOrEmpty(instance) || instance == "aggregate" || a.Key.Equals(instance, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(a => ArrCatalogIdentity.QueryKeys(config, a.Key)).Distinct().ToList();
            if (!string.IsNullOrEmpty(instance) && instance != "aggregate" && keys.Count == 0)
                return Results.BadRequest(new { error = "Unknown catalog instance" });
            CatalogRollupService.Counts counts;
            int total;
            string unit;
            switch (kind)
            {
                case "radarr":
                    (counts, total) = await rollups.GetRadarrRollupsAsync(keys, ct); unit = "movies"; break;
                case "sonarr":
                    (counts, _) = await rollups.GetSonarrRollupsAsync(keys, ct);
                    total = await db.Episodes.CountAsync(e => keys.Contains(e.ArrInstance), ct); unit = "episodes"; break;
                case "lidarr":
                    (counts, total, _) = await rollups.GetLidarrRollupsAsync(keys, ct); unit = "albums"; break;
                default:
                    (counts, total) = await rollups.GetReadarrRollupsAsync(keys, ct); unit = "books"; break;
            }
            return Results.Ok(new { unit, total, counts.Available, counts.Monitored, counts.Missing });
        });
        app.MapGet("/web/statistics/transfers", async (string? instance, string? range,
            TorrentarrConfig config, TorrentarrDbContext db, CancellationToken ct) =>
        {
            range ??= "24h";
            if (range is not ("1h" or "24h" or "7d"))
                return Results.BadRequest(new { error = "range must be 1h, 24h, or 7d" });
            using var configuration = config.BeginOperation();
            var configuredClients = config.GetAllTorrentClients();
            var clients = configuredClients.Where(c => !c.Value.Disabled)
                .ToDictionary(c => c.Key, c => EndpointBinding(c.Value));
            if (!string.IsNullOrEmpty(instance) &&
                (!instance.Equals("all", StringComparison.OrdinalIgnoreCase) || configuredClients.ContainsKey(instance)))
            {
                var match = clients.Keys.FirstOrDefault(n => n.Equals(instance, StringComparison.OrdinalIgnoreCase));
                if (match == null) return Results.BadRequest(new { error = "Unknown client instance" });
                clients = new() { [match] = clients[match] };
            }
            return Results.Ok(await QueryAsync(db, clients, range, DateTimeOffset.UtcNow, ct));
        });
    }

    public static async Task<TransferHistoryResponse> QueryAsync(TorrentarrDbContext db,
        IReadOnlyDictionary<string, string> clients, string range, DateTimeOffset now, CancellationToken ct = default)
    {
        var (minutes, bucket) = range switch
        {
            "1h" => (60, 1),
            "24h" => (1440, 5),
            "7d" => (WeekMinutes, WeekBucketMinutes),
            _ => throw new ArgumentOutOfRangeException(nameof(range))
        };
        // Use completed wall-clock buckets so the expected coverage is unambiguous.
        var end = now.ToUnixTimeSeconds() / 60 / bucket * bucket;
        var start = end - minutes;
        var names = clients.Keys.ToList();
        var bindings = clients.Values.Where(b => b.Length != 0).Distinct().ToList();
        var canonical = clients.ToDictionary(pair => pair.Key, pair => (Name: pair.Key, Binding: pair.Value), StringComparer.OrdinalIgnoreCase);
        // The minute ordering lets us resolve case-variant duplicates before aggregating, without
        // retaining an entire week's minute rows and their second grouping in memory.
        var rows = db.TransferSamples.AsNoTracking().Where(s => bindings.Contains(s.EndpointBinding)
            && s.Minute >= start && s.Minute < end).OrderBy(s => s.Minute).AsAsyncEnumerable();
        var byMinute = new Dictionary<string, TransferSample>();
        var totals = names.ToDictionary(name => name, _ => new (double Download, double Upload, int Count)[minutes / bucket]);
        long? observedMinute = null;
        void FlushMinute()
        {
            if (observedMinute is not { } minute) return;
            var index = (int)((minute / bucket * bucket - start) / bucket);
            if ((uint)index >= (uint)(minutes / bucket)) { byMinute.Clear(); return; }
            foreach (var (name, sample) in byMinute)
            {
                ref var total = ref totals[name][index];
                total.Download += sample.DownloadRate;
                total.Upload += sample.UploadRate;
                total.Count++;
            }
            byMinute.Clear();
        }
        await foreach (var row in rows.WithCancellation(ct))
        {
            if (observedMinute != row.Minute)
            {
                FlushMinute();
                observedMinute = row.Minute;
            }
            // Apply the registry's exact Unicode identity semantics, not SQLite NOCASE.
            if (!canonical.TryGetValue(row.ClientInstance, out var client) || client.Binding != row.EndpointBinding) continue;
            // Old case-variant duplicates represent one observation, not extra minute coverage.
            if (!byMinute.TryGetValue(client.Name, out var prior) || row.ClientInstance == client.Name
                || prior.ClientInstance != client.Name && string.CompareOrdinal(row.ClientInstance, prior.ClientInstance) < 0)
                byMinute[client.Name] = row;
        }
        FlushMinute();
        var series = names.Select(name => new TransferSeries(name,
            totals[name].Select((total, i) => new TransferBucket(DateTimeOffset.FromUnixTimeSeconds((start + i * bucket) * 60),
                total.Count == 0 ? null : total.Download / total.Count,
                total.Count == 0 ? null : total.Upload / total.Count, total.Count, bucket)).ToList())).ToList();
        return new(range, bucket, now, series);
    }
}
