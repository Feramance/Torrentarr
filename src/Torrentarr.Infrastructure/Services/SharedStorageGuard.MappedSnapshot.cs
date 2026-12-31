using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    private const string MappedVectorsKey = "monitor:shared-storage-file-vectors:v1";
    private const int MappedVectorLimit = 8 * 1024 * 1024;
    private sealed record SavedVectors(string Scope, long ObservedAt, SavedVector[] Torrents);
    private sealed record SavedVector(string Client, string Endpoint, string Hash, long AddedOn, string SavePath, string ContentPath,
        string? DownloadPath, bool VerifiedNoContentPath, TorrentFileRecord[] Files);

    // A disk-backed hint avoids a redundant first enumeration. Every candidate
    // still receives a fresh remote vector/layout/endpoint check and a fresh
    // physical reservation inspection before any negative authorization.
    private static Func<string, TorrentInfo, List<TorrentFileRecord>?>? ReadCachedMappedVectors(TorrentarrDbContext db,
        TorrentarrConfig config, ITorrentClientRegistry registry, string? actionScope = null)
    {
        if (db.Database.CurrentTransaction != null) return null;
        var previousTimeout = db.Database.GetCommandTimeout();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var previousConnectionTimeout = connection.DefaultTimeout;
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("optional mapped file inventory cache");
            db.Database.SetCommandTimeout(1); connection.DefaultTimeout = 1;
            var scope = actionScope ?? MappedDiscoveryScope(config, registry);
            if (scope == null || MaintenancePersistence.ReadRaw(db, MappedVectorsKey) is not { Length: > 0 and <= MappedVectorLimit } raw) return null;
            var saved = JsonConvert.DeserializeObject<SavedVectors>(raw);
            if (saved?.Scope != scope || saved.ObservedAt > DateTime.UtcNow.Ticks || saved.ObservedAt < DateTime.UtcNow.AddMinutes(-30).Ticks
                || saved.Torrents == null || saved.Torrents.Any(row => row == null || row.Files == null || row.Files.Any(file => file == null || !double.IsFinite(file.Progress) || file.Progress is < 0 or > 1))) return null;
            var rows = saved.Torrents.ToDictionary(row => (row.Client.ToUpperInvariant(), row.Hash.ToUpperInvariant()));
            return (client, torrent) => rows.TryGetValue((client.ToUpperInvariant(), torrent.Hash.ToUpperInvariant()), out var row)
                    && row.Endpoint == torrent.EndpointBinding && row.AddedOn == torrent.AddedOn && row.SavePath == torrent.SavePath
                    && row.ContentPath == torrent.ContentPath && row.DownloadPath == torrent.ReportedDownloadPath
                    && row.VerifiedNoContentPath == torrent.HasVerifiedNoContentPath && TorrentInventoryService.HasUsableFiles(torrent, row.Files)
                ? row.Files.ToList() : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NullReferenceException or System.Data.Common.DbException or IOException or UnauthorizedAccessException) { return null; }
        finally { db.Database.SetCommandTimeout(previousTimeout); connection.DefaultTimeout = previousConnectionTimeout; }
    }

    private static async Task SaveMappedVectorsAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInventory inventory, DateTime observed, CancellationToken ct, string? actionScope = null)
    {
        if (!inventory.IsScopeComplete || inventory.Torrents.Any(item => !item.FilesComplete || !TorrentLibraryIdentity.IsBound(item.Torrent))
            || (actionScope ?? MappedDiscoveryScope(config, registry)) is not { } scope || db.Database.CurrentTransaction != null) return;
        // Bound both row allocation and serialization before constructing a
        // hint. JSON strings may escape to six characters per UTF-16 code unit.
        long estimated = 128;
        foreach (var item in inventory.Torrents)
        {
            estimated += 384L + 6L * (item.Torrent.ClientInstanceId.Length + item.Torrent.Hash.Length + item.Torrent.SavePath.Length
                + item.Torrent.ContentPath.Length + (item.Torrent.ReportedDownloadPath?.Length ?? 0));
            foreach (var file in item.Files)
            {
                estimated += 192L + 6L * file.File.Name.Length;
                if (estimated > MappedVectorLimit) return;
            }
            if (estimated > MappedVectorLimit) return;
        }
        var previousTimeout = db.Database.GetCommandTimeout();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var previousConnectionTimeout = connection.DefaultTimeout;
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("optional mapped file inventory cache");
            db.Database.SetCommandTimeout(1); connection.DefaultTimeout = 1;
            var previous = MaintenancePersistence.ReadRaw(db, MappedVectorsKey);
            if (previous != null)
            {
                try
                {
                    var existing = JsonConvert.DeserializeObject<SavedVectors>(previous);
                    if (existing?.Scope == scope && existing.ObservedAt >= observed.Ticks) return;
                }
                catch (JsonException) { }
            }
            var rows = inventory.Torrents.Select(item => new SavedVector(item.Torrent.ClientInstanceId, item.Torrent.EndpointBinding!, item.Torrent.Hash,
                item.Torrent.AddedOn, item.Torrent.SavePath, item.Torrent.ContentPath, item.Torrent.ReportedDownloadPath, item.Torrent.HasVerifiedNoContentPath,
                item.Files.Select(file => new TorrentFileRecord
                {
                    Index = file.File.Index,
                    Name = file.File.Name,
                    Size = file.File.Size,
                    Progress = file.File.Progress,
                    Priority = file.File.Priority,
                    IsSeed = file.File.IsSeed
                }).ToArray())).ToArray();
            var data = JsonConvert.SerializeObject(new SavedVectors(scope, observed.Ticks, rows));
            if (data.Length > MappedVectorLimit) return; // Budget is a cache limit, not a safety-proof limit.
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!config.IsOperationCurrent() || actionScope == null && MappedDiscoveryScope(config, registry) != scope) return;
            if (previous == null)
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({MappedVectorsKey}, {data})", ct);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={MappedVectorsKey} AND Data={previous}", ct);
        }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or JsonException or UnauthorizedAccessException)
        { /* Optional cache failure never authorizes or prevents a verified action. */ }
        finally { db.Database.SetCommandTimeout(previousTimeout); connection.DefaultTimeout = previousConnectionTimeout; }
    }
}
