using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    internal sealed record ProjectionTicket(string ActionId, string Kind, string? TargetCategory = null);
    private const string ProjectionPrefix = "monitor:shared-storage-projection:";
    private const string ProjectionGenerationKey = "monitor:shared-storage-projection-generation:v1";
    internal const string ProjectionCode = "maintenance.preview.storage-projection-pending";
    private const string ProjectionRetryPrefix = "monitor:shared-storage-projection-retry:";
    private sealed record ProjectionOutcomeReceipt(ProjectionTicket Ticket, string Stage);
    private sealed record ProjectionFile(int Index, string Name, long Size);
    private sealed record ProjectionClaim(ProjectionTicket Ticket, ProspectiveScope Scope, string[] Native, string[] Local,
        ProjectionFile[] Files, long RecordedAt, string Stage, string? Owner = null, string? Resolution = null);

    private static string ProjectionKey(string actionId) => ProjectionPrefix + actionId;

    private static ProjectionClaim ReadProjection(string key, string data)
    {
        var claim = JsonConvert.DeserializeObject<ProjectionClaim>(data);
        if (claim?.Ticket is not { Kind: "placement" or "priority" } ticket || !Guid.TryParseExact(ticket.ActionId, "N", out _)
            || key != ProjectionKey(ticket.ActionId) || claim.Scope is not { Client.Length: > 0, Hash.Length: > 0, Added: > 0, Priorities: not null } scope
            || !QueueReceiptEndpointScope.Known(scope.Endpoint) || !QueueReceiptEndpointScope.Known(scope.Configuration)
            || claim.Stage is not ("prepared" or "accepted" or "uncertain" or "resolved") || claim.RecordedAt <= 0
            || claim.Native == null || claim.Local == null || claim.Files == null || claim.Native.Any(path => NativeKey(path) != path)
            || claim.Local.Any(path => !Path.IsPathFullyQualified(path)) || claim.Files.Any(file => file == null || file.Index < 0 || file.Size < 0 || string.IsNullOrEmpty(file.Name)))
            throw new InvalidDataException("Invalid projected storage reservation evidence.");
        return claim;
    }

    private static async Task<(string? Generation, (string Key, string Data, ProjectionClaim Claim)[] Claims)?> ReadProjectionsAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        var first = MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey);
        // Binary primary-key range plus explicit active-state predicate. Resolved
        // tombstones remain available to history recovery without inflating write proofs.
        var rows = await db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key >= {ProjectionPrefix} AND Key < {"monitor:shared-storage-projection;"}
              AND (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IS NOT 'resolved')
            """).AsNoTracking().Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        if (first != MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey)) return null;
        return (first, rows.Select(row => (row.Key, row.Data, ReadProjection(row.Key, row.Data))).ToArray());
    }

    private static async Task<bool> HasNativeProjectionAsync(TorrentarrDbContext db, TorrentInfo torrent, CancellationToken ct)
    {
        var read = await ReadProjectionsAsync(db, ct);
        return read == null || read.Value.Claims.Any(row => row.Claim.Stage != "resolved" && row.Claim.Scope.Endpoint == torrent.EndpointBinding);
    }

    private static void AdvanceProjectionGeneration(TorrentarrDbContext db)
        => MaintenancePersistence.Write(db, ProjectionGenerationKey, Guid.NewGuid().ToString("N"));

    // Expensive native/physical comparisons happen outside the short writer
    // transaction; every admission and retirement changes the durable generation.
    // Competing projected writes cannot both commit from the same observation.
    private static async Task<bool> CheckOrReserveProjectionAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo target, IEnumerable<string> nativePaths, IEnumerable<string> localPaths, ProspectiveScope? prospective,
        ProjectionTicket? ticket, IReadOnlyList<TorrentFileRecord> files, string? proofGeneration, CancellationToken ct, Func<bool>? currentFence = null, bool strict = false)
    {
        if (!db.Database.IsSqlite()) return true;
        var native = nativePaths.Distinct(StringComparer.Ordinal).ToArray();
        var local = localPaths.Distinct(SafeDeletionService.OrphanOwnershipComparer).ToArray();
        var read = await ReadProjectionsAsync(db, ct);
        if (read == null || read.Value.Generation != proofGeneration) return false;
        foreach (var other in read.Value.Claims.Where(row => row.Claim.Stage != "resolved"))
        {
            var claim = other.Claim;
            if (claim.Scope.Endpoint == target.EndpointBinding && claim.Scope.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase)
                && claim.Scope.Added == target.AddedOn) return false; // Unknown prior dispatch, even if names have changed.
            if (claim.Scope.Endpoint == target.EndpointBinding && claim.Native.Intersect(native, StringComparer.Ordinal).Any()) return false;
            if (local.Length > 0)
            {
                var relatedClients = config.GetAllTorrentClients().Where(pair =>
                    ((registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding ?? ConfiguredEndpoint(pair.Value)) == claim.Scope.Endpoint
                    && pair.Value.Maintenance.PathMappings.Count > 0).Select(pair => pair.Value).ToArray();
                // A native-only outstanding intent can acquire a mapped relationship on config reload.
                // Keep old projected names and current remapped paths; never treat an unknown mapping as independence.
                var currentLocal = new HashSet<string>(claim.Local, SafeDeletionService.OrphanOwnershipComparer);
                if (relatedClients.Length > 0 && (claim.Local.Length == 0 || claim.Scope.Configuration != ConfigurationDigest(config)))
                {
                    if (ConflictingAliasMappings(relatedClients)) return false;
                    var maps = relatedClients.SelectMany(client => client.Maintenance.PathMappings)
                        .GroupBy(mapping => (NativeKey(mapping.ClientPath) ?? mapping.ClientPath, SafeDeletionService.OrphanOwnershipKey(mapping.LocalPath)))
                        .Select(group => group.First()).ToArray();
                    var mapper = new PathMappingService();
                    foreach (var nativePath in claim.Native)
                    {
                        if (NativeClientPath.IsWindows(nativePath) && !OperatingSystem.IsWindows()) return false;
                        var mapped = mapper.Resolve(nativePath, maps);
                        if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return false;
                        currentLocal.Add(mapped.LocalPath);
                    }
                }
                if (strict && currentLocal.Count == 0) return false;
                if (currentLocal.Count > 0 && MappedPayloadOwnership.ReservationsOverlap(local, currentLocal, ct,
                    timeBudget: PhysicalProofBudget, allowSmb: true) != false) return false;
            }
        }
        if (ticket == null) return (currentFence == null || currentFence()) && config.IsOperationCurrent()
            && read.Value.Generation == MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey);
        if (prospective == null || !config.IsOperationCurrent() || currentFence != null && !currentFence() || ticket.Kind is not ("placement" or "priority")) return false;
        var claimData = JsonConvert.SerializeObject(new ProjectionClaim(ticket, prospective, native, local,
            files.Select(file => new ProjectionFile(file.Index, file.Name, file.Size)).ToArray(), DateTime.UtcNow.Ticks, "prepared", TorrentCommandProcessOwner.Id));
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || currentFence != null && !currentFence()
            || read.Value.Generation != MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey)) return false;
        if (await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({ProjectionKey(ticket.ActionId)}, {claimData})", ct) != 1)
            return false;
        AdvanceProjectionGeneration(db);
        await tx.CommitAsync(ct);
        return true;
    }

    // Only the action owner records definite non-dispatch/refusal. A crash or
    // lost reply leaves a reservation until a fresh native observation resolves it.
    internal static async Task FinishProjectionAsync(TorrentarrDbContext db, ProjectionTicket ticket, string stage, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        await SqliteWriteRetry.RunAsync(db, "projected storage dispatch evidence", async token =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var key = ProjectionKey(ticket.ActionId);
            var raw = MaintenancePersistence.ReadRaw(db, key);
            if (raw == null) return false;
            var claim = ReadProjection(key, raw);
            if (claim.Ticket != ticket || claim.Stage is not ("prepared" or "uncertain")) return false;
            var definitive = stage is "not-dispatched" or "rejected";
            var next = claim with
            {
                Stage = definitive ? "resolved" : stage == "accepted" ? "accepted" : "uncertain",
                Resolution = definitive ? "The projected operation was not dispatched or was definitively refused." : null,
                RecordedAt = DateTime.UtcNow.Ticks
            };
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(next)} WHERE Key={key} AND Data={raw}", token);
            if (changed != 1) return false;
            AdvanceProjectionGeneration(db);
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    private static string? ProjectionReceiptDirectory(TorrentarrDbContext db)
    {
        if (!db.Database.IsSqlite()) return null;
        var connection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(db.Database.GetDbConnection().ConnectionString);
        return connection.Mode == Microsoft.Data.Sqlite.SqliteOpenMode.Memory || connection.DataSource == ":memory:"
            ? null : Path.GetFullPath(connection.DataSource) + ".storage-projections";
    }

    internal static async Task FinishProjectionSafelyAsync(TorrentarrDbContext db, ProjectionTicket ticket, string stage)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await FinishProjectionAsync(db, ticket, stage, budget.Token); }
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or OperationCanceledException or ConfigurationBusyException)
        {
            // SQLite is busy: persist only the outcome receipt until its durable reservation
            // can be advanced. It is not a cache and never authorizes a new mutation.
            if (ProjectionReceiptDirectory(db) is not { } directory) return;
            string? temporary = null;
            try
            {
                Directory.CreateDirectory(directory);
                temporary = Path.Combine(directory, ticket.ActionId + "." + Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    var data = System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new ProjectionOutcomeReceipt(ticket, stage)));
                    stream.Write(data); stream.Flush(flushToDisk: true);
                }
                File.Move(temporary, Path.ChangeExtension(temporary, ".pending"));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* The prepared claim remains fail-closed. */ }
            finally { if (temporary != null) try { File.Delete(temporary); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { } }
        }
    }

    private static async Task FlushProjectionOutcomesAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        if (ProjectionReceiptDirectory(db) is not { } directory || !Directory.Exists(directory)) return;
        var processed = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.pending"))
        {
            ct.ThrowIfCancellationRequested();
            if (processed >= 32) break;
            try
            {
                ProjectionOutcomeReceipt? receipt;
                try { receipt = JsonConvert.DeserializeObject<ProjectionOutcomeReceipt>(await File.ReadAllTextAsync(path, ct)); }
                catch (JsonException) { receipt = null; }
                if (receipt?.Ticket is not { } ticket || !Guid.TryParseExact(ticket.ActionId, "N", out _)
                    || !Path.GetFileName(path).StartsWith(ticket.ActionId + ".", StringComparison.Ordinal)
                    || receipt.Stage is not ("not-dispatched" or "rejected" or "accepted" or "uncertain"))
                {
                    // Preserve corrupt outcome evidence for inspection without letting it
                    // occupy the recovery queue or retire the original pending claim.
                    File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
                    continue;
                }
                processed++;
                await FinishProjectionAsync(db, ticket, receipt.Stage, ct);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException) { }
        }
    }

    private static bool CanPublishProjection(TorrentarrDbContext db, OperationalIssueReport report, DateTime observed)
    {
        const string prefix = "storage-projection:";
        if (!report.SubjectId.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var action = report.SubjectId[prefix.Length..];
        if (!Guid.TryParseExact(action, "N", out _) || MaintenancePersistence.ReadRaw(db, ProjectionKey(action)) is not { } raw) return false;
        try
        {
            var claim = ReadProjection(ProjectionKey(action), raw);
            return claim.Stage != "resolved" && claim.RecordedAt == observed.Ticks && claim.Scope.Client == report.ClientInstance;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    internal static async Task<int> MarkExitedProjectionClaimsUncertainAsync(TorrentarrDbContext db, string owner, long exitedAt, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE torrentarr_maintenance_state SET Data=json_set(Data,'$.Stage','uncertain','$.RecordedAt',{exitedAt})
            WHERE Key LIKE 'monitor:shared-storage-projection:%' AND CASE WHEN json_valid(Data) THEN json_extract(Data,'$.Stage') END='prepared'
            AND CASE WHEN json_valid(Data) THEN json_extract(Data,'$.Owner') END={owner}
            """, ct);
        if (changed > 0) AdvanceProjectionGeneration(db);
        await tx.CommitAsync(ct);
        return changed;
    }

    private static OperationalIssueReport ProjectionReport(ProjectionClaim claim) => new(ProjectionCode, "automation",
        "Projected storage write is awaiting native confirmation", "A placement or file-selection request may have been accepted; overlapping writes are withheld until the native result is known.",
        "Check the torrent's current storage location or file priorities. Torrentarr retains the reservation and does not repeat an uncertain mutation.",
        ClientInstance: claim.Scope.Client, SubjectType: "preview", SubjectId: "storage-projection:" + claim.Ticket.ActionId, Severity: "warning", Target: "maintenance",
        Evidence: new(AffectedTorrents: 1, TorrentHashes: [claim.Scope.Hash]));

    private static async Task<bool> VerifyPriorityDispositionAsync(TorrentarrConfig config, ITorrentClientRegistry registry, string clientId,
        RegisteredTorrentClient client, TorrentInfo torrent, ProjectionClaim claim, IReadOnlyList<TorrentFileRecord> files, CancellationToken ct)
    {
        if (torrent.SavePath != claim.Scope.SavePath || torrent.ContentPath != claim.Scope.ContentPath || torrent.Category != claim.Scope.Category) return false;
        var layout = await client.GetNativeFileStorageLayoutAsync(ct);
        if (layout == null || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out var storageRoot)) return false;
        var scope = OrdinaryMappedScope(config, registry, clientId);
        if (scope == null)
        {
            // An unstable mapped scope is not a native-only endpoint. Without a
            // declared mapping, only an explicitly direct native layout rules out relocation.
            return !HasDeclaredMappedEndpoint(config, registry, clientId) && layout.UnwantedFolder == NativeUnwantedFolderMode.Direct
                && (layout.AppendIncomplete.HasValue || files.All(file => file.Progress == 1 || file.Size == 0))
                && await CurrentVectorAsync() && config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(clientId), client);
        }
        if (scope.Ambiguous || !scope.Mappings.TryGetValue(clientId, out var mappings)) return false;
        var mapper = new PathMappingService();
        if (mapper.Validate(mappings).Count != 0) return false;
        foreach (var file in files.Where(file => claim.Scope.Priorities.Any(pair => pair.Key == file.Index)))
            foreach (var root in new[] { storageRoot, torrent.SavePath }.Distinct(StringComparer.Ordinal))
            {
                var aliases = NativeFileStoragePaths.Resolve(root, file, layout);
                if (aliases?.Expected == null) return false;
                var paths = new List<string>();
                foreach (var alias in aliases.Possible)
                {
                    var mapped = mapper.Resolve(alias, mappings);
                    if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return false;
                    paths.Add(mapped.LocalPath);
                }
                var expected = mapper.MapToLocal(aliases.Expected, mappings);
                if (expected == null) return false;
                var existing = NativeFileStoragePaths.InspectExisting(paths, expected, SafeDeletionService.OrphanOwnershipComparer);
                if (existing.Length > 1 || existing.Length == 1 && !SafeDeletionService.OrphanOwnershipComparer.Equals(existing[0], expected)
                    || existing.Length == 0 && root == storageRoot && file.Size > 0 && file.Progress > 0) return false;
            }
        return await CurrentVectorAsync() && MappedScopeFence(config, registry) == scope.Fence;

        async Task<bool> CurrentVectorAsync()
        {
            var current = await client.GetTorrentFilesAsync(torrent.Hash, ct);
            if (files.Concat(current).Any(file => !double.IsFinite(file.Progress) || file.Progress is < 0 or > 1)) return false;
            var before = files.OrderBy(file => file.Index).Select(file => (file.Index, file.Name, file.Size, file.Priority, Materialized: file.Progress > 0, Complete: file.Progress == 1));
            return before.SequenceEqual(current.OrderBy(file => file.Index).Select(file => (file.Index, file.Name, file.Size, file.Priority, Materialized: file.Progress > 0, Complete: file.Progress == 1)))
                && Equals(layout, await client.GetNativeFileStorageLayoutAsync(ct));
        }
    }

    internal static async Task RecoverProjectionClaimsAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, IOperationalIssueReporter reporter, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        await FlushProjectionOutcomesAsync(db, ct);
        var read = await ReadProjectionsAsync(db, ct);
        if (read == null) return;
        var rows = read.Value.Claims;
        var resolvedRows = await db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key >= {ProjectionPrefix} AND Key < {"monitor:shared-storage-projection;"}
              AND (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END = 'resolved')
              AND (CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END < {DateTime.UtcNow.AddDays(-1).Ticks}
                   OR EXISTS (SELECT 1 FROM torrentarr_operational_issues WHERE Code={ProjectionCode} AND ResolvedAt IS NULL
                      AND SubjectId='storage-projection:' || substr(torrentarr_maintenance_state.Key, {ProjectionPrefix.Length + 1})))
            ORDER BY CASE WHEN json_valid(Data) THEN json_extract(Data, '$.RecordedAt') END LIMIT 64
            """).AsNoTracking().Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        foreach (var row in resolvedRows.Select(row => (row.Key, row.Data, Claim: ReadProjection(row.Key, row.Data))))
        {
            var at = new DateTime(row.Claim.RecordedAt, DateTimeKind.Utc);
            var issue = ProjectionReport(row.Claim);
            var active = await db.OperationalIssues.AsNoTracking().Where(value => value.Code == issue.Code && value.SubjectId == issue.SubjectId
                && value.ResolvedAt == null).ToArrayAsync(ct);
            foreach (var warning in active)
                await reporter.ResolveVerifiedAsync(issue with { ClientInstance = warning.ClientInstance }, DateTime.UtcNow,
                    row.Claim.Resolution ?? "The projected storage reservation was reconciled.", ct);
            if (at >= DateTime.UtcNow.AddDays(-1) || await db.OperationalIssues.AsNoTracking().AnyAsync(value => value.Code == issue.Code
                && value.SubjectId == issue.SubjectId && value.ResolvedAt == null, ct)) continue;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data}", ct);
            await tx.CommitAsync(ct);
        }
        var pending = rows.Where(row => row.Claim.Stage != "resolved").ToArray();
        foreach (var row in pending.Where(row => row.Claim.RecordedAt < DateTime.UtcNow.AddMinutes(-2).Ticks))
        {
            var issue = ProjectionReport(row.Claim);
            if (!await db.OperationalIssues.AsNoTracking().AnyAsync(value => value.Code == issue.Code
                && value.SubjectId == issue.SubjectId && value.ResolvedAt == null, ct))
            {
                if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(issue, new DateTime(row.Claim.RecordedAt, DateTimeKind.Utc), ct);
                else await reporter.ReportAsync(issue, ct);
            }
        }
        // Observe one reachable endpoint per pass, bounded independently of ordinary action cycles.
        foreach (var group in pending.Where(row => row.Claim.Stage is "accepted" or "uncertain")
            .GroupBy(row => row.Claim.Scope.Endpoint).OrderBy(group => group.Min(row => row.Claim.RecordedAt)))
        {
            var target = config.GetAllTorrentClients().Keys.Select(id => (Id: id, Registered: registry.GetClient(id) as RegisteredTorrentClient))
                .FirstOrDefault(pair => pair.Registered?.EndpointBinding == group.Key);
            if (target.Registered is not { } client) continue;
            var retryKey = ProjectionRetryPrefix + group.Key;
            var rawRetry = MaintenancePersistence.ReadRaw(db, retryKey);
            var now = DateTime.UtcNow;
            if (long.TryParse(rawRetry, out var retryTicks) && retryTicks > now.Ticks && retryTicks < now.AddMinutes(10).Ticks) continue;
            var nextRetry = now.AddMinutes(2).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var admitted = rawRetry == null
                ? await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({retryKey}, {nextRetry})", ct)
                : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={nextRetry} WHERE Key={retryKey} AND Data={rawRetry}", ct);
            if (admitted != 1) continue;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(30));
            var token = budget.Token;
            try
            {
                var observed = DateTime.UtcNow;
                var inventory = await client.GetTorrentsAsync(cancellationToken: token);
                foreach (var row in group)
                {
                    var claim = row.Claim;
                    if (observed.Ticks <= claim.RecordedAt) continue;
                    var matches = inventory.Where(torrent => torrent.Hash.Equals(claim.Scope.Hash, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length > 1) continue;
                    var native = matches.SingleOrDefault();
                    var absent = native == null || native.AddedOn > 0 && native.AddedOn != claim.Scope.Added;
                    if (!absent)
                    {
                        if (native == null || native.AddedOn != claim.Scope.Added || native.EndpointBinding != claim.Scope.Endpoint || native.State.Equals("moving", StringComparison.OrdinalIgnoreCase)) continue;
                        var files = await client.GetTorrentFilesAsync(native.Hash, token);
                        if (!TorrentInventoryService.HasUsableFiles(native, files) || !claim.Files.Select(file => (file.Index, file.Name, file.Size)).ToHashSet()
                            .SetEquals(files.Select(file => (file.Index, file.Name, file.Size)))) continue;
                        if (claim.Ticket.Kind == "placement")
                        {
                            if (NativeKey(native.SavePath) != NativeKey(claim.Scope.Destination ?? "")
                                || (claim.Ticket.TargetCategory == null ? native.AutoManaged != true : native.Category != claim.Ticket.TargetCategory)) continue;
                        }
                        else if (!claim.Scope.Priorities.All(pair => files.Any(file => file.Index == pair.Key && file.Priority == pair.Value))
                            || !await VerifyPriorityDispositionAsync(config, registry, target.Id, client, native, claim, files, token)) continue;
                        var latest = await client.GetTorrentAsync(native.Hash, token);
                        if (latest == null || !SameMutationState(native, latest)) continue;
                    }
                    if (!config.IsOperationCurrent() || !ReferenceEquals(registry.GetClient(target.Id), client)) continue;
                    using var admission = ConfigMutationGuard.EnterActionAdmission(token);
                    await using var tx = await db.Database.BeginTransactionAsync(token);
                    if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || !ReferenceEquals(registry.GetClient(target.Id), client)) continue;
                    var resolved = claim with
                    {
                        Stage = "resolved",
                        RecordedAt = observed.Ticks,
                        Resolution = absent ? "The exact original torrent incarnation is no longer present on its native endpoint." : "The native endpoint verified the projected storage operation's current result."
                    };
                    if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(resolved)} WHERE Key={row.Key} AND Data={row.Data}", token) == 1)
                        AdvanceProjectionGeneration(db);
                    await tx.CommitAsync(token);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException or HttpRequestException or ConfigurationBusyException) { }
            break;
        }
    }

}
