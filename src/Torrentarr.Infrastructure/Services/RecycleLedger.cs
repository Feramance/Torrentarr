using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal sealed class RecycleLedger(IServiceScopeFactory? scopes, TorrentarrConfig? config = null, ITorrentClientRegistry? registry = null)
{
    public static string Key(string client, string destination) => MaintenancePersistence.Key(client, "",
        "recycle:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? Path.GetFullPath(destination).ToUpperInvariant() : Path.GetFullPath(destination)))));

    // Historical records remain available to history/retention. Only validated terminal
    // destination retirement can remove a row from the hot ownership candidate index.
    internal const string ProtectivePredicate = """
        instr(Key, '|recycle:')>0 AND CASE WHEN json_valid(Data) THEN CASE WHEN
            json_extract(Data,'$.State') IN ('restored','purged')
            AND json_type(Data,'$.DestinationRetiredAt')='integer' AND json_extract(Data,'$.DestinationRetiredAt')>0
            AND json_extract(Data,'$.DestinationWitness.Destination')=json_extract(Data,'$.Destination')
            AND json_extract(Data,'$.DestinationWitness.Root')=json_extract(Data,'$.StorageRoot')
            AND length(json_extract(Data,'$.DestinationWitness.ParentIdentity'))>0
            AND length(json_extract(Data,'$.DestinationWitness.RootIdentity'))>0
            AND length(json_extract(Data,'$.DestinationWitness.MountIdentity'))>0
            AND (json_type(Data,'$.PrivateCopies') IS NULL OR json_type(Data,'$.PrivateCopies')='null'
                OR (json_type(Data,'$.PrivateCopies')='array' AND json_array_length(Data,'$.PrivateCopies')=0))
        THEN 0 ELSE 1 END ELSE 1 END=1
        """;
    private const string RetirementProofPrefix = "monitor:recycle-destination-retired:";
    internal static string RetirementProofKey(string key) => RetirementProofPrefix + Convert.ToHexString(Encoding.UTF8.GetBytes(key));
    // The witness contains the exact validated terminal row, in a disjoint namespace.
    // A malformed or changed row cannot be omitted merely by looking terminal in JSON.
    private const string ExactRetirement = "EXISTS (SELECT 1 FROM torrentarr_maintenance_state proof WHERE proof.Key='"
        + RetirementProofPrefix + "' || hex(candidate.Key) AND proof.Data=candidate.Data)";
    private const string HistoricalQuery = "SELECT candidate.Key, candidate.Data, " + ExactRetirement
        + " AS ExactRetirement FROM torrentarr_maintenance_state candidate WHERE instr(Key,'|recycle:')>0";
    private const string ProtectiveQuery = "SELECT candidate.Key, candidate.Data, " + ExactRetirement
        + " AS ExactRetirement FROM torrentarr_maintenance_state candidate WHERE " + ProtectivePredicate
        + " UNION ALL SELECT candidate.Key, candidate.Data, 0 AS ExactRetirement FROM torrentarr_maintenance_state candidate WHERE instr(Key,'|recycle:')>0 AND NOT ("
        + ProtectivePredicate + ") AND NOT " + ExactRetirement;

    internal static RecycleEntry[] ReadProtectiveEntries(TorrentarrDbContext db, string? excludeKey = null, CancellationToken ct = default)
        => ReadRows(db, ProtectiveQuery, excludeKey, ct).ToArray();

    private static List<RecycleEntry> ReadRows(TorrentarrDbContext db, string query, string? excludeKey = null, CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
            return db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains("|recycle:") && row.Key != excludeKey)
                .AsEnumerable().Select(row => ReadProtectionEntry(row.Key, row.Data, false)).ToList();
        var connection = db.Database.GetDbConnection();
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen) db.Database.OpenConnection();
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            if (db.Database.GetCommandTimeout() is int timeout) command.CommandTimeout = timeout;
            ct.ThrowIfCancellationRequested();
            command.CommandText = excludeKey == null ? query : "SELECT Key, Data, ExactRetirement FROM (" + query + ") WHERE Key<>$exclude";
            if (excludeKey != null)
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = "$exclude"; parameter.Value = excludeKey;
                command.Parameters.Add(parameter);
            }
            using var reader = command.ExecuteReader();
            var entries = new List<RecycleEntry>();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(ReadProtectionEntry(reader.GetString(0), reader.GetString(1), reader.GetInt64(2) != 0));
            }
            return entries;
        }
        finally { if (!wasOpen) db.Database.CloseConnection(); }
    }

    private static RecycleEntry ReadProtectionEntry(string key, string data, bool exactRetirement)
    {
        var entry = ReadEntry(key, data);
        return entry.DestinationRetiredAt != null && !exactRetirement ? entry with { DestinationRetiredAt = null } : entry;
    }

    private static void WriteRetirementProof(TorrentarrDbContext db, RecycleEntry entry)
    {
        var key = RetirementProofKey(entry.Key);
        if (entry.DestinationRetiredAt != null)
        {
            var data = JsonConvert.SerializeObject(entry);
            _ = ReadEntry(entry.Key, data); // Only a fully validated terminal row can publish an exclusion witness.
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
        }
        else db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={key}");
    }

    internal List<RecycleEntry> ReadProtectiveEntries(string? excludeKey = null, CancellationToken ct = default)
    {
        using var scope = Scope();
        return ReadProtectiveEntries(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), excludeKey, ct).ToList();
    }

    public List<RecycleEntry> Read()
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        return ReadRows(db, HistoricalQuery);
    }

    internal static RecycleEntry ReadEntry(string key, string json)
    {
        var entry = JsonConvert.DeserializeObject<RecycleEntry>(json) ?? throw new InvalidDataException("Invalid recycle evidence; purge blocked.");
        if (string.IsNullOrWhiteSpace(entry.ClientInstanceId) || !Path.IsPathFullyQualified(entry.Destination)
            || entry.StorageRoot is { } root && !Path.IsPathFullyQualified(root)
            || entry.RecycledAt == default || entry.Key != key || entry.Key != Key(entry.ClientInstanceId, entry.Destination)
            || entry.PrivateCopies?.Any(path => !ValidPrivateCopy(entry, path)) == true
            || entry.PrivateCopyParents?.Any(pair => entry.PrivateCopies?.Contains(pair.Key, StringComparer.Ordinal) != true || string.IsNullOrEmpty(pair.Value)) == true
            || entry.State is not ("preparing" or "committed" or "needs-recovery" or "restored" or "purged")
            || entry.DestinationWitness is { } witness && (witness.Destination != entry.Destination || witness.Root != entry.StorageRoot
                || string.IsNullOrEmpty(witness.ParentIdentity) || string.IsNullOrEmpty(witness.RootIdentity) || string.IsNullOrEmpty(witness.MountIdentity))
            || entry.DestinationRetiredAt is { } retired && (retired <= 0 || retired > DateTime.UtcNow.Ticks
                || entry.DestinationWitness == null || entry.State is not ("restored" or "purged")))
            throw new InvalidDataException("Invalid recycle identity or timestamp; purge blocked.");
        return entry;
    }

    private static bool ValidPrivateCopy(RecycleEntry entry, string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return false;
        return new[] { entry.Source, entry.Destination }.Any(destination => path.StartsWith(destination + ".", StringComparison.Ordinal)
            && path.EndsWith(".partial", StringComparison.Ordinal) && path.Length == destination.Length + 1 + 32 + ".partial".Length
            && Guid.TryParseExact(path.Substring(destination.Length + 1, 32), "N", out _));
    }

    public bool ReservePrivateCopy(string key, string path, CancellationToken ct)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var generation = SharedStorageGuard.StorageGeneration(db);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw == null || !ValidPrivateCopy(ReadEntry(key, raw), path)) return false;
        if (config != null && registry != null && db.Database.IsSqlite())
        {
            var reserved = SharedStorageGuard.LocalProjectionProtection(db, config, registry)
                .Concat(ReadReservationPaths(db, config, ct, excludeKey: key)).ToArray();
            if (Overlaps([path], reserved, ct)) return false;
        }
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (db.Database.IsSqlite() && generation != SharedStorageGuard.StorageGeneration(db)) return false;
        var entry = ReadEntry(key, raw);
        var updated = JsonConvert.SerializeObject(entry with { PrivateCopies = (entry.PrivateCopies ?? []).Append(path).Distinct(StringComparer.Ordinal).ToArray() });
        if (db.Database.IsRelational())
        {
            if (db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={updated} WHERE Key={key} AND Data={raw}") != 1) return false;
        }
        else MaintenancePersistence.Write(db, key, JsonConvert.DeserializeObject<RecycleEntry>(updated)!);
        if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
        tx?.Commit(); return true;
    }

    public bool BindPrivateCopyParent(string key, string path, string parentIdentity)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (MaintenancePersistence.ReadRaw(db, key) is not { } raw) return false;
        var entry = ReadEntry(key, raw);
        if (entry.PrivateCopies?.Contains(path, StringComparer.Ordinal) != true || string.IsNullOrEmpty(parentIdentity)) return false;
        var parents = entry.PrivateCopyParents ?? new Dictionary<string, string>(StringComparer.Ordinal);
        if (parents.TryGetValue(path, out var previous) && previous != parentIdentity) return false;
        parents[path] = parentIdentity;
        MaintenancePersistence.Write(db, key, entry with { PrivateCopyParents = parents });
        tx?.Commit(); return true;
    }

    private static RecycleEntry WithoutPrivateCopy(RecycleEntry entry, string path)
    {
        var retained = entry.PrivateCopies?.Where(value => value != path).ToArray() ?? [];
        var parents = entry.PrivateCopyParents?.Where(pair => pair.Key != path).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return entry with { PrivateCopies = retained.Length == 0 ? null : retained, PrivateCopyParents = parents?.Count > 0 ? parents : null };
    }

    public void ReleasePrivateCopy(string key, string path)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (MaintenancePersistence.ReadRaw(db, key) is not { } raw) return;
        var entry = ReadEntry(key, raw);
        if (entry.PrivateCopies?.Contains(path, StringComparer.Ordinal) != true) return;
        MaintenancePersistence.Write(db, key, WithoutPrivateCopy(entry, path));
        if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
        tx?.Commit();
    }

    public RecycleEntry Prepare(string client, string source, string destination, string storageRoot, string? hash = null,
        string? proofGeneration = null, bool verifyGeneration = false, CancellationToken ct = default)
    {
        var entry = new RecycleEntry(Key(client, destination), client, source, destination, DateTimeOffset.UtcNow, "preparing", hash) { StorageRoot = storageRoot };
        CreateEntries([entry], proofGeneration, verifyGeneration, ct); return entry;
    }

    internal void PrepareBatch(IReadOnlyList<RecycleEntry> entries, string? proofGeneration, CancellationToken ct = default)
        => CreateEntries(entries, proofGeneration, verifyGeneration: true, ct);

    public bool Contains(string client, string destination)
    {
        using var scope = Scope();
        var key = Key(client, destination);
        return scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().MaintenanceState.Any(row => row.Key == key);
    }

    public void Create(RecycleEntry entry, string? proofGeneration = null, bool verifyGeneration = false, CancellationToken ct = default)
        => CreateEntries([entry], proofGeneration, verifyGeneration, ct);

    private void CreateEntries(IReadOnlyList<RecycleEntry> entries, string? proofGeneration, bool verifyGeneration, CancellationToken ct)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (entries.Count == 0) return;
        ct.ThrowIfCancellationRequested();
        if (entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            throw new IOException("Recycle batch has duplicate destinations.");
        if (db.Database.IsRelational())
        {
            var generation = SharedStorageGuard.StorageGeneration(db);
            if (db.Database.IsSqlite() && verifyGeneration && generation != proofGeneration)
                throw new MaintenanceOwnershipDeferredException("Storage reservations changed after ownership verification; retry with fresh ownership.");
            if (config != null && registry != null && db.Database.IsSqlite())
            {
                var local = entries.SelectMany(RecycleReservationOwnership.ActivePaths).ToArray();
                var reserved = SharedStorageGuard.LocalProjectionProtection(db, config, registry)
                    .Concat(ReadReservationPaths(db, config, ct)).ToArray();
                if (Overlaps(local, reserved, ct) || BatchOverlaps(entries, ct))
                    throw new MaintenanceOwnershipDeferredException("Recycle paths overlap or cannot be verified independent of another storage reservation.");
            }
            var witnesses = new Dictionary<string, RecycleDestinationWitness?>(StringComparer.Ordinal);
            foreach (var entry in entries) { ct.ThrowIfCancellationRequested(); witnesses.Add(entry.Key, CaptureDestinationWitness(entry)); }
            using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
            if (db.Database.IsSqlite() && generation != SharedStorageGuard.StorageGeneration(db))
                throw new MaintenanceOwnershipDeferredException("Storage reservations changed before recycle admission; retry with fresh ownership.");
            var created = new List<(string Key, string Data)>();
            foreach (var entry in entries)
            {
                var json = JsonConvert.SerializeObject(entry with { DestinationWitness = witnesses.GetValueOrDefault(entry.Key), DestinationRetiredAt = null });
                if (db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({entry.Key}, {json}) ON CONFLICT(Key) DO NOTHING") != 1)
                {
                    // Preserve the competing receipt, but retire only this unstarted batch's exact inserts.
                    foreach (var inserted in created)
                        db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={inserted.Key} AND Data={inserted.Data}");
                    if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
                    transaction?.Commit();
                    throw new IOException("Recycle destination is already recorded; retry with a new destination.");
                }
                created.Add((entry.Key, json));
            }
            if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
            transaction?.Commit();
            return;
        }
        db.MaintenanceState.AddRange(entries.Select(entry => new Torrentarr.Infrastructure.Database.Models.MaintenanceState { Key = entry.Key, Data = JsonConvert.SerializeObject(entry) }));
        db.SaveChanges();
    }

    internal static IEnumerable<string> ReadReservationPaths(TorrentarrDbContext db, TorrentarrConfig config, CancellationToken ct, string? excludeKey = null)
    {
        var entries = ReadProtectiveEntries(db, excludeKey, ct);
        return entries.SelectMany(RecycleReservationOwnership.ActivePaths)
            .Concat(SafeDeletionService.OldResidualRecyclePaths(config, entries, new PathMappingService(), ct));
    }

    private static bool Overlaps(string[] first, string[] second, CancellationToken ct, TimeSpan? budget = null)
        => MappedPayloadOwnership.ReservationsOverlap(first, second, ct, timeBudget: budget, allowSmb: true) != false;

    private static bool BatchOverlaps(IReadOnlyList<RecycleEntry> entries, CancellationToken ct)
    {
        if (entries.Count < 2) return false;
        var groups = entries.Select(entry => RecycleReservationOwnership.ActivePaths(entry).ToArray()).ToArray();
        var budget = TimeSpan.FromSeconds(30);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var probe = new MappedPayloadOwnership.ReservationScope(groups.SelectMany(paths => paths), ct, budget, allowSmb: true);
        var lexical = new Dictionary<string, int>(SafeDeletionService.OrphanOwnershipComparer);
        var objects = new Dictionary<string, int>(StringComparer.Ordinal);
        var physical = new Dictionary<string, int>(SafeDeletionService.OrphanOwnershipComparer);
        static bool Conflicts(Dictionary<string, int> seen, string key, int owner)
            => seen.TryGetValue(key, out var previous) ? previous != owner : !seen.TryAdd(key, owner);
        // Batches are files, not directory registrations. Inspect each exact name once,
        // rather than repeating NlogN native identity probes on large multifile torrents.
        for (var owner = 0; owner < groups.Length; owner++)
            foreach (var path in groups[owner])
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > budget || Conflicts(lexical, SafeDeletionService.OrphanOwnershipKey(Path.GetFullPath(path)), owner)
                    || probe.Inspect(path) is not { Entry: not null } identity
                    || identity.Object != null && Conflicts(objects, identity.Object, owner)
                    || Conflicts(physical, identity.Entry, owner)) return true;
            }
        foreach (var (entry, owner) in physical)
            for (var split = entry.IndexOf('/'); split >= 0; split = entry.IndexOf('/', split + 1))
                if (physical.TryGetValue(entry[..split], out var ancestor) && ancestor != owner) return true;
        return clock.Elapsed > budget || !probe.IsCurrent();
    }

    private static RecycleDestinationWitness? CaptureDestinationWitness(RecycleEntry entry)
    {
        try
        {
            var parent = Path.GetDirectoryName(entry.Destination);
            if (parent == null || entry.StorageRoot == null || new PathMappingService().ValidateLocalPath(entry.Destination, entry.StorageRoot) != null) return null;
            var parentId = RecycleFileIdentity.ReadBackupIdentity(parent, directory: true);
            var rootId = RecycleFileIdentity.ReadBackupIdentity(entry.StorageRoot, directory: true);
            var mount = FreeSpaceService.StorageIdentity(parent, distinguishMounts: true);
            return string.IsNullOrEmpty(parentId) || string.IsNullOrEmpty(rootId) || string.IsNullOrEmpty(mount)
                ? null : new(entry.Destination, entry.StorageRoot, parentId, rootId, mount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    private static bool DestinationAbsenceVerified(RecycleEntry entry, CancellationToken ct)
    {
        if (entry.DestinationWitness is not { } witness || CaptureDestinationWitness(entry) != witness) return false;
        var probe = new MappedPayloadOwnership.ReservationScope([entry.Destination], ct, TimeSpan.FromSeconds(15), allowSmb: true);
        return probe.Inspect(entry.Destination) is { Object: null, Entry: not null } && probe.IsCurrent()
            && CaptureDestinationWitness(entry) == witness;
    }

    public void Write(RecycleEntry entry)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var generation = SharedStorageGuard.StorageGeneration(db);
        var original = MaintenancePersistence.ReadRaw(db, entry.Key);
        var witness = original == null ? null : ReadEntry(entry.Key, original).DestinationWitness;
        var retiredAt = entry.State is "restored" or "purged" && witness != null
            && DestinationAbsenceVerified(entry with { DestinationWitness = witness }, CancellationToken.None) ? DateTime.UtcNow.Ticks : (long?)null;
        using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        // A caller may still hold the original entry from before private-copy admission.
        // Lifecycle transitions must not discard a durable copy reservation.
        if (MaintenancePersistence.ReadRaw(db, entry.Key) is { } raw)
        {
            var current = ReadProtectionEntry(entry.Key, raw, MaintenancePersistence.ReadRaw(db, RetirementProofKey(entry.Key)) == raw);
            var retainedWitness = current.DestinationWitness is { } saved && saved.Destination == entry.Destination && saved.Root == entry.StorageRoot
                ? saved : null;
            entry = entry with
            {
                PrivateCopies = current.PrivateCopies,
                PrivateCopyParents = current.PrivateCopyParents,
                DestinationWitness = retainedWitness,
                DestinationRetiredAt = retainedWitness != null && entry.State is "restored" or "purged"
                    ? current.DestinationRetiredAt ?? (retainedWitness == witness && generation == SharedStorageGuard.StorageGeneration(db) ? retiredAt : null) : null
            };
        }
        MaintenancePersistence.Write(db, entry.Key, entry);
        if (db.Database.IsSqlite())
        {
            WriteRetirementProof(db, entry);
            SharedStorageGuard.AdvanceProjectionGeneration(db);
        }
        transaction?.Commit();
    }
    internal static async Task RecoverRetiredDestinationsAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        const string key = "monitor:recycle-destination-retirement-cursor:v1";
        var cursor = SharedStorageGuard.ReadRecoveryCursor(db, key, out var original);
        Task<Torrentarr.Infrastructure.Database.Models.MaintenanceState[]> Page(string after) => db.MaintenanceState.FromSqlInterpolated($"""
            SELECT candidate.Key, candidate.Data FROM torrentarr_maintenance_state candidate WHERE Key > {after} AND instr(Key,'|recycle:')>0
                AND CASE WHEN json_valid(Data) THEN json_extract(Data,'$.State') END IN ('restored','purged')
                AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.DestinationWitness') END='object'
                AND NOT EXISTS (SELECT 1 FROM torrentarr_maintenance_state proof
                    WHERE proof.Key={RetirementProofPrefix} || hex(candidate.Key) AND proof.Data=candidate.Data)
            ORDER BY Key LIMIT 8
            """).AsNoTracking().ToArrayAsync(ct);
        var rows = await Page(cursor);
        if (rows.Length == 0 && cursor.Length > 0) rows = await Page("");
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var row in rows)
        {
            if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, key, original, row.Key)) break;
            original = MaintenancePersistence.ReadRaw(db, key);
            try
            {
                var entry = ReadEntry(row.Key, row.Data);
                var generation = SharedStorageGuard.StorageGeneration(db);
                if (!DestinationAbsenceVerified(entry, ct)) continue;
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (generation != SharedStorageGuard.StorageGeneration(db)) continue;
                var retired = entry with { DestinationRetiredAt = DateTime.UtcNow.Ticks };
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(retired)} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
                    WriteRetirementProof(db, retired);
                    SharedStorageGuard.AdvanceProjectionGeneration(db);
                }
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.Data.Common.DbException) { }
        }
    }

    internal static async Task RecoverRetiredPrivateCopiesAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        const string cursorKey = "monitor:recycle-private-copy-cursor:v1";
        var cursor = SharedStorageGuard.ReadRecoveryCursor(db, cursorKey, out var original);
        Task<Torrentarr.Infrastructure.Database.Models.MaintenanceState[]> Page(string after) => db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key > {after} AND instr(Key,'|recycle:')>0 AND instr(Data,'"PrivateCopyParents"')>0
            ORDER BY Key LIMIT 8
            """).AsNoTracking().ToArrayAsync(ct);
        var rows = await Page(cursor);
        if (rows.Length == 0 && cursor.Length > 0) rows = await Page("");
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, cursorKey, original, row.Key)) break;
            original = MaintenancePersistence.ReadRaw(db, cursorKey);
            try
            {
                var entry = ReadEntry(row.Key, row.Data);
                // Preparing/recovery entries can still be in use. A terminal receipt plus the
                // exact original parent and verified absence is required to retire a stale copy.
                if (entry.State is not ("committed" or "restored" or "purged") || entry.PrivateCopyParents == null) continue;
                var current = entry;
                var pathCursorKey = cursorKey + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Key)));
                var pathCursor = SharedStorageGuard.ReadRecoveryCursor(db, pathCursorKey, out var pathOriginal);
                var paths = entry.PrivateCopyParents.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                foreach (var (path, identity) in paths.Where(pair => string.CompareOrdinal(pair.Key, pathCursor) > 0)
                    .Concat(paths.Where(pair => string.CompareOrdinal(pair.Key, pathCursor) <= 0)).Take(8))
                {
                    if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, pathCursorKey, pathOriginal, path)) break;
                    pathOriginal = MaintenancePersistence.ReadRaw(db, pathCursorKey);
                    var parent = Path.GetDirectoryName(path);
                    if (parent == null || RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != identity) continue;
                    try { _ = File.GetAttributes(path); continue; }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                    if (RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) == identity) current = WithoutPrivateCopy(current, path);
                }
                if (current == entry) continue;
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var hadRetirementProof = entry.DestinationRetiredAt != null && MaintenancePersistence.ReadRaw(db, RetirementProofKey(row.Key)) == row.Data;
                if (!hadRetirementProof) current = current with { DestinationRetiredAt = null };
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(current)} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
                    WriteRetirementProof(db, current);
                    SharedStorageGuard.AdvanceProjectionGeneration(db);
                    if (current.PrivateCopyParents == null) await MaintenancePersistence.DeleteAsync(db, pathCursorKey, ct);
                }
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.Data.Common.DbException) { }
        }
    }

    private IServiceScope Scope() => scopes?.CreateScope() ?? throw new InvalidOperationException("Durable recycle storage is unavailable; content is preserved.");
}
