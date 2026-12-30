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
    private readonly long _processStarted = System.Diagnostics.Stopwatch.GetTimestamp();
    private string PositiveEpoch => _positiveEpoch + ":" + (long)System.Diagnostics.Stopwatch.GetElapsedTime(_processStarted).TotalDays
        + ":" + config.Revision;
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
        string key, string binding, bool bound, Observation? previous) : IDisposable
    {
        internal readonly string Client = torrent.ClientInstanceId;
        internal readonly string Hash = torrent.Hash;
        internal readonly string Binding = binding;
        internal string? Name = string.IsNullOrWhiteSpace(torrent.Name) ? null : torrent.Name;
        internal string? Category = torrent.HasObservedCategory ? torrent.Category : null;
        private State? _state;
        private string? _raw;
        private bool _dirty;
        private bool _canSave = bound;
        private bool _needsReset;
        private bool _disposed;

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
                            if (saved.PositiveEpoch != service.PositiveEpoch)
                            {
                                _needsReset = saved.Priorities || saved.Filtered;
                                saved.Priorities = saved.Filtered = false;
                                saved.PositiveEpoch = service.PositiveEpoch;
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

        private State NewState() => new() { Binding = Binding, PositiveEpoch = service.PositiveEpoch, Expires = DateTime.UtcNow.AddHours(24).Ticks };

        internal void Invalidate()
        {
            _ = Data;
            _needsReset = _raw != null;
            _dirty = true;
            Name = string.IsNullOrWhiteSpace(torrent.Name) ? null : torrent.Name;
            Category = torrent.HasObservedCategory ? torrent.Category : null;
            _state = NewState();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            service._active.Value = previous;
            if (!_canSave || _state == null || !_dirty && !_needsReset || !service.ConfigCurrent()) return;
            // Do not serialize or write empty optional state for the common uncached torrent.
            if (_raw == null && !_state.Priorities && !_state.Filtered
                && _state.IgnoreUntil == 0 && _state.AllowlistRetryAt == 0 && _state.Diagnostics.Count == 0) return;
            var payload = JsonConvert.SerializeObject(_state);
            try
            {
                service.Bounded(db, () => _raw == null
                    ? db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {payload}) ON CONFLICT(Key) DO NOTHING")
                    : db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={payload} WHERE Key={key} AND Data={_raw}"));
            }
            catch (Exception ex) { service.LogUnavailable(ex); }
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
            Owner = TorrentLibraryIdentity.Owner(config, torrent),
            Config = _fingerprint.Value ?? ConfigFingerprint()
        }));
        if (previous != null && previous.Matches(torrent.ClientInstanceId, torrent.Hash) && previous.Binding == binding) return null;
        var observation = new Observation(this, db, torrent, Key(torrent.ClientInstanceId, torrent.Hash), binding,
            db.Database.IsSqlite() && TorrentLibraryIdentity.IsBound(torrent), previous);
        _active.Value = observation;
        return observation;
    }

    private T Bounded<T>(TorrentarrDbContext db, Func<T> operation)
    {
        var timeout = db.Database.GetCommandTimeout();
        try { db.Database.SetCommandTimeout(1); return operation(); }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    private void LogUnavailable(Exception ex) =>
        logger.LogDebug("Optional torrent working state unavailable ({ErrorType}); fresh checks remain eligible", ex.GetType().Name);

    private Observation? Current(string client, string hash) =>
        _active.Value is { } observation && observation.Matches(client, hash) ? observation : null;

    public string? GetCategory(string instanceId, string hash) => Current(instanceId, hash)?.Category;
    public void SetCategory(string instanceId, string hash, string category) { if (Current(instanceId, hash) is { } o) o.Category = category; }
    public string? GetName(string instanceId, string hash) => Current(instanceId, hash)?.Name;
    public void SetName(string instanceId, string hash, string name) { if (Current(instanceId, hash) is { } o) o.Name = name; }
    public bool IsInIgnoreCache(string instanceId, string hash) => Current(instanceId, hash) is { } o && o.Data.IgnoreUntil > DateTime.UtcNow.Ticks;
    public void AddToIgnoreCache(string instanceId, string hash, TimeSpan duration)
    { if (Current(instanceId, hash) is { } o) { o.Data.IgnoreUntil = DateTime.UtcNow.Add(duration).Ticks; o.Changed(); } }
    public bool AreFilePrioritiesApplied(string qBitInstanceName, string hash) => Current(qBitInstanceName, hash)?.Data.Priorities == true;
    public void MarkFilePrioritiesApplied(string qBitInstanceName, string hash)
    { if (Current(qBitInstanceName, hash) is { } o && !o.Data.Priorities) { o.Data.Priorities = true; o.Changed(); } }
    public bool IsFileFiltered(string qBitInstanceName, string hash) => Current(qBitInstanceName, hash)?.Data.Filtered == true;
    public void MarkFileFiltered(string qBitInstanceName, string hash)
    { if (Current(qBitInstanceName, hash) is { } o && !o.Data.Filtered) { o.Data.Filtered = true; o.Changed(); } }
    public void InvalidateFileFiltering(string instanceId, string hash)
    { if (Current(instanceId, hash) is { } o && (o.Data.Filtered || o.Data.Priorities)) { o.Data.Filtered = false; o.Data.Priorities = false; o.Changed(); } }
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
                if (all) return db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key >= {prefix} AND Key < {end}");
                // No writer is needed when there is no expired state.
                var expired = db.MaintenanceState.FromSqlInterpolated($"""
                    SELECT Key, Data FROM torrentarr_maintenance_state
                    WHERE Key >= {prefix} AND Key < {end}
                    AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.Expires') IS NOT 'integer'
                        OR json_extract(Data,'$.Expires') <= {now} OR json_extract(Data,'$.Expires') > {latest} ELSE 1 END
                    LIMIT 128
                    """).AsNoTracking().Select(row => row.Key).ToList();
                return expired.Count == 0 ? 0 : db.Database.ExecuteSqlInterpolated($"""
                    DELETE FROM torrentarr_maintenance_state WHERE Key IN (SELECT value FROM json_each({JsonConvert.SerializeObject(expired)}))
                    AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.Expires') IS NOT 'integer'
                        OR json_extract(Data,'$.Expires') <= {now} OR json_extract(Data,'$.Expires') > {latest} ELSE 1 END
                    """);
            });
        }
        catch (Exception ex) { LogUnavailable(ex); }
    }
}
