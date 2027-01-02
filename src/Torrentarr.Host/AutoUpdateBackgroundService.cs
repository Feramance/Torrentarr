using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;

namespace Torrentarr.Host;

/// <summary>
/// §1.8: Cron-based auto-update background service.
/// When <c>Settings.AutoUpdateEnabled = true</c>, checks for new releases on the
/// <c>Settings.AutoUpdateCron</c> schedule and applies the update automatically.
/// </summary>
public class AutoUpdateBackgroundService : BackgroundService
{
    private readonly ILogger<AutoUpdateBackgroundService> _logger;
    private readonly TorrentarrConfig _config;
    private readonly UpdateService _updateService;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly IConfigReloader? _reloader;

    public AutoUpdateBackgroundService(
        ILogger<AutoUpdateBackgroundService> logger,
        TorrentarrConfig config,
        UpdateService updateService,
        IHostApplicationLifetime lifetime, IConfigReloader? reloader = null)
    {
        _logger = logger;
        _config = config;
        _updateService = updateService;
        _lifetime = lifetime;
        _reloader = reloader;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTime? lastCheckMinute = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            using var configuration = _config.BeginOperation();
            var now = DateTime.UtcNow;
            var minute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc);
            var cron = _config.Settings.AutoUpdateCron ?? "0 3 * * 0";
            if (_config.Settings.AutoUpdateEnabled && !UpdateService.IsSourceBuild() && lastCheckMinute != minute && CronSchedule.Matches(cron, now))
            {
                lastCheckMinute = minute;
                _logger.LogInformation("AutoUpdateBackgroundService: Cron matched at {Time}, checking for update", now);
                try
                {
                    await CheckScheduledUpdateAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "AutoUpdateBackgroundService: Check/apply failed");
                }
            }

            // Metadata checks (including startup recovery) are independent of auto-install.
            // Release freshness and failure backoff suppress repeated network requests.
            _updateService.QueueUpdateCheck(stoppingToken);
            _reloader?.Acknowledge("auto-update", _config.Revision);
            if (_reloader != null) await _reloader.WaitForChangeAsync(_config.Revision, TimeSpan.FromSeconds(60 - DateTime.UtcNow.Second), stoppingToken);
            else await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    internal async Task<bool> CheckScheduledUpdateAsync(CancellationToken stoppingToken)
    {
        using var configuration = _config.BeginOperation();
        await _updateService.CheckForUpdateAsync(forceRefresh: true, stoppingToken);
        if (!_config.IsOperationCurrent() || !_config.Settings.AutoUpdateEnabled) return false;
        try
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(stoppingToken);
            if (!_config.IsOperationCurrent()) return false;
            if (_updateService.CanAutomaticallyApplyAvailableUpdate() && !_updateService.ApplyState.InProgress)
            {
                _logger.LogInformation("AutoUpdateBackgroundService: Update available — applying");
                // The apply claim and dispatch are synchronous; never hold admission through a download.
                await _updateService.ApplyUpdateAsync(_lifetime, stoppingToken);
            }
            return true;
        }
        catch (ConfigurationBusyException) { return false; }
    }

    /// <summary>
    /// Returns true when <paramref name="utcNow"/> matches the 5-field cron expression.
    /// Supports: literal values, '*' wildcard, comma-separated lists, and ranges (a-b).
    /// </summary>
    internal static bool MatchesCron(string cron, DateTime utcNow)
        => CronSchedule.Matches(cron, utcNow);
}
