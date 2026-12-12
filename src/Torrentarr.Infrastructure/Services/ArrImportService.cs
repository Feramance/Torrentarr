using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService : IArrImportService
{
    private readonly ILogger<ArrImportService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly TorrentarrDbContext _dbContext;
    private readonly ISearchExecutor _searchExecutor;
    private readonly IOperationalIssueReporter? _issues;
    private readonly SharedFileFilterService? _sharedFilters;
    private readonly ISeedingService? _seedingService;
    private readonly TimeProvider _rescueClock;

    public ArrImportService(
        ILogger<ArrImportService> logger,
        TorrentarrConfig config,
        ITorrentClientRegistry qbitManager,
        TorrentarrDbContext dbContext,
        ISearchExecutor? searchExecutor = null, IOperationalIssueReporter? issues = null, SharedFileFilterService? sharedFilters = null, TimeProvider? clock = null,
        ISeedingService? seedingService = null)
    {
        _logger = logger;
        _issues = issues;
        _sharedFilters = sharedFilters;
        _seedingService = seedingService;
        _rescueClock = clock ?? TimeProvider.System;
        _config = config;
        _qbitManager = qbitManager;
        _dbContext = dbContext;
        var coordinator = new DatabaseRestartCoordinator();
        _searchExecutor = searchExecutor ?? new SearchExecutor(NullLogger<SearchExecutor>.Instance, config, dbContext,
            new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, dbContext, coordinator, issues), coordinator, issues);
    }

    private OperationalIssueReport ImportIssue(string operation, string category, string hash) => new(
        "import." + operation, "automation", "Arr " + operation + " could not complete",
        "Import or replacement progress could not be confirmed; dependent work is held back.",
        "Check Arr connectivity, its queue, category ownership and application logs.",
        ArrInstance: CategoryOwnershipHelper.FindArrSectionForCategory(_config, category) ?? "", SubjectType: "torrent", SubjectId: hash.ToUpperInvariant(), Target: "logs");

    private async Task ObserveAsync(string operation, string category, string hash, bool success, CancellationToken ct, string? evidence = null, Exception? error = null)
    {
        if (_issues == null) return;
        var issue = ImportIssue(operation, category, hash);
        if (!success) issue = issue.WithFailure(error != null
            ? FailureDiagnostics.FromException(error, "Arr", operation)
            : FailureObservation.Current ?? FailureDiagnostics.Create("Arr", operation, "unknown"));
        if (success) await _issues.ResolveAsync(issue, ct); else await _issues.ReportAsync(issue.WithEvidence($"Operation={operation}; category={category}; torrent={hash}; {evidence ?? "Arr operation returned false without additional response details."}"), ct);
    }

    public async Task<ImportResult> TriggerImportAsync(
        string hash, string contentPath, string category, CancellationToken cancellationToken = default)
    {
        using var failureObservation = FailureObservation.Begin();
        var arr = _config.ArrInstances.Values.FirstOrDefault(instance => instance.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        if (arr == null) return new() { Message = $"No Arr instance configured for category {category}" };
        if (arr.Type.ToLowerInvariant() is not ("radarr" or "sonarr" or "lidarr" or "readarr"))
            return new() { Message = $"Unknown Arr type: {arr.Type}" };
        // Legacy callers must resolve the same explicit client identity as the processor.
        var torrent = await TorrentClientLookup.FindAsync(_qbitManager, hash, null, _logger, cancellationToken);
        if (torrent == null || ClientPathKey(torrent.ContentPath) != ClientPathKey(contentPath))
            return new() { Message = "Import requires one uniquely owned torrent and its current content path." };
        return await TriggerImportAsync(torrent, arr.Category, cancellationToken);
    }

    public async Task<bool> IsImportedAsync(TorrentInfo torrent, string category, DateTimeOffset historySince,
        CancellationToken cancellationToken = default)
    {
        using var failureObservation = FailureObservation.Begin();
        cancellationToken.ThrowIfCancellationRequested();
        var section = CategoryOwnershipHelper.FindArrSectionForCategory(_config, category);
        if (section == null || !_config.ArrInstances.TryGetValue(section, out var arr)) return false;

        try
        {
            var key = ImportPlanReceipt.Key(torrent);
            var previous = await _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key)
                .Select(row => row.Data).SingleOrDefaultAsync(cancellationToken);
            var receipt = previous == null ? null : ImportPlanReceipt.Parse(previous);
            if (receipt?.State == "pending") return false;
            if (receipt != null && receipt.AddedOn != torrent.AddedOn) receipt = null;
            var type = arr.Type.ToLowerInvariant();
            if (receipt != null && (receipt.Server != ArrActivityTracking.ServerKey(arr)
                || receipt.Instance != section || receipt.Type != type
                || ClientPathKey(receipt.ContentPath) != ClientPathKey(torrent.ContentPath)
                || ClientPathKey(receipt.SavePath) != ClientPathKey(torrent.SavePath))) return false;
            var evidence = new Torrentarr.Infrastructure.Database.Models.ArrActivityOperation
            {
                Type = type,
                DownloadId = torrent.Hash,
                SubmittedAt = historySince.ToUnixTimeSeconds()
            };
            var eventType = type is "lidarr" or "readarr" ? 8 : 3;
            var since = DateTimeOffset.FromUnixTimeSeconds(evidence.SubmittedAt);
            var history = await ArrActivityCollector.ReadAsync(arr,
                $"history/since?date={Uri.EscapeDataString(since.ToString("O"))}&eventType={eventType}", cancellationToken);
            var imported = history.Any(item => ArrActivityCollector.PositiveImport(item, evidence))
                && await IsImportQueueClearAsync(arr, type, torrent.Hash, cancellationToken);
            await ObserveAsync("history", category, torrent.Hash, true, cancellationToken);
            if (!imported || receipt == null || receipt.State == "confirmed") return imported;

            // A download-level history event cannot clear a partially imported pack.
            var ambiguousPaths = receipt.Files.SelectMany(file => new[] { file.OwnedPath, ClientPathKey(file.Path) }.Distinct())
                .Where(path => path.Length > 0).GroupBy(path => path).Any(group => group.Count() > 1);
            if (ambiguousPaths) return false;
            foreach (var file in receipt.Files.Where(file => file.State != "confirmed"))
            {
                if (!ConfirmExternalImportFile(history.OfType<JObject>(), evidence, file)) return false;
            }
            SetPlanState(receipt);
            return receipt.State == "confirmed" && await StoreImportPlanAsync(key, receipt, previous, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ObserveAsync("history", category, torrent.Hash, false, cancellationToken, DiagnosticText.Error(ex), error: ex);
            _logger.LogWarning("Could not verify Arr import history for {Category} and {Hash}", category, torrent.Hash);
            return false;
        }
    }

    private static async Task<bool> IsImportQueueClearAsync(ArrInstanceConfig arr, string type, string hash, CancellationToken ct)
    {
        bool Matches(string? downloadId) => string.Equals(downloadId, hash, StringComparison.OrdinalIgnoreCase);
        switch (type)
        {
            case "radarr":
                using (var client = new RadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify))
                    return !(await client.GetAllQueueAsync(ct)).Any(q => Matches(q.DownloadId));
            case "sonarr":
                using (var client = new SonarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify))
                    return !(await client.GetAllQueueAsync(ct)).Any(q => Matches(q.DownloadId));
            case "lidarr":
                using (var client = new LidarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify))
                    return !(await client.GetAllQueueAsync(ct)).Any(q => Matches(q.DownloadId));
            case "readarr":
                using (var client = new ReadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify))
                    return !(await client.GetAllQueueAsync(ct)).Any(q => Matches(q.DownloadId));
            default:
                return false;
        }
    }

    public async Task MarkAsImportedAsync(string instanceId, string hash, IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        using var failureObservation = FailureObservation.Begin();
        var client = _qbitManager.GetClient(instanceId);
        if (client == null || !client.Capabilities.Tags) return;
        var tagList = tags.SelectMany(TorrentTags.Split).Select(TorrentTags.Canonical).ToList();
        if (tagList.Count == 0) tagList.Add(TorrentTags.Imported);
        if (!await client.CreateTagsAsync(tagList, cancellationToken)
            || !await client.AddTagsAsync([hash], tagList, cancellationToken))
            _logger.LogWarning("Could not add import tags to torrent {Hash} on {Instance}", hash, instanceId);
    }

    /// <summary>
    /// Blocklist a torrent in the Arr queue (removeFromClient=false, blocklist=true).
    /// When <see cref="ArrInstanceConfig.ReSearch"/> is true, also fire Arr *Search for the media.
    /// </summary>
    public async Task<bool> BlocklistAndReSearchAsync(string hash, string category, CancellationToken cancellationToken = default)
    {
        using var failureObservation = FailureObservation.Begin();
        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["Operation"] = "BlocklistReplacement",
            ["TorrentHash"] = hash,
            ["TorrentCategory"] = category
        });
        var target = _config.ArrInstances.FirstOrDefault(p =>
            p.Value.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
        var arrInstance = target.Value;

        if (arrInstance == null)
        {
            _logger.LogWarning("No Arr instance for category {Category} — cannot blocklist", category);
            return false;
        }

        try
        {
            var downloadId = hash.ToUpperInvariant();
            var instanceName = _config.ArrInstances.First(kv => kv.Value == arrInstance).Key;
            if (arrInstance.ReSearch && await _dbContext.SonarrSearchRetries.AnyAsync(r => r.ArrInstance == instanceName && r.DownloadId == downloadId, cancellationToken))
            {
                _logger.LogDebug("Resuming persisted replacement intent for {Instance}; queue removal will follow the stored phase", instanceName);
                await SonarrRetryQueue.ExecuteAsync(_dbContext, _searchExecutor, instanceName, _logger, cancellationToken, arrInstance, _issues);
                return !await _dbContext.SonarrSearchRetries.AnyAsync(r => r.ArrInstance == instanceName && r.DownloadId == downloadId, cancellationToken);
            }

            var success = arrInstance.Type.ToLower() switch
            {
                "radarr" => await BlocklistRadarrAsync(arrInstance, downloadId, cancellationToken),
                "sonarr" => await BlocklistSonarrAsync(arrInstance, downloadId, cancellationToken),
                "lidarr" => await BlocklistLidarrAsync(arrInstance, downloadId, cancellationToken),
                "readarr" => await BlocklistReadarrAsync(arrInstance, downloadId, cancellationToken),
                _ => false
            };
            if (!arrInstance.ReSearch) await ObserveAsync("replacement", category, hash, success, cancellationToken);
            _logger.LogInformation("Blocklist/replacement result: type={Type}; reSearch={ReSearch}; completed={Completed}; removeFromClient=false", arrInstance.Type, arrInstance.ReSearch, success);
            return success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            await ObserveAsync("replacement", category, hash, false, cancellationToken, DiagnosticText.Error(ex), error: ex);
            _logger.LogError(ex, "Error blocklisting torrent {Hash} in {Category}", hash, category);
            return false;
        }
    }

    private async Task<bool> BlocklistRadarrAsync(ArrInstanceConfig config, string downloadId, CancellationToken ct)
    {
        var client = new RadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
        var queue = await client.GetAllQueueAsync(ct: ct);
        var record = queue.FirstOrDefault(r =>
            string.Equals(r.DownloadId, downloadId, StringComparison.OrdinalIgnoreCase));

        if (record == null)
        {
            _logger.LogDebug("Blocklist skipped: no matching Arr queue row for download {Hash}", downloadId);
            return false;
        }
        _logger.LogDebug("Blocklist queue match: queueId={QueueId}; reSearch={ReSearch}; removeFromClient=false", record.Id, config.ReSearch);

        if (!config.ReSearch) return await client.DeleteFromQueueAsync(record.Id, removeFromClient: false, blocklist: true, ct, skipRedownload: true);
        List<SearchCandidate> candidates = record.MovieId is int id ? [new SearchCandidate { ArrId = id, Type = "Movie", Reason = "Retry" }] : [];
        var instanceName = _config.ArrInstances.First(kv => kv.Value == config).Key;
        return await SonarrRetryQueue.StageAndExecuteAsync(_dbContext, _searchExecutor, instanceName, downloadId,
            candidates, config, _logger, _issues, ct);
    }

    private async Task<bool> BlocklistSonarrAsync(ArrInstanceConfig config, string downloadId, CancellationToken ct)
    {
        var client = new SonarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
        var queue = await client.GetAllQueueAsync(ct: ct);
        var records = queue.Where(r =>
            string.Equals(r.DownloadId, downloadId, StringComparison.OrdinalIgnoreCase)).ToList();

        if (records.Count == 0)
        {
            _logger.LogDebug("Blocklist skipped: no matching Sonarr queue rows for download {Hash}", downloadId);
            return false;
        }
        _logger.LogDebug("Blocklist queue match: rows={Count}; queueIds={QueueIds}; reSearch={ReSearch}; removeFromClient=false", records.Count, string.Join(",", records.Select(r => r.Id)), config.ReSearch);

        if (!config.ReSearch)
        {
            var succeeded = true;
            foreach (var id in records.Select(r => r.Id).Distinct())
                if (!await client.DeleteFromQueueAsync(id, removeFromClient: false, blocklist: true, ct, skipRedownload: true))
                    succeeded = false;
            return succeeded;
        }

        // A download may produce several queue rows, all removed by ConfirmBlocklistAsync.
        // Stage every affected episode before deleting any of them.
        var candidates = records
            .SelectMany(r => r.EpisodeIds.Where(id => id > 0).Select(id => new SearchCandidate
            {
                ArrId = id,
                SeriesId = r.SeriesId,
                Type = "Episode",
                Reason = "Retry"
            }))
            .DistinctBy(c => c.ArrId)
            .ToList();

        var unidentified = records.Where(r => !r.EpisodeIds.Any(id => id > 0)).ToList();
        if (unidentified.Count > 0)
        {
            // The retry planner deduplicates on ArrId; multiple ArrId=0 series
            // fallbacks would collapse and lose replacement intent.
            var seriesIds = unidentified.Where(r => r.SeriesId is > 0)
                .Select(r => r.SeriesId!.Value).Distinct().ToList();
            if (!config.Search.SearchBySeries.Equals("series", StringComparison.OrdinalIgnoreCase) ||
                seriesIds.Count != 1 || unidentified.Any(r => r.SeriesId is not > 0))
                throw new IOException("Cannot preserve replacement intent for all Sonarr queue rows; blocklisting was skipped.");

            candidates.Add(new SearchCandidate
            {
                SeriesId = seriesIds[0],
                Type = "Episode",
                Reason = "Retry"
            });
        }

        var instanceName = _config.ArrInstances.First(kv => kv.Value == config).Key;
        return await SonarrRetryQueue.StageAndExecuteAsync(_dbContext, _searchExecutor, instanceName, downloadId,
            candidates, config, _logger, _issues, ct);
    }

    private async Task<bool> BlocklistLidarrAsync(ArrInstanceConfig config, string downloadId, CancellationToken ct)
    {
        var client = new LidarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
        var queue = await client.GetAllQueueAsync(ct: ct);
        var record = queue.FirstOrDefault(r =>
            string.Equals(r.DownloadId, downloadId, StringComparison.OrdinalIgnoreCase));

        if (record == null)
        {
            _logger.LogDebug("Blocklist skipped: no matching Arr queue row for download {Hash}", downloadId);
            return false;
        }
        _logger.LogDebug("Blocklist queue match: queueId={QueueId}; reSearch={ReSearch}; removeFromClient=false", record.Id, config.ReSearch);

        if (!config.ReSearch) return await client.DeleteFromQueueAsync(record.Id, removeFromClient: false, blocklist: true, ct, skipRedownload: true);
        List<SearchCandidate> candidates = record.AlbumId is int id ? [new SearchCandidate { ArrId = id, Type = "Album", Reason = "Retry" }] : [];
        var instanceName = _config.ArrInstances.First(kv => kv.Value == config).Key;
        return await SonarrRetryQueue.StageAndExecuteAsync(_dbContext, _searchExecutor, instanceName, downloadId,
            candidates, config, _logger, _issues, ct);
    }

    private async Task<bool> BlocklistReadarrAsync(ArrInstanceConfig config, string downloadId, CancellationToken ct)
    {
        var client = new ReadarrClient(config.URI, config.APIKey, config.SkipTLSVerify);
        var queue = await client.GetAllQueueAsync(ct: ct);
        var record = queue.FirstOrDefault(r =>
            string.Equals(r.DownloadId, downloadId, StringComparison.OrdinalIgnoreCase));

        if (record == null)
        {
            _logger.LogDebug("Blocklist skipped: no matching Arr queue row for download {Hash}", downloadId);
            return false;
        }
        _logger.LogDebug("Blocklist queue match: queueId={QueueId}; reSearch={ReSearch}; removeFromClient=false", record.Id, config.ReSearch);

        if (!config.ReSearch) return await client.DeleteFromQueueAsync(record.Id, removeFromClient: false, blocklist: true, ct, skipRedownload: true);
        List<SearchCandidate> candidates = record.BookId is int book ? [new SearchCandidate { ArrId = book, Type = "Book", Reason = "Retry" }]
            : record.AuthorId is int author ? [new SearchCandidate { ArrId = author, AuthorId = author, Type = "Author", Reason = "Retry" }] : [];
        var instanceName = _config.ArrInstances.First(kv => kv.Value == config).Key;
        return await SonarrRetryQueue.StageAndExecuteAsync(_dbContext, _searchExecutor, instanceName, downloadId,
            candidates, config, _logger, _issues, ct);
    }

    internal static (string Kind, int Id)? ResolveReadarrReSearch(int? bookId, int? authorId)
    {
        if (bookId is int book)
            return ("book", book);
        if (authorId is int author)
            return ("author", author);
        return null;
    }

    /// <summary>
    /// Preserve source files until HnR clearance permits the configured import mode.
    /// Null/blank means the per-Arr TOML key was omitted — use Settings, not Auto.
    /// </summary>
    internal async Task<string> ResolveProtectedImportModeAsync(TorrentInfo torrent, ArrInstanceConfig instance, CancellationToken ct)
    {
        var mode = ResolveImportMode(instance, _config.Settings);
        if (instance.Torrent.RescueBlockedImports || mode.Equals("Copy", StringComparison.OrdinalIgnoreCase) || _seedingService == null)
            return "Copy";
        try
        {
            return await _seedingService.HnrAllowsDeleteAsync(torrent, "import source preservation", ct) ? mode : "Copy";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Import will preserve source files for {Hash}: tracker clearance is unavailable", torrent.Hash);
            return "Copy";
        }
    }

    internal static string ResolveImportMode(ArrInstanceConfig instance, SettingsConfig settings)
    {
        var perArr = instance.ImportMode?.Trim();
        if (!string.IsNullOrEmpty(perArr))
            return perArr;

        var global = settings.ImportMode?.Trim();
        if (!string.IsNullOrEmpty(global))
            return global;

        return "Auto";
    }
}
