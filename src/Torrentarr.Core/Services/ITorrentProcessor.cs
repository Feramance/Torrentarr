namespace Torrentarr.Core.Services;

/// <summary>
/// Interface for torrent processing operations
/// </summary>
public interface ITorrentProcessor
{
    /// <summary>
    /// Process all torrents for a specific category
    /// </summary>
    Task ProcessTorrentsAsync(string category, CancellationToken cancellationToken = default);
    Task ProcessTorrentsAsync(string category, IReadOnlySet<string>? clientIds, CancellationToken cancellationToken = default);

    /// <summary>Retry only retired client observations without resolving the incomplete category cycle.</summary>
    Task ProcessDeferredTorrentsAsync(string category, IReadOnlySet<string> clientIds, CancellationToken cancellationToken = default);

    /// <summary>Verify the full category after a genuine failure without replacing it with an unavailable warning.</summary>
    Task ProcessRecoveryTorrentsAsync(string category, IReadOnlySet<string> clientIds, CancellationToken cancellationToken = default);

    Task<bool> HasUnresolvedProcessingFailureAsync(string category, CancellationToken cancellationToken = default);

    /// <summary>
    /// Process all special category torrents (failed, recheck)
    /// </summary>
    Task ProcessSpecialCategoriesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Process a single torrent by hash
    /// </summary>
    Task ProcessTorrentAsync(string hash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if torrent is ready for import to Arr
    /// </summary>
    Task<bool> IsReadyForImportAsync(string hash, string? qbitInstance = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Import completed torrent to Arr
    /// </summary>
    Task ImportTorrentAsync(string hash, string? qbitInstance = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Torrent processing statistics
/// </summary>
public class TorrentProcessingStats
{
    public int TotalTorrents { get; set; }
    public int Downloading { get; set; }
    public int Completed { get; set; }
    public int Seeding { get; set; }
    public int Failed { get; set; }
    public int Paused { get; set; }
    public int Imported { get; set; }
    public int Ignored { get; set; }
    public DateTime LastProcessed { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Torrent state enumeration matching qBittorrent states
/// </summary>
public enum TorrentState
{
    Unknown,
    Downloading,
    Uploading,
    StalledDownloading,
    StalledUploading,
    CheckingUploading,
    CheckingDownloading,
    PausedUploading,
    PausedDownloading,
    QueuedUploading,
    QueuedDownloading,
    ForcedUploading,
    ForcedDownloading,
    Allocating,
    Error,
    MissingFiles,
    Moving,
    ForcedMetaDL,
    CheckingResumeData,
    MetadataDownloading
}

/// <summary>A requested torrent inventory could not be inspected; this is not a successful empty scan.</summary>
public sealed class TorrentProcessingUnavailableException(string message, IReadOnlySet<string>? deferredClientIds = null, IReadOnlySet<string>? unavailableClientIds = null, IReadOnlySet<string>? retiredClientIds = null) : IOException(message)
{
    public IReadOnlySet<string>? DeferredClientIds { get; } = deferredClientIds;
    public IReadOnlySet<string>? RetiredClientIds { get; } = retiredClientIds ?? deferredClientIds;
    public IReadOnlySet<string>? UnavailableClientIds { get; } = unavailableClientIds;
}

/// <summary>A real processing failure can coexist with clients known unavailable before work began.</summary>
public sealed class TorrentProcessingMixedException(IReadOnlySet<string> unavailableClientIds, IEnumerable<Exception> errors)
    : AggregateException("Some torrent work could not be completed.", errors)
{
    public IReadOnlySet<string> UnavailableClientIds { get; } = unavailableClientIds;
}

/// <summary>An interrupted processing scope needs a fresh scan, not a failed or successful result.</summary>
public sealed class TorrentProcessingDeferredException(IReadOnlySet<string> clientIds, IReadOnlySet<string>? retiredClientIds = null)
    : Configuration.ConfigurationBusyException("Torrent processing deferred; a fresh scan is required.", transient: true)
{
    public IReadOnlySet<string> ClientIds { get; } = clientIds;
    public IReadOnlySet<string> RetiredClientIds { get; } = retiredClientIds ?? clientIds;

    public static string[] ClientIdsFrom(Exception error, bool retiredOnly = false)
        => (error is AggregateException aggregate ? aggregate.Flatten().InnerExceptions.AsEnumerable() : [error])
            .SelectMany(exception => exception switch
            {
                TorrentProcessingDeferredException deferred => (retiredOnly ? deferred.RetiredClientIds : deferred.ClientIds).AsEnumerable(),
                TorrentProcessingUnavailableException unavailable => (retiredOnly ? unavailable.RetiredClientIds : unavailable.DeferredClientIds)?.AsEnumerable() ?? [],
                _ => []
            }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static Exception ActualFailure(Exception error)
        => error is AggregateException aggregate && (error is TorrentProcessingMixedException || ClientIdsFrom(error).Length > 0)
            ? new AggregateException("Some torrent work could not be completed.", aggregate.Flatten().InnerExceptions
                .Where(exception => exception is not TorrentProcessingDeferredException))
            : error;
}
