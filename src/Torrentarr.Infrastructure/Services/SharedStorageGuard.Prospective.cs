using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    internal const string ProspectiveCode = "maintenance.preview.shared-storage-prospective";
    internal const string VerifiedProspective = "The exact prospective storage reservation was verified safe for the current scoped request.";
    private const string ProspectiveKind = "|shared-storage-prospective:";
    private sealed record ProspectiveScope(string Client, string Hash, string Endpoint, long Added, string SavePath,
        string ContentPath, string Category, string Configuration, string? Destination, KeyValuePair<int, int>[] Priorities);
    private sealed record ProspectiveState(ProspectiveScope Scope, long First, long Observed, long Next, int DelaySeconds,
        bool? Allowed, bool Repeated);
    private static string Digest(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
    private static string ConfigurationDigest(TorrentarrConfig config) => Digest(JsonConvert.SerializeObject(new
    { config.Settings, config.TorrentClients, config.ArrInstances, config.Trackers, config.WebUI }));
    private static ProspectiveScope ScopeFor(TorrentarrConfig config, TorrentInfo torrent, string? destination, IReadOnlyDictionary<int, int>? priorities)
        => new(torrent.ClientInstanceId, torrent.Hash.ToUpperInvariant(), torrent.EndpointBinding!, torrent.AddedOn, torrent.SavePath,
            torrent.ContentPath, torrent.Category, ConfigurationDigest(config), destination, priorities?.OrderBy(pair => pair.Key).ToArray() ?? []);
    private static string ScopeDigest(ProspectiveScope scope) => Digest(JsonConvert.SerializeObject(scope));
    private static string ProspectiveKey(ProspectiveScope scope) => MaintenancePersistence.Key(scope.Client, scope.Hash,
        "endpoint:" + scope.Endpoint + ":" + scope.Added.ToString(System.Globalization.CultureInfo.InvariantCulture) + ProspectiveKind + ScopeDigest(scope));
    private static string ProspectiveSubject(ProspectiveScope scope) => SubjectPrefix + scope.Hash + ":" + scope.Endpoint + ":"
        + scope.Added.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + ScopeDigest(scope);
    private static ProspectiveState? ReadProspective(string key, string raw, bool historicalRename = false)
    {
        try
        {
            var state = JsonConvert.DeserializeObject<ProspectiveState>(raw);
            if (state?.Scope is not { Client.Length: > 0, Hash.Length: > 0, Added: > 0, Priorities: not null } scope
                || !QueueReceiptEndpointScope.Known(scope.Endpoint) || !QueueReceiptEndpointScope.Known(scope.Configuration)
                || scope.Destination == null && scope.Priorities.Length == 0 || state.First <= 0 || state.Observed < state.First
                || state.Next < state.Observed || state.DelaySeconds is < 30 or > 300) return null;
            var expected = ProspectiveKey(scope);
            if (key != expected)
            {
                // Client configuration renames rekey the outer ledger and issue.
                // Keep the original operation digest/history; this alias is never
                // eligible for dispatch, only historical presentation retirement.
                var separator = key.IndexOf('|'); var expectedSeparator = expected.IndexOf('|');
                if (!historicalRename || separator <= 0 || expectedSeparator <= 0
                    || key[separator..] != expected[expectedSeparator..]) return null;
            }
            return state;
        }
        catch (JsonException) { return null; }
    }

    private static bool ProspectiveDeferred(TorrentarrDbContext db, ProspectiveScope scope, DateTime now)
        => MaintenancePersistence.ReadRaw(db, ProspectiveKey(scope)) is { } raw
            && ReadProspective(ProspectiveKey(scope), raw) is { } state && state.Allowed != true && state.Next > now.Ticks
            && state.Observed <= now.Ticks;

    private static async Task RecordProspectiveAsync(TorrentarrDbContext db, TorrentarrConfig config, ProspectiveScope scope,
        DateTime observed, bool? allowed, CancellationToken ct)
    {
        if (observed <= DateTime.UtcNow - MaxObservationAge || !config.IsOperationCurrent()) return;
        var key = ProspectiveKey(scope);
        await SqliteWriteRetry.RunAsync(db, "prospective shared storage action evidence", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent() || scope.Configuration != ConfigurationDigest(config)) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var prior = MaintenancePersistence.ReadRaw(db, key) is { } raw ? ReadProspective(key, raw) : null;
            if (prior?.Observed >= observed.Ticks) return false;
            var repeated = allowed != true && prior is { Allowed: not true };
            var delay = repeated ? Math.Min(prior!.DelaySeconds * 2, 300) : 30;
            var state = new ProspectiveState(scope, repeated ? prior!.First : observed.Ticks, observed.Ticks,
                observed.AddSeconds(delay).Ticks, delay, allowed, repeated);
            var data = JsonConvert.SerializeObject(state);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", token);
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    internal static async Task UpdateProspectiveDiagnosticsAsync(TorrentarrDbContext db, TorrentarrConfig config,
        IOperationalIssueReporter reporter, DateTime now, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains(ProspectiveKind))
            .Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        if (rows.Length == 0) return;
        var configDigest = ConfigurationDigest(config);
        var active = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == ProspectiveCode && issue.ResolvedAt == null).ToArrayAsync(ct);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (ReadProspective(row.Key, row.Data, historicalRename: true) is not { } state) continue; // An unreadable optional status cannot authorize a dispatch.
            var scope = state.Scope;
            var subject = ProspectiveSubject(scope);
            var ledgerClient = row.Key[..row.Key.IndexOf('|')];
            var outdated = ledgerClient != scope.Client.ToUpperInvariant()
                || scope.Configuration != configDigest || state.Observed < now.AddMinutes(-30).Ticks;
            if (state.Allowed == true || outdated)
            {
                foreach (var issue in active.Where(issue => issue.SubjectType == "preview"
                    && issue.ClientInstance.ToUpperInvariant() == ledgerClient && issue.SubjectId == subject))
                {
                    await SqliteWriteRetry.RunAsync(db, "retire prospective shared storage diagnostic", async token =>
                    {
                        using var admission = ConfigMutationGuard.EnterActionAdmission(token);
                        if (!config.IsOperationCurrent()) return false;
                        await using var tx = await db.Database.BeginTransactionAsync(token);
                        if (MaintenancePersistence.ReadRaw(db, row.Key) != row.Data) return false;
                        var resolution = outdated ? "The original prospective write is no longer a recent request in the current configuration; no dispatch was authorized."
                            : VerifiedProspective;
                        var changed = await db.OperationalIssues.Where(i => i.Id == issue.Id && i.ResolvedAt == null
                            && i.LastObserved == issue.LastObserved && i.Occurrences == issue.Occurrences && i.EvidenceJson == issue.EvidenceJson)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(i => i.ResolvedAt, now).SetProperty(i => i.Resolution, resolution), token);
                        if (changed != 1) return false;
                        if (!outdated)
                        {
                            var observed = new DateTime(state.Observed, DateTimeKind.Utc);
                            await db.Database.ExecuteSqlInterpolatedAsync($"""
                                INSERT OR IGNORE INTO torrentarr_operational_repair_attempts (IssueId, StartedAt, FinishedAt, Outcome, Detail)
                                VALUES ({issue.Id}, {observed}, {now}, 'verified', {resolution})
                                """, token);
                        }
                        await tx.CommitAsync(token);
                        return true;
                    }, ct);
                }
                // Never prune a row that still represents an active warning. Fresh
                // tombstones fence delayed observations; expired older writes fail the age check.
                if (state.Observed < now.Subtract(MaxObservationAge).Ticks
                    && !await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.Code == ProspectiveCode && issue.ResolvedAt == null
                        && issue.SubjectId == subject, ct))
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data}", ct);
                continue;
            }
            if (!state.Repeated || state.First > now.AddMinutes(-2).Ticks || state.Observed > now.Ticks
                || active.Any(issue => issue.SubjectType == "preview" && issue.SubjectId == subject
                    && issue.ClientInstance.ToUpperInvariant() == ledgerClient && issue.LastObserved.Ticks >= state.Observed)) continue;
            var report = new OperationalIssueReport(ProspectiveCode, "automation", "Prospective torrent storage write is withheld",
                state.Allowed == false ? "The exact proposed placement or file-selection change overlaps a current torrent reservation."
                    : "The exact proposed placement or file-selection change could not be verified independent of current reservations.",
                "Torrentarr will retry this scoped operation when requested. Use independent storage or adjust the requested file selection or category.",
                ClientInstance: scope.Client, SubjectType: "preview", SubjectId: subject, Severity: "warning", Target: "maintenance",
                Evidence: new(AffectedTorrents: 1, TorrentHashes: [scope.Hash], AutomaticRecheckEligibleAt: new DateTimeOffset(state.Next, TimeSpan.Zero)));
            if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(report, new DateTime(state.Observed, DateTimeKind.Utc), ct);
            else await reporter.ReportAsync(report, ct);
        }
    }

    private static bool CanPublishProspective(TorrentarrDbContext db, OperationalIssueReport report, DateTime observed)
    {
        // The subject is a locator only. Validate the entire durable scoped receipt.
        var parts = report.SubjectId.Split(':');
        if (parts.Length != 5 || parts[0] != "shared-storage" || !QueueReceiptEndpointScope.Known(parts[2])
            || !long.TryParse(parts[3], out var added) || added <= 0 || !QueueReceiptEndpointScope.Known(parts[4])) return false;
        var key = MaintenancePersistence.Key(report.ClientInstance, parts[1], "endpoint:" + parts[2] + ":" + parts[3] + ProspectiveKind + parts[4]);
        return MaintenancePersistence.ReadRaw(db, key) is { } raw && ReadProspective(key, raw) is { Allowed: not true } state
            && state.Observed == observed.Ticks && state.Repeated && ProspectiveSubject(state.Scope) == report.SubjectId
            && observed <= DateTime.UtcNow && observed >= DateTime.UtcNow.AddMinutes(-30);
    }
}
