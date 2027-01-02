using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Service for validating media files using ffprobe.
/// Supports downloading and updating ffprobe binary automatically.
/// </summary>
public class MediaValidationService : IMediaValidationService
{
    private readonly ILogger<MediaValidationService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly IOperationalIssueReporter? _issues;
    private readonly string _ffprobePath;
    private readonly string _ffprobeVersionPath;
    internal static string ProbeDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "torrentarr");
    internal static string ProbeExecutableName => OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
    internal const string ProbeVersionName = "ffprobe_info.json";
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".avi", ".mov", ".wmv", ".flv", ".webm", ".m2ts", ".ts", ".vob", ".mpg", ".mpeg",
        ".m4v", ".mts", ".m2v", ".ogm", ".ogv", ".3gp", ".3g2", ".asf", ".avc", ".divx", ".dv", ".dvr-ms",
        ".fli", ".mk3d", ".nsv", ".nuv", ".pva", ".qt", ".rm", ".rmvb", ".svq3", ".ty", ".viv", ".vp3", ".wtv", ".xvid", ".bivx"
    };
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".aac", ".ogg", ".m4a", ".wma", ".opus", ".aiff", ".alac", ".ape", ".dsf",
        ".dff", ".wv", ".wavpack", ".mp2", ".m4b", ".m4p", ".mp4a", ".oga", ".aif", ".aifc", ".vorbis"
    };

    // Only self-contained demuxers may read an untrusted native payload. Playlist/manifest
    // formats (concat, HLS, SDP, DASH, image sequences, scripts) can open other paths.
    // Unsupported formats remain an inconclusive probe, never deletion evidence.
    private const string SelfContainedDemuxers = "matroska,webm,mov,mp4,m4a,3gp,3g2,mj2,avi,asf,flv,ogg,mpegts,mpegtsraw,mpeg,mpegvideo,h264,hevc,m4v,mjpeg,dv,flic,nsv,nuv,pva,rm,ty,vivo,wtv,"
        + "aac,ac3,eac3,dts,dtshd,flac,mp3,wav,aiff,ape,dsf,iff,wv,amr,au,caf,tta,"
        + "png_pipe,jpeg_pipe,bmp_pipe,tiff_pipe,webp_pipe,gif,apng,ico";

    internal static bool RequiresProbe(string path) => VideoExtensions.Contains(Path.GetExtension(path)) || AudioExtensions.Contains(Path.GetExtension(path));

    public bool IsFFprobeAvailable => File.Exists(_ffprobePath);

    public MediaValidationService(
        ILogger<MediaValidationService> logger,
        TorrentarrConfig config, IOperationalIssueReporter? issues = null)
        : this(logger, config, GetAppDataPath(), issues)
    {
    }

    internal MediaValidationService(ILogger<MediaValidationService> logger, TorrentarrConfig config,
        string appDataPath, IOperationalIssueReporter? issues = null)
    {
        _logger = logger;
        _config = config;
        _issues = issues;

        _ffprobePath = Path.Combine(appDataPath, ProbeExecutableName);
        _ffprobeVersionPath = Path.Combine(appDataPath, ProbeVersionName);
    }

    public async Task<MediaValidationResult> ValidateFileAsync(string filePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new MediaValidationResult { FilePath = filePath };

        if (!IsFFprobeAvailable)
        {
            result.Failure = FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution");
            if (_issues != null) await _issues.ReportAsync(ProbeIssue.WithFailure(result.Failure).WithEvidence($"Required executable={_ffprobePath}; available={IsFFprobeAvailable}; affected media file={filePath}. Enable ffprobe auto-update or install an executable at the expected path."), cancellationToken);
            result.IsValid = true;
            result.ErrorMessage = "ffprobe not available";
            _logger.LogTrace("ffprobe not available, skipping validation for {File}", filePath);
            return result;
        }

        if (!File.Exists(filePath))
        {
            result.IsValid = false;
            result.ErrorMessage = "File not found";
            await ReportValidationFailureAsync(result, FailureDiagnostics.Create("storage", "read media", "storage-access"), cancellationToken);
            return result;
        }

        if (filePath.EndsWith(".!qB", StringComparison.OrdinalIgnoreCase))
        {
            result.IsValid = false;
            result.ErrorMessage = "File still downloading";
            _logger.LogTrace("File still downloading: {File}", filePath);
            return result;
        }

        var extension = Path.GetExtension(filePath);
        if (ArrSectionHelper.IsEbookOrComicExtension(extension))
        {
            result.IsValid = true;
            result.IsMediaFile = false;
            _logger.LogTrace("Skipping ffprobe for ebook/comic file: {File}", filePath);
            return result;
        }

        if (!RequiresProbe(filePath))
        {
            result.IsValid = true;
            result.IsMediaFile = false;
            _logger.LogTrace("File is not a media file: {File}", filePath);
            return result;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(1));
            var probeResult = await RunFFprobeAsync(filePath, timeout.Token);

            if (probeResult == null)
            {
                result.IsValid = false;
                result.ErrorMessage = "ffprobe returned no output";
                await ReportValidationFailureAsync(result, FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution"), cancellationToken);
                return result;
            }

            var stream = RecognizedStream(probeResult, extension);
            if (stream == null)
            {
                result.ErrorMessage = "File contains no usable stream of the expected media type.";
                await ReportValidationFailureAsync(result, FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected"), cancellationToken);
                return result;
            }
            result.IsValid = true;
            result.IsMediaFile = true;
            result.Format = probeResult.Format?.FormatName;
            result.Duration = ParseDuration(probeResult.Format?.Duration);
            result.Codec = stream.CodecName;
            result.Width = stream.Width;
            result.Height = stream.Height;

            if (_issues != null) await _issues.ResolveAsync(ProbeIssue, cancellationToken);
            if (_issues != null) await _issues.ResolveAsync(FileIssue(filePath), cancellationToken);
            _logger.LogTrace("Validated media file: {File} (Format: {Format}, Duration: {Duration})",
                filePath, result.Format, result.Duration);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            result.IsValid = false;
            result.ErrorMessage = ex.Message;
            var failure = FailureDiagnostics.FromException(ex, "ffprobe", "validate media");
            if (ex is DefinitivelyRejectedMediaException)
                failure = FailureDiagnostics.Create("ffprobe", "validate media", "media-rejected");
            else if (ex is ProbeExecutionException or InvalidDataException || failure.Cause == "unknown" || failure.Cause == "malformed-response")
                failure = FailureDiagnostics.Create("ffprobe", "validate media", "probe-execution");
            await ReportValidationFailureAsync(result, failure, cancellationToken);

            if (failure.Cause != "media-rejected")
            {
                _logger.LogError(ex, "Error probing file: {File}", filePath);
            }
        }

        return result;
    }

    private static FFprobeStream? RecognizedStream(FFprobeResult result, string extension)
    {
        if (result.Streams == null || string.IsNullOrWhiteSpace(result.Format?.FormatName) || result.Error != null)
            throw new InvalidDataException("FFprobe did not return a complete format and stream inventory.");
        var video = VideoExtensions.Contains(extension);
        if (result.Format.FormatName.Split(',').Any(name => name is "concat" or "hls" or "dash" or "sdp" or "webm_dash_manifest" or "avisynth"))
            throw new InvalidDataException("FFprobe returned an indirect media format.");
        if (result.Streams.Any(stream => stream == null || stream.CodecType is not ("video" or "audio" or "subtitle" or "data" or "attachment")
                || stream.CodecType == (video ? "video" : "audio") && (string.IsNullOrWhiteSpace(stream.CodecName)
                    || video && (stream.Width == null || stream.Height == null || stream.Disposition?.AttachedPicture == null))))
            throw new InvalidDataException("FFprobe returned incomplete stream metadata.");
        // FFprobe exposes standalone still/animated image demuxers as video streams. A PNG
        // renamed to .mkv is not a movie; a genuine MOV/AVI containing MJPEG remains valid.
        if (video && result.Format.FormatName.Split(',').Any(name => name.EndsWith("_pipe", StringComparison.OrdinalIgnoreCase)
                || name is "image2" or "image2pipe" or "gif" or "apng" or "ico")) return null;
        return result.Streams.FirstOrDefault(stream => video
            ? stream.CodecType == "video" && stream.Width > 0 && stream.Height > 0 && stream.Disposition?.AttachedPicture == 0
            : stream.CodecType == "audio");
    }

    public async Task<bool?> RecognizePartialMediaAsync(string verifiedPrefixPath, CancellationToken cancellationToken = default)
    {
        if (!IsFFprobeAvailable || !RequiresProbe(verifiedPrefixPath)) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var result = await RunFFprobeAsync(verifiedPrefixPath, budget.Token);
            return result == null ? null : RecognizedStream(result, Path.GetExtension(verifiedPrefixPath)) != null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (DefinitivelyRejectedMediaException) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException || budget.IsCancellationRequested)
        {
            // Missing bytes or an unrecognized header cannot establish invalid media.
            _logger.LogDebug("Preliminary media probe is inconclusive ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }

    private static OperationalIssueReport FileIssue(string path) => new("media.inspection", "automation",
        "Media inspection could not complete", "Validation evidence is incomplete. Existing cleanup policy still applies; this failure alone does not establish torrent corruption.",
        "Check ffprobe and storage access.", SubjectType: "file", SubjectId: path);

    private async Task ReportValidationFailureAsync(MediaValidationResult result, FailureDiagnosis failure, CancellationToken ct)
    {
        result.Failure = failure;
        if (failure.Cause == "media-rejected")
        {
            // A definitive negative verdict completed inspection; cleanup is governed separately.
            _logger.LogDebug("Media rejected by completed inspection: {File}", DiagnosticText.Safe(result.FilePath));
            if (_issues != null) await _issues.ResolveAsync(FileIssue(result.FilePath), ct);
            return;
        }
        _logger.LogWarning("Media inspection: {Summary}; cause={Cause}; file={File}; existing cleanup policy is unchanged",
            failure.Summary, failure.Cause, DiagnosticText.Safe(result.FilePath));
        if (_issues != null) await _issues.ReportAsync(FileIssue(result.FilePath).WithFailure(failure)
            .WithEvidence($"File={DiagnosticText.Safe(result.FilePath)}; IsValid={result.IsValid}; {failure.Summary}"), ct);
    }

    public async Task<bool> UpdateFFprobeAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.Settings.FFprobeAutoUpdate)
        {
            _logger.LogTrace("FFprobe auto-update disabled");
            return false;
        }

        try
        {
            var currentVersion = GetCurrentVersion();
            var latestVersion = await GetLatestVersionAsync(cancellationToken);

            if (latestVersion == null || string.IsNullOrWhiteSpace(latestVersion.Version) || latestVersion.Bin == null)
            {
                if (_issues != null) await _issues.ReportAsync(UpdateIssue.WithEvidence("Release metadata has no usable version or binary list; no download was attempted."), cancellationToken);
                _logger.LogWarning("Could not retrieve usable ffprobe download metadata");
                return false;
            }

            if (currentVersion == latestVersion.Version && IsFFprobeAvailable)
            {
                if (_issues != null) await _issues.ResolveAsync(UpdateIssue, cancellationToken);
                _logger.LogTrace("FFprobe is up to date: {Version}", currentVersion);
                return true;
            }

            var downloadUrl = GetDownloadUrl(latestVersion);
            if (downloadUrl == null)
            {
                if (_issues != null) await _issues.ReportAsync(UpdateIssue.WithEvidence($"No supported ffprobe download for OS={RuntimeInformation.OSDescription}, architecture={RuntimeInformation.ProcessArchitecture}, release={latestVersion.Version}."), cancellationToken);
                _logger.LogWarning("Could not determine ffprobe download URL for current platform");
                return false;
            }

            _logger.LogInformation("Downloading ffprobe from: {Url}", downloadUrl);
            await DownloadAndExtractAsync(downloadUrl, cancellationToken);

            ConfigMutationGuard.WriteAtomic(_ffprobeVersionPath, JsonSerializer.Serialize(new { version = latestVersion.Version }));

            if (_issues != null) await _issues.ResolveAsync(UpdateIssue, cancellationToken);
            _logger.LogInformation("FFprobe updated to version {Version}", latestVersion.Version);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (_issues != null) await _issues.ReportAsync(UpdateIssue.WithFailure(ex, "ffprobe download", "update").WithEvidence($"Destination={_ffprobePath}; {DiagnosticText.Error(ex)}"), cancellationToken);
            _logger.LogError(ex, "Failed to update ffprobe");
            return false;
        }
    }

    private async Task<FFprobeResult?> RunFFprobeAsync(string filePath, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _ffprobePath,
            ArgumentList = { "-v", "error", "-protocol_whitelist", "file,pipe", "-format_whitelist", SelfContainedDemuxers, "-print_format", "json", "-show_error", "-show_entries",
                "format=format_name,duration:stream=codec_name,codec_type,width,height:stream_disposition=attached_pic:error=code,string", "-i", filePath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        try
        {
            using var readers = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var outputTask = ReadProbeOutputAsync(process.StandardOutput, 256 * 1024, readers);
            var errorTask = ReadProbeOutputAsync(process.StandardError, 32 * 1024, readers);
            await Task.WhenAll(outputTask, errorTask);
            await process.WaitForExitAsync(cancellationToken);

            var result = JsonSerializer.Deserialize<FFprobeResult>(await outputTask);
            if (process.ExitCode != 0)
            {
                // Only the structured AVERROR_INVALIDDATA code is definitive. A path or
                // unrelated diagnostic containing the message is never proof of corruption.
                if (result?.Error?.Code == -1094995529) throw new DefinitivelyRejectedMediaException();
                throw new ProbeExecutionException($"FFprobe exited with status {process.ExitCode} without a definitive invalid-media result.");
            }
            return result;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private sealed class DefinitivelyRejectedMediaException() : IOException("FFprobe reported invalid media data.");
    private sealed class ProbeExecutionException(string message) : IOException(message);

    private static async Task<string> ReadProbeOutputAsync(StreamReader reader, int limit, CancellationTokenSource cancellation)
    {
        try
        {
            var result = new System.Text.StringBuilder();
            var buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation.Token)) != 0)
            {
                if (result.Length + count > limit) throw new InvalidDataException("FFprobe output exceeded the inspection budget.");
                result.Append(buffer, 0, count);
            }
            return result.ToString();
        }
        catch { cancellation.Cancel(); throw; }
    }

    private string GetCurrentVersion()
    {
        try
        {
            if (!File.Exists(_ffprobeVersionPath))
                return "";

            var json = File.ReadAllText(_ffprobeVersionPath);
            var data = JsonSerializer.Deserialize<FFprobeVersionInfo>(json);
            return data?.Version ?? "";
        }
        catch
        {
            return "";
        }
    }

    private async Task<FFprobeLatestVersion?> GetLatestVersionAsync(CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(30);

        try
        {
            var response = await client.GetStringAsync("https://ffbinaries.com/api/v1/version/latest", cancellationToken);
            return JsonSerializer.Deserialize<FFprobeLatestVersion>(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get latest ffprobe version");
            return null;
        }
    }

    private string? GetDownloadUrl(FFprobeLatestVersion version)
    {
        var archKey = GetArchitectureKey();
        return version.Bin?.GetValueOrDefault(archKey)?.GetValueOrDefault("ffprobe");
    }

    private string GetArchitectureKey()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Environment.Is64BitOperatingSystem ? "windows-64" : "windows-32";
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var arch = RuntimeInformation.ProcessArchitecture;
            return arch switch
            {
                Architecture.Arm64 => "linux-arm64",
                Architecture.Arm => "linux-armhf",
                _ => Environment.Is64BitOperatingSystem ? "linux-64" : "linux-32"
            };
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "osx-64";
        }

        throw new PlatformNotSupportedException("Unsupported platform for ffprobe");
    }

    private async Task DownloadAndExtractAsync(string url, CancellationToken cancellationToken)
    {
        using var client = new HttpClient();
        var tempPath = Path.Combine(Path.GetTempPath(), $"ffprobe-{Guid.NewGuid()}.zip");
        await DownloadAndInstallProbeAsync(client, url, tempPath, _ffprobePath, VerifyProbeAsync, cancellationToken);
    }

    internal static async Task DownloadAndInstallProbeAsync(HttpClient client, string url, string tempPath, string destination,
        Func<string, CancellationToken, Task> verify, CancellationToken ct)
    {
        var created = false;
        try
        {
            // ResponseHeadersRead alone limits only the headers; retain the original download timeout for the entire body.
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(client.Timeout);
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                response.EnsureSuccessStatusCode();
                var limit = client.MaxResponseContentBufferSize;
                var expected = response.Content.Headers.ContentLength;
                if (expected > limit) throw new IOException("The ffprobe archive exceeds the download size limit.");
                await using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
                    var buffer = new byte[81920];
                    long received = 0;
                    // Preserve GetByteArrayAsync's size ceiling even when Content-Length is absent or inaccurate.
                    while (true)
                    {
                        var count = await body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - received + 1)), deadline.Token);
                        if (count == 0) break;
                        if (count > limit - received) throw new IOException("The ffprobe archive exceeds the download size limit.");
                        await target.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
                        received += count;
                    }
                    if (expected.HasValue && received != expected.Value)
                        throw new IOException("The downloaded ffprobe archive is incomplete.");
                    await target.FlushAsync(deadline.Token);
                }
                deadline.Token.ThrowIfCancellationRequested();
            }
            using var archive = ZipFile.OpenRead(tempPath);
            await InstallProbeArchiveAsync(archive, destination, verify, ct);
        }
        finally { if (created) File.Delete(tempPath); }
    }

    internal static async Task InstallProbeArchiveAsync(ZipArchive archive, string destination,
        Func<string, CancellationToken, Task> verify, CancellationToken ct)
    {
        var name = Path.GetFileName(destination);
        var entries = archive.Entries.Where(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (entries is not [var binary] || binary.Length == 0)
            throw new InvalidDataException("The update must contain exactly one non-empty ffprobe executable.");

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var stage = Path.Combine(Path.GetDirectoryName(destination)!, $".ffprobe-{Guid.NewGuid():N}{Path.GetExtension(destination)}");
        try
        {
            await using (var source = binary.Open())
            await using (var target = new FileStream(stage, FileMode.CreateNew, FileAccess.Write))
            {
                await source.CopyToAsync(target, ct);
                if (target.Length != binary.Length)
                    throw new InvalidDataException("The staged ffprobe copy is incomplete.");
            }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            await verify(stage, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(stage, destination, overwrite: true);
        }
        finally { File.Delete(stage); }
    }

    internal static async Task VerifyProbeAsync(string stage, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = Process.Start(new ProcessStartInfo(stage)
        {
            ArgumentList = { "-version" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        }) ?? throw new IOException("Unable to start the staged ffprobe.");
        try
        {
            var line = await process.StandardOutput.ReadLineAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0 || line?.StartsWith("ffprobe version ", StringComparison.Ordinal) != true)
                throw new IOException("The staged ffprobe did not pass its version check.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static string GetAppDataPath()
    {
        var configPath = ProbeDirectory;

        if (!Directory.Exists(configPath))
            Directory.CreateDirectory(configPath);

        return configPath;
    }

    internal static readonly OperationalIssueReport ProbeIssue = new("media.validation-unavailable", "automation", "Media inspection is unavailable",
        "Files are accepted without ffprobe inspection.", "Install ffprobe or enable its automatic update, then validate a media file.", Severity: "warning", Target: "config");
    private static readonly OperationalIssueReport UpdateIssue = new("ffprobe.update", "system", "ffprobe update failed",
        "Media inspection may be unavailable or out of date.", "Check network access and the ffprobe installation directory.", Target: "logs");

    internal static TimeSpan? ParseDuration(string? duration)
    {
        if (string.IsNullOrWhiteSpace(duration) || duration == "N/A") return null;
        if (!double.TryParse(duration, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || !double.IsFinite(seconds) || seconds < 0 || seconds >= TimeSpan.MaxValue.TotalSeconds)
            throw new InvalidDataException("Invalid ffprobe duration.");
        return TimeSpan.FromSeconds(seconds);
    }

    private class FFprobeResult
    {
        [JsonPropertyName("format")]
        public FFprobeFormat? Format { get; set; }
        [JsonPropertyName("streams")]
        public List<FFprobeStream>? Streams { get; set; }
        [JsonPropertyName("error")]
        public FFprobeError? Error { get; set; }
    }

    private sealed class FFprobeError
    {
        [JsonPropertyName("code")]
        public int? Code { get; set; }
    }

    private class FFprobeFormat
    {
        [JsonPropertyName("format_name")]
        public string? FormatName { get; set; }
        [JsonPropertyName("duration")]
        public string? Duration { get; set; }
    }

    private class FFprobeStream
    {
        [JsonPropertyName("codec_name")]
        public string? CodecName { get; set; }
        [JsonPropertyName("codec_type")]
        public string? CodecType { get; set; }
        [JsonPropertyName("disposition")]
        public FFprobeDisposition? Disposition { get; set; }
        [JsonPropertyName("width")]
        public int? Width { get; set; }
        [JsonPropertyName("height")]
        public int? Height { get; set; }
    }

    private class FFprobeDisposition
    {
        [JsonPropertyName("attached_pic")]
        public int? AttachedPicture { get; set; }
    }

    private class FFprobeVersionInfo
    {
        [JsonPropertyName("version")]
        public string? Version { get; set; }
    }

    private class FFprobeLatestVersion
    {
        [JsonPropertyName("version")]
        public string? Version { get; set; }
        [JsonPropertyName("bin")]
        public Dictionary<string, Dictionary<string, string>>? Bin { get; set; }
    }
}
