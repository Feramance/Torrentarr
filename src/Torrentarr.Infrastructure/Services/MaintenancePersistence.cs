using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static class MaintenancePersistence
{
    public static string Key(string client, string hash, string kind) => $"{client.ToUpperInvariant()}|{hash.ToUpperInvariant()}|{kind}";
    internal static string? ReadRaw(TorrentarrDbContext db, string key) =>
        db.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefault();

    public static T Read<T>(TorrentarrDbContext db, string key) where T : new()
    {
        var json = db.MaintenanceState.AsNoTracking().Where(s => s.Key == key).Select(s => s.Data).FirstOrDefault();
        return json == null ? new() : JsonConvert.DeserializeObject<T>(json) ?? throw new InvalidDataException("Invalid maintenance state; refusing to discard protection evidence.");
    }

    internal static string ReadInspectionCursor(TorrentarrDbContext db, string key, out string? original)
    {
        original = ReadRaw(db, key);
        return original == null ? "" : JsonConvert.DeserializeObject<ScanCursor>(original)?.Position
            ?? throw new InvalidDataException("Invalid maintenance inspection cursor.");
    }

    internal static bool TryCommitInspectionCursor(TorrentarrDbContext db, string key, string? original, string position)
    {
        var next = JsonConvert.SerializeObject(new ScanCursor { Position = position });
        // An unchanged scheduling cursor requires the same CAS observation, not another SQLite writer.
        if (original == next) return ReadRaw(db, key) == original;
        // Never overwrite durable progress or unreadable evidence introduced after the preview.
        return (original == null
            ? db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {next}) ON CONFLICT(Key) DO NOTHING")
            : db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={original}")) == 1;
    }

    public static void Write<T>(TorrentarrDbContext db, string key, T state)
    {
        var json = JsonConvert.SerializeObject(state);
        if (!db.Database.IsRelational())
        {
            var record = db.MaintenanceState.Find(key);
            if (record == null) db.MaintenanceState.Add(new() { Key = key, Data = json });
            else record.Data = json;
            db.SaveChanges(); return;
        }
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {json}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
    }
    // Finalize a claim even if its deciding configuration or caller's request is gone.
    // The exact receipt is the compare-and-swap value; never overwrite newer evidence.
    internal static async Task<bool> FinishClaimAsync(TorrentarrDbContext db, string key, string claim, string? next)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return (next == null
            ? await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM torrentarr_maintenance_state WHERE Key={key} AND Data={claim}", deadline.Token)
            : await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE torrentarr_maintenance_state SET Data={next} WHERE Key={key} AND Data={claim}", deadline.Token)) == 1;
    }

    internal static async Task RemoveAcceptedSearchReceiptAsync(TorrentarrDbContext db, string key, string expected)
    {
        if (!await FinishClaimAsync(db, key, expected, null))
            throw new IOException("Accepted search receipt changed before progress was saved.");
    }

    public static async Task DeleteAsync(TorrentarrDbContext db, string key, CancellationToken ct)
    {
        if (!db.Database.IsRelational())
        {
            var record = await db.MaintenanceState.FindAsync([key], ct);
            if (record != null) { db.MaintenanceState.Remove(record); await db.SaveChangesAsync(ct); }
            return;
        }
        // Raw delete stays idempotent when another worker clears the same row concurrently.
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key = {key}", ct);
    }

    internal const int TrackerObservationBatchSize = 32;

    internal static Task UpdateTrackerIssueAsync(TorrentarrDbContext db, string key, TorrentAutomationIssue? issue,
        DateTimeOffset observedAt, CancellationToken ct)
        => UpdateTrackerIssuesAsync(db, [new(key, issue, observedAt)], ct);

    internal static async Task UpdateTrackerIssuesAsync(TorrentarrDbContext db,
        IReadOnlyList<TrackerIssueObservation> observations, CancellationToken ct, ILogger? logger = null,
        IOperationalIssueReporter? issues = null, string instance = "", string client = "")
    {
        if (observations.Count == 0) return;
        if (observations.Count > TrackerObservationBatchSize)
        {
            foreach (var batch in observations.Chunk(TrackerObservationBatchSize))
                await UpdateTrackerIssuesAsync(db, batch, ct, logger, issues, instance, client);
            return;
        }
        if (!db.Database.IsSqlite())
        {
            await ApplyTrackerIssuesAsync(db, observations, ct);
            return;
        }

        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var keys = observations.Select(o => o.Key).Distinct().ToArray();
        await SqliteWriteRetry.RunAsync(db, "save tracker observation", async token =>
        {
            // A healthy scan without an incident doesn't need to acquire the writer.
            if (observations.All(o => o.Issue == null)
                && !await db.MaintenanceState.AsNoTracking().AnyAsync(s => keys.Contains(s.Key), token))
                return false;

            var elapsed = Stopwatch.StartNew();
            await db.Database.OpenConnectionAsync(token);
            try
            {
                // Acquire the writer before re-reading so a concurrent commit can't invalidate the snapshot.
                await using var transaction = connection.BeginTransaction(deferred: false);
                var acquired = elapsed.Elapsed;
                await using var enlisted = await db.Database.UseTransactionAsync(transaction, token);
                await ApplyTrackerIssuesAsync(db, observations, token);
                await transaction.CommitAsync(token);
                logger?.LogDebug("SQLite tracker transaction: instance={Instance}, client={Client}, pid={ProcessId}, keys={Keys}, waitMs={WaitMs:F0}, heldMs={HeldMs:F0}",
                    instance, client, Environment.ProcessId, keys.Length, acquired.TotalMilliseconds, (elapsed.Elapsed - acquired).TotalMilliseconds);
                return true;
            }
            finally { await db.Database.CloseConnectionAsync(); }
        }, ct, logger, issues, instance, client, completedWrite: changed => changed);
    }

    private static async Task ApplyTrackerIssuesAsync(TorrentarrDbContext db, IReadOnlyList<TrackerIssueObservation> observations,
        CancellationToken ct)
    {
        var keys = observations.Select(o => o.Key).Distinct().ToArray();
        var previous = await db.MaintenanceState.AsNoTracking().Where(s => keys.Contains(s.Key))
            .ToDictionaryAsync(s => s.Key, s => JsonConvert.DeserializeObject<TorrentAutomationIssue>(s.Data)
                ?? throw new InvalidDataException("Invalid tracker issue evidence."), ct);
        var updates = new Dictionary<string, TorrentAutomationIssue>();
        foreach (var observation in observations.OrderBy(o => o.ObservedAt))
        {
            var current = previous.GetValueOrDefault(observation.Key);
            if (current?.ObservedAt > observation.ObservedAt
                || observation.Issue == null && current == null)
                continue;

            // Retain a clear watermark for known incidents so a delayed rejection cannot reopen them.
            var updated = (observation.Issue ?? (current! with { Cleared = true })) with { ObservedAt = observation.ObservedAt, TorrentName = "" };
            updates[observation.Key] = updated;
            previous[observation.Key] = updated;
        }
        if (updates.Count == 0) return;
        if (!db.Database.IsSqlite())
        {
            foreach (var (key, issue) in updates) Write(db, key, issue);
            return;
        }
        var values = string.Join(", ", Enumerable.Range(0, updates.Count).Select(i => $"({{{2 * i}}}, {{{2 * i + 1}}})"));
        var parameters = updates.SelectMany(row => new object[] { row.Key, JsonConvert.SerializeObject(row.Value) }).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(FormattableStringFactory.Create($"""
            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES {values}
            ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data
            """, parameters), ct);
    }
}

internal sealed record TrackerIssueObservation(string Key, TorrentAutomationIssue? Issue, DateTimeOffset ObservedAt);

internal sealed class ScanCursor { public string Position { get; set; } = ""; }
internal sealed class TagAssignmentReceipt
{
    public bool Owned { get; set; }
    public long AddedOn { get; set; }
    public string? EndpointBinding { get; set; }
    public string? Tag { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string? MigrationClaim { get; set; }

    internal bool Matches(long addedOn, string? endpointBinding, string tag) => Owned && addedOn > 0
        && AddedOn == addedOn && EndpointBinding == endpointBinding
        && (Tag == tag || Tag == null && endpointBinding == null);
}

internal sealed class PauseAttribution
{
    public bool Owned { get; set; }
    public long AddedOn { get; set; }
    public string? EndpointBinding { get; set; }

    internal bool Matches(TorrentInfo torrent) => AddedOn == torrent.AddedOn
        && string.Equals(EndpointBinding, torrent.EndpointBinding, StringComparison.Ordinal);
    public bool PauseObserved { get; set; }
    public long ResumedAt { get; set; }
}
