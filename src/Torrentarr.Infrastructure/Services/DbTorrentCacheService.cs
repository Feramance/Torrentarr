using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>One observed torrent's optional working state; cross-pass state lives only in SQLite.</summary>
public sealed class DbTorrentCacheService(IServiceScopeFactory scopes, TorrentarrConfig config,
    ILogger<DbTorrentCacheService> logger, string owner) : ITorrentCacheService
{
    private sealed class State
    {
        public string Binding { get; set; } = "";
        public string PositiveEpoch { get; set; } = "";
        public long Expires { get; set; }
        public long IgnoreUntil { get; set; }
        public long AllowlistRetryAt { get; set; }
        public bool Priorities { get; set; }
        public bool Filtered { get; set; }
        public Dictionary<string, string> Diagnostics { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly string _prefix = "torrent-runtime-cache:v1:" + Digest(owner.ToUpperInvariant()) + ":";
    // Positive file inspection flags were never valid across process restarts.
    private readonly string _positiveEpoch = Guid.NewGuid().ToString("N");
    private long _positiveGeneration;
    private readonly long _processStarted = System.Diagnostics.Stopwatch.GetTimestamp();
    private long PositiveGeneration => Interlocked.Read(ref _positiveGeneration);
    private string PositiveEpoch(long generation) => _positiveEpoch + ":" + generation + ":"
        + (long)System.Diagnostics.Stopwatch.GetElapsedTime(_processStarted).TotalDays + ":" + config.Revision;
    private void FencePositiveEpoch() => Interlocked.Increment(ref _positiveGeneration);
    private readonly AsyncLocal<Observation?> _active = new();
    private readonly AsyncLocal<string?> _fingerprint = new();
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private string Key(string client, string hash) => _prefix + Digest(client.ToUpperInvariant() + "\0" + hash.ToUpperInvariant());
    private string ConfigFingerprint() => Digest(JsonConvert.SerializeObject(new { config.Settings, config.TorrentClients, config.ArrInstances, config.Trackers, config.WebUI }));

    private sealed class Pass(DbTorrentCacheService service, string? previous) : IDisposable
    {
        public void Dispose() => service._fingerprint.Value = previous;
    }

    internal IDisposable BeginPass()
    {
        var previous = _fingerprint.Value;
        _fingerprint.Value = ConfigFingerprint();
        return new Pass(this, previous);
    }

    private sealed class Observation(DbTorrentCacheService service, TorrentarrDbContext db, TorrentInfo torrent,
        string key, string binding, bool bound, long generation, string positiveEpoch, Observation? previous) : IDisposable
    {
        internal readonly string Client = torrent.ClientInstanceId;
        internal readonly string Hash = torrent.Hash;
        internal readonly long AddedOn = torrent.AddedOn;
        internal readonly string? EndpointBinding = torrent.EndpointBinding;
        internal readonly string Binding = binding;
        internal string? Name = string.IsNullOrWhiteSpace(torrent.Name) ? null : torrent.Name;
        internal string? Category = torrent.HasObservedCategory ? torrent.Category : null;
        private State? _state;
        private string? _raw;
        private bool _dirty;
        private bool _canSave = bound;
        private bool _needsReset;
        private bool _invalidatedPositive;
        private bool _disposed;

        internal bool PositiveCurrent => generation == service.PositiveGeneration;

        internal bool Matches(string client, string hash) => !_disposed && string.Equals(Client, client, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Hash, hash, StringComparison.OrdinalIgnoreCase);

        internal State Data
        {
            get
            {
                if (_state != null) return _state;
                var now = DateTime.UtcNow.Ticks;
                if (_canSave)
                {
                    try
                    {
                        _raw = service.Bounded(db, () => MaintenancePersistence.ReadRaw(db, key));
                        if (_raw != null && ReadState(_raw, Binding, now) is { } saved)
                        {
                            _state = saved;
                            if (saved.PositiveEpoch != positiveEpoch || !PositiveCurrent)
                            {
                                _needsReset = saved.Priorities || saved.Filtered;
                                saved.Priorities = saved.Filtered = false;
                                saved.PositiveEpoch = positiveEpoch;
                            }
                        }
                    }
                    catch (JsonException) { } // optional state, never authority for a recovered action
                    catch (Exception ex) { _canSave = false; service.LogUnavailable(ex); }
                }
                _needsReset |= _raw != null && _state == null;
                _state ??= NewState();
                return _state;
            }
        }

        internal void Changed() => _dirty = true;

        private State NewState() => new() { Binding = Binding, PositiveEpoch = positiveEpoch, Expires = DateTime.UtcNow.AddHours(24).Ticks };

        internal void Invalidate()
        {
            _ = Data;
            _invalidatedPositive |= db.Database.IsSqlite() && (_raw != null || !_canSave);
            _needsReset = _raw != null;
            _dirty = true;
            Name = string.IsNullOrWhiteSpace(torrent.Name) ? null : torrent.Name;
            Category = torrent.HasObservedCategory ? torrent.Category : null;
            _state = NewState();
        }

        internal void InvalidateFileFiltering()
        {
            var state = Data;
            // A mismatched stored binding can still hold positive flags even
            // when the current observation has already reset its local state.
            _invalidatedPositive |= db.Database.IsSqlite() && (!_canSave || state.Filtered || state.Priorities || _raw != null && _needsReset);
            if (!state.Filtered && !state.Priorities) return;
            state.Filtered = state.Priorities = false;
            Changed();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            service._active.Value = previous;
            // A failed invalidation must never expose an old positive cache entry
            // on the next pass. Fence this worker's positive epoch, not durable
            // safety records or hints, when the exact committed reset is uncertain.
            var confirmed = !_invalidatedPositive;
            try
            {
                if (!_canSave || _state == null || !_dirty && !_needsReset || !service.ConfigCurrent()) return;
                if (_raw == null && !_state.Priorities && !_state.Filtered
                    && _state.IgnoreUntil == 0 && _state.AllowlistRetryAt == 0 && _state.Diagnostics.Count == 0) return;
                var payload = JsonConvert.SerializeObject(_state);
                if (!_invalidatedPositive && payload == _raw) return;
                var changed = service.Bounded(db, () => _raw == null
                    ? SqliteWriteRetry.ExecuteProviderCommand(db, "INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ($key, $data) ON CONFLICT(Key) DO NOTHING",
                        ("$key", key), ("$data", payload))
                    : SqliteWriteRetry.ExecuteProviderCommand(db, "UPDATE torrentarr_maintenance_state SET Data=$data WHERE Key=$key AND Data=$original",
                        ("$key", key), ("$data", payload), ("$original", _raw)));
                confirmed = changed == 1 && db.Database.CurrentTransaction == null;
            }
            catch (Exception ex) { service.LogUnavailable(ex); }
            finally { if (_invalidatedPositive && !confirmed) service.FencePositiveEpoch(); }
        }
    }

    private static State? ReadState(string raw, string binding, long now)
    {
        // Do not coerce malformed JSON values into a positive file decision.
        var value = Newtonsoft.Json.Linq.JObject.Parse(raw,
            new Newtonsoft.Json.Linq.JsonLoadSettings { DuplicatePropertyNameHandling = Newtonsoft.Json.Linq.DuplicatePropertyNameHandling.Error });
        if (value.Count != 8
            || value["Binding"]?.Type != Newtonsoft.Json.Linq.JTokenType.String
            || value["PositiveEpoch"]?.Type != Newtonsoft.Json.Linq.JTokenType.String
            || value["Expires"]?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
            || value["IgnoreUntil"]?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
            || value["AllowlistRetryAt"]?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
            || value["Priorities"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean
            || value["Filtered"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean
            || value["Diagnostics"] is not Newtonsoft.Json.Linq.JObject diagnostics
            || diagnostics.Properties().Any(property => property.Value.Type != Newtonsoft.Json.Linq.JTokenType.String))
            return null;
        return value.ToObject<State>() is { } saved && saved.Binding == binding
            && saved.Expires > now && saved.Expires <= DateTime.UtcNow.AddHours(24).Ticks
            && saved.IgnoreUntil >= 0 && saved.AllowlistRetryAt >= 0 && saved.AllowlistRetryAt <= now
            ? saved : null;
    }

    private bool ConfigCurrent() => config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending();

    internal IDisposable? BeginObservation(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var previous = _active.Value;
        var binding = Digest(JsonConvert.SerializeObject(new
        {
            torrent.EndpointBinding,
            torrent.AddedOn,
            torrent.Category,
            torrent.SavePath,
            torrent.ContentPath,
            Owner = TorrentLibraryIdentity.ResolveProcessingScope(config, torrent),
            Config = _fingerprint.Value ?? ConfigFingerprint()
        }));
        if (previous != null && previous.Matches(torrent.ClientInstanceId, torrent.Hash) && previous.Binding == binding) return null;
        var generation = PositiveGeneration;
        var observation = new Observation(this, db, torrent, Key(torrent.ClientInstanceId, torrent.Hash), binding,
            db.Database.IsSqlite() && TorrentLibraryIdentity.IsBound(torrent), generation, PositiveEpoch(generation), previous);
        _active.Value = observation;
        return observation;
    }

    private T Bounded<T>(TorrentarrDbContext db, Func<T> operation)
    {
        var timeout = db.Database.GetCommandTimeout();
        try { using var recovery = SqliteFailureLogging.EnterRecovery("optional torrent working state"); db.Database.SetCommandTimeout(1); return operation(); }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    private void LogUnavailable(Exception ex)
    {
        switch (SqliteWriteRetry.FindSqlite(ex))
        {
            case { SqliteErrorCode: 5 or 6 }:
                logger.LogDebug("Optional torrent working state deferred by SQLite contention; fresh checks remain eligible");
                break;
            case { } sqlite:
                logger.LogError("Optional torrent working state unavailable (SQLite {Code}/{ExtendedCode}); fresh checks remain eligible", sqlite.SqliteErrorCode, sqlite.SqliteExtendedErrorCode);
                break;
            default:
                logger.LogError("Optional torrent working state unavailable ({ErrorType}); fresh checks remain eligible", ex.GetType().Name);
                break;
        }
    }

    private Observation? Current(string client, string hash) =>
        _active.Value is { } observation && observation.Matches(client, hash) ? observation : null;

    internal TorrentSubjectDisplay? GetObservedSubject(string client, string hash)
        => Current(client, hash) is { } observation
            ? new(client, hash, observation.Name, observation.Category, observation.AddedOn > 0 ? observation.AddedOn : null, observation.EndpointBinding) : null;

    public string? GetCategory(string instanceId, string hash) => Current(instanceId, hash)?.Category;
    public void SetCategory(string instanceId, string hash, string category) { if (Current(instanceId, hash) is { } o) o.Category = category; }
    public string? GetName(string instanceId, string hash) => Current(instanceId, hash)?.Name;
    public void SetName(string instanceId, string hash, string name) { if (Current(instanceId, hash) is { } o) o.Name = name; }
    public bool IsInIgnoreCache(string instanceId, string hash) => Current(instanceId, hash) is { } o && o.Data.IgnoreUntil > DateTime.UtcNow.Ticks;
    public void AddToIgnoreCache(string instanceId, string hash, TimeSpan duration)
    { if (Current(instanceId, hash) is { } o) { o.Data.IgnoreUntil = DateTime.UtcNow.Add(duration).Ticks; o.Changed(); } }
    public bool AreFilePrioritiesApplied(string qBitInstanceName, string hash) => Current(qBitInstanceName, hash) is { PositiveCurrent: true } o && o.Data.Priorities;
    public void MarkFilePrioritiesApplied(string qBitInstanceName, string hash)
    { if (Current(qBitInstanceName, hash) is { PositiveCurrent: true } o && !o.Data.Priorities) { o.Data.Priorities = true; o.Changed(); } }
    public bool IsFileFiltered(string qBitInstanceName, string hash) => Current(qBitInstanceName, hash) is { PositiveCurrent: true } o && o.Data.Filtered;
    public void MarkFileFiltered(string qBitInstanceName, string hash)
    { if (Current(qBitInstanceName, hash) is { PositiveCurrent: true } o && !o.Data.Filtered) { o.Data.Filtered = true; o.Changed(); } }
    public void InvalidateFileFiltering(string instanceId, string hash)
    { Current(instanceId, hash)?.InvalidateFileFiltering(); }
    public bool IsAllowlistRetryCoolingDown(string qBitInstanceName, string hash, TimeSpan cooldown) =>
        Current(qBitInstanceName, hash) is { } o && o.Data.AllowlistRetryAt > 0
            && DateTime.UtcNow.Ticks - o.Data.AllowlistRetryAt < cooldown.Ticks;
    public void MarkAllowlistRetry(string qBitInstanceName, string hash)
    { if (Current(qBitInstanceName, hash) is { } o) { o.Data.AllowlistRetryAt = DateTime.UtcNow.Ticks; o.Changed(); } }
    public bool DiagnosticChanged(string instanceId, string hash, string stream, string? evidence)
    {
        if (Current(instanceId, hash) is not { } o) return evidence != null;
        var diagnostics = o.Data.Diagnostics;
        if (evidence == null)
        {
            if (!diagnostics.Remove(stream)) return false;
            o.Changed();
            return true;
        }
        if (diagnostics.GetValueOrDefault(stream) == evidence) return false;
        diagnostics[stream] = evidence;
        o.Changed();
        return true;
    }
    public void InvalidateTorrent(string instanceId, string hash)
    { if (Current(instanceId, hash) is { } o) o.Invalidate(); }

    public void Clear() => Prune(all: true);
    public void CleanExpired() => Prune(all: false);

    private void Prune(bool all)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (!db.Database.IsSqlite()) return;
        try
        {
            var prefix = !all && (owner is "host" or "standalone") ? "torrent-runtime-cache:v1:" : _prefix;
            var end = prefix + "~";
            var instant = DateTime.UtcNow;
            var now = instant.Ticks;
            var latest = instant.AddHours(24).Ticks;
            Bounded(db, () =>
            {
                if (all) return SqliteWriteRetry.ExecuteProviderCommand(db, "DELETE FROM torrentarr_maintenance_state WHERE Key >= $prefix AND Key < $end", ("$prefix", prefix), ("$end", end));
                // No writer is needed when there is no expired state.
                var expired = db.MaintenanceState.FromSqlInterpolated($"""
                    SELECT Key, Data FROM torrentarr_maintenance_state
                    WHERE Key >= {prefix} AND Key < {end}
                    AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.Expires') IS NOT 'integer'
                        OR json_extract(Data,'$.Expires') <= {now} OR json_extract(Data,'$.Expires') > {latest} ELSE 1 END
                    LIMIT 128
                    """).AsNoTracking().Select(row => row.Key).ToList();
                return expired.Count == 0 ? 0 : SqliteWriteRetry.ExecuteProviderCommand(db, """
                    DELETE FROM torrentarr_maintenance_state WHERE Key IN (SELECT value FROM json_each($keys))
                    AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.Expires') IS NOT 'integer'
                        OR json_extract(Data,'$.Expires') <= $now OR json_extract(Data,'$.Expires') > $latest ELSE 1 END
                    """, ("$keys", JsonConvert.SerializeObject(expired)), ("$now", now), ("$latest", latest));
            });
        }
        catch (Exception ex) { LogUnavailable(ex); }
    }
}
