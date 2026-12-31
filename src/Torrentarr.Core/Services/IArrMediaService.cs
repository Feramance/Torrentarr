namespace Torrentarr.Core.Services;

public interface IArrMediaService
{
    Task<SearchResult> SearchMissingMediaAsync(string category, CancellationToken cancellationToken = default);

    Task<SearchResult> SearchQualityUpgradesAsync(string category, CancellationToken cancellationToken = default);

    Task<SearchResult> SearchMissingMediaAsync(string category, DateTimeOffset? deadline, CancellationToken cancellationToken)
        => SearchMissingMediaAsync(category, cancellationToken);

    Task<SearchResult> SearchQualityUpgradesAsync(string category, DateTimeOffset? deadline, CancellationToken cancellationToken)
        => SearchQualityUpgradesAsync(category, cancellationToken);

    Task<List<WantedMedia>> GetWantedMediaAsync(string category, CancellationToken cancellationToken = default);

    Task<QualityUpgradeResult> GetCustomFormatUnmetMediaAsync(string category, CancellationToken cancellationToken = default);
}

[Flags]
public enum SearchPhase
{
    None = 0, Preparation = 1, RetryQueue = 2, Catalog = 4, Metadata = 8,
    Requests = 16, Reset = 32, Missing = 64, Upgrade = 128, Finalization = 256
}

public class SearchResult
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool BudgetExhausted { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CapacityUnavailable { get; set; }
    public int ItemsSearched { get; set; }
    public int SearchesTriggered { get; set; }
    public List<int> SearchedIds { get; set; } = new();
    [System.Text.Json.Serialization.JsonIgnore]
    public List<SearchCandidate>? RetryCandidates { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OnlyRetryResolutionFailed { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CandidateRejected { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public int HeldSubmissions { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public SearchDispatchFailureBinding? SearchDispatchFailure { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public List<SearchDispatchAcceptance> AcceptedDispatches { get; } = [];
    public List<string> Errors { get; set; } = new();
    public DateTime SearchTime { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// True when this tick drained the candidate list (qBitrr loop_completed).
    /// False when SearchLimit/active-command cap left work queued, or the run was cancelled.
    /// </summary>
    public bool LoopCompleted { get; set; }
}

public sealed record SearchDispatchAcceptance(string SubjectId, string EndpointBinding, bool FreshDispatch = false);

public class WantedMedia
{
    public int Id { get; set; }
    public int ArrId { get; set; }
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public string Quality { get; set; } = "";
    public int Year { get; set; }
    public int SeriesId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public int ArtistId { get; set; }
    public int AuthorId { get; set; }
    public DateTime Added { get; set; }
    public bool Monitored { get; set; }
}

public class QualityUpgradeResult
{
    public List<CustomFormatUnmetItem> UnmetMedia { get; set; } = new();
    public int TotalUnmet => UnmetMedia.Count;
}

public class CustomFormatUnmetItem
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public int CurrentCustomFormatScore { get; set; }
    public int MinCustomFormatScore { get; set; }
    public int QualityProfileId { get; set; }
    public string QualityProfileName { get; set; } = "";
    public string FilePath { get; set; } = "";
    public int? SeriesId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public int? ArtistId { get; set; }
    public int? AuthorId { get; set; }
}
