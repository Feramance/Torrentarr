using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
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

    public List<RecycleEntry> Read()
    {
        using var scope = Scope();
        return scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().MaintenanceState.AsNoTracking()
            .Where(s => s.Key.Contains("|recycle:")).ToList()
            .Select(s => ReadEntry(s.Key, s.Data)).ToList();
    }

    internal static RecycleEntry ReadEntry(string key, string json)
    {
        var entry = JsonConvert.DeserializeObject<RecycleEntry>(json) ?? throw new InvalidDataException("Invalid recycle evidence; purge blocked.");
        if (string.IsNullOrWhiteSpace(entry.ClientInstanceId) || !Path.IsPathFullyQualified(entry.Destination)
            || entry.StorageRoot is { } root && !Path.IsPathFullyQualified(root)
            || entry.RecycledAt == default || entry.Key != key || entry.Key != Key(entry.ClientInstanceId, entry.Destination)
            || entry.PrivateCopies?.Any(path => !ValidPrivateCopy(entry, path)) == true
            || entry.PrivateCopyParents?.Any(pair => entry.PrivateCopies?.Contains(pair.Key, StringComparer.Ordinal) != true || string.IsNullOrEmpty(pair.Value)) == true
            || entry.State is not ("preparing" or "committed" or "needs-recovery" or "restored" or "purged"))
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
            var projected = SharedStorageGuard.LocalProjectionProtection(db, config, registry);
            if (SafeDeletionService.OrphanPathIsReserved(projected, path, directory: true)
                || MappedPayloadOwnership.ReservationsOverlap([path], projected, ct, allowSmb: true) != false) return false;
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
        string? proofGeneration = null, bool verifyGeneration = false)
    {
        var entry = new RecycleEntry(Key(client, destination), client, source, destination, DateTimeOffset.UtcNow, "preparing", hash) { StorageRoot = storageRoot };
        CreateEntries([entry], proofGeneration, verifyGeneration); return entry;
    }

    internal void PrepareBatch(IReadOnlyList<RecycleEntry> entries, string? proofGeneration)
        => CreateEntries(entries, proofGeneration, verifyGeneration: true);

    public bool Contains(string client, string destination)
    {
        using var scope = Scope();
        var key = Key(client, destination);
        return scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().MaintenanceState.Any(row => row.Key == key);
    }

    public void Create(RecycleEntry entry) => CreateEntries([entry], null, verifyGeneration: false);

    private void CreateEntries(IReadOnlyList<RecycleEntry> entries, string? proofGeneration, bool verifyGeneration)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (entries.Count == 0) return;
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
                var projected = SharedStorageGuard.LocalProjectionProtection(db, config, registry);
                if (local.Any(path => SafeDeletionService.OrphanPathIsReserved(projected, path, directory: true))
                    || MappedPayloadOwnership.ReservationsOverlap(local, projected, CancellationToken.None, allowSmb: true) != false)
                    throw new MaintenanceOwnershipDeferredException("Recycle paths overlap or cannot be verified independent of a projected storage operation.");
            }
            using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
            if (db.Database.IsSqlite() && generation != SharedStorageGuard.StorageGeneration(db))
                throw new MaintenanceOwnershipDeferredException("Storage reservations changed before recycle admission; retry with fresh ownership.");
            var created = new List<(string Key, string Data)>();
            foreach (var entry in entries)
            {
                var json = JsonConvert.SerializeObject(entry);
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

    public void Write(RecycleEntry entry)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        // A caller may still hold the original entry from before private-copy admission.
        // Lifecycle transitions must not discard a durable copy reservation.
        if (MaintenancePersistence.ReadRaw(db, entry.Key) is { } raw)
        {
            var current = ReadEntry(entry.Key, raw);
            entry = entry with { PrivateCopies = current.PrivateCopies, PrivateCopyParents = current.PrivateCopyParents };
        }
        MaintenancePersistence.Write(db, entry.Key, entry);
        if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
        transaction?.Commit();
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
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(current)} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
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
