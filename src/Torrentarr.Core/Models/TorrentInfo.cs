using Newtonsoft.Json;

namespace Torrentarr.Core.Models;

/// <summary>
/// Domain model for torrent information
/// </summary>
public class TorrentInfo
{
    public const string ManualIgnoreTag = TorrentTags.Ignored;
    public const string RecoveryHoldTag = "torrentarr-recovery-hold";

    public static bool IsReservedAutomationTag(string tag) =>
        TorrentTags.Equivalent(tag.Trim(), ManualIgnoreTag)
        || TorrentTags.Equivalent(tag.Trim(), RecoveryHoldTag);

    public bool IsAutomationExcluded() => Tags?.Split(',', StringSplitOptions.RemoveEmptyEntries)
        .Any(IsReservedAutomationTag) == true;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long ObservedAtUnixSeconds { get; set; }

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? NativeObservationStartedAt { get; set; }

    // Assigned by the registered client adapter, never accepted from client JSON.
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public string? EndpointBinding { get; set; }

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public string? ObservedRetirementState { get; set; }

    [JsonProperty("hash")]
    public string Hash { get; set; } = "";

    [JsonProperty("name")]
    public string Name { get; set; } = "";

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("progress")]
    public double Progress { get; set; }

    [JsonProperty("state")]
    public string State { get; set; } = "";

    [JsonProperty("has_metadata", NullValueHandling = NullValueHandling.Ignore), System.Text.Json.Serialization.JsonIgnore]
    public bool? ReportedHasMetadata { get; set; }

    [JsonProperty("category")]
    public string Category { get => _category ?? ""; set => _category = value; }
    private string? _category;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasObservedCategory => _category != null;

    [JsonProperty("ratio")]
    public double Ratio { get; set; }

    [JsonProperty("seeding_time")]
    public long SeedingTime { get; set; }

    [JsonProperty("added_on")]
    public long AddedOn { get; set; }

    [JsonProperty("completion_on")]
    public long CompletionOn { get; set; }

    [JsonProperty("save_path")]
    public string SavePath { get; set; } = "";

    [JsonProperty("tracker")]
    public string Tracker { get; set; } = "";

    [JsonProperty("uploaded", NullValueHandling = NullValueHandling.Ignore)]
    public long Uploaded { get => ObservedUploaded ?? 0; set => ObservedUploaded = value; }
    public bool ShouldSerializeUploaded() => ObservedUploaded.HasValue;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ObservedUploaded { get; private set; }

    [JsonProperty("downloaded")]
    public long Downloaded { get => ObservedDownloaded ?? 0; set => ObservedDownloaded = value; }
    public bool ShouldSerializeDownloaded() => ObservedDownloaded.HasValue;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ObservedDownloaded { get; private set; }

    [JsonProperty("tags")]
    public string Tags { get => _tags ?? ""; set => _tags = value; }
    private string? _tags;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasObservedTags => _tags != null;

    [JsonProperty("priority")]
    public int Priority { get; set; }

    /// <summary>
    /// The name of the TorrentClients key this torrent was fetched from (e.g. "qBit", "qBit-seedbox").
    /// Not from JSON — set by the code that fetches the torrent from a specific qBit client.
    /// </summary>
    [JsonIgnore]
    public string ClientInstanceId { get; set; } = "qBit";

    [JsonIgnore]
    // qBitrr compatibility alias; runtime code uses ClientInstanceId.
    public string QBitInstanceName
    {
        get => ClientInstanceId;
        set => ClientInstanceId = value;
    }

    [JsonProperty("content_path")]
    public string ContentPath { get; set; } = "";

    // Modern qBittorrent reports configured incomplete storage separately from final SavePath.
    [JsonProperty("download_path", NullValueHandling = NullValueHandling.Ignore), System.Text.Json.Serialization.JsonIgnore]
    public string? ReportedDownloadPath { get; set; }

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasVerifiedNoContentPath { get; set; }

    [JsonProperty("amount_left", NullValueHandling = NullValueHandling.Ignore)]
    public long AmountLeft { get => ObservedAmountLeft ?? 0; set => ObservedAmountLeft = value; }

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ObservedAmountLeft { get; private set; }
    public bool ShouldSerializeAmountLeft() => ObservedAmountLeft.HasValue;

    [JsonProperty("availability", NullValueHandling = NullValueHandling.Ignore)]
    public double Availability { get => ReportedAvailability ?? 0; set => ReportedAvailability = value; }
    public bool ShouldSerializeAvailability() => ReportedAvailability.HasValue;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public double? ReportedAvailability { get; private set; }

    [JsonProperty("eta")]
    public long Eta { get; set; }

    [JsonProperty("last_activity")]
    public long LastActivity { get; set; }

    [JsonProperty("auto_tmm")]
    public bool? AutoManaged { get; set; }

    [JsonProperty("super_seeding")]
    public bool SuperSeeding { get => _superSeeding ?? false; set => _superSeeding = value; }
    public bool ShouldSerializeSuperSeeding() => HasObservedSuperSeeding;
    private bool? _superSeeding;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasObservedSuperSeeding => _superSeeding.HasValue;

    [JsonProperty("private")]
    public bool? IsPrivate { get; set; }

    [JsonProperty("num_complete", NullValueHandling = NullValueHandling.Ignore)]
    public int CompletePeers { get => ObservedSeeders ?? 0; set => ObservedSeeders = value; }
    public bool ShouldSerializeCompletePeers() => ObservedSeeders.HasValue;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public int? ObservedSeeders { get; private set; }

    [JsonProperty("dlspeed", NullValueHandling = NullValueHandling.Ignore)]
    public long DownloadSpeed { get => ReportedDownloadSpeed ?? 0; set => ReportedDownloadSpeed = value; }
    public bool ShouldSerializeDownloadSpeed() => ReportedDownloadSpeed.HasValue;

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ReportedDownloadSpeed { get; private set; }
    [JsonProperty("upspeed", NullValueHandling = NullValueHandling.Ignore)]
    public long UploadSpeed { get => ReportedUploadSpeed ?? 0; set => ReportedUploadSpeed = value; }
    public bool ShouldSerializeUploadSpeed() => ReportedUploadSpeed.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ReportedUploadSpeed { get; private set; }
    [JsonProperty("num_seeds")]
    public int NumSeeds { get => ObservedConnectedSeeds ?? 0; set => ObservedConnectedSeeds = value; }
    public bool ShouldSerializeNumSeeds() => ObservedConnectedSeeds.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public int? ObservedConnectedSeeds { get; private set; }
    [JsonProperty("num_leechs")]
    public int NumLeechs { get => ObservedConnectedLeechers ?? 0; set => ObservedConnectedLeechers = value; }
    public bool ShouldSerializeNumLeechs() => ObservedConnectedLeechers.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public int? ObservedConnectedLeechers { get; private set; }
    [JsonProperty("num_incomplete")]
    public int IncompletePeers { get; set; }
    [JsonProperty("total_size", NullValueHandling = NullValueHandling.Ignore)]
    public long TotalSize { get => ObservedTotalSize ?? 0; set => ObservedTotalSize = value; }
    public bool ShouldSerializeTotalSize() => ObservedTotalSize.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ObservedTotalSize { get; private set; }
    [JsonProperty("time_active")]
    public long TimeActive { get; set; }
    [JsonProperty("ratio_limit", NullValueHandling = NullValueHandling.Ignore)]
    public double RatioLimit { get => ReportedRatioLimit ?? 0; set => ReportedRatioLimit = value; }
    public bool ShouldSerializeRatioLimit() => ReportedRatioLimit.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public double? ReportedRatioLimit { get; private set; }

    [JsonProperty("seeding_time_limit", NullValueHandling = NullValueHandling.Ignore)]
    public long SeedingTimeLimit { get => ReportedSeedingTimeLimit ?? 0; set => ReportedSeedingTimeLimit = value; }
    public bool ShouldSerializeSeedingTimeLimit() => ReportedSeedingTimeLimit.HasValue;
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public long? ReportedSeedingTimeLimit { get; private set; }

    [JsonProperty("inactive_seeding_time_limit")]
    public long? InactiveSeedingTimeLimit { get; set; }
    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public bool HasVerifiedNoInactiveSeedingTimeLimit { get; set; }

    [JsonProperty("max_ratio")]
    [System.Text.Json.Serialization.JsonIgnore]
    public double? EffectiveRatioLimit { get; set; }
    [JsonProperty("max_seeding_time")]
    [System.Text.Json.Serialization.JsonIgnore]
    public long? EffectiveSeedingTimeLimit { get; set; }
    [JsonProperty("max_inactive_seeding_time")]
    [System.Text.Json.Serialization.JsonIgnore]
    public long? EffectiveInactiveSeedingTimeLimit { get; set; }
    [JsonProperty("share_limit_action")]
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ShareLimitAction { get; set; }
    [JsonProperty("share_limits_mode")]
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ShareLimitsMode { get; set; }
    [JsonProperty("dl_limit")]
    public long DownloadLimit { get; set; }
    [JsonProperty("up_limit")]
    public long UploadLimit { get; set; }

    // Display counts include idle and queued seeds, without changing lifecycle policy.
    [JsonIgnore]
    public bool IsSeeding => State.ToLowerInvariant() is "uploading" or "stalledup" or "forcedup" or "queuedup" or "seeding";

    /// <summary>
    /// Check if torrent state indicates uploading/seeding.
    /// Matches qBitrr's is_uploading check.
    /// </summary>
    public bool IsUploading => !string.IsNullOrEmpty(State) && (
        State.Contains("uploading", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("stalledupload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("queuedupload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("pausedupload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("forcedupload", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Check if torrent state indicates downloading.
    /// Matches qBitrr's is_downloading check.
    /// </summary>
    public bool IsDownloading => !string.IsNullOrEmpty(State) && (
        State.Contains("downloading", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("stalleddownload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("queueddownload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("pauseddownload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("forceddownload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("metadata", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Check if torrent is stopped (not just paused).
    /// </summary>
    public bool IsStopped => !string.IsNullOrEmpty(State) && (
        State.Equals("stoppeddownload", StringComparison.OrdinalIgnoreCase) ||
        State.Equals("stoppedupload", StringComparison.OrdinalIgnoreCase) ||
        State.Contains("stopped", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Domain model for torrent tracker information
/// </summary>
public class TorrentTracker
{
    public static bool IsFailureStatus(int? status) => status is 4 or 5 or 6;

    [JsonProperty("next_announce")]
    public long? NextAnnounce { get; set; }

    [JsonProperty("min_announce")]
    public long? MinAnnounce { get; set; }

    [JsonProperty("url")]
    public string Url { get; set; } = "";

    [JsonProperty("status")]
    public int Status { get; set; }

    [JsonProperty("tier")]
    public int Tier { get; set; }

    [JsonProperty("num_peers")]
    public int NumPeers { get; set; }

    [JsonProperty("num_seeds")]
    public int NumSeeds { get; set; }

    [JsonProperty("num_leeches")]
    public int NumLeeches { get; set; }

    [JsonProperty("num_downloaded")]
    public int NumDownloaded { get; set; }

    [JsonProperty("msg")]
    public string Msg { get; set; } = "";
}
