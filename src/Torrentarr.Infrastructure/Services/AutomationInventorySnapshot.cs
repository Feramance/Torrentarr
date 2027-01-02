using System.Collections.Concurrent;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal sealed record TrackerHealthEvidence(string Host, int Status, bool HasMessage, bool Unregistered)
{
    internal bool Healthy => Status == 2 && !HasMessage;
    internal static TrackerHealthEvidence From(TorrentTracker tracker, bool unregistered = false)
        => new(SeedingService.ExtractTrackerHost(tracker.Url), tracker.Status, !string.IsNullOrWhiteSpace(tracker.Msg), unregistered);
}
internal sealed record AutomationTrackerInspection(DateTimeOffset At, List<TrackerHealthEvidence> Trackers, long AddedOn);
internal sealed record AutomationTrackerAttempt(long Sweep, long AddedOn);
internal sealed record AutomationPartialRisk(long AddedOn, string? EndpointBinding, string Category, List<ProtectionDecision> Decisions);
internal sealed record AutomationProcessingState(AutomationTrackerInspection? Inspection = null,
    List<ProtectionDecision>? Protection = null, AutomationPartialRisk? Partial = null, AutomationTrackerAttempt? Attempt = null);

internal sealed record AutomationInventoryEntry(string Hash, long AddedOn, string Category, string? EndpointBinding,
    string State, string Tags, double Progress, long? AmountLeft, bool? HasMetadata,
    DateTimeOffset? NativeObservationStartedAt, bool Reserved, bool Excluded, AutomationProcessingState? Processing = null)
{
    internal static AutomationInventoryEntry From(TorrentInfo t)
    {
        var reserved = t.IsAutomationExcluded();
        return new(t.Hash, t.AddedOn, t.Category, t.EndpointBinding, t.State, t.Tags,
            t.Progress, t.ObservedAmountLeft, t.ReportedHasMetadata, t.NativeObservationStartedAt, reserved, reserved);
    }
}

// A fresh native observation is shared only while the inspection runs. After its atomic commit,
// readers use the indexed database snapshot; a missing generation is not proof of an absent hash.
internal sealed class AutomationInventorySnapshot(string clientId, IServiceScopeFactory? scopes = null)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };
    internal sealed record Manifest(int Count, string KeyDigest, bool HasPartialRisk = false, bool? HasProtection = null, int? ProtectionCount = null, string? ProtectionKeyDigest = null, int ProjectionVersion = 2);
    internal static byte[] Serialize(AutomationInventoryEntry row)
    {
        static ProtectionDecision Minimal(ProtectionDecision source)
        {
            var decision = source.Copy();
            decision.TrackerMessageReported |= !string.IsNullOrWhiteSpace(source.TrackerMessage);
            decision.TrackerCause ??= TrackerRecovery.Diagnose(source.TrackerMessage).Cause;
            decision.TrackerNetworkFailure |= OperationalIssueMonitor.NetworkFailure(source);
            decision.TrackerRegistrationLost |= TrackerRecovery.TorrentRegistrationLost(source.TrackerStatus, source.TrackerMessage);
            decision.TrackerRegistrationRejected |= TrackerRecovery.IsRegistrationRejection(source.TrackerStatus, source.TrackerMessage);
            decision.TorrentName = "";
            decision.TrackerMessage = null;
            decision.ObservedSeedSeconds = decision.RemainingSeedSeconds = -1;
            decision.EstimatedCompletion = decision.EstimatedLocalClearance = null;
            return decision;
        }
        var state = row.Processing;
        return JsonSerializer.SerializeToUtf8Bytes(row with
        {
            Processing = state == null ? null : state with
            {
                Protection = state.Protection?.Select(Minimal).ToList(),
                Partial = state.Partial == null ? null : state.Partial with { Decisions = state.Partial.Decisions.Select(Minimal).ToList() }
            }
        }, Json);
    }
    internal static AutomationInventoryEntry? Deserialize(byte[] data) => JsonSerializer.Deserialize<AutomationInventoryEntry>(data, Json);

    private static Manifest MakeManifest(IEnumerable<string> keys)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var count = 0;
        foreach (var key in keys)
        {
            var bytes = Encoding.UTF8.GetBytes(key);
            digest.AppendData(BitConverter.GetBytes(bytes.Length));
            digest.AppendData(bytes);
            count++;
        }
        return new(count, Convert.ToHexString(digest.GetHashAndReset()));
    }

    private readonly string _client = clientId.ToUpperInvariant();
    private readonly string _generation = Guid.NewGuid().ToString("N");
    private ConcurrentDictionary<string, AutomationInventoryEntry>? _working = new(StringComparer.OrdinalIgnoreCase);
    private bool _published;

    internal bool IsAvailable => Volatile.Read(ref _working) != null || Volatile.Read(ref _published);

    internal IReadOnlyDictionary<string, AutomationInventoryEntry> WorkingEntries => _working!;

    internal void Add(TorrentInfo torrent, AutomationProcessingState? previous = null)
    {
        var item = AutomationInventoryEntry.From(torrent);
        if (!item.Excluded) item = item with { Processing = previous };
        if (!_working!.TryAdd(torrent.Hash, item) && item.Excluded)
            _working[torrent.Hash] = _working[torrent.Hash] with { Excluded = true, Processing = null };
    }

    internal void ResetProcessing()
    {
        if (Volatile.Read(ref _working) is not { } working) return;
        foreach (var (key, entry) in working) working[key] = entry with { Processing = null };
    }

    internal void DiscardConfirmedAbsent(TorrentInfo torrent)
    {
        if (Volatile.Read(ref _working) is not { } working) return;
        while (working.TryGetValue(torrent.Hash, out var item) && item.AddedOn == torrent.AddedOn && item.EndpointBinding == torrent.EndpointBinding)
            if (working.TryRemove(new KeyValuePair<string, AutomationInventoryEntry>(torrent.Hash, item))) return;
    }

    internal void UpdateProcessing(string hash, Func<AutomationInventoryEntry, AutomationProcessingState, AutomationProcessingState> update)
    {
        if (Volatile.Read(ref _working) is not { } working) return;
        while (working.TryGetValue(hash, out var entry) && !entry.Excluded)
        {
            var next = entry with { Processing = update(entry, entry.Processing ?? new()) };
            if (working.TryUpdate(hash, next, entry)) return;
        }
    }

    internal bool HasPartialRisk(TorrentarrDbContext db, ReadCache? cache = null)
    {
        if (Volatile.Read(ref _working) is { } working) return working.Values.Any(entry => entry.Processing?.Partial != null);
        cache ??= new ReadCache();
        return VerifyComplete(db, cache) && cache.TryManifest(_generation, out var manifest) && manifest.HasPartialRisk;
    }

    internal IEnumerable<string> ProtectionHashes(TorrentarrDbContext db, ReadCache cache)
    {
        if (Volatile.Read(ref _working) is { } working)
            return working.Values.Where(HasProtection).Select(entry => entry.Hash).ToArray();
        if (!VerifyComplete(db, cache) || !cache.TryManifest(_generation, out var manifest) || manifest.HasProtection == false) return [];
        var all = cache.GetVerifiedKeys(_generation) ?? [];
        // Pre-projection manifests are safe to read conservatively until the next publication.
        if (manifest.ProtectionCount == null || manifest.ProtectionKeyDigest == null) return all;
        if (manifest.ProtectionCount == manifest.Count && manifest.ProtectionKeyDigest == manifest.KeyDigest) return all;
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("protected inventory read");
            db.Database.SetCommandTimeout(1);
            var protectedKeys = db.Set<AutomationInventoryRecord>().AsNoTracking()
                .Where(row => row.Client == _client && row.Generation == _generation && row.HasProtection && row.Hash != "")
                .OrderBy(row => row.Hash).Select(row => row.Hash).ToArray();
            var actual = MakeManifest(protectedKeys);
            if (actual.Count == manifest.ProtectionCount && actual.KeyDigest == manifest.ProtectionKeyDigest
                && protectedKeys.All(key => Array.BinarySearch(all, key, StringComparer.Ordinal) >= 0)) return protectedKeys;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException) { }
        finally { db.Database.SetCommandTimeout(timeout); }
        Volatile.Write(ref _published, false);
        return [];
    }

    private static bool HasProtection(AutomationInventoryEntry entry) => entry.Processing?.Protection != null || entry.Processing?.Partial != null;

    // Per-operation cache, never kept in a singleton or shared across loops.
    internal sealed class ReadCache
    {
        private readonly Dictionary<(string Generation, string Hash), AutomationInventoryEntry?> _entries = [];
        private readonly Dictionary<string, string[]?> _manifests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Manifest> _headers = new(StringComparer.Ordinal);
        internal bool TryManifest(string generation, out Manifest manifest) => _headers.TryGetValue(generation, out manifest!);
        internal void PutManifest(string generation, Manifest manifest) => _headers[generation] = manifest;
        internal string[]? GetVerifiedKeys(string generation) => _manifests.GetValueOrDefault(generation);
        internal string[]? VerifiedKeys(string generation, Func<string[]?> verify)
        {
            if (_manifests.TryGetValue(generation, out var cached)) return cached;
            return _manifests[generation] = verify();
        }
        internal bool TryGet(string generation, string hash, out AutomationInventoryEntry? entry)
            => _entries.TryGetValue((generation, hash), out entry);
        internal void ResetEntries() => _entries.Clear();
        internal void Prepare(int count)
        {
            if (_entries.Count + count > 64) _entries.Clear();
        }
        internal void Put(string generation, string hash, AutomationInventoryEntry? entry)
            => _entries[(generation, hash)] = entry;
    }

    internal bool TryGetValue(string hash, out AutomationInventoryEntry entry)
    {
        if (Volatile.Read(ref _working) is { } working) return working.TryGetValue(hash, out entry!);
        if (!Volatile.Read(ref _published) || scopes == null)
        {
            entry = null!;
            return false;
        }
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        return TryGetValue(db, hash, out entry);
    }

    internal bool ContainsKey(string hash) => TryGetValue(hash, out _);

    internal bool VerifyComplete(TorrentarrDbContext? db = null, ReadCache? cache = null)
    {
        if (Volatile.Read(ref _working) != null) return true;
        if (!Volatile.Read(ref _published)) return false;
        // The reserved marker key is never a torrent; an absence read verifies the full key manifest.
        if (db != null) TryGetValue(db, "", out _, cache);
        else if (scopes != null)
        {
            using var scope = scopes.CreateScope();
            TryGetValue(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), "", out _, cache);
        }
        else return false;
        return Volatile.Read(ref _published);
    }

    internal bool TryGetValue(TorrentarrDbContext db, string hash, out AutomationInventoryEntry entry,
        ReadCache? cache = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _working) is { } working) return working.TryGetValue(hash, out entry!);
        entry = null!;
        if (!Volatile.Read(ref _published)) return false;
        cache ??= new ReadCache();
        var key = hash.ToUpperInvariant();
        if (!cache.TryGet(_generation, key, out var result))
        {
            if (!Prefetch(db, [key], cache, ct) || !cache.TryGet(_generation, key, out result)) return false;
        }
        entry = result!;
        return entry != null && Volatile.Read(ref _published);
    }

    internal bool Prefetch(TorrentarrDbContext db, IEnumerable<string> hashes, ReadCache cache, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _working) != null) return true;
        if (!Volatile.Read(ref _published)) return false;
        var keys = hashes.Select(hash => hash.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length > 64) throw new ArgumentOutOfRangeException(nameof(hashes), "Inventory reads are limited to 64 hashes.");
        cache.Prepare(keys.Length);
        keys = keys.Where(key => !cache.TryGet(_generation, key, out _)).ToArray();
        if (keys.Length == 0) return true;

        bool Read()
        {
            var timeout = db.Database.GetCommandTimeout();
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("inventory snapshot read");
                db.Database.SetCommandTimeout(1);
                var rows = db.Set<AutomationInventoryRecord>().AsNoTracking()
                    .Where(p => p.Client == _client && p.Generation == _generation && (p.Hash == "" || keys.Contains(p.Hash)))
                    .Select(p => new { p.Hash, p.Data, p.Digest }).ToDictionary(p => p.Hash, StringComparer.Ordinal);
                if (!rows.TryGetValue("", out var marker) || !SHA256.HashData(marker.Data).AsSpan().SequenceEqual(marker.Digest)) return false;
                var manifest = JsonSerializer.Deserialize<Manifest>(marker.Data, Json);
                if (manifest == null || manifest is { HasPartialRisk: true, HasProtection: false }
                    || (manifest.ProtectionCount == null) != (manifest.ProtectionKeyDigest == null)
                    || manifest.ProtectionCount is { } count && (count < 0 || count > manifest.Count
                        || manifest.HasProtection != (count > 0) || manifest.HasPartialRisk && count == 0)) return false;
                cache.PutManifest(_generation, manifest);
                string[]? VerifiedKeys()
                {
                    var found = db.Set<AutomationInventoryRecord>().AsNoTracking()
                        .Where(p => p.Client == _client && p.Generation == _generation && p.Hash != "")
                        .OrderBy(p => p.Hash).Select(p => p.Hash).ToArray();
                    var actual = MakeManifest(found);
                    return actual.Count == manifest.Count && actual.KeyDigest == manifest.KeyDigest ? found : null;
                }
                foreach (var key in keys)
                {
                    ct.ThrowIfCancellationRequested();
                    if (key == "" || !rows.TryGetValue(key, out var row))
                    {
                        // A missing stored row is not absence unless the full committed key set still agrees.
                        var verified = cache.VerifiedKeys(_generation, VerifiedKeys);
                        if (verified == null || Array.BinarySearch(verified, key, StringComparer.Ordinal) >= 0) return false;
                        cache.Put(_generation, key, null);
                        continue;
                    }
                    if (!SHA256.HashData(row.Data).AsSpan().SequenceEqual(row.Digest)) return false;
                    var item = Deserialize(row.Data);
                    if (item == null || !string.Equals(item.Hash, key, StringComparison.OrdinalIgnoreCase)) return false;
                    cache.Put(_generation, key, item);
                }
                return true;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or JsonException or InvalidOperationException)
            {
                return false;
            }
            finally { db.Database.SetCommandTimeout(timeout); }
        }
        if (Read()) return Volatile.Read(ref _published);
        // Make every proof that observed this snapshot recheck its current generation.
        Volatile.Write(ref _published, false);
        return false;
    }

    internal static void PruneRemovedClients(TorrentarrDbContext db, IEnumerable<string> enabled)
    {
        if (!db.Database.IsSqlite()) return;
        var active = enabled.Select(id => id.ToUpperInvariant()).ToArray();
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            db.Database.SetCommandTimeout(1);
            db.Set<AutomationInventoryRecord>().Where(p => !active.Contains(p.Client)).ExecuteDelete();
        }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    internal void Finish(TorrentarrDbContext db, Func<bool> current, CancellationToken ct)
    {
        try
        {
            if (!db.Database.IsSqlite() || ct.IsCancellationRequested || !current()) return;
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var previousTimeout = connection.DefaultTimeout;
            var commandTimeout = db.Database.GetCommandTimeout();
            try
            {
                connection.DefaultTimeout = 1;
                db.Database.SetCommandTimeout(1);
                db.Database.OpenConnection();
                using var settings = connection.CreateCommand();
                settings.CommandTimeout = 1;
                int ReadPragma(string name)
                {
                    settings.CommandText = "PRAGMA " + name;
                    return Convert.ToInt32(settings.ExecuteScalar());
                }
                void SetPragma(string name, int value)
                {
                    settings.CommandText = $"PRAGMA {name}={value.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                    settings.ExecuteNonQuery();
                }
                int? previousTempStore = null, previousTempCache = null;
                var stageCreated = false;
                try
                {
                    // Changing temp_store invalidates other temporary objects. This scope owns none of those.
                    settings.CommandText = "SELECT count(*) FROM sqlite_temp_master";
                    if (Convert.ToInt32(settings.ExecuteScalar()) != 0)
                        throw new IOException("Inspection inventory staging requires an unused temporary database.");
                    previousTempStore = ReadPragma("temp_store");
                    previousTempCache = ReadPragma("temp.cache_size");
                    if (previousTempStore != 1) SetPragma("temp_store", 1);
                    if (ReadPragma("temp_store") != 1) throw new IOException("SQLite could not enable disk-backed inventory staging.");
                    SetPragma("temp.cache_size", -2048);
                    // Serialize one row at a time into connection-local disk staging before taking the shared writer.
                    // Publication remains a single atomic replacement; no other reader can see the staged generation.
                    db.Database.ExecuteSqlRaw("CREATE TEMP TABLE torrentarr_inventory_stage (Hash TEXT NOT NULL, Data BLOB NOT NULL, Digest BLOB NOT NULL, HasProtection INTEGER NOT NULL)");
                    stageCreated = true;
                    using (var staging = connection.BeginTransaction(deferred: true))
                    using (var insert = connection.CreateCommand())
                    {
                        insert.Transaction = staging;
                        insert.CommandTimeout = 1;
                        insert.CommandText = "INSERT INTO temp.torrentarr_inventory_stage (Hash, Data, Digest, HasProtection) VALUES ($hash,$data,$digest,$protection)";
                        var key = insert.Parameters.Add("$hash", SqliteType.Text);
                        var payload = insert.Parameters.Add("$data", SqliteType.Blob);
                        var digest = insert.Parameters.Add("$digest", SqliteType.Blob);
                        var hasProtection = insert.Parameters.Add("$protection", SqliteType.Integer);
                        void Stage(string hash, byte[] data, bool protection)
                        {
                            key.Value = hash; payload.Value = data; digest.Value = SHA256.HashData(data); hasProtection.Value = protection;
                            insert.ExecuteNonQuery();
                        }
                        foreach (var row in _working!.Values)
                        {
                            if (ct.IsCancellationRequested || !current()) return;
                            Stage(row.Hash.ToUpperInvariant(), Serialize(row), HasProtection(row));
                        }
                        var protectedKeys = MakeManifest(_working.Values.Where(HasProtection).Select(entry => entry.Hash.ToUpperInvariant()).Order(StringComparer.Ordinal));
                        var manifest = MakeManifest(_working.Keys.Select(value => value.ToUpperInvariant()).Order(StringComparer.Ordinal)) with
                        {
                            HasPartialRisk = _working.Values.Any(entry => entry.Processing?.Partial != null),
                            HasProtection = protectedKeys.Count > 0,
                            ProtectionCount = protectedKeys.Count,
                            ProtectionKeyDigest = protectedKeys.KeyDigest
                        };
                        Stage("", JsonSerializer.SerializeToUtf8Bytes(manifest, Json), false);
                        staging.Commit();
                    }
                    if (ct.IsCancellationRequested || !current()) return;
                    using var transaction = db.Database.BeginTransaction();
                    if (ct.IsCancellationRequested || !current()) return;
                    db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_inventory_cache WHERE Client={_client}");
                    db.Database.ExecuteSqlInterpolated($"""
                        INSERT INTO torrentarr_inventory_cache (Client, Hash, Generation, Data, Digest, HasProtection)
                        SELECT {_client}, Hash, {_generation}, Data, Digest, HasProtection FROM temp.torrentarr_inventory_stage
                        """);
                    if (ct.IsCancellationRequested || !current()) return;
                    transaction.Commit();
                    Volatile.Write(ref _published, true);
                }
                finally
                {
                    try
                    {
                        try { if (stageCreated) db.Database.ExecuteSqlRaw("DROP TABLE IF EXISTS temp.torrentarr_inventory_stage"); }
                        finally
                        {
                            if (previousTempStore is { } store && store != 1) SetPragma("temp_store", store);
                            if (previousTempCache is { } cacheSize) SetPragma("temp.cache_size", cacheSize);
                        }
                    }
                    catch
                    {
                        // A failed cleanup must not leave the temporary database on a reused pooled connection.
                        SqliteConnection.ClearPool(connection);
                        throw;
                    }
                    finally { db.Database.CloseConnection(); }
                }
            }
            finally
            {
                db.Database.SetCommandTimeout(commandTimeout);
                connection.DefaultTimeout = previousTimeout;
            }
        }
        finally { Volatile.Write(ref _working, null); }
    }
}
