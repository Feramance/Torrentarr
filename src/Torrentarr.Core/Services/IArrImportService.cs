using Torrentarr.Core.Models;

namespace Torrentarr.Core.Services;

/// <summary>Category arguments are resolved owner categories, not raw client subcategories.</summary>
public interface IArrImportService
{
    Task<ImportResult> TriggerImportAsync(
        string hash,
        string contentPath,
        string category,
        CancellationToken cancellationToken = default);

    Task<ImportResult> TriggerImportAsync(TorrentInfo torrent, string category, CancellationToken cancellationToken = default)
        => TriggerImportAsync(torrent.Hash, torrent.ContentPath, category, cancellationToken);

    Task<bool> IsImportedAsync(TorrentInfo torrent, string category, DateTimeOffset historySince, CancellationToken cancellationToken = default);

    Task ParkFailedTorrentAsync(TorrentInfo torrent, string category, bool blocklist, bool replace,
        CancellationToken ct = default) => Task.CompletedTask;
    Task ParkFailedTorrentAsync(TorrentInfo torrent, string category, bool blocklist, bool replace,
        TorrentRemovalIntent intent, CancellationToken ct = default) => Task.CompletedTask;

    Task ReconcileFailedTorrentMovesAsync(string category, CancellationToken ct = default) => Task.CompletedTask;

    Task ReconcilePreparedQueueAttributionAsync(string instance, CancellationToken ct = default) => Task.CompletedTask;

    Task ReconcileImportRescuesAsync(string category, CancellationToken ct = default) => Task.CompletedTask;

    Task<ImportRescueOutcome> TryRescueImportAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
        => Task.FromResult(ImportRescueOutcome.NotApplicable);

    Task MarkAsImportedAsync(string instanceId, string hash, IEnumerable<string> tags, CancellationToken cancellationToken = default);

    Task MarkAsImportedAsync(TorrentInfo torrent, IEnumerable<string> tags, CancellationToken cancellationToken = default)
        => MarkAsImportedAsync(torrent.ClientInstanceId, torrent.Hash, tags, cancellationToken);

    /// <summary>
    /// Check whether an Arr queue score fails an applicable custom-format threshold.
    /// A failed score is a removal candidate that still requires fresh evidence and policy checks.
    /// </summary>
    Task<bool> IsCustomFormatUnmetAsync(TorrentInfo expected, string category, CancellationToken cancellationToken = default);
    Task<bool> ConfirmCustomFormatUnmetAsync(TorrentInfo expected, string category, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>
    /// Blocklist a torrent in the Arr queue and trigger a re-search.
    /// Used by ReSearchStalled: removes from queue with blocklist=true so Arr re-searches.
    /// Matches qBitrr's process_entries + _process_failed_individual.
    /// </summary>
    Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
        => Task.CompletedTask;
    Task PrepareStalledBlocklistAsync(TorrentInfo torrent, string category, TorrentRemovalIntent intent, CancellationToken ct = default)
        => Task.CompletedTask;
    Task ProcessStalledBlocklistAsync(TorrentInfo torrent, string category, bool removed, CancellationToken ct = default)
        => Task.CompletedTask;

    Task<bool> VerifyInactiveForContentRejectionAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
        => Task.FromResult(false);

    Task PreparePostImportBlocklistAsync(TorrentInfo torrent, string category, CancellationToken ct = default)
        => Task.CompletedTask;
}

public enum ImportRescueOutcome { NotApplicable, Pending, Confirmed, Unconfirmed, PayloadChanged, ConfirmedSourceHeld }

public class ImportResult
{
    public bool Success { get; set; }
    public bool Deferred { get; set; }
    public bool RoutineDeferral { get; init; }
    public string Message { get; set; } = "";
    public int? CommandId { get; set; }
}
