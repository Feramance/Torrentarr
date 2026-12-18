using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Torrentarr.Infrastructure.Services;

/// <summary>
/// Manages connections to one or more qBittorrent instances.
/// Instances are keyed by their config section name ("qBit", "qBit-seedbox", …).
/// </summary>
public class QBittorrentConnectionManager : BackgroundService, ITorrentClientRegistry
{
    private long _connectionRevision;
    public long ConnectionRevision => Interlocked.Read(ref _connectionRevision);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config == null) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var processing = ConfigMutationGuard.EnterProcessing();
                using var configuration = _config.BeginOperation();
                await EnsureAllConnectedAsync(_config.GetAllTorrentClients(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("Torrent client connection recovery deferred ({ErrorType})", ex.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    private readonly ILogger<QBittorrentConnectionManager> _logger;
    // A regular dictionary is kept behind a lock so existing reflection-based
    // integrations remain compatible while snapshots stay race-free.
    private readonly Dictionary<string, ITorrentClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _clientsLock = new();
    private readonly SemaphoreSlim _reconcile = new(1, 1);
    private readonly Dictionary<string, ConnectionSettings> _settings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, AuthenticationFailure> _authenticationFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _connectionErrors = new(StringComparer.OrdinalIgnoreCase);
    private sealed record ConnectionSettings(string Type, string Host, int Port, string UserName, string Password, bool SkipTLSVerify, string AuthMode, string APIKey);
    private sealed record AuthenticationFailure(ConnectionSettings Settings, long Revision);

    private static ConnectionSettings SettingsFor(TorrentClientInstanceConfig config) =>
        new(config.Type, config.Host, config.Port, config.UserName, config.Password, config.SkipTLSVerify, config.AuthMode, config.APIKey);

    private bool IsDesiredConnectionCurrent(string name, ConnectionSettings settings)
        => _config == null || _config.GetLatestTorrentClient(name) is { Disabled: false } current
            && current.Host != "CHANGE_ME" && SettingsFor(current) == settings;

    // Caller holds _clientsLock. The settings check blocks exposure of an old endpoint
    // immediately on publication, even while a network reconciliation is outstanding.
    private bool IsRegisteredCurrent(string name) =>
        !_settings.TryGetValue(name, out var settings) || IsDesiredConnectionCurrent(name, settings);
    private readonly Dictionary<string, (string Version, DateTimeOffset ObservedAt, DateTime LastConnected)> _verifiedSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyDictionary<string, ITorrentClientFactory> _factories;
    private readonly TorrentarrConfig? _config;
    private readonly IServiceScopeFactory? _scopes;

    public QBittorrentConnectionManager(
        ILogger<QBittorrentConnectionManager> logger,
        IEnumerable<ITorrentClientFactory>? factories = null,
        TorrentarrConfig? config = null, IServiceScopeFactory? scopes = null)
    {
        _logger = logger;
        _config = config;
        _scopes = scopes;
        _factories = (factories ?? [new QBittorrentTorrentClientFactory()])
            .ToDictionary(factory => factory.Type, StringComparer.OrdinalIgnoreCase);
    }

    public Task<bool> InitializeAsync(string name, QBitConfig config, CancellationToken cancellationToken = default)
        => InitializeAsync(name, (TorrentClientInstanceConfig)config, cancellationToken);

    public async Task<bool> InitializeAsync(string name, TorrentClientInstanceConfig config, CancellationToken cancellationToken = default)
    {
        await _reconcile.WaitAsync(cancellationToken);
        try { return await ConnectAsync(name, config, cancellationToken); }
        finally { _reconcile.Release(); }
    }

    /// <summary>Explicit operator-initiated reconnection, including after credentials are restored externally.</summary>
    public async Task<bool> ForceReconnectAsync(string name, TorrentClientInstanceConfig config, CancellationToken ct = default)
    {
        await _reconcile.WaitAsync(ct);
        try
        {
            lock (_clientsLock)
            {
                _authenticationFailures.Remove(name);
                _connectionErrors.Remove(name);
                RemoveClient(name);
            }
            return await ConnectAsync(name, config, ct);
        }
        finally { _reconcile.Release(); }
    }

    /// <summary>Let a worker retry rejected credentials after the Host explicitly reconnects.</summary>
    public async Task InvalidateAuthenticationFailureAsync(string name, CancellationToken ct = default)
    {
        await _reconcile.WaitAsync(ct);
        try
        {
            lock (_clientsLock)
            {
                _authenticationFailures.Remove(name);
                _connectionErrors.Remove(name);
            }
        }
        finally { _reconcile.Release(); }
    }

    private async Task<bool> ConnectAsync(string name, TorrentClientInstanceConfig config, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        var settings = SettingsFor(config);
        var revision = _config?.Revision ?? 0;
        using var connectionScope = _logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "ClientConnection", ["ClientInstance"] = name });
        _logger.LogDebug("Client connection reconciliation: type={Type}; endpoint={Host}:{Port}; disabled={Disabled}; revision={Revision}; probeBudget=5s", config.Type, DiagnosticText.Safe(config.Host), config.Port, config.Disabled, revision);
        ITorrentClient? existing = null;
        lock (_clientsLock)
        {
            if (!config.Disabled && config.Host != "CHANGE_ME" && _settings.GetValueOrDefault(name) == settings)
                _clients.TryGetValue(name, out existing);
        }
        if (existing != null)
        {
            try
            {
                // A registered object is not proof the remote service is still available.
                var verifiedVersion = await existing.GetVersionAsync(ct);
                if (string.IsNullOrWhiteSpace(verifiedVersion))
                    throw new IOException("Torrent client returned an empty version response.");
                lock (_clientsLock)
                    if (_clients.GetValueOrDefault(name) == existing && IsRegisteredCurrent(name)
                        && _verifiedSessions.TryGetValue(name, out var previous))
                        _verifiedSessions[name] = (verifiedVersion, DateTimeOffset.UtcNow, previous.LastConnected);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                lock (_clientsLock)
                {
                    RemoveClient(name);
                    _connectionErrors[name] = "The existing torrent-client session is unavailable; reconnection will be retried. " + DiagnosticText.Error(ex);
                }
                // HTTP exceptions can include credential-bearing URLs: log only safe diagnostic context.
                _logger.LogWarning("Torrent client {Name} failed its connection health check ({ErrorType})",
                    name, ex.GetType().Name);
                return false;
            }
        }
        if (config.Disabled || config.Host == "CHANGE_ME")
        {
            lock (_clientsLock)
            {
                RemoveClient(name);
                _authenticationFailures.Remove(name);
                _connectionErrors.Remove(name);
            }
            return false;
        }
        lock (_clientsLock)
        {
            if (_authenticationFailures.TryGetValue(name, out var failure))
            {
                if (failure.Settings == settings && failure.Revision == revision)
                {
                    _logger.LogDebug("Client login deferred: credentials were rejected at revision {Revision}; waiting for changed configuration or explicit reconnect", revision);
                    return false;
                }
                _authenticationFailures.Remove(name);
            }
            RemoveClient(name);
            _connectionErrors.Remove(name);
        }
        if (config.Disabled || config.Host == "CHANGE_ME") return false;
        if (!_factories.TryGetValue(config.Type, out var factory))
        {
            lock (_clientsLock) _connectionErrors[name] = $"Unsupported client type: {config.Type}.";
            _logger.LogError("Torrent client type {Type} is not registered for {Name}", config.Type, name);
            return false;
        }
        ITorrentClient? client = null;
        try
        {
            client = factory.Create(name, config);
            if (!await client.LoginAsync(ct))
            {
                var rejectedCredentials = client.LastConnectionFailureKind == TorrentClientConnectionFailureKind.AuthenticationRejected;
                lock (_clientsLock) _connectionErrors[name] = rejectedCredentials
                    ? $"Authentication rejected. {DiagnosticText.Safe(client.LastConnectionFailure)} Check credentials or reconnect after restoring access."
                    : $"Connection/login failed. {DiagnosticText.Safe(client.LastConnectionFailure ?? "The client supplied no HTTP status or transport detail.")}";
                _logger.LogDebug("Client login failed: kind={Kind}; evidence={Evidence}; retrySuppressed={Suppressed}", client.LastConnectionFailureKind, DiagnosticText.Safe(client.LastConnectionFailure), rejectedCredentials);
                (client as IDisposable)?.Dispose();
                if (rejectedCredentials)
                    lock (_clientsLock) _authenticationFailures[name] = new AuthenticationFailure(settings, revision);
                return false;
            }
            var version = await client.GetVersionAsync(ct);
            if (string.IsNullOrWhiteSpace(version))
                throw new IOException("Torrent client returned an empty version response.");
            lock (_clientsLock)
            {
                if (!IsDesiredConnectionCurrent(name, settings))
                {
                    (client as IDisposable)?.Dispose();
                    return false;
                }
                _clients[name] = new RegisteredTorrentClient(client, TorrentClientTagTarget.From(config),
                    _scopes, () => IsDesiredConnectionCurrent(name, settings));
                _settings[name] = settings;
                _authenticationFailures.Remove(name);
                _connectionErrors.Remove(name);
                var now = DateTimeOffset.UtcNow;
                _verifiedSessions[name] = (version, now, now.UtcDateTime);
                Interlocked.Increment(ref _connectionRevision);
            }
            _logger.LogInformation("Connected torrent client {Name} ({Type}) {Version}", name, config.Type, version);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { (client as IDisposable)?.Dispose(); throw; }
        catch (Exception ex)
        {
            lock (_clientsLock) _connectionErrors[name] = $"Connection to {DiagnosticText.Safe(config.Host)}:{config.Port} failed. {DiagnosticText.Error(ex)}";
            (client as IDisposable)?.Dispose();
            _logger.LogWarning("Could not connect torrent client {Name} ({Type})", name, config.Type);
            return false;
        }
    }

    private void RemoveClient(string name)
    {
        if (_clients.Remove(name, out var client)) (client as IDisposable)?.Dispose();
        _settings.Remove(name);
        _verifiedSessions.Remove(name);
    }

    public Task<int> EnsureAllConnectedAsync(IEnumerable<KeyValuePair<string, QBitConfig>> instances, CancellationToken cancellationToken = default)
        => EnsureAllConnectedAsync(instances.Select(p => new KeyValuePair<string, TorrentClientInstanceConfig>(p.Key, p.Value)), cancellationToken);

    public Task<int> EnsureAllConnectedAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances, CancellationToken cancellationToken = default)
        => ReconcileAsync(instances, ct: cancellationToken);

    public Task<int> ReconcileAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances, bool connect = true, CancellationToken ct = default) =>
        ReconcileCoreAsync(instances, connect, probeExisting: true, ct);

    // Configuration changes need only retire obsolete connections and connect missing
    // endpoints. Periodic recovery remains responsible for probing existing sessions.
    public Task<int> ReconcileConfigurationAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances, CancellationToken ct = default) =>
        ReconcileCoreAsync(instances, connect: true, probeExisting: false, ct);

    private async Task<int> ReconcileCoreAsync(IEnumerable<KeyValuePair<string, TorrentClientInstanceConfig>> instances,
        bool connect, bool probeExisting, CancellationToken ct)
    {
        var desired = instances.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        if (!await _reconcile.WaitAsync(TimeSpan.FromSeconds(5), ct))
            throw new TimeoutException("Torrent-client reconciliation is busy; retry shortly.");
        try
        {
            lock (_clientsLock)
            {
                foreach (var name in _clients.Keys.Where(id => !desired.ContainsKey(id)).ToList())
                {
                    RemoveClient(name);
                    _authenticationFailures.Remove(name);
                }
                foreach (var name in _authenticationFailures.Keys.Where(id => !desired.ContainsKey(id)).ToList())
                    _authenticationFailures.Remove(name);
                foreach (var name in _connectionErrors.Keys.Where(id => !desired.ContainsKey(id)).ToList())
                    _connectionErrors.Remove(name);
            }
            if (!connect || !probeExisting)
            {
                // Invalidate every changed endpoint before starting any network probe.
                lock (_clientsLock)
                    foreach (var (name, config) in desired)
                        RetireChangedConnection(name, config);
            }
            if (!connect) return 0;

            var count = 0;
            foreach (var (name, config) in desired)
            {
                ct.ThrowIfCancellationRequested();
                if (!probeExisting && IsConnected(name))
                {
                    count++;
                    continue;
                }
                if (await ConnectAsync(name, config, ct)) count++;
            }
            return count;
        }
        finally { _reconcile.Release(); }
    }

    // Caller holds _clientsLock.
    private void RetireChangedConnection(string name, TorrentClientInstanceConfig config)
    {
        var settings = SettingsFor(config);
        var inactive = config.Disabled || config.Host == "CHANGE_ME";
        if (inactive || _settings.GetValueOrDefault(name) != settings)
            RemoveClient(name);
        // Keep rejected credentials suppressed until the actual connection settings change.
        if (inactive || _authenticationFailures.TryGetValue(name, out var failure)
            && failure.Settings != settings)
            _authenticationFailures.Remove(name);
        if (inactive || !_authenticationFailures.ContainsKey(name))
            _connectionErrors.Remove(name);
    }

    /// <summary>Connection errors for runtime diagnostics.</summary>
    public IReadOnlyDictionary<string, string> GetConnectionErrors()
    {
        lock (_clientsLock) return new Dictionary<string, string>(_connectionErrors, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get the client for a named qBit instance.
    /// </summary>
    public ITorrentClient? GetClient(string instanceName)
    {
        lock (_clientsLock) return IsRegisteredCurrent(instanceName) && _clients.TryGetValue(instanceName, out var client) ? client : null;
    }

    /// <summary>
    /// Get all connected (name, client) pairs.
    /// </summary>
    public IReadOnlyDictionary<string, ITorrentClient> GetAllClients()
    {
        lock (_clientsLock) return _clients.Where(pair => IsRegisteredCurrent(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true if any qBit instance is connected.
    /// </summary>
    public bool IsConnected()
    {
        lock (_clientsLock) return _clients.Keys.Any(IsRegisteredCurrent);
    }

    /// <summary>
    /// Returns true if the named qBit instance is connected.
    /// </summary>
    public bool IsConnected(string instanceName)
    {
        lock (_clientsLock) return _clients.ContainsKey(instanceName) && IsRegisteredCurrent(instanceName);
    }

    public Dictionary<string, ConnectionInfo> GetConnectionInfo()
    {
        lock (_clientsLock)
            return _clients.Where(pair => IsRegisteredCurrent(pair.Key)).ToDictionary(pair => pair.Key, pair =>
            {
                var observed = _verifiedSessions.TryGetValue(pair.Key, out var session);
                return new ConnectionInfo
                {
                    InstanceName = pair.Key,
                    IsConnected = true,
                    Capabilities = pair.Value.Capabilities,
                    LastConnected = observed ? session.LastConnected : null,
                    Version = observed ? session.Version : null,
                    ObservedAt = observed ? session.ObservedAt : null
                };
            }, StringComparer.OrdinalIgnoreCase);
    }
}

public class ConnectionInfo
{
    public string InstanceName { get; set; } = "";
    public bool IsConnected { get; set; }
    public DateTime? LastConnected { get; set; }
    public string? Version { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }
    public TorrentClientCapabilities Capabilities { get; set; } = TorrentClientCapabilities.None;
}
