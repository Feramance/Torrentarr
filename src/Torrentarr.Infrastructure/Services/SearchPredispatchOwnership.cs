using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Ownership evidence for an Arr search before its dispatch receipt is stamped.</summary>
public static class SearchPredispatchOwnership
{
    internal const string ExitedOwner = "exited";
    internal const string BackupOwner = "backup-uncertain";
    private static readonly string UnregisteredOwner = Guid.NewGuid().ToString("N");
    internal static string CurrentOwner => TorrentCommandProcessOwner.Id ?? UnregisteredOwner;
    private static readonly ConcurrentDictionary<Guid, byte> ActiveMarkers = new();

    internal sealed class ActiveClaim : IDisposable
    {
        public Guid Id { get; } = Guid.NewGuid();
        public ActiveClaim()
        {
            if (!ActiveMarkers.TryAdd(Id, 0)) throw new InvalidOperationException("Duplicate local Arr search marker.");
        }
        public void Dispose() => ActiveMarkers.TryRemove(Id, out _);
    }

    internal static bool CanTakeOver(Guid id, string? owner) => owner == ExitedOwner
        || owner == CurrentOwner && !ActiveMarkers.ContainsKey(id);

    // Both historical serializers emitted the two null fields. Missing, duplicate, or
    // unknown fields cannot prove that a receipt uses the verified pre-dispatch format.
    internal static bool HasExplicitProof(string raw, string[] required)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!seen.Add(property.Name)) return false;
                if (property.Name is "Owner" or "ReplacementAction")
                {
                    if (property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return false;
                }
                else if (property.Name == "NativeQueuedAt")
                {
                    // A queued observation is acceptance evidence, never pre-dispatch proof.
                    if (property.Value.ValueKind != JsonValueKind.Null) return false;
                }
                else if (property.Name == "SubmissionVersion")
                {
                    if (property.Value.ValueKind != JsonValueKind.Null && !(property.Value.ValueKind == JsonValueKind.Number
                        && property.Value.TryGetInt32(out var version) && version == 1)) return false;
                }
                else if (!required.Contains(property.Name, StringComparer.Ordinal)) return false;
            }
            return required.All(seen.Contains) && root.GetProperty("AcceptedId").ValueKind == JsonValueKind.Null
                && root.GetProperty("SubmittedAt").ValueKind == JsonValueKind.Null;
        }
        catch (JsonException) { return false; }
    }

    // A live SQLite snapshot is a historical point, not proof the originating
    // candidate stopped preparing. The live process may stamp and send a search
    // after capture, including after taking over an ownerless or exited claim.
    // Never let a restored copy use that earlier state to authorize another POST.
    internal static async Task NormalizeBackupAsync(SqliteConnection backup, CancellationToken ct)
    {
        var rows = new List<(string Key, string Data)>();
        await using var tx = (SqliteTransaction)await backup.BeginTransactionAsync(ct);
        await using (var read = backup.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT Key, Data FROM torrentarr_maintenance_state
                WHERE (Key LIKE '%|radarr-search' OR Key LIKE 'OTHER-ARR-SEARCH|%')
                AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.AcceptedId')='null'
                    AND json_type(Data,'$.SubmittedAt')='null' END
                """;
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var key = reader.GetString(0); var raw = reader.GetString(1);
                if (RadarrSearchReceipt.IsBackupPredispatch(key, raw) || OtherArrSearchReceipt.IsBackupPredispatch(key, raw)) rows.Add((key, raw));
            }
        }
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            await using var update = backup.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.Owner',$owner) WHERE Key=$key AND Data=$original";
            update.Parameters.AddWithValue("$owner", BackupOwner);
            update.Parameters.AddWithValue("$key", row.Key);
            update.Parameters.AddWithValue("$original", row.Data);
            await update.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // Ownerless claims predate process ownership. Drain existing processing, and require
    // proof that even a prior worker using another config path cannot be preparing.
    public static Task<int> RecoverStartupPredispatchAsync(TorrentarrDbContext db, string configPath, string dataDirectory, CancellationToken ct = default)
        => ConfigMutationGuard.RunQueuedRenameAsync(configPath, async () =>
        {
            try { await TorrentCommandProcessOwner.RecoverExitedFromDataDirectoryAsync(db, dataDirectory, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
            if (TorrentCommandProcessOwner.HasUnverifiedForeignOwner(dataDirectory)) return 0;
            return await SqliteWriteRetry.RunAsync(db, "recover predispatch Arr searches",
                token => MarkRecoverableAsync(db, null, token), ct);
        }, ct);

    internal static async Task<int> MarkRecoverableAsync(TorrentarrDbContext db, string? owner, CancellationToken ct)
        => await RadarrSearchReceipt.MarkPredispatchRecoverableAsync(db, owner, ct)
            + await OtherArrSearchReceipt.MarkPredispatchRecoverableAsync(db, owner, ct)
            + await SearchSubmissionTiming.MarkRecoverableAsync(db, owner, ct);
}
