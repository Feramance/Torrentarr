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
