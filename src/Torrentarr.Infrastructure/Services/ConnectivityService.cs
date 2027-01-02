using System.Net;
using System.Net.Sockets;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Service for checking internet and network connectivity.
/// Used to delay processing during network outages.
/// </summary>
public class ConnectivityService : IConnectivityService
{
    private static readonly HttpClient ProbeHttpClient = CreateProbeClient();

    private readonly ILogger<ConnectivityService> _logger;
    private readonly ITorrentClientRegistry _qbitManager;
    private readonly TorrentarrConfig _config;
    private readonly IOperationalIssueReporter? _issues;
    private readonly Func<string, CancellationToken, Task<bool>> _probeAsync;

    private volatile bool _isConnected = true;
    private volatile bool _lastCheckedSet = false;
    private DateTime _lastChecked;
    private readonly object _stateLock = new();

    public bool IsConnected => _isConnected;
    public string? FailureReason { get; private set; }
    public DateTime? LastChecked
    {
        get
        {
            lock (_stateLock) return _lastCheckedSet ? _lastChecked : null;
        }
    }

    public ConnectivityService(
        ILogger<ConnectivityService> logger,
        ITorrentClientRegistry qbitManager,
        TorrentarrConfig config, IOperationalIssueReporter? issues = null)
        : this(logger, qbitManager, config, probe: null, issues)
    {
    }

    internal ConnectivityService(
        ILogger<ConnectivityService> logger,
        ITorrentClientRegistry qbitManager,
        TorrentarrConfig config,
        Func<string, CancellationToken, Task<bool>>? probe, IOperationalIssueReporter? issues = null)
    {
        _logger = logger;
        _qbitManager = qbitManager;
        _config = config;
        _issues = issues;
        _probeAsync = probe ?? ProbeHostAsync;
    }

    private async Task SetStateAsync(bool connected, CancellationToken ct, string? evidence = null)
    {
        _isConnected = connected;
        FailureReason = connected ? null : DiagnosticText.Safe(evidence);
        lock (_stateLock)
        {
            _lastChecked = DateTime.UtcNow;
            _lastCheckedSet = true;
        }
        if (_issues != null)
        {
            var issue = new OperationalIssueReport("network.internet", "system", "Configured connectivity checks failed", "The connectivity gate is closed; host internet connectivity has not been established.", "Check the host network, DNS and configured connectivity hosts.");
            if (connected) await _issues.ResolveAsync(issue, ct); else await _issues.ReportAsync(issue.WithEvidence(evidence ?? "Connectivity could not be established; no additional probe evidence was supplied."), ct);
        }
    }

    public async Task<bool> IsConnectedAsync(CancellationToken cancellationToken = default)
    {
        _logger.LogTrace("Checking connectivity status");

        try
        {
            _logger.LogTrace("Checking qBittorrent reachability");
            var qbitReachable = await IsQBittorrentReachableAsync(cancellationToken);
            if (qbitReachable)
            {
                _logger.LogTrace("qBittorrent API is reachable; connectivity gate satisfied, tracker and internet reachability remain unverified");
                await SetStateAsync(true, cancellationToken);
                return true;
            }

            var pingUrls = GetPingUrls();
            _logger.LogTrace("qBittorrent not reachable, probing {Count} PingURLS via HTTP/TCP", pingUrls.Count);
            var failed = new List<string>();
            foreach (var host in pingUrls)
            {
                try
                {
                    if (await _probeAsync(host, cancellationToken))
                    {
                        _logger.LogTrace("Probe successful to {Host} - connectivity confirmed", host);
                        await SetStateAsync(true, cancellationToken);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogTrace(ex, "Connectivity probe failed for {Host}", DiagnosticText.Safe(host));
                }
                cancellationToken.ThrowIfCancellationRequested();
                failed.Add(host);
                _logger.LogTrace("Probe failed to {Host}", host);
            }

            var evidence = $"Torrent client version probes failed; HTTP/TCP probe targets: {string.Join(", ", failed.Select(DiagnosticText.Safe))}; no successful response.";
            var changed = IsConnected || FailureReason != evidence;
            await SetStateAsync(false, cancellationToken, evidence);
            _logger.Log(changed ? LogLevel.Warning : LogLevel.Debug,
                "Configured connectivity checks failed (torrent client API unreachable; failed host probes: {Hosts}); internet outage is unconfirmed",
                failed.Count == 0 ? "(no PingURLS configured)" : string.Join(", ", failed.Select(DiagnosticText.Safe)));
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error checking internet connectivity");
            await SetStateAsync(false, cancellationToken, DiagnosticText.Error(ex));
            return false;
        }
    }

    public async Task<bool> IsQBittorrentReachableAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var probes = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probes.CancelAfter(TimeSpan.FromSeconds(5));
        // One unreachable client must not delay a healthy sibling's eligibility until its timeout.
        var pending = _qbitManager.GetAllClients().Select(pair => ProbeClientAsync(pair.Key, pair.Value, probes.Token)).ToList();
        try
        {
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(probes.Token);
                pending.Remove(completed);
                if (await completed) return true;
            }
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            await probes.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task<bool> ProbeClientAsync(string id, ITorrentClient client, CancellationToken ct)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(await client.GetVersionAsync(ct));
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                _logger.LogTrace(ex, "Torrent client {Instance} not reachable", id);
            return false;
        }
    }

    internal IReadOnlyList<string> GetPingUrls()
    {
        var urls = _config.Settings.PingURLS?
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? new List<string>();
        if (urls.Count == 0)
        {
            urls.Add("one.one.one.one");
            urls.Add("dns.google.com");
        }
        return urls;
    }

    private async Task<bool> ProbeHostAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            if (Uri.TryCreate(host, UriKind.Absolute, out var absolute) &&
                (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
            {
                return await HttpProbeAsync(absolute, cancellationToken);
            }

            var hostname = host;
            if (IPAddress.TryParse(host, out var ipAddress))
            {
                hostname = ipAddress.ToString();
                var authority = ToProbeAuthority(hostname, ipAddress.AddressFamily);

                if (await HttpProbeAsync(new Uri($"https://{authority}"), cancellationToken))
                    return true;
                if (await HttpProbeAsync(new Uri($"http://{authority}"), cancellationToken))
                    return true;
            }
            else
            {
                if (await HttpProbeAsync(new Uri($"https://{host}"), cancellationToken))
                    return true;
                if (await HttpProbeAsync(new Uri($"http://{host}"), cancellationToken))
                    return true;

                if (Uri.TryCreate($"http://{host}", UriKind.Absolute, out var parsed))
                    hostname = parsed.Host;
            }

            return await TcpProbeAsync(hostname, 443, cancellationToken)
                || await TcpProbeAsync(hostname, 80, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogTrace(ex, "Probe failed for host {Host}", host);
            return false;
        }
    }

    private static async Task<bool> HttpProbeAsync(Uri uri, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await ProbeHttpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return true;
        }
        catch (HttpRequestException)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await ProbeHttpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
        catch (TaskCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> TcpProbeAsync(string host, int port, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, timeoutCts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Formats an IP literal for use as a URI authority. IPv6 addresses require brackets.
    /// </summary>
    internal static string ToProbeAuthority(string hostname, AddressFamily addressFamily) =>
        addressFamily == AddressFamily.InterNetworkV6 ? $"[{hostname}]" : hostname;

    private static HttpClient CreateProbeClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(5)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }
}
