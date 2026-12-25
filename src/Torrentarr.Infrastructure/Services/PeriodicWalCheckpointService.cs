using Torrentarr.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Periodic WAL checkpoint and health check (qBitrr 5.12.9 <c>maintain_database</c>, 5-minute interval).
/// </summary>
public class PeriodicWalCheckpointService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HealthInterval = TimeSpan.FromHours(1);
    internal const long WalWarningBytes = 128L * 1024 * 1024;
    private readonly ILogger<PeriodicWalCheckpointService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOperationalIssueReporter? _issues;
    private DateTimeOffset _nextHealth;
    private int _backlogSamples;
    private long _previousRemaining;
    private bool? _backlogReported;

    public PeriodicWalCheckpointService(
        ILogger<PeriodicWalCheckpointService> logger,
        IServiceScopeFactory scopeFactory, IOperationalIssueReporter? issues = null)
    {
        _logger = logger;
        _scopeFactory = scopeFactory;
        _issues = issues;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Starting SQLite passive checkpoints every {Minutes} minutes and an hourly quick check",
            Interval.TotalMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await SampleAsync(DateTimeOffset.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Periodic database maintenance failed");
            }
        }
    }

    internal async Task SampleAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDatabaseHealthService>();
        if (await db.SampleWalAsync(ct) is { } sample)
        {
            var issue = new OperationalIssueReport("database.wal-backlog", "system", "SQLite WAL backlog is sustained",
                "The background checkpoint is falling behind.", "Inspect long-lived readers, writer timing and available disk space.",
                Severity: "warning");
            if (sample.WalSizeBytes > WalWarningBytes && sample.RemainingFrames > 0)
            {
                _backlogSamples = sample.RemainingFrames >= _previousRemaining ? Math.Min(3, _backlogSamples + 1) : 1;
                if (_backlogSamples == 3 && _backlogReported != true && _issues != null)
                {
                    await _issues.ReportAsync(issue.WithEvidence($"WAL bytes={sample.WalSizeBytes}. Uncheckpointed frames={sample.RemainingFrames}."), ct);
                    _backlogReported = true;
                }
            }
            else
            {
                _backlogSamples = 0;
                if (_backlogReported != false && _issues != null)
                {
                    await _issues.ResolveAsync(issue, ct);
                    _backlogReported = false;
                }
            }
            _previousRemaining = sample.RemainingFrames;
        }
        else _backlogSamples = 0;

        if (now >= _nextHealth)
        {
            var health = await db.CheckHealthAsync(ct);
            _nextHealth = now + (health.Deferred ? Interval : HealthInterval);
        }
    }
}
