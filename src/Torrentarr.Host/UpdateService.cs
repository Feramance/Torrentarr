using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Torrentarr.Core.Services;

namespace Torrentarr.Host;

/// <summary>
/// Singleton service that checks GitHub for new releases and, on request, downloads and applies the update.
/// §6.10 update endpoints + §1.8 auto-update.
/// </summary>
public class UpdateService
{
    private readonly ILogger<UpdateService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly WorkerProcessSupervisor? _workers;
    private readonly IOperationalIssueReporter? _issues;
    private int _applyClaim;
    private static OperationalIssueReport Issue(string operation) => new("update." + operation, "system", "Application update " + operation + " failed", "Update progress could not be confirmed; the last known installation is retained.", "Check network connectivity, release availability and application logs.");

    // Cached check result — refreshed at most once per hour
    private JObject? _latestPublishedRelease;
    private DateTime _latestPublishedChecked;
    internal sealed record ReleaseAssets(string Channel, string? HostUrl, string? HostName, long? HostSize,
        string? WorkerUrl, string? WorkerName, long? WorkerSize = null, string? HostDigest = null, string? WorkerDigest = null)
    {
        internal bool CanVerify => HostSize is > 0 && WorkerSize is > 0
            && IsSha256(HostDigest) && IsSha256(WorkerDigest);

        private static bool IsSha256(string? digest) => digest is { Length: 71 }
            && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            && digest.Skip("sha256:".Length).All(Uri.IsHexDigit);
    }
    private sealed record ReleaseMetadata(string Channel, DateTime CheckedAt, string? Version = null,
        bool UpdateAvailable = false, string? Changelog = null, string? ChangelogUrl = null,
        ReleaseAssets? Assets = null, string? BinaryDownloadError = null, string? Error = null, int Failures = 0);
    private volatile ReleaseMetadata? _releaseMetadata;

    private ReleaseMetadata? MetadataForChannel(string channel)
        => _releaseMetadata is { } metadata && metadata.Channel == channel ? metadata : null;

    internal ReleaseAssets? AssetsForChannel(string channel) => MetadataForChannel(channel)?.Assets;

    private const string UnverifiedBinaryError = "This release does not provide both binary sizes and SHA-256 digests. Install it manually if you trust the release.";
    private readonly SemaphoreSlim _checkLock = new(1, 1);
    private int _queuedCheck;
    internal Func<HttpClient, string, CancellationToken, Task<JObject?>>? ReleaseFetcher { get; set; }
    internal TimeProvider CheckClock { get; set; } = TimeProvider.System;

    private const string RepoOwner = "Feramance";
    private const string RepoName = "Torrentarr";
    private const string GithubLatestUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    private const string GithubReleasesUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases";
    public const string RepositoryUrl = $"https://github.com/{RepoOwner}/{RepoName}";

    /// <summary>State of any in-progress or last completed apply operation.</summary>
    public UpdateApplyState ApplyState { get; } = new();

    private static bool IsContainer() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
        || File.Exists("/.dockerenv");

    public UpdateService(ILogger<UpdateService> logger, TorrentarrConfig config, WorkerProcessSupervisor? workers = null, IOperationalIssueReporter? issues = null)
    {
        _logger = logger;
        _config = config;
        _workers = workers;
        _issues = issues;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var saved = System.Text.Json.JsonSerializer.Deserialize<UpdateApplyState>(File.ReadAllText(UpdateResultPath));
                if (saved != null)
                {
                    ApplyState.LastResult = saved.LastResult;
                    ApplyState.LastError = saved.LastError;
                    ApplyState.CompletedAt = saved.CompletedAt;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
    }

    private static string UpdateResultPath => Path.Combine(ConfigurationLoader.GetDataDirectoryPath(), "update-result.json");

    public string AutoUpdateChannel =>
        ConfigurationLoader.NormalizeAutoUpdateChannel(_config.Settings.AutoUpdateChannel);

    public bool CanApplyBinaries => CanApplyBinariesForChannel(AutoUpdateChannel);

    internal bool CanAutomaticallyApplyAvailableUpdate()
    {
        var channel = AutoUpdateChannel;
        return _config.IsOperationCurrent() && CanApplyBinariesForChannel(channel)
            && ApplyUnavailableReason(channel, MetadataForChannel(channel)) == null;
    }

    private static bool CanApplyBinariesForChannel(string channel) => !IsContainer() && !IsSourceBuild() && channel != "nightly";

    public static string GetCurrentVersion()
    {
        var asm = Assembly.GetEntryAssembly();
        var informational = asm?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
            return informational;

        var ver = asm?.GetName().Version;
        if (ver == null) return "0.0.0";
        return $"{ver.Major}.{ver.Minor}.{ver.Build}";
    }

    internal async Task ObserveApplyResultAsync(CancellationToken ct = default)
    {
        if (_issues == null) return;
        if (ApplyState.LastResult == "success") await _issues.ResolveAsync(Issue("apply"), ct);
        else if (ApplyState.LastResult == "error") await _issues.ReportAsync(Issue("apply"), ct);
    }

    internal void QueueUpdateCheck(CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested || CheckIsFresh(AutoUpdateChannel)
            || Interlocked.CompareExchange(ref _queuedCheck, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await CheckForUpdateAsync(ct: stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { _logger.LogWarning(ex, "Unable to refresh GitHub release information"); }
            finally { Interlocked.Exchange(ref _queuedCheck, 0); }
        });
    }

    private bool CheckIsFresh(string channel) => MetadataForChannel(channel) is { } metadata
        && CheckClock.GetUtcNow().UtcDateTime - metadata.CheckedAt < (metadata.Error == null ? TimeSpan.FromHours(1)
            : TimeSpan.FromMinutes(Math.Min(15, 1 << Math.Clamp(metadata.Failures - 1, 0, 4))));

    private ReleaseMetadata FailedCheck(string channel, string error) => new(channel, CheckClock.GetUtcNow().UtcDateTime, Error: error,
        Failures: Math.Min(5, (MetadataForChannel(channel)?.Failures ?? 0) + 1));

    /// <summary>
    /// Fetches the latest GitHub release and caches the result for one hour.
    /// Set <paramref name="forceRefresh"/> to bypass the cache.
    /// </summary>
    public async Task CheckForUpdateAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        await ObserveApplyResultAsync(ct);
        await _checkLock.WaitAsync(ct);
        try
        {
            var channel = AutoUpdateChannel;
            if (!forceRefresh && CheckIsFresh(channel)) return;
            var currentVersion = GetCurrentVersion();
            var assetPattern = GetAssetPattern();

            try
            {
                using var http = new HttpClient();
                http.DefaultRequestHeaders.Add("User-Agent", $"{RepoName}/{currentVersion}");
                http.Timeout = TimeSpan.FromSeconds(10);

                var fetch = ReleaseFetcher ?? FetchReleaseForChannelAsync;
                var latest = _latestPublishedRelease;
                if (forceRefresh || CheckClock.GetUtcNow().UtcDateTime - _latestPublishedChecked >= TimeSpan.FromHours(1))
                {
                    try
                    {
                        latest = await fetch(http, "latest", ct);
                        ct.ThrowIfCancellationRequested();
                        if (latest != null)
                        {
                            _latestPublishedRelease = latest;
                            _latestPublishedChecked = CheckClock.GetUtcNow().UtcDateTime;
                        }
                        else _latestPublishedChecked = default;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) when (channel != "latest")
                    {
                        _latestPublishedChecked = default;
                        _logger.LogDebug(ex, "Could not check the latest published release");
                    }
                }

                var release = channel == "latest" ? latest : await fetch(http, channel, ct);
                ct.ThrowIfCancellationRequested();
                if (release == null)
                {
                    _releaseMetadata = FailedCheck(channel, "GitHub API returned no matching release");
                    if (_issues != null) await _issues.ReportAsync(Issue("check"), ct);
                    return;
                }

                ApplyReleaseMetadata(release, currentVersion, assetPattern, channel, allowBinary: CanApplyBinariesForChannel(channel));
                if (_issues != null) await _issues.ResolveAsync(Issue("check"), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A failed refresh must not make a prior success look current or delay automatic recovery.
                if (channel == "latest") _latestPublishedChecked = default;
                _releaseMetadata = FailedCheck(channel, ex.Message);
                if (_issues != null) await _issues.ReportAsync(Issue("check"), ct);
                _logger.LogWarning(ex, "UpdateService: GitHub check failed");
            }
        }
        finally
        {
            _checkLock.Release();
        }
    }

    /// <summary>Builds the MetaResponse-compatible anonymous object for <c>GET /web/meta</c>. When <paramref name="webUi"/> is provided, includes auth_required, local_auth_enabled, oidc_enabled.</summary>
    public object BuildMetaResponse(WebUIConfig? webUi = null)
    {
        var channel = AutoUpdateChannel;
        var metadata = MetadataForChannel(channel);
        var assets = metadata?.Assets;
        var autoApplyError = assets is { CanVerify: false } ? UnverifiedBinaryError : null;
        var currentVersion = GetCurrentVersion();
        var isTestBuild = IsTestBuild(currentVersion, _latestPublishedRelease?["tag_name"]?.ToObject<string>());
        var updateState = new
        {
            in_progress = ApplyState.InProgress,
            last_result = ApplyState.LastResult,
            last_error = ApplyState.LastError,
            completed_at = ApplyState.CompletedAt?.ToString("o")
        };
        if (webUi == null)
        {
            return new
            {
                current_version = currentVersion,
                is_test_build = isTestBuild,
                latest_version = metadata?.Version,
                update_available = metadata?.UpdateAvailable ?? false,
                changelog = metadata?.Changelog,
                current_version_changelog = (string?)null,
                changelog_url = metadata?.ChangelogUrl,
                repository_url = RepositoryUrl,
                homepage_url = RepositoryUrl,
                last_checked = metadata?.CheckedAt.ToString("o"),
                error = metadata?.Error,
                update_state = updateState,
                installation_type = IsContainer() ? "docker" : IsSourceBuild() ? "source" : "binary",
                auto_update_supported = CanApplyBinariesForChannel(channel),
                auto_update_error = autoApplyError,
                update_channel = channel,
                binary_download_url = assets?.HostUrl,
                binary_download_name = assets?.HostName,
                binary_download_size = assets?.HostSize,
                binary_download_error = metadata?.BinaryDownloadError,
                worker_download_url = assets?.WorkerUrl,
                worker_download_name = assets?.WorkerName,
                platform = Environment.OSVersion.Platform.ToString(),
                runtime = $".NET {Environment.Version}"
            };
        }
        return new
        {
            current_version = currentVersion,
            is_test_build = isTestBuild,
            latest_version = metadata?.Version,
            update_available = metadata?.UpdateAvailable ?? false,
            changelog = metadata?.Changelog,
            current_version_changelog = (string?)null,
            changelog_url = metadata?.ChangelogUrl,
            repository_url = RepositoryUrl,
            homepage_url = RepositoryUrl,
            last_checked = metadata?.CheckedAt.ToString("o"),
            error = metadata?.Error,
            update_state = updateState,
            installation_type = IsContainer() ? "docker" : IsSourceBuild() ? "source" : "binary",
            auto_update_supported = CanApplyBinariesForChannel(channel),
            auto_update_error = autoApplyError,
            update_channel = channel,
            binary_download_url = assets?.HostUrl,
            binary_download_name = assets?.HostName,
            binary_download_size = assets?.HostSize,
            binary_download_error = metadata?.BinaryDownloadError,
            worker_download_url = assets?.WorkerUrl,
            worker_download_name = assets?.WorkerName,
            platform = Environment.OSVersion.Platform.ToString(),
            runtime = $".NET {Environment.Version}",
            auth_required = !webUi.AuthDisabled,
            local_auth_enabled = webUi.LocalAuthEnabled,
            oidc_enabled = webUi.OIDCEnabled,
            setup_required = !webUi.AuthDisabled && webUi.LocalAuthEnabled && string.IsNullOrEmpty(webUi.PasswordHash),
            url_base = UrlBaseHelper.NormalizeUrlBase(webUi.UrlBase)
        };
    }

    /// <summary>
    /// Downloads the latest binary for the current platform, replaces the running executable,
    /// and stops the application so it can be restarted (by Docker / a process supervisor).
    /// Runs asynchronously in the background so the HTTP response can be returned immediately.
    /// </summary>
    public Task ApplyUpdateAsync(IHostApplicationLifetime lifetime, CancellationToken ct = default)
    {
        if (ApplyState.InProgress)
            return Task.CompletedTask;

        if (IsContainer())
        {
            ApplyState.LastResult = "error";
            ApplyState.LastError = "Docker installations update by pulling and recreating the container.";
            ApplyState.CompletedAt = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        if (IsSourceBuild())
        {
            ApplyState.LastResult = "error";
            ApplyState.LastError = "Auto-update is disabled for source / dotnet run builds.";
            ApplyState.CompletedAt = DateTime.UtcNow;
            return Task.CompletedTask;
        }

        var assets = TryClaimAvailableUpdate(ct);
        if (assets == null)
            return Task.CompletedTask;

        _ = Task.Run(async () =>
        {
            string? tempDir = null;
            var helperStarted = false;
            var workersStopped = false;
            var unixActivated = false;
            string? currentExe = null;
            try
            {
                currentExe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                    ?? throw new InvalidOperationException("Cannot determine current executable path");
                EnsureNoPendingUpdate(currentExe);
                var currentDir = Path.GetDirectoryName(currentExe)!;
                tempDir = Path.Combine(Path.GetTempPath(), $"torrentarr-update-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);

                _logger.LogInformation("UpdateService: Downloading {Url}", assets.HostUrl);

                using var http = new HttpClient();
                http.DefaultRequestHeaders.Add("User-Agent", $"{RepoName}/{GetCurrentVersion()}");
                http.Timeout = TimeSpan.FromMinutes(10);

                var (archivePath, workerPath) = await DownloadReleaseAssetsAsync(http, assets, tempDir, ct);
                var archiveName = Path.GetFileName(archivePath);
                var workerName = Path.GetFileName(workerPath);

                _logger.LogInformation("UpdateService: Extracting {Archive}", archiveName);

                var extractDir = Path.Combine(tempDir, "extracted");
                Directory.CreateDirectory(extractDir);

                if (archiveName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(archivePath, extractDir, overwriteFiles: true);
                }
                else if (archiveName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                         archiveName.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
                {
                    await using var gzStream = File.OpenRead(archivePath);
                    await using var decompressed = new GZipStream(gzStream, CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(decompressed, extractDir, overwriteFiles: true, ct);
                }
                else
                {
                    File.Copy(archivePath, Path.Combine(extractDir, archiveName), overwrite: true);
                }
                File.Copy(workerPath, Path.Combine(extractDir, workerName), overwrite: true);

                if (OperatingSystem.IsWindows())
                {
                    if (_workers != null)
                    {
                        workersStopped = true;
                        await ((Torrentarr.Core.Interfaces.IProcessOrchestrator)_workers).StopAsync(CancellationToken.None);
                    }
                    ApplyWindowsUpdate(currentExe, currentDir, extractDir);
                    helperStarted = true;
                    ApplyState.LastResult = "pending";
                }
                else
                {
                    if (_workers != null)
                    {
                        workersStopped = true;
                        await ((Torrentarr.Core.Interfaces.IProcessOrchestrator)_workers).StopAsync(CancellationToken.None);
                    }
                    await ApplyUnixUpdateAsync(currentExe, currentDir, extractDir, requireReady: true);
                    unixActivated = true;
                    ApplyState.LastResult = "pending";
                }
                ApplyState.LastError = null;

                await ObserveApplyResultAsync(ct);
                _logger.LogInformation("UpdateService: Update staged or applied — stopping application for restart");
                await Task.Delay(500, CancellationToken.None);
                lifetime.StopApplication();
            }
            catch (Exception ex)
            {
                var recoveryPending = ex is not PendingUpdateCleanupException && currentExe != null && File.Exists(JournalPath(currentExe));
                if (helperStarted || unixActivated || recoveryPending)
                    lifetime.StopApplication();
                else if (workersStopped && !helperStarted && _workers != null)
                    try { await ((Torrentarr.Core.Interfaces.IProcessOrchestrator)_workers).StartAsync(CancellationToken.None); }
                    catch (Exception restartError) { _logger.LogError(restartError, "Unable to resume workers after failed update"); }
                _logger.LogError(ex, "UpdateService: Update failed");
                ApplyState.LastResult = "error";
                ApplyState.LastError = ex.Message;
                ApplyState.CompletedAt = DateTime.UtcNow;
                if (!helperStarted && !unixActivated && !recoveryPending)
                {
                    ApplyState.InProgress = false;
                    Interlocked.Exchange(ref _applyClaim, 0);
                }
                if (_issues != null) await _issues.ReportAsync(Issue("apply"), CancellationToken.None);
            }
            finally
            {
                if (!helperStarted && tempDir != null)
                    try { Directory.Delete(tempDir, true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "Unable to remove update staging directory"); }
            }
        }, CancellationToken.None);

        return Task.CompletedTask;
    }

    private static string? ApplyUnavailableReason(string channel, ReleaseMetadata? metadata)
    {
        if (channel == "nightly") return "Nightly channel does not download or apply binaries.";
        if (metadata == null || metadata.Error != null) return "No binary download URL available — run update check first.";
        if (!metadata.UpdateAvailable) return "No newer release is available on the selected update channel.";
        var assets = metadata.Assets;
        if (assets == null || string.IsNullOrEmpty(assets.HostUrl) || string.IsNullOrEmpty(assets.WorkerUrl))
            return "No binary download URL available — run update check first.";
        return assets.CanVerify ? null : UnverifiedBinaryError;
    }

    // Both scheduled and manual updates claim one immutable release snapshot before queuing any work.
    internal ReleaseAssets? TryClaimAvailableUpdate(CancellationToken ct = default)
    {
        if (ApplyState.InProgress)
            return null;

        ReleaseAssets? Refuse(string error)
        {
            if (Volatile.Read(ref _applyClaim) == 0)
            {
                ApplyState.LastResult = "error";
                ApplyState.LastError = error;
                ApplyState.CompletedAt = DateTime.UtcNow;
            }
            return null;
        }

        const string changed = "Update configuration changed — run the update check again.";
        using var configuration = _config.BeginOperation();
        try
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!_config.IsOperationCurrent()) return Refuse(changed);

            var channel = AutoUpdateChannel;
            var metadata = MetadataForChannel(channel);
            if (ApplyUnavailableReason(channel, metadata) is { } error) return Refuse(error);

            if (!_config.IsOperationCurrent()
                || channel != ConfigurationLoader.NormalizeAutoUpdateChannel(_config.GetLatestSettings().AutoUpdateChannel))
                return Refuse(changed);
            if (Interlocked.CompareExchange(ref _applyClaim, 1, 0) != 0)
                return null;

            ApplyState.InProgress = true;
            ApplyState.LastResult = null;
            ApplyState.LastError = null;
            return metadata!.Assets!;
        }
        catch (ConfigurationBusyException)
        {
            return Refuse(changed);
        }
    }

    internal static async Task<(string HostPath, string WorkerPath)> DownloadReleaseAssetsAsync(
        HttpClient http, ReleaseAssets assets, string directory, CancellationToken ct = default)
    {
        var host = Path.Combine(directory, assets.HostName ?? "update.zip");
        var worker = Path.Combine(directory, assets.WorkerName ?? "worker-update");
        await DownloadAsync(assets.HostUrl!, host, assets.HostSize, assets.HostDigest);
        await DownloadAsync(assets.WorkerUrl!, worker, assets.WorkerSize, assets.WorkerDigest);
        return (host, worker);

        async Task DownloadAsync(string url, string path, long? expectedBytes, string? expectedDigest)
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (expectedBytes is { } size && response.Content.Headers.ContentLength is { } advertised && size != advertised)
                throw new IOException("The binary download length does not match the release metadata.");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) != 0)
            {
                total += read;
                if (expectedBytes.HasValue && total > expectedBytes.Value)
                    throw new IOException("The binary download exceeded its release size.");
                hash.AppendData(buffer.AsSpan(0, read));
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (expectedBytes.HasValue && total != expectedBytes.Value)
                throw new IOException("The binary download length does not match the release metadata.");
            if (expectedDigest != null && !string.Equals(expectedDigest,
                    "sha256:" + Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The binary download digest does not match the release metadata.");
        }
    }

    private sealed record UpdateTarget(string Source, string Destination, string Staged, string Backup, bool Existed);

    private static List<UpdateTarget> ResolveUpdateTargets(string currentExe, string currentDir, string extractDir, string? configuredWorker)
    {
        var host = Directory.GetFiles(extractDir, "torrentarr-*").Single(file => !Path.GetFileName(file).StartsWith("torrentarr-workers-", StringComparison.OrdinalIgnoreCase));
        var worker = Directory.GetFiles(extractDir, "torrentarr-workers-*").Single();
        configuredWorker ??= Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH");
        var workerDestination = string.IsNullOrWhiteSpace(configuredWorker)
            ? Path.Combine(currentDir, Path.GetFileName(worker)) : Path.GetFullPath(configuredWorker);
        var comparer = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (workerDestination.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(configuredWorker) && !File.Exists(workerDestination)
            || string.Equals(Path.GetFullPath(currentExe), Path.GetFullPath(workerDestination), comparer))
            throw new InvalidOperationException("The configured worker must be an existing executable distinct from the Host; DLL overrides cannot receive binary updates.");
        var suffix = Guid.NewGuid().ToString("N");
        // Install the worker first; rollback restores the pair if installing the Host fails.
        return new[] { (worker, workerDestination), (host, currentExe) }
            .Select(pair => new UpdateTarget(pair.Item1, pair.Item2, pair.Item2 + ".new-" + suffix, pair.Item2 + ".bak-" + suffix, File.Exists(pair.Item2))).ToList();
    }

    private static void StageUpdate(List<UpdateTarget> targets, bool unix)
    {
        try
        {
            foreach (var target in targets)
            {
                File.Copy(target.Source, target.Staged, overwrite: false);
                if (unix && !OperatingSystem.IsWindows()) File.SetUnixFileMode(target.Staged, File.GetUnixFileMode(target.Source) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                if (target.Existed) File.Copy(target.Destination, target.Backup, overwrite: false);
            }
        }
        catch
        {
            foreach (var target in targets)
            {
                File.Delete(target.Staged);
                File.Delete(target.Backup);
            }
            throw;
        }
    }

    private sealed class PendingUpdateCleanupException() : IOException("The previous binary update still needs recovery cleanup. Close any process using its files and restart Torrentarr.");
    private sealed record UpdateJournal(string Suffix, string WorkerPath, string OldHost, string NewHost, string? OldWorker, string NewWorker, bool RequireReady = false);
    internal sealed record PendingReadiness(string Host, string Worker, string Suffix, string? ResultPath);
    private static string JournalPath(string host) => host + ".update-pending";
    private static string UpdateLockPath(string host) => host + ".update-lock";
    private static FileStream LockUpdate(string host) =>
        new(UpdateLockPath(host), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private static string? DigestIfPresent(string path)
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
    }

    private static UpdateJournal DescribeUpdate(UpdateTarget host, UpdateTarget worker, bool requireReady)
    {
        var journal = new UpdateJournal(host.Staged[(host.Destination.Length + 5)..],
            Path.GetFullPath(worker.Destination),
            DigestIfPresent(host.Backup) ?? throw new IOException("The installed Host executable is unavailable."),
            DigestIfPresent(host.Staged) ?? throw new IOException("The staged Host executable is unavailable."),
            DigestIfPresent(worker.Backup),
            DigestIfPresent(worker.Staged) ?? throw new IOException("The staged Worker executable is unavailable."), requireReady);
        if (journal.OldHost == journal.NewHost && journal.OldWorker != journal.NewWorker)
            throw new IOException("Cannot change the Worker without a distinct Host binary.");
        return journal;
    }

    private static void WriteUpdateJournal(string pending, UpdateJournal journal)
    {
        var temporary = pending + ".new-" + journal.Suffix;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                System.Text.Json.JsonSerializer.Serialize(stream, journal);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, pending, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }

    internal static Task ApplyUnixUpdateAsync(string currentExe, string currentDir, string extractDir,
        string? configuredWorker = null, Action? afterWorkerInstalled = null, bool requireReady = false)
    {
        var targets = ResolveUpdateTargets(currentExe, currentDir, extractDir, configuredWorker);
        var worker = targets[0];
        var host = targets[1];
        using var gate = LockUpdate(currentExe);
        FinishPreviousUpdate(currentExe, worker.Destination);
        if (!File.Exists(host.Destination))
            throw new IOException("The installed Host executable is unavailable.");
        StageUpdate(targets, unix: true);
        var pending = JournalPath(currentExe);
        try
        {
            WriteUpdateJournal(pending, DescribeUpdate(host, worker, requireReady));
            File.Move(worker.Staged, worker.Destination, overwrite: true);
            afterWorkerInstalled?.Invoke();
            File.Move(host.Staged, host.Destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(pending)) RecoverUpdate(currentExe, worker.Destination);
            else foreach (var target in targets) { File.Delete(target.Staged); File.Delete(target.Backup); }
        }
        return Task.CompletedTask;
    }

    internal static PendingReadiness? RecoverUpdateOnStartup(string? host = null, string? worker = null, string? resultPath = null)
    {
        host ??= System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
        if (host == null) return null;
        var windows = OperatingSystem.IsWindows();
        var lockPath = UpdateLockPath(host);
        var lockExists = File.Exists(lockPath);
        if (!lockExists && !File.Exists(JournalPath(host))) return null;
        using var gate = windows || lockExists
            ? new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None)
            : LockUpdate(host);
        worker ??= Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH");
        if (string.IsNullOrWhiteSpace(worker))
        {
            worker = Path.Combine(Path.GetDirectoryName(host)!, "torrentarr-workers-" + GetWorkerAssetPattern() + (windows ? ".exe" : ""));
        }
        worker = Path.GetFullPath(worker);
        resultPath = windows ? resultPath ?? UpdateResultPath : null;
        var pending = JournalPath(host);
        return RecoverUpdate(host, worker, resultPath) == true && File.Exists(pending)
            && ReadJournal(pending) is { RequireReady: true } journal
            ? new(host, worker, journal.Suffix, resultPath) : null;
    }

    internal static bool ConfirmInstalledUpdate(PendingReadiness candidate)
    {
        using var gate = new FileStream(UpdateLockPath(candidate.Host), FileMode.Open, FileAccess.Read, FileShare.None);
        var pending = JournalPath(candidate.Host);
        return File.Exists(pending) && ReadJournal(pending)?.Suffix == candidate.Suffix
            && RecoverUpdate(candidate.Host, candidate.Worker, candidate.ResultPath, candidate.Suffix) == true
            && !File.Exists(pending);
    }

    internal async Task ConfirmAfterStartupAsync(PendingReadiness candidate, WorkerProcessSupervisor workers, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var status = await workers.GetProcessStatusAsync();
                if (AreWorkersReady(status.Values))
                {
                    if (ConfirmInstalledUpdate(candidate))
                    {
                        ApplyState.LastResult = "success";
                        ApplyState.CompletedAt = DateTime.UtcNow;
                        await ObserveApplyResultAsync(ct);
                    }
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogWarning(ex, "Unable to confirm startup of the updated binary pair; recovery copies were retained"); }
    }

    private static UpdateJournal? ReadJournal(string path)
    {
        using var input = File.OpenRead(path);
        return System.Text.Json.JsonSerializer.Deserialize<UpdateJournal>(input);
    }

    internal static bool AreWorkersReady(IEnumerable<Torrentarr.Core.Interfaces.ProcessStatus> statuses) =>
        statuses.All(worker => worker.IsAlive && worker.LastHeartbeat.HasValue
            && worker.ConfigRevision > 0 && !worker.RestartRequested);

    internal static void EnsureNoPendingUpdate(string host)
    {
        if (File.Exists(JournalPath(host))) throw new PendingUpdateCleanupException();
    }

    private static void FinishPreviousUpdate(string host, string worker, string? resultPath = null)
    {
        RecoverUpdate(host, worker, resultPath);
        EnsureNoPendingUpdate(host);
    }

    private static void PublishRecoveryResult(string status, bool updated)
    {
        if (File.Exists(status))
        {
            try
            {
                var existing = System.Text.Json.JsonSerializer.Deserialize<UpdateApplyState>(File.ReadAllText(status));
                if (existing is { LastResult: "success" or "error", CompletedAt: not null }) return;
            }
            catch (System.Text.Json.JsonException) { }
        }
        ConfigMutationGuard.WriteAtomic(status, System.Text.Json.JsonSerializer.Serialize(new UpdateApplyState
        {
            LastResult = updated ? "success" : "error",
            LastError = updated ? null : "The update was interrupted; the previous binaries were retained.",
            CompletedAt = DateTime.UtcNow
        }));
    }

    internal static bool? RecoverUpdate(string host, string worker, string? resultPath = null, string? confirmedSuffix = null)
    {
        var pending = JournalPath(host);
        if (!File.Exists(pending)) return null;
        var journal = ReadJournal(pending);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (journal == null || !Guid.TryParseExact(journal.Suffix, "N", out _) ||
            !string.Equals(journal.WorkerPath, Path.GetFullPath(worker), comparison) ||
            journal.OldHost == null || journal.NewHost == null || journal.NewWorker == null ||
            journal.OldHost == journal.NewHost && journal.OldWorker != journal.NewWorker ||
            string.Equals(Path.GetFullPath(host), Path.GetFullPath(worker), comparison))
            throw new IOException("The interrupted update journal is invalid; recovery copies were preserved.");
        var hostDigest = DigestIfPresent(host);
        var workerDigest = DigestIfPresent(worker);
        var updated = hostDigest == journal.NewHost && workerDigest == journal.NewWorker;
        if (hostDigest == journal.OldHost && workerDigest == journal.NewWorker && workerDigest != journal.OldWorker)
        {
            var backup = worker + ".bak-" + journal.Suffix;
            if (journal.OldWorker == null) File.Delete(worker);
            else if (DigestIfPresent(backup) == journal.OldWorker) File.Move(backup, worker, overwrite: true);
            else throw new IOException("The previous Worker could not be verified; recovery copies were preserved.");
        }
        else if (!updated && !(hostDigest == journal.OldHost && workerDigest == journal.OldWorker))
            throw new IOException("The installed Host/Worker pair could not be verified; recovery copies were preserved.");
        // The installed bytes can match even when a new instance cannot start. Keep the known-good pair until readiness.
        if (updated && journal.RequireReady && journal.Suffix != confirmedSuffix) return true;
        try
        {
            if (resultPath != null) PublishRecoveryResult(resultPath, updated);
            foreach (var destination in new[] { host, worker })
            {
                File.Delete(destination + ".new-" + journal.Suffix);
                File.Delete(destination + ".bak-" + journal.Suffix);
            }
            if (resultPath != null) File.Delete(resultPath + ".new-" + journal.Suffix);
            File.Delete(pending);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("The binary pair is verified, but update cleanup remains pending: " + ex.Message);
        }
        return updated;
    }

    private static void ApplyWindowsUpdate(string currentExe, string currentDir, string extractDir)
    {
        using var host = System.Diagnostics.Process.GetCurrentProcess();
        var script = PrepareWindowsUpdateScript(currentExe, currentDir, extractDir, host.Id,
            host.StartTime.ToUniversalTime().Ticks, UpdateResultPath, cleanupDirectory: Path.GetDirectoryName(extractDir)!, requireReady: true);
        try
        {
            var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            using var helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded },
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Unable to start the Windows update helper");
        }
        catch
        {
            RecoverUpdateOnStartup(currentExe);
            throw;
        }
    }

    internal static string PrepareWindowsUpdateScript(string currentExe, string currentDir, string extractDir, int pid, long startedAt,
        string resultPath, string? configuredWorker = null, string? cleanupDirectory = null, bool requireReady = false)
    {
        var targets = ResolveUpdateTargets(currentExe, currentDir, extractDir, configuredWorker);
        using var gate = LockUpdate(currentExe);
        FinishPreviousUpdate(currentExe, targets[0].Destination, resultPath);
        StageUpdate(targets, unix: false);
        try
        {
            var journal = DescribeUpdate(targets[1], targets[0], requireReady);
            var script = BuildWindowsUpdateScript(currentExe, cleanupDirectory ?? extractDir, pid, startedAt, resultPath, targets, journal);
            File.Delete(resultPath);
            WriteUpdateJournal(JournalPath(currentExe), journal);
            return script;
        }
        catch
        {
            foreach (var target in targets) { File.Delete(target.Staged); File.Delete(target.Backup); }
            throw;
        }
    }

    private static string BuildWindowsUpdateScript(string currentExe, string cleanupDirectory, int pid, long startedAt,
        string resultPath, List<UpdateTarget> targets, UpdateJournal journal)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var targetObjects = string.Join(",\n", targets.Select((t, i) =>
            $"@{{Destination={Quote(t.Destination)};Staged={Quote(t.Staged)};Digest={Quote(i == 0 ? journal.NewWorker : journal.NewHost)}}}"));
        var pending = JournalPath(currentExe);
        return $$"""
            $ErrorActionPreference = 'Stop'
            $targets = @({{targetObjects}})
            $resultPath = {{Quote(resultPath)}}
            $resultStaging = {{Quote(resultPath + ".new-" + journal.Suffix)}}
            $pending = {{Quote(pending)}}
            $journal = {{Quote(System.Text.Json.JsonSerializer.Serialize(journal))}}
            $gate = $null
            $claimed = $false
            $result = @{LastResult='error';LastError=$null;CompletedAt=$null}
            try {
                $process = Get-Process -Id {{pid}} -ErrorAction SilentlyContinue
                if ($process) {
                    try {
                        $sameHost = $false
                        try {
                            $null = $process.Handle
                            $sameHost = $process.StartTime.ToUniversalTime().Ticks -eq {{startedAt}}
                        } catch { if (-not $process.HasExited) { throw } }
                        if ($sameHost) { $process.WaitForExit() }
                    } finally { $process.Dispose() }
                }
                $wait = [Diagnostics.Stopwatch]::StartNew()
                while (-not $gate) {
                    try {
                        $gate = [IO.File]::Open({{Quote(UpdateLockPath(currentExe))}}, 'Open', 'ReadWrite', 'None')
                    } catch {
                        $errorCause = $_.Exception.GetBaseException()
                        $win32Code = $errorCause.HResult -band 0xffff
                        if ($errorCause -isnot [IO.IOException] -or $win32Code -notin 32, 33 -or $wait.ElapsedMilliseconds -ge 5000) { throw }
                        Start-Sleep -Milliseconds 100
                    }
                }
                if (-not [IO.File]::Exists($pending) -or [IO.File]::ReadAllText($pending) -cne $journal) { return }
                $claimed = $true
                foreach ($target in $targets) {
                    if ((Get-FileHash -LiteralPath $target.Staged -Algorithm SHA256).Hash -cne $target.Digest) {
                        throw 'A staged executable no longer matches the verified update.'
                    }
                }
                Add-Type -Namespace Torrentarr -Name UpdateFiles -MemberDefinition @'
            [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "MoveFileExW",
                CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
            private static extern bool MoveFileEx(string source, string destination, int flags);
            public static void Install(string source, string destination)
            {
                // Staged files share the destination directory: replace by rename, never copy or pre-delete.
                const int replaceExisting = 1;
                if (!MoveFileEx(source, destination, replaceExisting))
                    throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            }
            '@
                foreach ($target in $targets) {
                    [Torrentarr.UpdateFiles]::Install($target.Staged, $target.Destination)
                }
                $result.LastResult = {{Quote(journal.RequireReady ? "pending" : "success")}}
            } catch {
                $result.LastError = $_.Exception.Message
            } finally {
                try {
                    if ($claimed) {
                        $result.CompletedAt = [DateTime]::UtcNow.ToString('o')
                        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($resultPath)) | Out-Null
                        [IO.File]::WriteAllText($resultStaging, ($result | ConvertTo-Json -Compress))
                        [IO.File]::Move($resultStaging, $resultPath)
                    }
                    Remove-Item -LiteralPath {{Quote(cleanupDirectory)}} -Recurse -Force -ErrorAction SilentlyContinue
                } finally {
                    if ($claimed) { Remove-Item -LiteralPath $resultStaging -Force -ErrorAction SilentlyContinue }
                    if ($gate) { $gate.Dispose() }
                    if ($claimed) { Start-Process -FilePath {{Quote(currentExe)}} -WorkingDirectory {{Quote(Directory.GetCurrentDirectory())}} }
                }
            }
            """;
    }

    internal static bool IsSourceBuild()
    {
        var env = Environment.GetEnvironmentVariable("TORRENTARR_SOURCE_BUILD")
                  ?? Environment.GetEnvironmentVariable("QBITRR_SOURCE_BUILD");
        if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            return true;

        // Assembly.Location is empty for assemblies bundled into a single-file app.
        // AppContext.BaseDirectory remains available in both bundled and source builds.
        var location = AppContext.BaseDirectory;
        var sep = Path.DirectorySeparatorChar;
        if (location.Contains($"{sep}bin{sep}Debug{sep}", StringComparison.OrdinalIgnoreCase)
            || location.Contains($"{sep}bin{sep}Release{sep}", StringComparison.OrdinalIgnoreCase))
            return true;

        return HasGitDirectory(Directory.GetCurrentDirectory())
               || HasGitDirectory(AppContext.BaseDirectory);
    }

    private static bool HasGitDirectory(string? start)
    {
        var dir = start;
        for (var i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
        {
            if (Directory.Exists(Path.Combine(dir, ".git")))
                return true;
            dir = Path.GetDirectoryName(dir);
        }
        return false;
    }

    private async Task<JObject?> FetchReleaseForChannelAsync(HttpClient http, string channel, CancellationToken ct)
    {
        if (channel == "latest")
        {
            using var response = await http.GetAsync(GithubLatestUrl, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            var json = await response.Content.ReadAsStringAsync(ct);
            return JObject.Parse(json);
        }

        using var listResponse = await http.GetAsync(GithubReleasesUrl, ct);
        if (!listResponse.IsSuccessStatusCode)
            return null;

        var listJson = await listResponse.Content.ReadAsStringAsync(ct);
        var releases = JArray.Parse(listJson);
        foreach (var item in releases.OfType<JObject>())
        {
            var prerelease = item["prerelease"]?.ToObject<bool>() ?? false;
            var tag = item["tag_name"]?.ToObject<string>();
            if (SkipReleaseForChannel(channel, prerelease, tag))
                continue;
            return item;
        }

        return null;
    }

    internal void ApplyReleaseMetadata(JObject release, string currentVersion, string assetPattern, string channel, bool allowBinary)
    {
        var latestTag = release["tag_name"]?.ToObject<string>() ?? currentVersion;
        var latestVersion = latestTag.TrimStart('v');
        var metadata = new ReleaseMetadata(channel, CheckClock.GetUtcNow().UtcDateTime, latestVersion,
            IsNewerVersion(latestVersion, currentVersion),
            release["body"]?.ToObject<string>(), release["html_url"]?.ToObject<string>());

        if (!allowBinary)
        {
            var binaryDownloadError = IsContainer() ? "Docker installations update by pulling and recreating the container."
                : channel == "nightly"
                    ? "Nightly channel does not download or apply binaries"
                    : "Source builds cannot apply binary updates";
            _releaseMetadata = metadata with { BinaryDownloadError = binaryDownloadError };
            return;
        }

        var assets = release["assets"] as JArray;
        var asset = assets?.FirstOrDefault(a =>
            a["name"]?.ToObject<string>() is { } name
            && name.StartsWith("torrentarr-", StringComparison.OrdinalIgnoreCase)
            && !name.StartsWith("torrentarr-workers-", StringComparison.OrdinalIgnoreCase)
            && name.Contains(assetPattern, StringComparison.OrdinalIgnoreCase));
        var workerAsset = assets?.FirstOrDefault(a =>
            a["name"]?.ToObject<string>() is { } name
            && name.StartsWith("torrentarr-workers-", StringComparison.OrdinalIgnoreCase)
            && name.Contains(GetWorkerAssetPattern(), StringComparison.OrdinalIgnoreCase));

        var hostUrl = asset?["browser_download_url"]?.ToObject<string>();
        var workerUrl = workerAsset?["browser_download_url"]?.ToObject<string>();
        var releaseAssets = !string.IsNullOrWhiteSpace(hostUrl) && !string.IsNullOrWhiteSpace(workerUrl)
            ? new ReleaseAssets(channel, hostUrl, asset?["name"]?.ToObject<string>(),
                asset?["size"]?.ToObject<long?>(), workerUrl, workerAsset?["name"]?.ToObject<string>(),
                workerAsset?["size"]?.ToObject<long?>(), asset?["digest"]?.ToObject<string>(), workerAsset?["digest"]?.ToObject<string>())
            : null;
        _releaseMetadata = metadata with
        {
            Assets = releaseAssets,
            BinaryDownloadError = releaseAssets == null ? $"No complete Host and Worker download found for platform: {assetPattern}" : null
        };
    }

    private static string GetAssetPattern() => GetAssetPattern(
        OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux,
        RuntimeInformation.ProcessArchitecture);

    internal static string GetAssetPattern(OSPlatform platform, Architecture architecture)
    {
        var os = platform == OSPlatform.Windows ? "windows" : platform == OSPlatform.OSX ? "macos" : "linux";
        return $"{os}-{(architecture == Architecture.Arm64 ? "arm64" : "x64")}";
    }

    private static string GetWorkerAssetPattern() => GetAssetPattern().Replace("macos-", "osx-", StringComparison.Ordinal);

    /// <summary>
    /// <c>stable</c> matches Docker <c>:stable</c>: skip GitHub prereleases and weekly
    /// dependency builds (<c>MAJOR.MINOR.PATCH-N</c> where <c>N &gt; 1</c>).
    /// Patch/minor/major releases use <c>-1</c> (or no suffix) and remain eligible.
    /// </summary>
    internal static bool SkipReleaseForChannel(string channel, bool prerelease, string? tagName)
    {
        if (!string.Equals(channel, "stable", StringComparison.OrdinalIgnoreCase))
            return false;
        return prerelease || IsWeeklyBuildTag(tagName);
    }

    /// <summary>
    /// Weekly <c>release_type=build</c> increments the numeric suffix
    /// (<c>6.14.3-1</c> → <c>6.14.3-2</c>). First-of-line tags (<c>6.14.3</c> / <c>6.14.3-1</c>)
    /// are patch/minor/major and must not be skipped on <c>stable</c>.
    /// </summary>
    internal static bool IsWeeklyBuildTag(string? tag)
    {
        var parsed = ParseReleaseVersion(tag ?? "");
        return parsed is { Build: > 1 };
    }

    internal static bool IsNewerVersion(string latest, string current)
    {
        var parsedLatest = ParseReleaseVersion(latest);
        var parsedCurrent = ParseReleaseVersion(WithoutBuildSuffix(current));
        if (parsedLatest is null || parsedCurrent is null)
            return false;
        return parsedLatest.Value.CompareTo(parsedCurrent.Value) > 0;
    }

    private static string WithoutBuildSuffix(string version)
        => version.Split('+', 2)[0].Split("-pr.", 2, StringSplitOptions.None)[0];

    internal static bool IsTestBuild(string current, string? latest)
    {
        var canonical = WithoutBuildSuffix(current);
        var parsedCurrent = ParseReleaseVersion(canonical);
        var parsedLatest = ParseReleaseVersion(latest ?? "");
        if (parsedCurrent is null || parsedLatest is null)
            return false;

        var comparison = parsedCurrent.Value.CompareTo(parsedLatest.Value);
        return comparison > 0 || (comparison == 0 && current != canonical);
    }

    /// <summary>
    /// Parse <c>MAJOR.MINOR.PATCH</c> or qBitrr-style <c>MAJOR.MINOR.PATCH-BUILD</c> (optional leading <c>v</c>).
    /// </summary>
    internal static (int Major, int Minor, int Patch, int Build)? ParseReleaseVersion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var build = 0;
        if (dash >= 0)
        {
            var suffix = s[(dash + 1)..];
            if (!int.TryParse(suffix, out build))
                return null;
        }

        if (!Version.TryParse(core, out var v))
            return null;

        return (v.Major, v.Minor, v.Build, build);
    }
}

/// <summary>State of an in-progress or last completed update-apply operation.</summary>
public class UpdateApplyState
{
    public bool InProgress { get; set; }
    /// <summary>"pending" | "success" | "error" | null</summary>
    public string? LastResult { get; set; }
    public string? LastError { get; set; }
    public DateTime? CompletedAt { get; set; }
}
