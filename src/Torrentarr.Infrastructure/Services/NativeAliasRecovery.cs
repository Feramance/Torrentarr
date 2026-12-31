using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// A rename is allowed only for an exclusive, paused, exact current payload.
// The original name is never overwritten or deleted by a fallback copy operation.
internal static class NativeAliasRecovery
{
    internal const string Kind = "AliasPayload";
    internal const string IssueCode = "maintenance.preview.native-alias-repair";
    internal const string VerifiedResolution = "The exclusive native alias is present at the verified destination and its ordered native check completed.";
    private const string Marker = "|native-alias-repair:";
    private const string CursorKey = "monitor:native-alias-repair-cursor:v1";
    private static readonly string UnreadableAction = Guid.Empty.ToString("N");
    internal sealed record Claim(long AddedOn, string Endpoint, int Index, string NativeName, string Source, string Destination,
        string ObjectIdentity, string Version, long Size, long ModifiedTicks, string ActionId, long ObservedAt, string Stage,
        long? CheckedAt = null);

    private static string Prefix(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash,
        "endpoint:" + torrent.EndpointBinding + ":" + torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture) + Marker);
    private static string Key(TorrentInfo torrent, int index) => Prefix(torrent) + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static Claim Parse(string key, string json, TorrentInfo torrent)
    {
        var claim = JsonConvert.DeserializeObject<Claim>(json) ?? throw new InvalidDataException("Unreadable native alias repair evidence.");
        if (claim.AddedOn != torrent.AddedOn || claim.Endpoint != torrent.EndpointBinding || claim.Index < 0
            || key != Key(torrent, claim.Index) || claim.Size <= 0 || claim.ModifiedTicks <= 0
            || claim.Stage is not ("prepared" or "moved" or "verified" or "retired") || claim.ObservedAt <= 0
            || claim.Stage == "verified" && (claim.CheckedAt == null || claim.CheckedAt < claim.ObservedAt || claim.CheckedAt > DateTime.UtcNow.Ticks)
            || claim.Stage != "verified" && claim.CheckedAt != null
            || !Guid.TryParseExact(claim.ActionId, "N", out _) || string.IsNullOrEmpty(claim.NativeName)
            || string.IsNullOrEmpty(claim.Version) || string.IsNullOrEmpty(claim.ObjectIdentity)
            || !Path.IsPathFullyQualified(claim.Source) || !Path.IsPathFullyQualified(claim.Destination)
            || SafeDeletionService.OrphanOwnershipComparer.Equals(claim.Source, claim.Destination))
            throw new InvalidDataException("Invalid native alias repair scope.");
        return claim;
    }

    private static (string Key, string Data, Claim State)[] Claims(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return [];
        var prefix = Prefix(torrent);
        return db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix))
            .Select(row => new { row.Key, row.Data }).AsEnumerable().Select(row => (row.Key, row.Data, Parse(row.Key, row.Data, torrent))).ToArray();
    }

    internal static bool HasUnverified(TorrentarrDbContext db, TorrentInfo torrent)
    {
        try { return Claims(db, torrent).Any(row => row.State.Stage is not ("verified" or "retired")); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
    }

    internal static bool BlocksCommand(TorrentarrDbContext db, TorrentInfo torrent, string kind)
        => (kind is TorrentStateCommands.Resume or TorrentStateCommands.RoutineResume or TorrentStateCommands.Park
            or TorrentStateCommands.AutomaticManagement or TorrentStateCommands.Remove or TorrentStateCommands.Delete
            or TorrentStateCommands.ProtectedRecycle) && HasUnverified(db, torrent);

    internal static bool CanRecheck(TorrentarrDbContext db, TorrentInfo torrent)
    {
        try
        {
            var claims = Claims(db, torrent);
            var moved = claims.Where(row => row.State.Stage == "moved").ToArray();
            return moved.Length > 0 && claims.All(row => row.State.Stage != "prepared")
                && moved.All(row => Absent(row.State.Source) && SoleObject(row.State.Destination, row.State, originalVersion: false));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool CanStageAdditionalAlias(TorrentarrDbContext db, TorrentInfo torrent, int index)
    {
        try
        {
            return !MaintenanceRecovery.HasPendingRecheck(db, torrent) && Claims(db, torrent).All(row =>
                row.State.Stage is "verified" or "retired" || row.State.Stage == "moved" && row.State.Index != index);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    private static async Task<bool> ReadyForNativeRecheckAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry registry, ITorrentClient native, TorrentInfo torrent, CancellationToken ct)
    {
        if (!Eligible(config, torrent) || !CanRecheck(db, torrent)
            || config.GetTorrentClient(torrent.ClientInstanceId) is not { } settings) return false;
        var moved = Claims(db, torrent).Where(row => row.State.Stage == "moved").ToDictionary(row => row.State.Index, row => row.State);
        var files = await native.GetTorrentFilesAsync(torrent.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out var storageRoot)) return false;
        var layout = files.Any(NativeFileStoragePaths.RequiresLayout) ? await native.GetNativeFileStorageLayoutAsync(ct) : null;
        var mapper = new PathMappingService();
        var matched = new HashSet<int>();
        foreach (var file in files.Where(file => file.Priority > 0))
        {
            if (NativeFileStoragePaths.Resolve(storageRoot, file, layout) is not { Expected: { } expected } aliases) return false;
            var mapped = mapper.Resolve(expected, settings.Maintenance.PathMappings);
            if (mapped.LocalPath == null || mapped.LocalRoot == null || mapper.ValidateLocalPath(mapped.LocalPath, mapped.LocalRoot) != null) return false;
            var possible = aliases.Possible.Select(path => mapper.MapToLocal(path, settings.Maintenance.PathMappings)).ToArray();
            if (possible.Any(path => path == null)) return false;
            var existing = NativeFileStoragePaths.InspectExisting(possible.OfType<string>(), mapped.LocalPath, SafeDeletionService.OrphanOwnershipComparer);
            if (existing.Length > 1 || existing.Length == 1 && !SafeDeletionService.OrphanOwnershipComparer.Equals(existing[0], mapped.LocalPath)
                || existing.Length == 0 && (file.Progress == 1 || file.IsSeed || torrent.State.Equals("missingFiles", StringComparison.OrdinalIgnoreCase))) return false;
            if (!moved.TryGetValue(file.Index, out var claim)) continue;
            if (file.Name != claim.NativeName || existing.Length != 1 || !SafeDeletionService.OrphanOwnershipComparer.Equals(mapped.LocalPath, claim.Destination)
                || !possible.OfType<string>().Contains(claim.Source, SafeDeletionService.OrphanOwnershipComparer)
                || !Absent(claim.Source) || !SoleObject(claim.Destination, claim, originalVersion: false)) return false;
            matched.Add(file.Index);
        }
        var again = await native.GetTorrentFilesAsync(torrent.Hash, ct);
        if (matched.Count != moved.Count || !TorrentInventoryService.HasUsableFiles(torrent, again) || files.Count != again.Count
            || files.Any(old => again.Count(current => current.Index == old.Index && current.Name == old.Name && current.Size == old.Size
                && current.Priority == old.Priority && (current.Progress == 1) == (old.Progress == 1)) != 1)
            || files.Any(NativeFileStoragePaths.RequiresLayout) && !Equals(layout, await native.GetNativeFileStorageLayoutAsync(ct))) return false;
        var latest = await native.GetTorrentAsync(torrent.Hash, ct);
        if (latest == null || !TorrentInventoryService.SameOwner(torrent, latest) || latest.State != torrent.State
            || latest.ObservedAmountLeft != torrent.ObservedAmountLeft || !ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), native)) return false;
        latest.ClientInstanceId = torrent.ClientInstanceId;
        return config.IsOperationCurrent() && CanRecheck(db, latest);
    }

    internal static bool Eligible(TorrentarrConfig config, TorrentInfo torrent)
    {
        var operation = MaintenanceOperation.RepairPaused;
        if (!config.IsOperationCurrent() || !TorrentLibraryIdentity.IsBound(torrent)
            || config.GetTorrentClient(torrent.ClientInstanceId) is not { Disabled: false } settings
            || !MaintenanceCoordinator.IsAutomatic(config, settings, operation) || MaintenancePolicies.Get(settings.Maintenance, operation)?.MaxActionsPerRun is <= 0
            || !settings.Maintenance.Repair.RecheckIncomplete || settings.Maintenance.Repair.MaxPerRun <= 0 || !settings.AutoResume
            || !MaintenanceCoordinator.IsCategoryAndTagInScope(torrent, settings, config, operation)
            || !MaintenanceCoordinator.IsOperationScope(torrent, settings.Maintenance, operation)
            || !(torrent.IsStopped || torrent.State.Contains("paused", StringComparison.OrdinalIgnoreCase))) return false;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return torrent.Progress is >= 0 and < 1 && torrent.AddedOn <= now
            && now - torrent.AddedOn >= Math.Max(config.Settings.IgnoreTorrentsYoungerThan, settings.Maintenance.MinimumTorrentAgeMinutes * 60L);
    }

    private static string? ObjectIdentity(string path)
    {
        var raw = RecycleFileIdentity.ReadIndependentFile(path);
        return raw == null ? null : raw[(raw.LastIndexOf('/') + 1)..];
    }

    private static bool SoleObject(string path, Claim claim, bool originalVersion)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == claim.Size && info.LastWriteTimeUtc.Ticks == claim.ModifiedTicks
                && ObjectIdentity(path) == claim.ObjectIdentity
                && (!originalVersion || RecycleFileIdentity.ReadVersionedIndependentFile(path) == claim.Version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return false; }
    }

    private static bool Absent(string path) => !NativeFileStoragePaths.TryReadAttributes(path, out _);

    internal static async Task<bool> TryRepairAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ISeedingService seeding, IPathMappingService paths, TorrentInventoryItem item, TorrentFileInventoryItem file,
        ILogger logger, CancellationToken ct)
    {
        // Linux is the platform with a verified directory-handle, no-replace
        // rename implementation. Other platforms retain the visible hold.
        if (!OperatingSystem.IsLinux() || !db.Database.IsSqlite() || !Eligible(config, item.Torrent)
            || SharedStorageGuard.IsShared(db, item.Torrent) || FreeSpacePauseGuard.IsOwnedOrMarked(db, item.Torrent)
            || file.File.Priority <= 0 || file.ExpectedLocalPath == null || file.PossibleLocalPaths == null
            || registry.GetClient(item.Torrent.ClientInstanceId) is not { } client
            || config.GetTorrentClient(item.Torrent.ClientInstanceId) is not { } settings) return false;
        var torrent = item.Torrent;
        var key = Key(torrent, file.File.Index);
        try
        {
            var raw = MaintenancePersistence.ReadRaw(db, key);
            Claim? claim = raw == null ? null : Parse(key, raw, torrent);
            var priorVerified = claim is { Stage: "verified" or "retired" };
            if (priorVerified) claim = null;
            if (claim == null)
            {
                if (!file.NativePathAmbiguous || !CanStageAdditionalAlias(db, torrent, file.File.Index)) return false;
                var existing = NativeFileStoragePaths.InspectExisting(file.PossibleLocalPaths, file.ExpectedLocalPath, SafeDeletionService.OrphanOwnershipComparer);
                if (existing is not [var source] || SafeDeletionService.OrphanOwnershipComparer.Equals(source, file.ExpectedLocalPath)
                    || !Absent(file.ExpectedLocalPath)) return false;
                var sourceInfo = new FileInfo(source);
                if (!sourceInfo.Exists || sourceInfo.Length <= 0 || sourceInfo.Length > file.File.Size
                    || RecycleFileIdentity.ReadVersionedIndependentFile(source) is not { } version || ObjectIdentity(source) is not { } objectId)
                    return false;
                claim = new(torrent.AddedOn, torrent.EndpointBinding!, file.File.Index, file.File.Name, Path.GetFullPath(source),
                    Path.GetFullPath(file.ExpectedLocalPath), objectId, version, sourceInfo.Length, sourceInfo.LastWriteTimeUtc.Ticks,
                    Guid.NewGuid().ToString("N"), DateTime.UtcNow.Ticks, "prepared");
            }
            if (claim.NativeName != file.File.Name || !SafeDeletionService.OrphanOwnershipComparer.Equals(claim.Destination, file.ExpectedLocalPath)
                || !file.PossibleLocalPaths.Contains(claim.Source, SafeDeletionService.OrphanOwnershipComparer)
                || !file.PossibleLocalPaths.Contains(claim.Destination, SafeDeletionService.OrphanOwnershipComparer)) return false;

            // Reconcile a lost local result before any new operation, never infer
            // that a competing name is the renamed payload from its size alone.
            if (claim.Stage == "prepared" && Absent(claim.Source) && SoleObject(claim.Destination, claim, originalVersion: false))
            {
                if (raw == null) return false;
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (!config.IsOperationCurrent() || MaintenancePersistence.ReadRaw(db, key) != raw
                    || !Absent(claim.Source) || !SoleObject(claim.Destination, claim, originalVersion: false)
                    || !RootHardlinkInspector.SyncAliasParents(claim.Source, claim.Destination)
                    || !Absent(claim.Source) || !SoleObject(claim.Destination, claim, originalVersion: false)) return false;
                var moved = JsonConvert.SerializeObject(claim with { Stage = "moved" });
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={moved} WHERE Key={key} AND Data={raw}", ct) != 1) return false;
                await tx.CommitAsync(ct);
                raw = moved; claim = claim with { Stage = "moved" };
            }
            async Task<bool> CurrentPolicy(TorrentInfo current, CancellationToken token)
                => Eligible(config, current) && !SharedStorageGuard.IsShared(db, current) && !FreeSpacePauseGuard.IsOwnedOrMarked(db, current)
                    && await seeding.HnrAllowsDeleteAsync(current, "repair exclusive native file alias", token);
            if (claim.Stage == "prepared")
            {
                if (!SoleObject(claim.Source, claim, originalVersion: true) || !Absent(claim.Destination)
                    || !Directory.Exists(Path.GetDirectoryName(claim.Destination))
                    || TorrentStateCommands.PendingCommand(db, torrent) != null || MaintenanceRecovery.HasPendingRecheck(db, torrent)
                    || SharedFileFilterPriorities.Read(db, torrent).Entries.Any(entry => entry.Index == file.File.Index)) return false;
                // Both paths must belong to the same explicit verified mapping.
                var expectedNative = file.PossibleClientPaths?.FirstOrDefault(path =>
                    paths.MapToLocal(path, settings.Maintenance.PathMappings) is { } mapped
                    && SafeDeletionService.OrphanOwnershipComparer.Equals(Path.GetFullPath(mapped), claim.Destination));
                var sourceNative = file.PossibleClientPaths?.FirstOrDefault(path =>
                    paths.MapToLocal(path, settings.Maintenance.PathMappings) is { } mapped
                    && SafeDeletionService.OrphanOwnershipComparer.Equals(Path.GetFullPath(mapped), claim.Source));
                if (expectedNative == null || sourceNative == null) return false;
                var sourceMapping = paths.Resolve(sourceNative, settings.Maintenance.PathMappings);
                var destinationMapping = paths.Resolve(expectedNative, settings.Maintenance.PathMappings);
                if (sourceMapping.LocalRoot == null || destinationMapping.LocalRoot == null
                    || !SafeDeletionService.OrphanOwnershipComparer.Equals(sourceMapping.LocalRoot, destinationMapping.LocalRoot)
                    || paths.ValidateLocalPath(claim.Source, sourceMapping.LocalRoot, true) != null
                    || paths.ValidateLocalPath(claim.Destination, destinationMapping.LocalRoot) != null) return false;
                if (raw == null || priorVerified)
                {
                    var prepared = JsonConvert.SerializeObject(claim);
                    var staged = raw == null
                        ? await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {prepared})", ct)
                        : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={prepared} WHERE Key={key} AND Data={raw}", ct);
                    if (staged != 1) return false;
                    raw = prepared;
                }
                if (!await SharedStorageGuard.VerifyIndependentStorageAsync(db, config, registry, torrent, ct)) return false;
                var fresh = await SeedingService.ReadMutationTargetAsync(config, registry, client, torrent, ct, exactRemovalCandidate: true);
                if (fresh == null || !Eligible(config, fresh)) return false;
                var vector = await client.GetTorrentFilesAsync(torrent.Hash, ct);
                if (!TorrentInventoryService.HasUsableFiles(fresh, vector) || vector.Count != item.Files.Count
                    || item.Files.Any(old => vector.Count(current => current.Index == old.File.Index && current.Name == old.File.Name
                        && current.Size == old.File.Size && current.Priority == old.File.Priority
                        && (current.Progress == 1) == (old.File.Progress == 1)) != 1)) return false;
                if (NativeFileStoragePaths.RequiresLayout(file.File) && !Equals(await client.GetNativeFileStorageLayoutAsync(ct), item.NativeFileStorageLayout)) return false;
                fresh = await SeedingService.ReadHnrAuthorizedTargetAsync(config, registry, client, fresh, CurrentPolicy, ct);
                if (fresh == null || !Eligible(config, fresh)) return false;
                // A short SQLite writer transaction fences competing local actions
                // through the one atomic local no-replace rename. Crash after the
                // syscall leaves a prepared claim, recoverable by object identity.
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (!config.IsOperationCurrent() || MaintenancePersistence.ReadRaw(db, key) != raw
                    || TorrentStateCommands.PendingCommand(db, torrent) != null || MaintenanceRecovery.HasPendingRecheck(db, torrent)
                    || SharedFileFilterPriorities.Read(db, torrent).Entries.Any(entry => entry.Index == file.File.Index)
                    || SharedStorageGuard.IsShared(db, torrent) || FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent)
                    || !SoleObject(claim.Source, claim, originalVersion: true) || !Absent(claim.Destination)
                    || !ReferenceEquals(registry.GetClient(torrent.ClientInstanceId), client)) return false;
                if (!RootHardlinkInspector.RenameExclusiveAlias(claim.Source, claim.Destination, claim.Version)) return false;
                if (!Absent(claim.Source) || !SoleObject(claim.Destination, claim, originalVersion: false)) return false;
                var moved = JsonConvert.SerializeObject(claim with { Stage = "moved" });
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={moved} WHERE Key={key} AND Data={raw}", ct) != 1)
                    return false;
                await tx.CommitAsync(ct);
                claim = claim with { Stage = "moved" };
            }
            if (claim.Stage != "moved" || !Absent(claim.Source) || !SoleObject(claim.Destination, claim, originalVersion: false)) return false;
            // Keep the repair held until an actual native full check is observed.
            var incident = MaintenanceRecovery.Read(db, torrent, Kind);
            if (incident.Stage is "requested" or "checking" or "unconfirmed") return true;
            async Task<bool> RecheckPolicy(TorrentInfo current, CancellationToken token)
                => await ReadyForNativeRecheckAsync(db, config, registry, client, current, token)
                    && await CurrentPolicy(current, token);
            // A second wrong alias is a separate file claim. Move each proven
            // exclusive alias before a single ordered native check, never recheck
            // the first file against an unresolved sibling.
            if (!await RecheckPolicy(torrent, ct)) return false;
            await MaintenanceRecovery.RequestWithResultAsync(db, config, registry, client, torrent, Kind,
                settings.Maintenance.ErrorRecovery, ct, RecheckPolicy, automaticRepair: true, logger: logger);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Data.Common.DbException or JsonException or NotSupportedException)
        {
            logger.LogDebug("Native alias repair deferred ({ErrorType}); source and durable evidence retained", ex.GetType().Name);
            return false;
        }
    }

    private static string Subject(TorrentInfo torrent, Claim claim) => Subject(torrent, claim.Index, claim.ActionId);
    private static string Subject(TorrentInfo torrent, int index, string action) => "alias-repair:" + torrent.Hash.ToUpperInvariant()
        + ":" + torrent.EndpointBinding + ":" + torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ":" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + action;
    private static (TorrentInfo Torrent, int Index, string Action)? SubjectScope(string client, string subject)
    {
        var parts = subject.Split(':');
        if (parts.Length != 6 || parts[0] != "alias-repair" || !QueueReceiptEndpointScope.Known(parts[2])
            || !long.TryParse(parts[3], out var added) || added <= 0 || !int.TryParse(parts[4], out var index) || index < 0
            || !Guid.TryParseExact(parts[5], "N", out _)) return null;
        return (new TorrentInfo { ClientInstanceId = client, Hash = parts[1], EndpointBinding = parts[2], AddedOn = added }, index, parts[5]);
    }

    private static async Task<(TorrentInfo Torrent, string Key, string Data, Claim? State)[]> PendingClaimsAsync(TorrentarrDbContext db,
        TorrentarrConfig config, ITorrentClientRegistry? registry, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return [];
        var clients = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
            .Select(pair => pair.Key).ToDictionary(id => id.ToUpperInvariant(), StringComparer.Ordinal);
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains(Marker)).Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        var result = new List<(TorrentInfo, string, string, Claim?)>();
        foreach (var row in rows)
        {
            var parts = row.Key.Split('|');
            if (parts.Length != 4 || !clients.TryGetValue(parts[0], out var id) || !parts[2].StartsWith("endpoint:", StringComparison.Ordinal)) continue;
            var endpointParts = parts[2]["endpoint:".Length..].Split(':');
            if (endpointParts.Length != 2 || !QueueReceiptEndpointScope.Known(endpointParts[0])
                || !long.TryParse(endpointParts[1], out var added) || added <= 0) continue;
            var torrent = new TorrentInfo { ClientInstanceId = id, Hash = parts[1], EndpointBinding = endpointParts[0], AddedOn = added };
            if (registry?.GetClient(id) is RegisteredTorrentClient { EndpointBinding: { } binding } && binding != torrent.EndpointBinding) continue;
            Claim? state;
            try { state = Parse(row.Key, row.Data, torrent); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { state = null; }
            if (state?.Stage is "verified" or "retired") continue;
            result.Add((torrent, row.Key, row.Data, state));
        }
        return result.ToArray();
    }

    internal static async Task<HashSet<string>> PendingClientsAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry? registry, CancellationToken ct)
        => (await PendingClaimsAsync(db, config, registry, ct)).Select(row => row.Torrent.ClientInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static bool CanPublish(TorrentarrDbContext db, OperationalIssueReport report, DateTime observed)
    {
        if (SubjectScope(report.ClientInstance, report.SubjectId) is not { } target) return false;
        var key = Key(target.Torrent, target.Index);
        try
        {
            return MaintenancePersistence.ReadRaw(db, key) is { } raw && Parse(key, raw, target.Torrent) is { } claim
                && claim.Stage is "prepared" or "moved" && claim.ActionId == target.Action && claim.ObservedAt == observed.Ticks;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return target.Action == UnreadableAction; }
    }

    internal static async Task<bool> TryResolveIssueAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry? registry, OperationalIssue issue, CancellationToken ct)
    {
        if (issue.Code != IssueCode || SubjectScope(issue.ClientInstance, issue.SubjectId) is not { } target) return false;
        var key = Key(target.Torrent, target.Index);
        return await SqliteWriteRetry.RunAsync(db, "native alias issue outcome", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var raw = MaintenancePersistence.ReadRaw(db, key);
            var historicalEndpoint = registry?.GetClient(target.Torrent.ClientInstanceId) is RegisteredTorrentClient { EndpointBinding: { } binding }
                && binding != target.Torrent.EndpointBinding;
            Claim? state = null;
            try { if (raw != null) state = Parse(key, raw, target.Torrent); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { if (!historicalEndpoint) return false; }
            if (!historicalEndpoint && (state == null || state.ActionId == target.Action && state.Stage is not ("verified" or "retired"))) return false;
            var verified = !historicalEndpoint && state?.ActionId == target.Action && state.Stage == "verified";
            var resolution = verified ? VerifiedResolution : "The original alias repair scope is retired or replaced; no recovery of its data is inferred.";
            var now = DateTime.UtcNow;
            var changed = await db.OperationalIssues.Where(row => row.Id == issue.Id && row.ResolvedAt == null
                && row.LastObserved == issue.LastObserved && row.Occurrences == issue.Occurrences && row.EvidenceJson == issue.EvidenceJson)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ResolvedAt, now).SetProperty(row => row.Resolution, resolution), token);
            if (changed != 1) return false;
            if (verified)
            {
                var started = new DateTime(state!.ObservedAt, DateTimeKind.Utc);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT OR IGNORE INTO torrentarr_operational_repair_attempts (IssueId, StartedAt, FinishedAt, Outcome, Detail)
                    VALUES ({issue.Id}, {started}, {now}, 'verified', {resolution})
                    """, token);
            }
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    internal static async Task<bool> TryRepairPendingAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ISeedingService seeding, IPathMappingService paths, IOperationalIssueReporter reporter, TorrentInventory inventory, ILogger logger, CancellationToken ct,
        bool allowAttempt = true)
    {
        var pending = await PendingClaimsAsync(db, config, registry, ct);
        string cursor;
        try { cursor = MaintenancePersistence.Read<ScanCursor>(db, CursorKey).Position; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { cursor = ""; }
        var attempted = false;
        foreach (var row in pending.OrderBy(row => string.CompareOrdinal(row.Key, cursor) <= 0 ? 1 : 0).ThenBy(row => row.Key, StringComparer.Ordinal))
        {
            if (row.State is not { } claim)
            {
                var last = row.Key.LastIndexOf(Marker, StringComparison.Ordinal);
                if (last < 0 || !int.TryParse(row.Key[(last + Marker.Length)..], out var index) || index < 0) continue;
                await PublishIssueAsync(row.Torrent, index, UnreadableAction, DateTime.UtcNow, unreadable: true);
                continue;
            }
            var items = inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(row.Torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
                && item.Torrent.Hash.Equals(row.Torrent.Hash, StringComparison.OrdinalIgnoreCase) && item.Torrent.EndpointBinding == claim.Endpoint
                && item.Torrent.AddedOn == claim.AddedOn).ToArray();
            var verifiedNativeEndpoint = inventory.OwnershipRequested
                && inventory.InspectedEndpointBindings.GetValueOrDefault(row.Torrent.ClientInstanceId) == claim.Endpoint;
            var exactFileScope = items is [var inspected] && inspected.FilesComplete
                && inspected.Files.Any(file => file.File.Index == claim.Index && file.File.Name == claim.NativeName
                    && file.ExpectedLocalPath != null && SafeDeletionService.OrphanOwnershipComparer.Equals(file.ExpectedLocalPath, claim.Destination)
                    && file.PossibleLocalPaths?.Contains(claim.Source, SafeDeletionService.OrphanOwnershipComparer) == true);
            var absentIncarnation = items.Length == 0 && verifiedNativeEndpoint;
            var obsoletePreparedScope = items is [var current] && claim.Stage == "prepared"
                && (!Eligible(config, current.Torrent) || verifiedNativeEndpoint && current.FilesComplete && !exactFileScope);
            if (absentIncarnation || obsoletePreparedScope)
            {
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                // The exact row and local evidence must be checked under the same
                // SQLite writer transaction used for the rename. An older probe
                // cannot retire a rename whose syscall succeeded before rollback.
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (config.IsOperationCurrent() && MaintenancePersistence.ReadRaw(db, row.Key) == row.Data
                    && (absentIncarnation || SoleObject(claim.Source, claim, originalVersion: true) && Absent(claim.Destination))
                    && await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(claim with { Stage = "retired" })} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
                    await tx.CommitAsync(ct);
                    continue;
                }
            }
            if (allowAttempt && !attempted && items is [var item] && Eligible(config, item.Torrent)
                && item.Files.Where(file => file.File.Index == claim.Index && file.File.Name == claim.NativeName).ToArray() is [var file])
            {
                attempted = true;
                MaintenancePersistence.Write(db, CursorKey, new ScanCursor { Position = row.Key });
                await TryRepairAsync(db, config, registry, seeding, paths, item, file, logger, ct);
            }
            if (DateTime.UtcNow.Ticks - claim.ObservedAt >= TimeSpan.FromMinutes(2).Ticks)
                await PublishIssueAsync(row.Torrent, claim.Index, claim.ActionId, new DateTime(claim.ObservedAt, DateTimeKind.Utc), unreadable: false);
        }
        return attempted;

        async Task PublishIssueAsync(TorrentInfo torrent, int index, string action, DateTime observed, bool unreadable)
        {
            var subject = Subject(torrent, index, action);
            if (await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.Code == IssueCode && issue.ClientInstance == torrent.ClientInstanceId
                && issue.SubjectId == subject && issue.ResolvedAt == null, ct)) return;
            var report = new OperationalIssueReport(IssueCode, "automation",
                unreadable ? "Native file alias recovery evidence is unreadable" : "Native file alias recovery is held",
                unreadable ? "The saved file rename evidence could not be verified. New write and removal actions are withheld."
                    : "The exclusive file rename or its native recheck has not been verified. New write and removal actions are withheld.",
                "Verify the current mapped file, storage ownership, and native recheck before resuming the torrent.",
                ClientInstance: torrent.ClientInstanceId, SubjectType: "preview", SubjectId: subject, Severity: "warning", Target: "maintenance",
                Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]));
            if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(report, observed, ct);
            else await reporter.ReportAsync(report, ct);
        }
    }

    private const string NewCursorKey = CursorKey + ":new";
    private const string TurnKey = CursorKey + ":turn";

    internal static async Task RunRepairsAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ISeedingService seeding, IPathMappingService paths, IOperationalIssueReporter reporter, IEnumerable<OperationalIssue> issues,
        TorrentInventory inventory, ILogger logger, CancellationToken ct)
    {
        // One repair attempt per scan (including a prepared rename). Alternate
        // pending and newly discovered claims without ignoring current budgets.
        var preferNew = false;
        try { preferNew = MaintenancePersistence.Read<ScanCursor>(db, TurnKey).Position == "new"; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        var newAttempt = preferNew && await TryRepairIssuesAsync(db, config, registry, seeding, paths, issues, inventory, logger, ct);
        var pendingAttempt = await TryRepairPendingAsync(db, config, registry, seeding, paths, reporter, inventory, logger, ct, allowAttempt: !newAttempt);
        if (!newAttempt && !pendingAttempt && !preferNew)
            newAttempt = await TryRepairIssuesAsync(db, config, registry, seeding, paths, issues, inventory, logger, ct);
        if (newAttempt || pendingAttempt)
            MaintenancePersistence.Write(db, TurnKey, new ScanCursor { Position = pendingAttempt ? "new" : "pending" });
    }


    internal static async Task<bool> TryRepairIssuesAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry,
        ISeedingService seeding, IPathMappingService paths, IEnumerable<OperationalIssue> issues, TorrentInventory inventory, ILogger logger, CancellationToken ct)
    {
        var candidates = new Dictionary<string, (TorrentInventoryItem Item, TorrentFileInventoryItem File)>(StringComparer.Ordinal);
        foreach (var issue in issues)
        {
            if (issue.Code != "maintenance.preview.native-file-layout-unknown" || !issue.TryReadVerificationEvidence(out var evidence)
                || evidence?.Files is not { Length: > 0 } examples) continue;
            foreach (var example in examples)
            {
                var items = inventory.Torrents.Where(item => item.Torrent.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase)
                    && item.Torrent.Hash.Equals(example.TorrentHash, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (items is not [var item]) continue;
                var files = item.Files.Where(file => file.PossibleClientPaths != null && example.ClientPath != null
                    && file.PossibleClientPaths.Append(file.ClientPath).Any(path =>
                        NativeClientPath.TryNormalize(path, out var a) && NativeClientPath.TryNormalize(example.ClientPath, out var b) && a == b)).ToArray();
                if (files is not [var file] || !Eligible(config, item.Torrent) || SharedStorageGuard.IsShared(db, item.Torrent)
                    || !file.NativePathAmbiguous || !CanStageAdditionalAlias(db, item.Torrent, file.File.Index)) continue;
                candidates.TryAdd(Key(item.Torrent, file.File.Index), (item, file));
            }
        }
        string cursor;
        try { cursor = MaintenancePersistence.Read<ScanCursor>(db, NewCursorKey).Position; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { cursor = ""; }
        foreach (var (key, candidate) in candidates.OrderBy(row => string.CompareOrdinal(row.Key, cursor) <= 0 ? 1 : 0).ThenBy(row => row.Key, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            MaintenancePersistence.Write(db, NewCursorKey, new ScanCursor { Position = key });
            await TryRepairAsync(db, config, registry, seeding, paths, candidate.Item, candidate.File, logger, ct);
            return true;
        }
        return false;
    }

    internal static async Task ObserveChecksAsync(TorrentarrDbContext db, TorrentarrConfig config, ITorrentClientRegistry registry, string client,
        IReadOnlyList<TorrentInfo> torrents, DateTimeOffset observed, ILogger logger, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || config.GetTorrentClient(client) is not { } settings) return;
        var prefix = client.ToUpperInvariant() + "|";
        var keys = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix) && row.Key.EndsWith("|recovery:" + Kind))
            .Select(row => row.Key).ToArrayAsync(ct);
        var hashes = keys.Select(key => key.Split('|')[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (hashes.Count == 0 || registry.GetClient(client) is not { } native) return;
        var mapper = new PathMappingService();
        foreach (var torrent in torrents.Where(torrent => hashes.Contains(torrent.Hash)))
        {
            torrent.ClientInstanceId = client;
            try
            {
                var state = MaintenanceRecovery.Read(db, torrent, Kind);
                if (state.RequestedAt == null) continue;
                await MaintenanceRecovery.ObserveAsync(db, torrent, Kind, false, settings.Maintenance.ErrorRecovery, observed, ct, logger);
                state = MaintenanceRecovery.Read(db, torrent, Kind);
                if (!state.FullCheckObserved || state.DispatchConfirmed != true || state.Stage != "checked"
                    || !MaintenanceRecovery.HasOrderedCheckEvidence(state) || state.CompletedAt is not { } completed) continue;
                var pending = Claims(db, torrent).Where(row => row.State.Stage == "moved"
                    && state.RequestedAt.HasValue && state.RequestedAt.Value.UtcTicks >= row.State.ObservedAt).ToArray();
                if (pending.Length == 0) continue;
                var files = await native.GetTorrentFilesAsync(torrent.Hash, ct);
                if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out var storageRoot)) continue;
                var layout = await native.GetNativeFileStorageLayoutAsync(ct);
                var again = await native.GetTorrentFilesAsync(torrent.Hash, ct);
                if (!TorrentInventoryService.HasUsableFiles(torrent, again) || files.Count != again.Count
                    || files.Any(old => again.Count(current => current.Index == old.Index && current.Name == old.Name && current.Size == old.Size
                        && current.Priority == old.Priority && (current.Progress == 1) == (old.Progress == 1)) != 1)
                    || !Equals(layout, await native.GetNativeFileStorageLayoutAsync(ct))) continue;
                var latest = await native.GetTorrentAsync(torrent.Hash, ct);
                if (latest == null || !TorrentInventoryService.SameOwner(torrent, latest) || latest.State != torrent.State
                    || latest.ObservedAmountLeft != torrent.ObservedAmountLeft || !ReferenceEquals(registry.GetClient(client), native)) continue;
                foreach (var claim in pending)
                {
                    var matched = files.Where(file => file.Index == claim.State.Index && file.Name == claim.State.NativeName && file.Priority > 0).ToArray();
                    if (matched is not [var file] || NativeFileStoragePaths.Resolve(storageRoot, file, layout) is not { Expected: { } expected } aliases) continue;
                    var expectedLocal = mapper.Resolve(expected, settings.Maintenance.PathMappings);
                    if (expectedLocal.LocalPath == null || expectedLocal.LocalRoot == null
                        || mapper.ValidateLocalPath(expectedLocal.LocalPath, expectedLocal.LocalRoot, true) != null
                        || !SafeDeletionService.OrphanOwnershipComparer.Equals(Path.GetFullPath(expectedLocal.LocalPath), claim.State.Destination)
                        || !Absent(claim.State.Source)) continue;
                    var names = aliases.Possible.Select(path => mapper.MapToLocal(path, settings.Maintenance.PathMappings)).ToArray();
                    if (names.Any(path => path == null) || NativeFileStoragePaths.InspectExisting(names.OfType<string>(), expectedLocal.LocalPath,
                            SafeDeletionService.OrphanOwnershipComparer) is not [var existing]
                        || !SafeDeletionService.OrphanOwnershipComparer.Equals(existing, expectedLocal.LocalPath)
                        || ObjectIdentity(existing) != claim.State.ObjectIdentity) continue;
                    using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                    if (!config.IsOperationCurrent()) continue;
                    var verified = JsonConvert.SerializeObject(claim.State with { Stage = "verified", CheckedAt = completed.UtcTicks });
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={verified} WHERE Key={claim.Key} AND Data={claim.Data}", ct);
                }
            }
            catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or JsonException or UnauthorizedAccessException)
            { logger.LogDebug("Native alias recheck observation deferred ({ErrorType})", ex.GetType().Name); }
        }
    }

    internal static bool HasUnverifiedIssue(TorrentarrDbContext db, OperationalIssue issue, TorrentInventory inventory)
    {
        if (!issue.TryReadVerificationEvidence(out var evidence) || evidence?.Files == null) return false;
        var hashes = evidence.Files.Select(file => file.TorrentHash).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return inventory.Torrents.Any(item => item.Torrent.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase)
            && hashes.Contains(item.Torrent.Hash) && HasUnverified(db, item.Torrent));
    }
}
