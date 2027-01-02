using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static partial class SharedStorageGuard
{
    internal sealed record ProjectionTicket(string ActionId, string Kind, string? TargetCategory = null, string? ReceiptKey = null, int ExpectedFiles = 0);
    private const string ProjectionPrefix = "monitor:shared-storage-projection:";
    private const string RetiredProjectionPrefix = "monitor:shared-storage-projection-retired:";
    private const string ProjectionGenerationKey = "monitor:shared-storage-projection-generation:v1";
    internal const string ProjectionCode = "maintenance.preview.storage-projection-pending";
    internal const string UnreadableProjectionCode = "maintenance.preview.storage-projection-unreadable";
    private const string ProjectionRetryPrefix = "monitor:shared-storage-projection-retry:";
    private sealed record ProjectionOutcomeReceipt(ProjectionTicket Ticket, string Stage);
    private sealed record ProjectionFile(int Index, string Name, long Size, int? OriginalPriority = null);
    private sealed record ProjectionClaim(ProjectionTicket Ticket, ProspectiveScope Scope, string[] Native, string[] Local,
        ProjectionFile[] Files, long RecordedAt, string Stage, string? Owner = null, string? Resolution = null, string? LocalParentIdentity = null, string[]? DuplicatePreserve = null,
        ProspectiveScope? DuplicatePeerScope = null, string[]? DuplicatePeerNative = null);

    private static string ProjectionKey(string actionId) => ProjectionPrefix + actionId;
    private static string RetiredProjectionKey(string actionId) => RetiredProjectionPrefix + actionId;
    internal static bool HasActiveImportSource(TorrentarrDbContext db, string? actionId)
        => actionId != null && db.Database.IsSqlite() && MaintenancePersistence.ReadRaw(db, ProjectionKey(actionId)) is { } raw
            && TryReadProjection(ProjectionKey(actionId), raw)?.Stage != "resolved";
    internal static bool HasActiveImportSource(TorrentarrDbContext db, ImportPlanReceipt receipt)
        => receipt.Files.Select(file => file.SubmissionId).Where(id => id != null)
            .Distinct().Any(id => HasActiveImportSource(db, id));
    internal static string? ReadProjectionReceipt(TorrentarrDbContext db, string actionId)
        => MaintenancePersistence.ReadRaw(db, ProjectionKey(actionId)) ?? MaintenancePersistence.ReadRaw(db, RetiredProjectionKey(actionId));

    private static ProjectionClaim ReadProjection(string key, string data)
    {
        var claim = JsonConvert.DeserializeObject<ProjectionClaim>(data);
        if (claim?.Ticket is not { Kind: "placement" or "priority" or "removal" or "local-removal" or "import-source" or "duplicate-pair" } ticket || !Guid.TryParseExact(ticket.ActionId, "N", out _)
            || key != ProjectionKey(ticket.ActionId) && (key != RetiredProjectionKey(ticket.ActionId) || claim.Stage != "resolved") || claim.Scope is not { Client.Length: > 0, Hash.Length: > 0, Added: > 0, Priorities: not null } scope
            || !QueueReceiptEndpointScope.Known(scope.Endpoint) || !QueueReceiptEndpointScope.Known(scope.Configuration)
            || claim.Stage is not ("prepared" or "accepted" or "uncertain" or "resolved") || claim.RecordedAt <= 0 || claim.RecordedAt > DateTime.MaxValue.Ticks
            || claim.Native == null || claim.Local == null || claim.Files == null || claim.Native.Any(path => string.IsNullOrEmpty(path) || NativeKey(path) != path)
            || claim.Local.Any(path => string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) || claim.Files.Any(file => file == null || file.Index < 0 || file.Size < 0 || string.IsNullOrEmpty(file.Name)))
            throw new InvalidDataException("Invalid projected storage reservation evidence.");
        if (claim.Files.Select(file => file.Index).Distinct().Count() != claim.Files.Length
            || claim.Files.Any(file => file.OriginalPriority is < 0)
            || claim.Scope.Priorities.Select(pair => pair.Key).Distinct().Count() != claim.Scope.Priorities.Length)
            throw new InvalidDataException("Invalid projected file identities.");
        if (claim.Stage == "resolved" && string.IsNullOrEmpty(claim.Resolution))
            throw new InvalidDataException("Invalid retired projected storage evidence.");
        if (ticket.Kind == "local-removal" && (claim.Local.Length != 1 || claim.Native.Length != 0 || claim.Files.Length != 0))
            throw new InvalidDataException("Invalid local storage reservation evidence.");
        if (ticket.Kind == "import-source" && (string.IsNullOrEmpty(ticket.ReceiptKey) || ticket.ExpectedFiles <= 0))
            throw new InvalidDataException("Invalid import source reservation evidence.");
        if (ticket.Kind == "duplicate-pair" && (claim.DuplicatePreserve is not { Length: > 0 }
            || claim.DuplicatePreserve.Any(path => !Path.IsPathFullyQualified(path) || !claim.Local.Contains(path, SafeDeletionService.OrphanReferenceComparer))
            || claim.DuplicatePeerScope is not { Client.Length: > 0, Hash.Length: > 0, Added: > 0, Priorities.Length: 0 } peer
            || !QueueReceiptEndpointScope.Known(peer.Endpoint) || peer.Configuration != scope.Configuration
            || peer.Endpoint == scope.Endpoint && peer.Hash.Equals(scope.Hash, StringComparison.OrdinalIgnoreCase)
            || claim.DuplicatePeerNative is not { Length: > 0 }
            || claim.DuplicatePeerNative.Any(path => string.IsNullOrEmpty(path) || NativeKey(path) != path)))
            throw new InvalidDataException("Invalid duplicate retained-file reservation evidence.");
        return claim;
    }

    private static ProjectionClaim? TryReadProjection(string key, string data)
    {
        try { return ReadProjection(key, data); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException) { return null; }
    }

    // Standalone snapshots omit live process leases and emergency receipt files.
    // An in-flight operation may have dispatched after the copy was taken.
    internal static async Task NormalizeProjectionBackupAsync(SqliteConnection backup, CancellationToken ct)
    {
        var rows = new List<(string Key, string Data, ProjectionClaim Claim)>();
        await using (var read = backup.CreateCommand())
        {
            read.CommandText = "SELECT Key, Data FROM torrentarr_maintenance_state WHERE Key >= $prefix AND Key < $upper AND CASE WHEN json_valid(Data) THEN json_extract(Data,'$.Stage') END='prepared'";
            read.Parameters.AddWithValue("$prefix", ProjectionPrefix);
            read.Parameters.AddWithValue("$upper", "monitor:shared-storage-projection;");
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (TryReadProjection(reader.GetString(0), reader.GetString(1)) is { Stage: "prepared" } claim)
                    rows.Add((reader.GetString(0), reader.GetString(1), claim));
        }
        if (rows.Count == 0) return;
        await using var tx = backup.BeginTransaction();
        var now = DateTime.UtcNow.Ticks;
        foreach (var row in rows)
        {
            await using var update = backup.CreateCommand(); update.Transaction = tx;
            update.CommandText = "UPDATE torrentarr_maintenance_state SET Data=$next WHERE Key=$key AND Data=$original";
            update.Parameters.AddWithValue("$next", JsonConvert.SerializeObject(row.Claim with { Stage = "uncertain", RecordedAt = Math.Max(now, row.Claim.RecordedAt) }));
            update.Parameters.AddWithValue("$key", row.Key); update.Parameters.AddWithValue("$original", row.Data);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using var generation = backup.CreateCommand(); generation.Transaction = tx;
        generation.CommandText = "INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ($key, $data) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data";
        generation.Parameters.AddWithValue("$key", ProjectionGenerationKey); generation.Parameters.AddWithValue("$data", JsonConvert.SerializeObject(Guid.NewGuid().ToString("N")));
        await generation.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static IQueryable<MaintenanceState> ActiveProjectionRows(TorrentarrDbContext db) => db.MaintenanceState.FromSqlInterpolated($"""
        SELECT Key, Data FROM torrentarr_maintenance_state
        WHERE Key >= {ProjectionPrefix} AND Key < {"monitor:shared-storage-projection;"}
        """).AsNoTracking();

    private static IEnumerable<(ProspectiveScope Scope, string[] Native)> ProjectionNativeScopes(ProjectionClaim claim)
    {
        yield return (claim.Scope, claim.Native);
        if (claim.Ticket.Kind == "duplicate-pair") yield return (claim.DuplicatePeerScope!, claim.DuplicatePeerNative!);
    }

    // The active projection is an independent durable barrier even when a paired
    // command receipt is damaged or claims a terminal-looking stage. A valid
    // terminal duplicate moves this reservation to the retired key in one CAS.
    private static IEnumerable<ProspectiveScope> ActiveDuplicateScopes(TorrentarrDbContext db)
    {
        if (!db.Database.IsSqlite()) yield break;
        var rows = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key >= {ProjectionPrefix} AND Key < {"monitor:shared-storage-projection;"}
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Ticket.Kind') END = 'duplicate-pair'
            """).AsNoTracking();
        foreach (var row in rows.AsEnumerable())
        {
            if (TryReadProjection(row.Key, row.Data) is { } claim)
            {
                foreach (var entry in ProjectionNativeScopes(claim)) yield return entry.Scope;
            }
            else
            {
                // A parseable but invalid reservation retains any identifiable exact scopes.
                Newtonsoft.Json.Linq.JObject? partial = null;
                try { partial = Newtonsoft.Json.Linq.JObject.Parse(row.Data); } catch (JsonException) { }
                foreach (var name in new[] { "Scope", "DuplicatePeerScope" })
                {
                    ProspectiveScope? scope = null;
                    try { scope = partial?[name]?.ToObject<ProspectiveScope>(); } catch (JsonException) { }
                    if (scope != null && !string.IsNullOrEmpty(scope.Hash) && QueueReceiptEndpointScope.Known(scope.Endpoint)) yield return scope;
                }
            }
        }
    }

    internal static bool HasActiveDuplicateProjection(TorrentarrDbContext db, TorrentInfo torrent)
        => QueueReceiptEndpointScope.Known(torrent.EndpointBinding) && ActiveDuplicateScopes(db).Any(scope =>
            scope.Endpoint == torrent.EndpointBinding && scope.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase));

    internal static bool ClientHasActiveDuplicateProjection(TorrentarrDbContext db, string client)
        => ActiveDuplicateScopes(db).Any(scope => string.Equals(scope.Client, client, StringComparison.OrdinalIgnoreCase));

    // Called in the same writer transaction as duplicate-pair admission.
    // Malformed active reservations never establish that either record is safe.
    internal static bool HasActiveProjectionForPair(TorrentarrDbContext db, TorrentInfo candidate, TorrentInfo survivor)
    {
        bool Matches(ProspectiveScope scope, TorrentInfo torrent) => scope.Endpoint == torrent.EndpointBinding
            && scope.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase);
        foreach (var row in ActiveProjectionRows(db).ToArray())
        {
            var claim = TryReadProjection(row.Key, row.Data);
            if (claim == null || (claim.Stage != "resolved" || claim.Ticket.Kind == "duplicate-pair") && ProjectionNativeScopes(claim).Any(entry => Matches(entry.Scope, candidate) || Matches(entry.Scope, survivor)))
                return true;
        }
        return false;
    }

    private static async Task<(string? Generation, (string Key, string Data, ProjectionClaim Claim)[] Claims, string[] Unreadable,
        (string Key, string Data, ProjectionClaim Claim)[] LegacyResolved)?> ReadProjectionsAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        var first = MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey);
        // Only a validated retirement is moved outside this binary primary-key range.
        // A malformed resolved-looking active row is not a storage clearance certificate.
        var rows = await ActiveProjectionRows(db).Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        if (first != MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey)) return null;
        var parsed = rows.Select(row => (row.Key, row.Data, Claim: TryReadProjection(row.Key, row.Data))).ToArray();
        return (first, parsed.Where(row => row.Claim is { Stage: not "resolved" } or { Ticket.Kind: "duplicate-pair" }).Select(row => (row.Key, row.Data, row.Claim!)).ToArray(),
            parsed.Where(row => row.Claim == null).Select(row => row.Key).ToArray(),
            parsed.Where(row => row.Claim is { Stage: "resolved", Ticket.Kind: not "duplicate-pair" }).Select(row => (row.Key, row.Data, row.Claim!)).ToArray());
    }

    private static async Task<bool> HasNativeProjectionAsync(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo torrent, CancellationToken ct)
    {
        var read = await ReadProjectionsAsync(db, ct);
        return read == null || read.Value.Unreadable.Length > 0 || read.Value.Claims.Any(row => (row.Claim.Stage != "resolved" || row.Claim.Ticket.Kind == "duplicate-pair") && (ProjectionNativeScopes(row.Claim).Any(entry => entry.Scope.Endpoint == torrent.EndpointBinding)
            || row.Claim.Ticket.Kind == "local-removal" && config.GetTorrentClient(torrent.ClientInstanceId) is { } configured
                && SafeDeletionService.IsLocalTorrentEndpoint(configured.Host)));
    }

    internal static void AdvanceProjectionGeneration(TorrentarrDbContext db)
        => MaintenancePersistence.Write(db, ProjectionGenerationKey, Guid.NewGuid().ToString("N"));

    // Native-only evidence may acquire a local spelling after reconfiguration. Preserve
    // both historical and currently mapped names rather than assuming old paths are separate.
    private static HashSet<string>? ProjectionLocalPaths(ProjectionClaim claim, TorrentarrConfig config, ITorrentClientRegistry registry)
    {
        var local = new HashSet<string>(claim.Local, SafeDeletionService.OrphanReferenceComparer);
        foreach (var (scope, native) in ProjectionNativeScopes(claim))
            if (!MergeMappedProjectionPaths(scope, native, local, claim.Local.Length > 0, config, registry)) return null;
        return local;
    }

    private static bool MergeMappedProjectionPaths(ProspectiveScope scope, string[] native, HashSet<string> local, bool hasOriginal,
        TorrentarrConfig config, ITorrentClientRegistry registry)
    {
        var relatedClients = config.GetAllTorrentClients().Where(pair =>
            ((registry.GetClient(pair.Key) as RegisteredTorrentClient)?.EndpointBinding ?? ConfiguredEndpoint(pair.Value)) == scope.Endpoint
                && pair.Value.Maintenance.PathMappings.Count > 0).Select(pair => pair.Value).ToArray();
        if (relatedClients.Length == 0 || hasOriginal && scope.Configuration == ConfigurationDigest(config)) return true;
        if (ConflictingAliasMappings(relatedClients)) return false;
        var mappings = relatedClients.SelectMany(client => client.Maintenance.PathMappings)
            .GroupBy(mapping => (NativeKey(mapping.ClientPath) ?? mapping.ClientPath, SafeDeletionService.OrphanReferenceKey(mapping.LocalPath)))
            .Select(group => group.First()).ToArray();
        var mapper = new PathMappingService();
        foreach (var path in native)
        {
            if (NativeClientPath.IsWindows(path) && !OperatingSystem.IsWindows()) return false;
            var mapped = mapper.Resolve(path, mappings);
            if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return false;
            local.Add(mapped.LocalPath);
        }
        return true;
    }

    internal static IReadOnlyList<string> LocalProjectionProtection(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry)
    {
        if (!db.Database.IsSqlite()) return [];
        var generation = StorageGeneration(db);
        var paths = new HashSet<string>(SafeDeletionService.OrphanReferenceComparer);
        var rows = ActiveProjectionRows(db).ToArray();
        foreach (var row in rows)
        {
            if (TryReadProjection(row.Key, row.Data) is not { } claim)
                throw new FileReferenceInspectionDeferredException("A projected storage reservation is unreadable; file mutation is withheld.");
            if (claim.Stage == "resolved" && claim.Ticket.Kind != "duplicate-pair") continue;
            if (ProjectionLocalPaths(claim, config, registry) is not { Count: > 0 } local)
                throw new FileReferenceInspectionDeferredException("A projected storage reservation has no verifiable local file reference; file mutation is withheld.");
            paths.UnionWith(local);
        }
        if (generation != StorageGeneration(db)) throw new FileReferenceInspectionDeferredException("Projected storage reservations changed during inspection.");
        return paths.ToArray();
    }

    private static bool? OverlapsRecycle(TorrentarrDbContext db, IReadOnlyList<string> local, CancellationToken ct)
    {
        if (local.Count == 0) return false;
        try
        {
            var entries = RecycleLedger.ReadProtectiveEntries(db, ct: ct);
            var reserved = entries.SelectMany(RecycleReservationReferences.ActivePaths)
                .Concat(SafeDeletionService.ResidualRecyclePaths(entries, new PathMappingService(), ct)).ToArray();
            if (local.Any(path => SafeDeletionService.OrphanPathIsReserved(reserved, path, directory: true))) return true;
            return MappedPayloadReferences.ReservationsOverlap(local, reserved, ct, timeBudget: PhysicalProofBudget, allowSmb: true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException) { return null; }
    }

    // Expensive native/physical comparisons happen outside the short writer
    // transaction; every admission and retirement changes the durable generation.
    // Competing projected writes cannot both commit from the same observation.
    private static async Task<bool?> CheckOrReserveProjectionAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        TorrentInfo target, IEnumerable<string> nativePaths, IEnumerable<string> localPaths, ProspectiveScope? prospective,
        ProjectionTicket? ticket, IReadOnlyList<TorrentFileRecord> files, string? proofGeneration, CancellationToken ct, Func<bool>? currentFence = null, bool strict = false)
    {
        if (!db.Database.IsSqlite()) return true;
        var native = nativePaths.Distinct(StringComparer.Ordinal).ToArray();
        var local = localPaths.Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
        var read = await ReadProjectionsAsync(db, ct);
        if (read == null || read.Value.Unreadable.Length > 0 || read.Value.Generation != proofGeneration) return null;
        foreach (var other in read.Value.Claims.Where(row => row.Claim.Stage != "resolved" || row.Claim.Ticket.Kind == "duplicate-pair"))
        {
            var claim = other.Claim;
            foreach (var (scope, reservedNative) in ProjectionNativeScopes(claim))
            {
                if (scope.Endpoint == target.EndpointBinding && scope.Hash.Equals(target.Hash, StringComparison.OrdinalIgnoreCase)
                    && scope.Added == target.AddedOn) return null; // Unknown prior dispatch, even if names have changed.
                if (scope.Endpoint == target.EndpointBinding && reservedNative.Intersect(native, StringComparer.Ordinal).Any()) return false;
                if (strict && local.Length == 0 && scope.Endpoint != target.EndpointBinding) return null;
            }
            if (local.Length == 0 && claim.Ticket.Kind == "local-removal" && config.GetTorrentClient(target.ClientInstanceId) is { } configured
                && SafeDeletionService.IsLocalTorrentEndpoint(configured.Host)) return null;
            if (local.Length > 0)
            {
                var currentLocal = ProjectionLocalPaths(claim, config, registry);
                if (currentLocal == null) return null;
                if (strict && currentLocal.Count == 0) return null;
                if (currentLocal.Count > 0)
                {
                    if (local.Any(path => SafeDeletionService.OrphanPathIsReserved(currentLocal, path, directory: true))) return false;
                    var overlap = MappedPayloadReferences.ReservationsOverlap(local, currentLocal, ct, timeBudget: PhysicalProofBudget, allowSmb: true);
                    if (overlap != false) return overlap.HasValue ? false : null;
                }
            }
        }
        var recycleOverlap = OverlapsRecycle(db, local, ct);
        if (recycleOverlap != false) return recycleOverlap.HasValue ? false : null;
        if (ticket == null) return (currentFence == null || currentFence()) && config.IsOperationCurrent()
            && read.Value.Generation == MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey) ? true : null;
        if (prospective == null || !config.IsOperationCurrent() || currentFence != null && !currentFence() || ticket.Kind is not ("placement" or "priority" or "removal" or "import-source")) return null;
        var claimData = JsonConvert.SerializeObject(new ProjectionClaim(ticket, prospective, native, local,
            files.Select(file => new ProjectionFile(file.Index, file.Name, file.Size, file.Priority)).ToArray(), DateTime.UtcNow.Ticks, "prepared", TorrentCommandProcessLease.Id));
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || currentFence != null && !currentFence()
            || read.Value.Generation != MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey)
            || TorrentStateCommands.HasPendingDuplicatePair(db, target)) return null;
        if (MaintenancePersistence.ReadRaw(db, RetiredProjectionKey(ticket.ActionId)) != null) return null;
        if (await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({ProjectionKey(ticket.ActionId)}, {claimData})", ct) != 1)
            return null;
        AdvanceProjectionGeneration(db);
        await tx.CommitAsync(ct);
        return true;
    }

    internal static string? StorageGeneration(TorrentarrDbContext db) => db.Database.IsSqlite()
        ? MaintenancePersistence.ReadRaw(db, ProjectionGenerationKey) : null;

    internal sealed record DuplicateProjectionPlan(string? Generation, string CandidateScope, string SurvivorScope,
        string[] Native, string[] SurvivorNative, string[] Local, string[] Preserve, TorrentFileRecord[] CandidateFiles);

    internal static async Task<DuplicateProjectionPlan?> PrepareDuplicateProjectionAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, TorrentInventoryItem candidate, TorrentInventoryItem survivor, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return null;
        var generation = StorageGeneration(db);
        string?[] Native(TorrentInventoryItem item) => item.Files.SelectMany(file => file.PossibleClientPaths ?? [file.ClientPath, file.ClientPath + ".!qB"])
            .Concat(item.NativePathReservations).Concat(TorrentInventoryService.NativePartsPaths(item.Torrent, includeReportedDownloadPath: true))
            .Select(NativeKey).ToArray();
        IEnumerable<string> LocalPaths(TorrentInventoryItem item) => item.Files
            .SelectMany(file => (file.PossibleLocalPaths ?? Array.Empty<string>()).Concat(file.LocalPath == null ? [] : [file.LocalPath]));
        var preserve = LocalPaths(candidate).Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
        var local = preserve.Concat(LocalPaths(survivor)).Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
        if (local.Length == 0 || local.Any(path => !Path.IsPathFullyQualified(path) || SafeDeletionService.IsAutomationStorage(path, config))) return null;
        var left = Native(candidate);
        var right = Native(survivor);
        if (left.Length == 0 || right.Length == 0 || left.Any(path => path == null) || right.Any(path => path == null)) return null;
        foreach (var (item, native) in new[] { (candidate, left), (survivor, right) })
        {
            var target = item.Torrent;
            if (registry.GetClient(target.ClientInstanceId) is not { } client
                || await CheckOrReserveProjectionAsync(db, config, registry, target, native.OfType<string>(), local, null, null,
                    item.Files.Select(file => file.File).ToArray(), generation, ct,
                    () => ReferenceEquals(registry.GetClient(target.ClientInstanceId), client), strict: true) != true) return null;
        }
        return new(generation, ScopeDigest(ScopeFor(config, candidate.Torrent, null, null)),
            ScopeDigest(ScopeFor(config, survivor.Torrent, null, null)), left.OfType<string>().Distinct().ToArray(),
            right.OfType<string>().Distinct().ToArray(), local, preserve, candidate.Files.Select(file => file.File).ToArray());
    }

    // Called inside the same writer transaction that admits both native record claims.
    internal static bool StoreDuplicateProjection(TorrentarrDbContext db, TorrentarrConfig config, TorrentInfo candidate,
        TorrentInfo survivor, string actionId, DuplicateProjectionPlan plan)
    {
        var scope = ScopeFor(config, candidate, null, null);
        if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || StorageGeneration(db) != plan.Generation
            || ScopeDigest(scope) != plan.CandidateScope || ScopeDigest(ScopeFor(config, survivor, null, null)) != plan.SurvivorScope
            || MaintenancePersistence.ReadRaw(db, RetiredProjectionKey(actionId)) != null) return false;
        var ticket = new ProjectionTicket(actionId, "duplicate-pair");
        var claim = new ProjectionClaim(ticket, scope, plan.Native, plan.Local,
            plan.CandidateFiles.Select(file => new ProjectionFile(file.Index, file.Name, file.Size, file.Priority)).ToArray(),
            DateTime.UtcNow.Ticks, "prepared", TorrentCommandProcessLease.Id, DuplicatePreserve: plan.Preserve,
            DuplicatePeerScope: ScopeFor(config, survivor, null, null), DuplicatePeerNative: plan.SurvivorNative);
        if (db.Database.ExecuteSqlInterpolated($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({ProjectionKey(actionId)}, {JsonConvert.SerializeObject(claim)})") != 1)
            return false;
        AdvanceProjectionGeneration(db);
        return true;
    }

    internal static bool DuplicateProjectionStillReserved(TorrentarrDbContext db, string actionId, DuplicateProjectionPlan plan)
    {
        var key = ProjectionKey(actionId);
        return MaintenancePersistence.ReadRaw(db, key) is { } raw
            && TryReadProjection(key, raw) is { Ticket.Kind: "duplicate-pair", Stage: "prepared" } claim
            && claim.Owner == TorrentCommandProcessLease.Id
            && ScopeDigest(claim.Scope) == plan.CandidateScope && ScopeDigest(claim.DuplicatePeerScope!) == plan.SurvivorScope
            && claim.Native.SequenceEqual(plan.Native, StringComparer.Ordinal)
            && claim.DuplicatePeerNative!.SequenceEqual(plan.SurvivorNative, StringComparer.Ordinal)
            && claim.Local.SequenceEqual(plan.Local, SafeDeletionService.OrphanReferenceComparer)
            && claim.DuplicatePreserve!.SequenceEqual(plan.Preserve, SafeDeletionService.OrphanReferenceComparer)
            && claim.Files.SequenceEqual(plan.CandidateFiles.Select(file => new ProjectionFile(file.Index, file.Name, file.Size, file.Priority)));
    }

    internal static bool HasActiveProjectionReceipt(TorrentarrDbContext db, string actionId)
        => MaintenancePersistence.ReadRaw(db, ProjectionKey(actionId)) != null;

    internal static bool DuplicateProjectionMatchesPair(TorrentarrDbContext db, string actionId, TorrentInfo candidate, TorrentInfo survivor)
    {
        var key = ProjectionKey(actionId);
        bool Matches(ProspectiveScope scope, TorrentInfo current) => scope.Client.Equals(current.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
            && scope.Hash.Equals(current.Hash, StringComparison.OrdinalIgnoreCase) && scope.Endpoint == current.EndpointBinding && scope.Added == current.AddedOn
            && scope.Category == current.Category && scope.SavePath == current.SavePath && scope.ContentPath == current.ContentPath;
        return MaintenancePersistence.ReadRaw(db, key) is { } raw
            && TryReadProjection(key, raw) is { Ticket.Kind: "duplicate-pair", Stage: not "resolved" } claim
            && Matches(claim.Scope, candidate) && Matches(claim.DuplicatePeerScope!, survivor);
    }

    internal sealed record DuplicateProjectionRetirement(string Raw, string[] Preserve);

    internal static DuplicateProjectionRetirement? ReadDuplicateProjectionRetirement(TorrentarrDbContext db, string actionId,
        TorrentarrConfig config, ITorrentClientRegistry registry)
    {
        var key = ProjectionKey(actionId);
        if (!config.IsOperationCurrent() || MaintenancePersistence.ReadRaw(db, key) is not { } raw
            || TryReadProjection(key, raw) is not { Ticket.Kind: "duplicate-pair", Stage: not "resolved" } claim) return null;
        var preserve = new HashSet<string>(claim.DuplicatePreserve!, SafeDeletionService.OrphanReferenceComparer);
        if (!MergeMappedProjectionPaths(claim.Scope, claim.Native, preserve, true, config, registry)
            || !config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return null;
        return new(raw, preserve.ToArray());
    }

    internal static bool RetireDuplicateProjection(TorrentarrDbContext db, string actionId, string stage, DuplicateProjectionRetirement? retirement = null)
    {
        var key = ProjectionKey(actionId);
        if (MaintenancePersistence.ReadRaw(db, key) is not { } raw
            || TryReadProjection(key, raw) is not { Ticket.Kind: "duplicate-pair", Stage: not "resolved" } claim) return false;
        if (stage == "confirmed")
        {
            if (retirement == null || retirement.Raw != raw || retirement.Preserve.Length == 0
                || !claim.DuplicatePreserve!.All(path => retirement.Preserve.Contains(path, SafeDeletionService.OrphanReferenceComparer))) return false;
            var preserveKey = MaintenancePersistence.Key(claim.Scope.Client, claim.Scope.Hash,
                "endpoint:" + claim.Scope.Endpoint + ":" + claim.Scope.Added.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + SafeDeletionService.PreservedDuplicateFiles);
            var prior = MaintenancePersistence.Read<List<string>>(db, preserveKey);
            MaintenancePersistence.Write(db, preserveKey, prior.Concat(retirement.Preserve).Distinct(SafeDeletionService.OrphanReferenceComparer).ToList());
        }
        var next = claim with
        {
            Stage = "resolved",
            RecordedAt = DateTime.UtcNow.Ticks,
            Resolution = stage == "confirmed"
            ? "The redundant torrent record removal and retained native payload were verified."
            : "The duplicate record removal was not dispatched or was definitively refused."
        };
        if (db.Database.ExecuteSqlInterpolated($"UPDATE OR IGNORE torrentarr_maintenance_state SET Key={RetiredProjectionKey(actionId)}, Data={JsonConvert.SerializeObject(next)} WHERE Key={key} AND Data={raw}") != 1)
            return false;
        AdvanceProjectionGeneration(db);
        return true;
    }

    internal static async Task<bool?> ReserveNativeRemovalAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient client, TorrentInventoryItem inspected, IReadOnlyList<string> localPaths,
        ProjectionTicket ticket, string? proofGeneration, CancellationToken ct)
    {
        var target = inspected.Torrent;
        var native = inspected.Files.SelectMany(file => file.PossibleClientPaths ?? [file.ClientPath, file.ClientPath + ".!qB"])
            .Concat(inspected.NativePathReservations).Concat(TorrentInventoryService.NativePartsPaths(target, includeReportedDownloadPath: true)).Select(NativeKey).ToArray();
        if (native.Length == 0 || native.Any(path => path == null) || !TorrentLibraryIdentity.IsBound(target)) return null;
        // Reuse the same durable claim and generation CAS as placement and priorities.
        return await CheckOrReserveProjectionAsync(db, config, registry, target, native.OfType<string>(), localPaths,
            ScopeFor(config, target, null, null), ticket, inspected.Files.Select(file => file.File).ToArray(), proofGeneration, ct,
            () => ReferenceEquals(registry.GetClient(target.ClientInstanceId), client), strict: true);
    }

    internal static bool ExecuteLocalRemoval(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        string client, string path, string? proofGeneration, Action mutation, CancellationToken ct, Func<CancellationToken, bool>? stillCurrent = null)
    {
        if (!db.Database.IsSqlite())
        {
            using var finalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            finalDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            return ConfigMutationGuard.AdmitAction(() =>
            {
                if (!config.IsOperationCurrent() || stillCurrent?.Invoke(finalDeadline.Token) == false || finalDeadline.IsCancellationRequested) return false;
                mutation(); return true;
            }, finalDeadline.Token);
        }
        var ticket = new ProjectionTicket(Guid.NewGuid().ToString("N"), "local-removal");
        var local = Path.GetFullPath(path);
        string? dispatchGeneration;
        string? parentIdentity;
        string? candidateIdentity;
        string? candidateVersion;
        bool smb;
        string? parent;
        var directory = Directory.Exists(local);
        FreeSpaceService.LinuxStorageMount[]? mounts;
        try
        {
            mounts = OperatingSystem.IsLinux() ? FreeSpaceService.ReadLinuxStorageMounts().ToArray() : null;
            candidateIdentity = RecycleFileIdentity.ReadReviewedOrphan(local, directory);
            smb = mounts != null && SmbStorageProof.FindMount(local, mounts) is { IsSmb: true };
            candidateVersion = smb ? null : directory ? RecycleFileIdentity.ReadDirectoryChangeVersion(local)
                : RecycleFileIdentity.ReadVersionedIndependentFile(local);
            parent = Path.GetDirectoryName(local);
            if (candidateIdentity == null || parent == null) return false;
            parentIdentity = RecycleFileIdentity.ReadBackupIdentity(parent, directory: true);
            if (parentIdentity == null) return false;
            var projected = LocalProjectionProtection(db, config, registry);
            if (SafeDeletionService.OrphanPathIsReserved(projected, local, directory: true)
                || MappedPayloadReferences.ReservationsOverlap([local], projected, ct, timeBudget: PhysicalProofBudget, allowSmb: true) != false) return false;
            var scope = new ProspectiveScope(client, ticket.ActionId, Digest("local-filesystem"), DateTime.UtcNow.Ticks,
                "", "", "", ConfigurationDigest(config), null, []);
            var data = JsonConvert.SerializeObject(new ProjectionClaim(ticket, scope, [], [local], [], DateTime.UtcNow.Ticks,
                "prepared", TorrentCommandProcessLease.Id, LocalParentIdentity: parentIdentity));
            using var tx = db.Database.BeginTransaction();
            if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || proofGeneration != StorageGeneration(db)) return false;
            if (db.Database.ExecuteSqlInterpolated($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({ProjectionKey(ticket.ActionId)}, {data})") != 1) return false;
            AdvanceProjectionGeneration(db); dispatchGeneration = StorageGeneration(db); tx.Commit();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException or ArgumentException) { return false; }
        var outcome = "not-dispatched";
        try
        {
            // Projected ownership and reservation CAS were prepared before
            // admission. Keep only the exact current checks and syscall inside it.
            using var finalDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            finalDeadline.CancelAfter(TimeSpan.FromSeconds(2));
            using var admission = ConfigMutationGuard.EnterActionAdmission(finalDeadline.Token);
            ct.ThrowIfCancellationRequested();
            var connection = (Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection();
            var previousDefault = connection.DefaultTimeout;
            var previousCommand = db.Database.GetCommandTimeout();
            try
            {
                connection.DefaultTimeout = 1;
                db.Database.SetCommandTimeout(1);
                if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending() || StorageGeneration(db) != dispatchGeneration
                    || stillCurrent?.Invoke(finalDeadline.Token) == false
                    || mounts != null && !mounts.SequenceEqual(FreeSpaceService.ReadLinuxStorageMounts())
                    || RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != parentIdentity
                    || RecycleFileIdentity.ReadReviewedOrphan(local, directory) != candidateIdentity
                    || candidateVersion != null && (directory ? RecycleFileIdentity.ReadDirectoryChangeVersion(local)
                        : RecycleFileIdentity.ReadVersionedIndependentFile(local)) != candidateVersion
                    || StorageGeneration(db) != dispatchGeneration || finalDeadline.IsCancellationRequested) return false;
                outcome = "uncertain";
                mutation();
                outcome = "completed";
                return true;
            }
            finally
            {
                connection.DefaultTimeout = previousDefault;
                db.Database.SetCommandTimeout(previousCommand);
            }
        }
        catch (OperationCanceledException) when (outcome == "not-dispatched" && !ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (outcome == "not-dispatched" && (ex is IOException or UnauthorizedAccessException or NotSupportedException or ConfigurationBusyException or System.Data.Common.DbException)) { return false; }
        finally { FinishProjectionSafelyAsync(db, ticket, outcome).GetAwaiter().GetResult(); }
    }

    private static Task<int> StoreResolvedProjectionAsync(TorrentarrDbContext db, string key, string raw, ProjectionClaim claim, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE OR IGNORE torrentarr_maintenance_state SET Key={RetiredProjectionKey(claim.Ticket.ActionId)}, Data={JsonConvert.SerializeObject(claim)} WHERE Key={key} AND Data={raw}", ct);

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
            var definitive = stage is "not-dispatched" or "rejected" || stage == "completed" && ticket.Kind == "local-removal";
            var next = claim with
            {
                Stage = definitive ? "resolved" : stage == "accepted" ? "accepted" : "uncertain",
                Resolution = definitive ? stage == "completed" ? "The authorized local storage operation completed." : "The projected operation was not dispatched or was definitively refused." : null,
                RecordedAt = DateTime.UtcNow.Ticks
            };
            var changed = definitive ? await StoreResolvedProjectionAsync(db, key, raw, next, token)
                : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(next)} WHERE Key={key} AND Data={raw}", token);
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
        catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or OperationCanceledException or ConfigurationBusyException or JsonException or InvalidDataException or ArgumentException)
        {
            // SQLite is busy or evidence cannot be updated: persist only the outcome receipt until its durable reservation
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
        var cursorKey = ProjectionRetryPrefix + "outcome:cursor";
        var cursor = ReadRecoveryCursor(db, cursorKey, out var original);
        foreach (var path in RecoveryOrder(Directory.EnumerateFiles(directory, "*.pending"), Path.GetFileName, cursor).Take(32))
        {
            ct.ThrowIfCancellationRequested();
            if (!MaintenancePersistence.TryCommitInspectionCursor(db, cursorKey, original, Path.GetFileName(path))) break;
            original = MaintenancePersistence.ReadRaw(db, cursorKey);
            try
            {
                ProjectionOutcomeReceipt? receipt;
                try { receipt = JsonConvert.DeserializeObject<ProjectionOutcomeReceipt>(await File.ReadAllTextAsync(path, ct)); }
                catch (JsonException) { receipt = null; }
                if (receipt?.Ticket is not { } ticket || !Guid.TryParseExact(ticket.ActionId, "N", out _)
                    || !Path.GetFileName(path).StartsWith(ticket.ActionId + ".", StringComparison.Ordinal)
                    || receipt.Stage is not ("not-dispatched" or "rejected" or "accepted" or "uncertain" or "completed")
                    || receipt.Stage == "completed" && ticket.Kind != "local-removal")
                {
                    // Preserve corrupt outcome evidence for inspection without letting it
                    // occupy the recovery queue or retire the original pending claim.
                    File.Move(path, path + ".invalid-" + Guid.NewGuid().ToString("N"));
                    continue;
                }
                await FinishProjectionAsync(db, ticket, receipt.Stage, ct);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException or JsonException or InvalidDataException or ArgumentException) { }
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
            return (claim.Stage != "resolved" || claim.Ticket.Kind == "duplicate-pair") && claim.RecordedAt == observed.Ticks && claim.Scope.Client == report.ClientInstance;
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
        "Storage operation is awaiting confirmation", "A storage-changing request may have been accepted; overlapping writes are withheld until the result is known.",
        claim.Ticket.Kind == "local-removal" ? "Verify the original local storage path and its parent. Torrentarr retains uncertain reservations."
            : "Verify the current torrent or import result. Torrentarr retains the reservation and does not repeat an uncertain mutation.",
        ClientInstance: claim.Scope.Client, SubjectType: "preview", SubjectId: "storage-projection:" + claim.Ticket.ActionId, Severity: "warning", Target: "maintenance",
        Evidence: claim.Ticket.Kind == "local-removal" ? null : new(AffectedTorrents: 1, TorrentHashes: [claim.Scope.Hash]));

    private static async Task<bool> VerifyPriorityDispositionAsync(TorrentarrConfig config, ITorrentClientRegistry registry, string clientId,
        RegisteredTorrentClient client, TorrentInfo torrent, ProjectionClaim claim, IReadOnlyList<TorrentFileRecord> files, CancellationToken ct)
    {
        if (torrent.SavePath != claim.Scope.SavePath || torrent.ContentPath != claim.Scope.ContentPath || torrent.Category != claim.Scope.Category) return false;
        var layout = await client.GetNativeFileStorageLayoutAsync(ct);
        if (layout == null || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out var storageRoot)) return false;
        var original = claim.Files.ToDictionary(file => file.Index);
        var proposed = claim.Scope.Priorities.ToDictionary(pair => pair.Key, pair => pair.Value);
        bool SameLegacyAlias(TorrentFileRecord file)
        {
            if (!original.TryGetValue(file.Index, out var prior) || prior.Size != file.Size) return false;
            if (prior.Name == file.Name)
            {
                // The old qBit API can expose the requested priority before it exposes the
                // asynchronous unwanted-folder rename. Materialized data must show that rename.
                if (layout.UnwantedFolder == NativeUnwantedFolderMode.LegacyExposed && file.Progress > 0
                    && proposed.ContainsKey(file.Index) && (prior.OriginalPriority == null || (prior.OriginalPriority == 0) != (file.Priority == 0))) return false;
                return true;
            }
            if (layout.UnwantedFolder != NativeUnwantedFolderMode.LegacyExposed || !proposed.TryGetValue(file.Index, out var priority) || file.Priority != priority
                || !NativeClientPath.TryNormalizeRelative(prior.Name, NativeClientPath.IsWindows(storageRoot), out var oldName)
                || !NativeClientPath.TryNormalizeRelative(file.Name, NativeClientPath.IsWindows(storageRoot), out var newName)) return false;
            static string Hidden(string name) { var split = name.LastIndexOf('/') + 1; return name[..split] + ".unwanted/" + name[split..]; }
            // Legacy clients expose exactly one inserted/removed .unwanted directory at the
            // filename edge. No other rename, index, size, priority or root change can confirm it.
            return file.Priority == 0 ? prior.OriginalPriority is null or > 0 && Hidden(oldName) == newName
                : prior.OriginalPriority is null or 0 && Hidden(newName) == oldName;
        }
        if (original.Count != files.Count || files.Any(file => !SameLegacyAlias(file))) return false;
        var scope = OrdinaryMappedScope(config, registry, clientId);
        if (scope == null)
        {
            // An unstable mapped scope is not a native-only endpoint. Without a
            // declared mapping, only an explicitly direct native layout rules out relocation.
            return !HasDeclaredMappedEndpoint(config, registry, clientId) && (layout.UnwantedFolder is NativeUnwantedFolderMode.Direct or NativeUnwantedFolderMode.LegacyExposed)
                && files.All(file => NativeFileStoragePaths.Resolve(storageRoot, file, layout)?.Expected != null)
                && (layout.AppendIncomplete.HasValue || files.All(file => file.Progress == 1 || file.Size == 0))
                && await CurrentVectorAsync() && config.IsOperationCurrent() && ReferenceEquals(registry.GetClient(clientId), client);
        }
        if (scope.Ambiguous || !scope.Mappings.TryGetValue(clientId, out var mappings)) return false;
        var mapper = new PathMappingService();
        if (mapper.Validate(mappings).Count != 0) return false;
        foreach (var file in files.Where(file => proposed.ContainsKey(file.Index)))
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
                var existing = NativeFileStoragePaths.InspectExisting(paths, expected, SafeDeletionService.OrphanReferenceComparer);
                if (existing.Length > 1 || existing.Length == 1 && !SafeDeletionService.OrphanReferenceComparer.Equals(existing[0], expected)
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

    internal static string ReadRecoveryCursor(TorrentarrDbContext db, string key, out string? original)
    {
        try { return MaintenancePersistence.ReadInspectionCursor(db, key, out original); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            // A scheduling cursor carries no protection authority. Recover it by CAS rather than
            // letting malformed scheduling metadata prevent inspection of the actual reservations.
            original = MaintenancePersistence.ReadRaw(db, key); return "";
        }
    }

    private static IEnumerable<T> RecoveryOrder<T>(IEnumerable<T> rows, Func<T, string> key, string cursor)
    {
        var ordered = rows.OrderBy(key, StringComparer.Ordinal).ToArray();
        return ordered.Where(row => string.CompareOrdinal(key(row), cursor) > 0)
            .Concat(ordered.Where(row => string.CompareOrdinal(key(row), cursor) <= 0));
    }

    private static string LegacyProjectionEvidenceSubject(string key)
        => "storage-projection-evidence:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));

    private static string ProjectionEvidenceSubject(string key)
    {
        var prefix = key.StartsWith(ProjectionPrefix, StringComparison.Ordinal) ? ProjectionPrefix
            : key.StartsWith(RetiredProjectionPrefix, StringComparison.Ordinal) ? RetiredProjectionPrefix : null;
        return prefix != null && Guid.TryParseExact(key[prefix.Length..], "N", out var action)
            ? "storage-projection-evidence:" + action.ToString("N") : LegacyProjectionEvidenceSubject(key);
    }

    private static OperationalIssueReport ProjectionEvidenceReport(string subject) => new(UnreadableProjectionCode, "automation",
        "Projected storage reservation evidence is unreadable", "Storage writes are withheld when a durable reservation cannot be verified. Other recovery work continues.",
        "Restore or repair the matching reservation from a verified database backup. Do not remove uncertain evidence to force an action.",
        SubjectType: "service", SubjectId: subject, Severity: "error", Target: "maintenance");

    private static async Task ReportUnreadableProjectionsAsync(TorrentarrDbContext db, IOperationalIssueReporter reporter,
        IEnumerable<string> unreadable, DateTime observed, CancellationToken ct)
    {
        var subjects = unreadable.Select(ProjectionEvidenceSubject).ToHashSet(StringComparer.Ordinal);
        var active = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == UnreadableProjectionCode && issue.ResolvedAt == null).ToArrayAsync(ct);
        foreach (var subject in subjects.Where(subject => !active.Any(issue => issue.SubjectId == subject)))
            await reporter.ReportAsync(ProjectionEvidenceReport(subject), ct);
        const string prefix = "storage-projection-evidence:";
        foreach (var issue in active)
            if (!subjects.Contains(issue.SubjectId) && issue.SubjectId.StartsWith(prefix, StringComparison.Ordinal)
                && Guid.TryParseExact(issue.SubjectId[prefix.Length..], "N", out var action)
                && ReadProjectionReceipt(db, action.ToString("N")) is { } raw
                && (TryReadProjection(ProjectionKey(action.ToString("N")), raw) != null || TryReadProjection(RetiredProjectionKey(action.ToString("N")), raw) != null))
                await reporter.ResolveVerifiedAsync(ProjectionEvidenceReport(issue.SubjectId), observed, "The exact reservation evidence is readable again; its normal protection remains in force.", ct);
    }

    private static bool ImportSourceSettled(ProjectionClaim claim, ImportPlanReceipt receipt)
    {
        var submitted = receipt.Files.Where(file => file.SubmissionId == claim.Ticket.ActionId).ToArray();
        return receipt.Hash.ToUpperInvariant() == claim.Scope.Hash && receipt.ClientEndpointBinding == claim.Scope.Endpoint
            && receipt.AddedOn == claim.Scope.Added && receipt.SavePath == claim.Scope.SavePath && receipt.ContentPath == claim.Scope.ContentPath
            && submitted.Length == claim.Ticket.ExpectedFiles && submitted.All(file => file.State is "confirmed" or "failed")
            && submitted.All(file => file.StorageDispatchSettled && file.StorageSettlementVersion == 2
                && file.CommandId is > 0 && file.SubmittedAt > 0)
            && submitted.Select(file => (file.CommandId, file.SubmittedAt, file.DispatchMode)).Distinct().Count() == 1
            && submitted.Select(file => file.OwnedPath).Distinct(StringComparer.Ordinal).Count() == submitted.Length;
    }

    internal static async Task RetireVerifiedImportSourcesAsync(TorrentarrDbContext db, string receiptKey, ImportPlanReceipt receipt, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var data = JsonConvert.SerializeObject(receipt);
        var actions = receipt.Files.Where(file => file.SubmissionId != null && file.StorageSettlementVersion == 2)
            .Select(file => file.SubmissionId!).Distinct().ToArray();
        foreach (var action in actions)
        {
            var key = ProjectionKey(action);
            var raw = MaintenancePersistence.ReadRaw(db, key);
            if (raw == null || TryReadProjection(key, raw) is not { Ticket.Kind: "import-source", Stage: "prepared" or "accepted" or "uncertain" } claim
                || !ImportSourceSettled(claim, receipt)) continue;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (MaintenancePersistence.ReadRaw(db, receiptKey) != data) continue;
            var resolved = claim with
            {
                Stage = "resolved",
                RecordedAt = DateTime.UtcNow.Ticks,
                Resolution = "The exact Arr import submission settled and its selected source files were reconciled."
            };
            if (await StoreResolvedProjectionAsync(db, key, raw, resolved, ct) == 1) AdvanceProjectionGeneration(db);
            await tx.CommitAsync(ct);
        }
    }

    internal static async Task RecoverProjectionClaimsAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, IOperationalIssueReporter reporter, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        await FlushProjectionOutcomesAsync(db, ct);
        var observationStarted = DateTime.UtcNow;
        var read = await ReadProjectionsAsync(db, ct);
        if (read == null) return;
        var rows = read.Value.Claims;
        var unreadable = read.Value.Unreadable.ToList();
        foreach (var legacy in read.Value.LegacyResolved.Take(64))
            await StoreResolvedProjectionAsync(db, legacy.Key, legacy.Data, legacy.Claim, ct);
        // Validate archived evidence even if it is malformed JSON or no longer resembles a
        // terminal row. A bounded rotating pass avoids starvation behind old damaged rows.
        var retiredCursorKey = ProjectionRetryPrefix + "retired:cursor";
        var retiredCursor = ReadRecoveryCursor(db, retiredCursorKey, out var retiredOriginal);
        Task<MaintenanceState[]> RetiredPage(string after) => db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key >= {RetiredProjectionPrefix} AND Key < {"monitor:shared-storage-projection-retired;"} AND Key > {after}
            ORDER BY Key LIMIT 64
            """).AsNoTracking().ToArrayAsync(ct);
        var resolvedRows = await RetiredPage(retiredCursor);
        if (resolvedRows.Length == 0 && retiredCursor.Length > 0) resolvedRows = await RetiredPage("");
        foreach (var row in resolvedRows.Select(row => (row.Key, row.Data, Claim: TryReadProjection(row.Key, row.Data))))
        {
            if (row.Claim == null) { unreadable.Add(row.Key); continue; }
            var at = new DateTime(row.Claim.RecordedAt, DateTimeKind.Utc);
            var issue = ProjectionReport(row.Claim);
            var active = await db.OperationalIssues.AsNoTracking().Where(value => value.Code == issue.Code && value.SubjectId == issue.SubjectId
                && value.ResolvedAt == null).ToArrayAsync(ct);
            foreach (var warning in active)
                await reporter.ResolveVerifiedAsync(issue with { ClientInstance = warning.ClientInstance }, DateTime.UtcNow,
                    row.Claim.Resolution ?? "The projected storage reservation was reconciled.", ct);
            var evidenceSubjects = new[] { ProjectionEvidenceSubject(row.Key), LegacyProjectionEvidenceSubject(row.Key) };
            var repaired = await db.OperationalIssues.AsNoTracking().Where(value => value.Code == UnreadableProjectionCode
                && evidenceSubjects.Contains(value.SubjectId) && value.ResolvedAt == null).ToArrayAsync(ct);
            foreach (var warning in repaired)
                await reporter.ResolveVerifiedAsync(ProjectionEvidenceReport(warning.SubjectId), observationStarted,
                    "The exact archived reservation evidence is readable again.", ct);
            if (at >= DateTime.UtcNow.AddDays(-1)) continue;
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            // Keep the repaired evidence until both diagnostics have actually closed.
            if (!await db.OperationalIssues.AsNoTracking().AnyAsync(value => value.ResolvedAt == null
                && (value.Code == issue.Code && value.SubjectId == issue.SubjectId
                    || value.Code == UnreadableProjectionCode && evidenceSubjects.Contains(value.SubjectId)), ct))
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data}", ct);
            await tx.CommitAsync(ct);
        }
        if (resolvedRows.Length > 0)
            MaintenancePersistence.TryCommitInspectionCursor(db, retiredCursorKey, retiredOriginal, resolvedRows[^1].Key);
        await ReportUnreadableProjectionsAsync(db, reporter, unreadable, observationStarted, ct);
        var pending = rows.Where(row => row.Claim.Stage != "resolved" || row.Claim.Ticket.Kind == "duplicate-pair").ToArray();
        static TorrentInfo NativeTarget(ProspectiveScope scope) => new()
        {
            ClientInstanceId = scope.Client,
            Hash = scope.Hash,
            EndpointBinding = scope.Endpoint,
            AddedOn = scope.Added,
            Category = scope.Category,
            SavePath = scope.SavePath,
            ContentPath = scope.ContentPath
        };
        foreach (var row in pending.Where(row => row.Claim.RecordedAt < DateTime.UtcNow.AddMinutes(-2).Ticks
            && (row.Claim.Ticket.Kind != "duplicate-pair" || row.Claim.Stage == "resolved"
                || !TorrentStateCommands.ValidActiveDuplicatePair(db, row.Claim.Ticket.ActionId, NativeTarget(row.Claim.Scope), NativeTarget(row.Claim.DuplicatePeerScope!)))))
        {
            var issue = ProjectionReport(row.Claim);
            if (!await db.OperationalIssues.AsNoTracking().AnyAsync(value => value.Code == issue.Code
                && value.SubjectId == issue.SubjectId && value.ResolvedAt == null, ct))
            {
                if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(issue, new DateTime(row.Claim.RecordedAt, DateTimeKind.Utc), ct);
                else await reporter.ReportAsync(issue, ct);
            }
        }
        // A local operation never has a native torrent receipt. Resolve only verified absence
        // at the original parent; an inaccessible or remounted parent is not proof of deletion.
        var localCursorKey = ProjectionRetryPrefix + "local:cursor";
        var localCursor = ReadRecoveryCursor(db, localCursorKey, out var localOriginal);
        foreach (var row in RecoveryOrder(pending.Where(row => row.Claim.Ticket.Kind == "local-removal" && row.Claim.Stage == "uncertain"), row => row.Key, localCursor).Take(8))
        {
            ct.ThrowIfCancellationRequested();
            if (!MaintenancePersistence.TryCommitInspectionCursor(db, localCursorKey, localOriginal, row.Key)) break;
            localOriginal = MaintenancePersistence.ReadRaw(db, localCursorKey);
            var path = row.Claim.Local[0]; var parent = Path.GetDirectoryName(path);
            try
            {
                if (parent == null || row.Claim.LocalParentIdentity == null
                    || RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != row.Claim.LocalParentIdentity) continue;
                try { _ = File.GetAttributes(path); continue; }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                if (RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != row.Claim.LocalParentIdentity) continue;
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var resolved = row.Claim with { Stage = "resolved", RecordedAt = DateTime.UtcNow.Ticks, Resolution = "The original local parent and absence of the exact removal path were verified." };
                if (await StoreResolvedProjectionAsync(db, row.Key, row.Data, resolved, ct) == 1)
                    AdvanceProjectionGeneration(db);
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException) { }
        }
        // A Move/Auto import may be queued even while the torrent remains present. Only its
        // exact, settled per-file Arr receipt can release the source reservation.
        var importCursorKey = ProjectionRetryPrefix + "import:cursor";
        var importCursor = ReadRecoveryCursor(db, importCursorKey, out var importOriginal);
        foreach (var row in RecoveryOrder(pending.Where(row => row.Claim.Ticket.Kind == "import-source" && (row.Claim.Stage is "prepared" or "accepted" or "uncertain")), row => row.Key, importCursor).Take(32))
        {
            ct.ThrowIfCancellationRequested();
            if (!MaintenancePersistence.TryCommitInspectionCursor(db, importCursorKey, importOriginal, row.Key)) break;
            importOriginal = MaintenancePersistence.ReadRaw(db, importCursorKey);
            var claim = row.Claim;
            try
            {
                bool Settled(string data) => ImportSourceSettled(claim, ImportPlanReceipt.Parse(data));
                var key = claim.Ticket.ReceiptKey!;
                var raw = MaintenancePersistence.ReadRaw(db, key);
                if (raw == null || !Settled(raw))
                {
                    // A client rename rekeys the import plan, not the native endpoint or submission ID.
                    var matches = await db.MaintenanceState.AsNoTracking().Where(value => value.Key.EndsWith("|import-plan")
                        && value.Data.Contains(claim.Ticket.ActionId)).Select(value => new { value.Key, value.Data }).ToArrayAsync(ct);
                    var verified = matches.Where(value => Settled(value.Data)).ToArray();
                    if (verified.Length != 1) continue;
                    key = verified[0].Key; raw = verified[0].Data;
                }
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (MaintenancePersistence.ReadRaw(db, key) != raw) continue;
                var resolved = claim with { Stage = "resolved", RecordedAt = DateTime.UtcNow.Ticks, Resolution = "The exact Arr import submission settled and its selected source files were reconciled." };
                if (await StoreResolvedProjectionAsync(db, row.Key, row.Data, resolved, ct) == 1)
                    AdvanceProjectionGeneration(db);
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or System.Data.Common.DbException or ArgumentException) { }
        }
        // Observe one reachable endpoint per pass, bounded independently of ordinary action cycles.
        foreach (var group in pending.Where(row => row.Claim.Ticket.Kind is not ("local-removal" or "import-source" or "duplicate-pair") && (row.Claim.Stage is "accepted" or "uncertain"))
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
                // A slow unresolved prefix cannot consume every pass. Advance the durable cursor
                // before each attempted claim, so even timeout/restart rotates to the next one.
                var cursorKey = retryKey + ":cursor";
                var cursor = ReadRecoveryCursor(db, cursorKey, out var originalCursor);
                foreach (var row in RecoveryOrder(group, row => row.Key, cursor))
                {
                    token.ThrowIfCancellationRequested();
                    if (!MaintenancePersistence.TryCommitInspectionCursor(db, cursorKey, originalCursor, row.Key)) break;
                    originalCursor = MaintenancePersistence.ReadRaw(db, cursorKey);
                    var claim = row.Claim;
                    if (observed.Ticks <= claim.RecordedAt) continue;
                    var matches = inventory.Where(torrent => torrent.Hash.Equals(claim.Scope.Hash, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length > 1) continue;
                    var native = matches.SingleOrDefault();
                    var absent = native == null || native.AddedOn > 0 && native.AddedOn != claim.Scope.Added;
                    if (!absent)
                    {
                        if (claim.Ticket.Kind == "removal") continue;
                        if (native == null || native.AddedOn != claim.Scope.Added || native.EndpointBinding != claim.Scope.Endpoint || native.State.Equals("moving", StringComparison.OrdinalIgnoreCase)) continue;
                        var files = await client.GetTorrentFilesAsync(native.Hash, token);
                        if (!TorrentInventoryService.HasUsableFiles(native, files) || !claim.Files.Select(file => (file.Index, file.Size)).ToHashSet()
                            .SetEquals(files.Select(file => (file.Index, file.Size)))) continue;
                        if (claim.Ticket.Kind == "placement" && !claim.Files.Select(file => (file.Index, file.Name, file.Size)).ToHashSet()
                            .SetEquals(files.Select(file => (file.Index, file.Name, file.Size)))) continue;
                        if (claim.Ticket.Kind == "placement")
                        {
                            if (NativeKey(native.SavePath) != NativeKey(claim.Scope.Destination ?? "")
                                || (claim.Ticket.TargetCategory == null ? native.AutoManaged != true : native.Category != claim.Ticket.TargetCategory)) continue;
                        }
                        else
                        {
                            var currentPriorities = files.ToDictionary(file => file.Index, file => file.Priority);
                            if (!claim.Scope.Priorities.All(pair => currentPriorities.TryGetValue(pair.Key, out var priority) && priority == pair.Value)
                                || !await VerifyPriorityDispositionAsync(config, registry, target.Id, client, native, claim, files, token)) continue;
                        }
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
                    if (await StoreResolvedProjectionAsync(db, row.Key, row.Data, resolved, token) == 1)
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
