using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal sealed class RecycleLedger(IServiceScopeFactory? scopes)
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
            || entry.State is not ("preparing" or "committed" or "needs-recovery" or "restored" or "purged"))
            throw new InvalidDataException("Invalid recycle identity or timestamp; purge blocked.");
        return entry;
    }

    public RecycleEntry Prepare(string client, string source, string destination, string storageRoot, string? hash = null)
    {
        var entry = new RecycleEntry(Key(client, destination), client, source, destination, DateTimeOffset.UtcNow, "preparing", hash) { StorageRoot = storageRoot };
        Create(entry); return entry;
    }

    public bool Contains(string client, string destination)
    {
        using var scope = Scope();
        var key = Key(client, destination);
        return scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().MaintenanceState.Any(row => row.Key == key);
    }

    public void Create(RecycleEntry entry)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var json = JsonConvert.SerializeObject(entry);
        if (db.Database.IsRelational())
        {
            if (db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({entry.Key}, {json}) ON CONFLICT(Key) DO NOTHING") != 1)
                throw new IOException("Recycle destination is already recorded; retry with a new destination.");
            return;
        }
        db.MaintenanceState.Add(new() { Key = entry.Key, Data = json });
        db.SaveChanges();
    }

    public void Write(RecycleEntry entry)
    {
        using var scope = Scope();
        MaintenancePersistence.Write(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), entry.Key, entry);
    }
    private IServiceScope Scope() => scopes?.CreateScope() ?? throw new InvalidOperationException("Durable recycle storage is unavailable; content is preserved.");
}
