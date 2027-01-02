namespace Torrentarr.Core.Services;

/// <summary>
/// Service for validating media files using ffprobe
/// </summary>
public interface IMediaValidationService
{
    /// <summary>
    /// Check if ffprobe is available
    /// </summary>
    bool IsFFprobeAvailable { get; }

    /// <summary>
    /// Validate a media file
    /// </summary>
    Task<MediaValidationResult> ValidateFileAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>True: recognized; false: inspected prefix could not identify media; null: inspection failed and may retry. None authorizes rejection.</summary>
    Task<bool?> RecognizePartialMediaAsync(string verifiedPrefixPath, CancellationToken cancellationToken = default)
        => Task.FromResult<bool?>(null);

    /// <summary>
    /// Download/update ffprobe binary
    /// </summary>
    Task<bool> UpdateFFprobeAsync(CancellationToken cancellationToken = default);
}

public class MediaValidationResult
{
    public string FilePath { get; set; } = "";
    public bool IsValid { get; set; }
    public bool IsMediaFile { get; set; }
    public string? Codec { get; set; }
    public string? Format { get; set; }
    public TimeSpan? Duration { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? ErrorMessage { get; set; }
    public FailureDiagnosis? Failure { get; set; }
}
