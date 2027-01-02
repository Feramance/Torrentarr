using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// A positive shared-path observation constrains writes, not normal read-only seeding.
internal static partial class SharedStorageGuard
{
    private const string Suffix = "|shared-storage";
    private static readonly TimeSpan MappedProofBudget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PhysicalProofBudget = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan VectorProofBudget = TimeSpan.FromMinutes(5);
    private const string MappedDiscoveryKey = "monitor:shared-storage-mapped-discovery:v1";
    private sealed record MappedDiscovery(string Scope, long ObservedAt);
    internal const string IssueCode = "maintenance.preview.shared-storage-conflict";
    internal const string UnreadableCode = "maintenance.preview.shared-storage-unreadable";
    internal const string PendingCode = "maintenance.preview.shared-storage-verification-pending";
    internal static bool IsSharedIssue(string code) => code is IssueCode or UnreadableCode or PendingCode;
    internal const string VerifiedIndependent = "Verified independent storage or only read-only reservations; conflicting writes are no longer held.";
    internal const string VerifiedReadable = "Current shared storage evidence was verified and is readable again.";
    private const string NativeLayoutConsolidated = "Consolidated into the verified shared-storage conflict; conflicting writes remain held.";
    internal static bool IsVerifiedResolution(string code, string? resolution) =>
        (code is IssueCode or PendingCode) && resolution == VerifiedIndependent || code == UnreadableCode && resolution == VerifiedReadable;
    private const string SubjectPrefix = "shared-storage:";
    private sealed record Held(long AddedOn, string EndpointBinding, long ObservedAt, bool Shared, bool WritableConflict, bool Pending = false, bool PhysicalPending = false, long? PendingSince = null, string[]? PhysicalEndpoints = null);
    internal sealed record Collision(TorrentInventoryItem Item, bool WritableConflict,
        HashSet<string> NativePaths, HashSet<string> LocalPaths);
    private sealed record Candidate(TorrentInventoryItem Item, string[] Native, string[] Local, bool AllMapped);

    private static string Key(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash,
        "endpoint:" + torrent.EndpointBinding + ":" + torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture) + Suffix);

    private static string Subject(TorrentInfo torrent) => SubjectPrefix + torrent.Hash.ToUpperInvariant() + ":"
        + torrent.EndpointBinding + ":" + torrent.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static readonly TimeSpan MaxObservationAge = TimeSpan.FromHours(1);
    private const string ObservationFloorKey = "shared-storage:observation-floor:v1";

    private static Held Parse(string key, string raw)
    {
        var json = Newtonsoft.Json.Linq.JObject.Parse(raw);
        if (json["Shared"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean
            || json["WritableConflict"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean
            || json["AddedOn"]?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
            || json["ObservedAt"]?.Type != Newtonsoft.Json.Linq.JTokenType.Integer
            || json["EndpointBinding"]?.Type != Newtonsoft.Json.Linq.JTokenType.String
            || json["Pending"] is { Type: not Newtonsoft.Json.Linq.JTokenType.Boolean }
            || json["PhysicalPending"] is { Type: not Newtonsoft.Json.Linq.JTokenType.Boolean }
            || json["PendingSince"] is { Type: not (Newtonsoft.Json.Linq.JTokenType.Integer or Newtonsoft.Json.Linq.JTokenType.Null) }
            || json["PhysicalEndpoints"] is { Type: not (Newtonsoft.Json.Linq.JTokenType.Array or Newtonsoft.Json.Linq.JTokenType.Null) })
            throw new InvalidDataException("Invalid shared storage evidence.");
        var held = json.ToObject<Held>() ?? throw new InvalidDataException("Invalid shared storage evidence.");
        if (held.AddedOn <= 0 || !QueueReceiptEndpointScope.Known(held.EndpointBinding) || held.ObservedAt <= 0
            || !key.EndsWith("|endpoint:" + held.EndpointBinding + ":" + held.AddedOn.ToString(System.Globalization.CultureInfo.InvariantCulture) + Suffix,
                StringComparison.Ordinal) || !held.Shared && held.WritableConflict || held.Shared && held.Pending
            || held.PhysicalPending && !held.Pending || held.PendingSince is { } since && (!held.Pending || since <= 0 || since > held.ObservedAt)
            || held.PhysicalEndpoints is { } endpoints && (!held.PhysicalPending || endpoints.Length == 0 || endpoints.Any(string.IsNullOrWhiteSpace)))
            throw new InvalidDataException("Invalid shared storage scope.");
        return held;
    }

    private static Held? Read(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (!db.Database.IsSqlite() || !TorrentLibraryIdentity.IsBound(torrent)) return null;
        // Two configured aliases of one physical endpoint share protection, but
        // different endpoints (even same hash/addition) do not. Keep exact
        // per-client observations and check all exact endpoint/incarnation rows.
        var key = Key(torrent);
        var endpointKey = key[(key.IndexOf('|') + 1)..];
        var rows = db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -15) = '|shared-storage' AND substr(Key, instr(Key, '|') + 1) = {endpointKey}
            """).AsNoTracking().Select(row => new { row.Key, row.Data }).ToArray();
        static int Rank(Held held) => held.WritableConflict ? 2 : held.Shared ? 1 : 0;
        Held? strongest = null;
        foreach (var row in rows)
        {
            var held = Parse(row.Key, row.Data);
            if (held.AddedOn != torrent.AddedOn || held.EndpointBinding != torrent.EndpointBinding)
                throw new InvalidDataException("Invalid shared storage scope.");
            if (!held.Shared && !held.Pending) continue;
            if (strongest == null || Rank(held) > Rank(strongest) || Rank(held) == Rank(strongest) && held.ObservedAt > strongest.ObservedAt)
                strongest = held;
        }
        return strongest;
    }

    internal static bool IsShared(TorrentarrDbContext db, TorrentInfo torrent) => Read(db, torrent) != null;
    internal static bool HasConfirmedWritableConflict(TorrentarrDbContext db, TorrentInfo torrent)
        => Read(db, torrent) is { Shared: true, WritableConflict: true };
    internal static bool BlocksResume(TorrentarrDbContext db, TorrentInfo torrent)
        => !TorrentStateCommands.StorageDownloadCompleted(torrent) && IsShared(db, torrent);
    internal static bool BlocksRecheck(TorrentarrDbContext db, TorrentInfo torrent) => IsShared(db, torrent);

    internal static bool BlocksCommand(TorrentarrDbContext db, TorrentInfo torrent, string kind) => kind switch
    {
        TorrentStateCommands.Resume or TorrentStateCommands.RoutineResume => BlocksResume(db, torrent),
        TorrentStateCommands.Park or TorrentStateCommands.AutomaticManagement => IsShared(db, torrent),
        _ => false
    };

    internal static async Task<Collision[]> ObserveAsync(TorrentarrDbContext db, TorrentInventory inventory, TorrentarrConfig config,
        IPathMappingService paths, IOperationalIssueReporter? issues, DateTime observed, CancellationToken ct, ITorrentClientRegistry? registry = null,
        IReadOnlyDictionary<string, IReadOnlyList<PathMappingConfig>>? scopeMappings = null, Collision[]? scopedCollisions = null)
    {
        var collisions = await ReconcileAsync(db, inventory, config, paths, observed, ct, registry, scopeMappings, scopedCollisions);
        if (issues == null) return collisions;
        foreach (var collision in collisions)
        {
            var torrent = collision.Item.Torrent;
            if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return collisions;
            if (Read(db, torrent) is not { WritableConflict: true } held || held.ObservedAt < observed.Ticks) continue;
            var subject = Subject(torrent);
            // Refresh the actionable issue watermark with every positively held observation.
            // A prior clear cannot close a newer durable writable reservation.
            var report = new OperationalIssueReport(IssueCode, "automation", "Shared storage has a conflicting writable torrent reservation",
                "A selected file or its possible native destination is also reserved by another native torrent incarnation. Torrentarr withholds new conflicting write actions.",
                "Verify independent current incomplete and final storage without moving another torrent's files. Do not rely on a save-location change alone. Managed downloads are paused only when current interruption policy permits it; read-only seeding is preserved.",
                ClientInstance: torrent.ClientInstanceId, SubjectType: "preview", SubjectId: subject,
                Severity: "warning", Target: "maintenance",
                Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash],
                    Files: collision.NativePaths.Select(path => new MaintenanceDiagnosticExample(torrent.Hash, torrent.Name, path, null))
                        .Concat(collision.LocalPaths.Select(path => new MaintenanceDiagnosticExample(torrent.Hash, torrent.Name, null, path))).Take(5).ToArray()));
            if (issues is OperationalIssueReporter reporter) await reporter.ReportSharedStorageAsync(report, observed, ct);
            else await issues.ReportAsync(report, ct);
        }
        return collisions;
    }

    private static Dictionary<string, TorrentInfo>? RepresentedNativeLayout(string client, IssueEvidence? evidence, IReadOnlyList<Collision> collisions)
    {
        if (evidence is not { Files.Length: > 0, AffectedFiles: { } count } || count != evidence.Files.Length
            || evidence.AffectedTorrents != evidence.Files.Select(file => file.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count()) return null;
        var represented = new Dictionary<string, TorrentInfo>(StringComparer.Ordinal);
        foreach (var file in evidence.Files)
        {
            var matches = collisions.Where(collision => collision.WritableConflict
                && collision.Item.Torrent.ClientInstanceId.Equals(client, StringComparison.OrdinalIgnoreCase)
                && collision.Item.Torrent.Hash.Equals(file.TorrentHash, StringComparison.OrdinalIgnoreCase)
                && (file.ClientPath != null && NativeKey(file.ClientPath) is { } native && collision.NativePaths.Contains(native)
                    || file.LocalPath != null && collision.LocalPaths.Contains(SafeDeletionService.OrphanReferenceKey(file.LocalPath))))
                .ToArray();
            if (matches is not [var match]) return null;
            represented[Subject(match.Item.Torrent)] = match.Item.Torrent;
        }
        return represented;
    }

    private static async Task<bool> ExactVisibleRepresentationAsync(TorrentarrDbContext db, string client,
        Dictionary<string, TorrentInfo> represented, DateTime observed, CancellationToken token)
    {
        ClientIdentityQuery.Prepare(db);
        var cutoff = DateTime.UtcNow - OperationalIssue.VisibilityGracePeriod;
        foreach (var (subject, torrent) in represented)
        {
            if (Read(db, torrent) is not { WritableConflict: true } held || held.ObservedAt != observed.Ticks
                || !await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == IssueCode
                    && ClientIdentityQuery.Matches(row.ClientInstance, client) && row.SubjectType == "preview" && row.SubjectId == subject
                    && row.ResolvedAt == null && row.DismissedAt == null && row.FirstObserved <= cutoff && row.LastObserved == observed, token)) return false;
        }
        return true;
    }

    internal static async Task<bool> IsNativeLayoutRepresentedAsync(TorrentarrDbContext db, TorrentarrConfig config,
        string client, IssueEvidence? evidence, IReadOnlyList<Collision> collisions, DateTime observed, CancellationToken ct)
    {
        if (!db.Database.IsSqlite() || RepresentedNativeLayout(client, evidence, collisions) is not { } represented) return false;
        return await SqliteWriteRetry.RunAsync(db, "shared storage presentation verification", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await ExactVisibleRepresentationAsync(db, client, represented, observed, token) || !config.IsOperationCurrent()) return false;
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    internal static async Task<bool> ConsolidateNativeLayoutAsync(TorrentarrDbContext db, TorrentarrConfig config,
        OperationalIssue old, IReadOnlyList<Collision> collisions, DateTime observed, CancellationToken ct)
    {
        if (old.Code != "maintenance.preview.native-file-layout-unknown" || old.SubjectType != "preview"
            || old.LastObserved >= observed || !old.TryReadVerificationEvidence(out var evidence)
            || RepresentedNativeLayout(old.ClientInstance, evidence, collisions) is not { } represented) return false;
        // Presentation consolidation is not successful repair. Keep original
        // evidence/history; every affected path must have an active visible replacement.
        return await SqliteWriteRetry.RunAsync(db, "shared storage issue consolidation", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            if (!await ExactVisibleRepresentationAsync(db, old.ClientInstance, represented, observed, token)) return false;
            var resolved = DateTime.UtcNow;
            var changed = await db.OperationalIssues.Where(row => row.Id == old.Id && row.Code == old.Code && row.ResolvedAt == null
                && row.LastObserved == old.LastObserved && row.Occurrences == old.Occurrences && row.EvidenceJson == old.EvidenceJson)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ResolvedAt, resolved)
                    .SetProperty(row => row.Resolution, NativeLayoutConsolidated), token);
            if (changed != 1 || !config.IsOperationCurrent()) return false;
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    // A previous presentation consolidation is not a permanent native-layout
    // clearance. If a fresh shared inspection still finds an exact unresolved
    // alias but no visible writable replacement, expose that current evidence again.
    internal static async Task<bool> RestoreConsolidatedNativeLayoutAsync(TorrentarrDbContext db, TorrentarrConfig config,
        TorrentInventory inventory, IReadOnlyList<Collision> collisions, IOperationalIssueReporter reporter, DateTime observed, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return false;
        var ambiguous = inventory.Torrents.Where(item => item.FilesComplete && inventory.InspectedClients.Contains(item.Torrent.ClientInstanceId))
            .SelectMany(item => item.Files.Where(file => file.NativePathAmbiguous).Select(file => (Item: item, File: file))).ToArray();
        if (ambiguous.Length == 0) return false;
        var clients = ambiguous.Select(entry => entry.Item.Torrent.ClientInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var previous = await db.OperationalIssues.AsNoTracking().Where(row => row.Code == "maintenance.preview.native-file-layout-unknown"
            && row.SubjectType == "preview" && row.ResolvedAt != null && row.DismissedAt == null && row.Resolution == NativeLayoutConsolidated)
            .ToArrayAsync(ct);
        var restored = false;
        foreach (var old in previous.Where(row => clients.Contains(row.ClientInstance)))
        {
            if (!config.IsOperationCurrent()) return restored;
            if (!old.TryReadVerificationEvidence(out var evidence) || evidence?.Files is not { Length: > 0 } previousFiles) continue;
            var current = new List<MaintenanceDiagnosticExample>();
            foreach (var example in previousFiles)
            {
                var matches = ambiguous.Where(entry => entry.Item.Torrent.ClientInstanceId.Equals(old.ClientInstance, StringComparison.OrdinalIgnoreCase)
                    && entry.Item.Torrent.Hash.Equals(example.TorrentHash, StringComparison.OrdinalIgnoreCase)
                    && (example.ClientPath != null && NativeKey(example.ClientPath) is { } native
                        && (entry.File.PossibleClientPaths ?? [entry.File.ClientPath]).Append(entry.File.ClientPath).Select(NativeKey).Contains(native)
                        || example.LocalPath != null && (entry.File.PossibleLocalPaths ?? new[] { entry.File.LocalPath, entry.File.ExpectedLocalPath }.OfType<string>().ToArray())
                            .Contains(example.LocalPath, SafeDeletionService.OrphanReferenceComparer))).ToArray();
                if (matches is not [var match]) continue;
                current.Add(new(match.Item.Torrent.Hash, match.Item.Torrent.Name, match.File.ClientPath, match.File.LocalPath));
            }
            var files = current.Distinct().ToArray();
            if (files.Length == 0) continue;
            var fresh = new IssueEvidence(Operations: evidence.Operations, AffectedFiles: files.Length,
                AffectedTorrents: files.Select(file => file.TorrentHash).Distinct(StringComparer.OrdinalIgnoreCase).Count(), Files: files);
            if (await IsNativeLayoutRepresentedAsync(db, config, old.ClientInstance, fresh, collisions, observed, ct)) continue;
            var report = new OperationalIssueReport(old.Code, old.Category, old.Title, old.Impact, old.Remediation,
                ArrInstance: old.ArrInstance, ClientInstance: old.ClientInstance, SubjectType: old.SubjectType, SubjectId: old.SubjectId,
                Severity: old.Severity, Target: old.Target, Evidence: fresh);
            if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(report, observed, ct);
            else await reporter.ReportAsync(report, ct);
            restored = true;
        }
        return restored;
    }

    private static TorrentInfo? SubjectTorrent(string client, string subject)
    {
        if (!subject.StartsWith(SubjectPrefix, StringComparison.Ordinal)) return null;
        var parts = subject[SubjectPrefix.Length..].Split(':');
        if (parts.Length != 3 || !long.TryParse(parts[2], out var added) || added <= 0) return null;
        var torrent = new TorrentInfo { ClientInstanceId = client, Hash = parts[0], EndpointBinding = parts[1], AddedOn = added };
        return TorrentLibraryIdentity.IsBound(torrent) ? torrent : null;
    }

    internal static bool CanPublish(TorrentarrDbContext db, OperationalIssueReport report, DateTime observed)
    {
        if (report.Code == ProspectiveCode) return CanPublishProspective(db, report, observed);
        if (report.Code == ProjectionCode) return CanPublishProjection(db, report, observed);
        if (report.Code == NativeAliasRecovery.IssueCode) return NativeAliasRecovery.CanPublish(db, report, observed);
        if (SubjectTorrent(report.ClientInstance, report.SubjectId) is not { } torrent) return false;
        var raw = MaintenancePersistence.ReadRaw(db, Key(torrent));
        if (raw == null) return false;
        try
        {
            var held = Parse(Key(torrent), raw);
            return held.ObservedAt == observed.Ticks && (report.Code == IssueCode && held.WritableConflict
                || report.Code == PendingCode && held.Pending);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return report.Code == UnreadableCode; }
    }

    private static TorrentInfo? KeyTorrent(string key, string client)
    {
        var parts = key.Split('|');
        if (parts.Length != 4 || parts[0] != client.ToUpperInvariant() || !parts[2].StartsWith("endpoint:", StringComparison.Ordinal)) return null;
        var torrent = SubjectTorrent(client, SubjectPrefix + parts[1] + ":" + parts[2]["endpoint:".Length..]);
        return torrent != null && Key(torrent) == key ? torrent : null;
    }

    private static bool HistoricalEndpoint(ITorrentClientRegistry? registry, TorrentInfo torrent)
        => registry?.GetClient(torrent.ClientInstanceId) is RegisteredTorrentClient { EndpointBinding: { } binding }
            && QueueReceiptEndpointScope.Known(binding) && binding != torrent.EndpointBinding;

    private static string? MappedDiscoveryScope(TorrentarrConfig config, ITorrentClientRegistry? registry)
    {
        if (registry == null) return null;
        var clients = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (!clients.Any(pair => pair.Value.Maintenance.PathMappings.Count > 0)) return null;
        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var reachableMapped = false;
        foreach (var (id, settings) in clients)
        {
            var client = registry.GetClient(id) as RegisteredTorrentClient;
            bindings[id] = client?.EndpointBinding ?? "unavailable";
            reachableMapped |= !settings.Disabled && settings.Maintenance.PathMappings.Count > 0 && client?.EndpointBinding != null;
        }
        if (!reachableMapped) return null;
        var data = JsonConvert.SerializeObject(clients.Select(pair => new
        {
            pair.Key,
            pair.Value.Disabled,
            Binding = bindings[pair.Key],
            pair.Value.Maintenance.PathMappings
        }));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(data)));
    }

    internal static async Task<HashSet<string>> PendingClientsAsync(TorrentarrDbContext db, TorrentarrConfig config, CancellationToken ct,
        ITorrentClientRegistry? registry = null, IOperationalIssueReporter? reporter = null, DateTime? observed = null)
    {
        if (!db.Database.IsSqlite()) return new(StringComparer.OrdinalIgnoreCase);
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith(Suffix))
            .Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
        var configured = config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
            .Select(pair => pair.Key).ToDictionary(id => id.ToUpperInvariant(), StringComparer.Ordinal);
        var clients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var actualScope = MappedDiscoveryScope(config, registry);
        if (actualScope != null)
        {
            MappedDiscovery? discovery = null;
            try { if (MaintenancePersistence.ReadRaw(db, MappedDiscoveryKey) is { } raw) discovery = JsonConvert.DeserializeObject<MappedDiscovery>(raw); }
            catch (JsonException) { }
            if (discovery == null || discovery.Scope != actualScope || discovery.ObservedAt > DateTime.UtcNow.Ticks
                || discovery.ObservedAt < DateTime.UtcNow.AddMinutes(-30).Ticks)
                clients.UnionWith(config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value)
                    && pair.Value.Maintenance.PathMappings.Count > 0).Select(pair => pair.Key));
        }
        foreach (var row in rows)
        {
            var separator = row.Key.IndexOf('|');
            if (separator <= 0 || !configured.TryGetValue(row.Key[..separator], out var client)
                || KeyTorrent(row.Key, client) is not { } torrent || HistoricalEndpoint(registry, torrent)) continue;
            try
            {
                var held = Parse(row.Key, row.Data);
                if (held.Shared || held.Pending && (!held.PhysicalPending || registry == null || !HasDeclaredMappedEndpoint(config, registry, client))) clients.Add(client);
                if (reporter == null || !held.Pending || DateTime.UtcNow.Ticks - (held.PendingSince ?? held.ObservedAt) < TimeSpan.FromMinutes(2).Ticks) continue;
                var subject = Subject(torrent);
                if (await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.Code == PendingCode && issue.ClientInstance == client
                    && issue.SubjectId == subject && issue.ResolvedAt == null && issue.LastObserved == new DateTime(held.ObservedAt, DateTimeKind.Utc), ct)) continue;
                var pendingReport = new OperationalIssueReport(PendingCode, "automation", "Torrent storage write verification remains pending",
                    held.PhysicalPending ? "The mapped storage reservation could not be verified; conflicting writes are withheld until current physical file references are known."
                        : "The native file reservation could not be verified; conflicting writes are withheld until current storage is known.",
                    "Check the current client, native file inventory and configured storage paths. Torrentarr retries verification and does not infer a conflict from unavailable evidence.",
                    ClientInstance: client, SubjectType: "preview", SubjectId: subject, Severity: "warning", Target: "maintenance",
                    Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]));
                if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(pendingReport, new DateTime(held.ObservedAt, DateTimeKind.Utc), ct);
                else await reporter.ReportAsync(pendingReport, ct);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                clients.Add(client);
                if (reporter == null) continue;
                var report = new OperationalIssueReport(UnreadableCode, "automation", "Shared storage protection evidence is unreadable",
                    "The saved reservation for this torrent cannot be verified; conflicting writes are withheld.",
                    "Inspect the current mapped storage and durable protection record before resuming the torrent.",
                    ClientInstance: client, SubjectType: "preview", SubjectId: Subject(torrent), Severity: "warning", Target: "maintenance",
                    Evidence: new(AffectedTorrents: 1, TorrentHashes: [torrent.Hash]));
                if (reporter is OperationalIssueReporter concrete) await concrete.ReportSharedStorageAsync(report, observed ?? DateTime.UtcNow, ct);
                else await reporter.ReportAsync(report, ct);
            }
        }
        return clients;
    }

    internal static async Task<bool> TryRetireHistoricalIssueAsync(TorrentarrDbContext db, TorrentarrConfig config,
        ITorrentClientRegistry? registry, OperationalIssue issue, CancellationToken ct)
    {
        if (!IsSharedIssue(issue.Code) || issue.SubjectType != "preview"
            || SubjectTorrent(issue.ClientInstance, issue.SubjectId) is not { } torrent || !HistoricalEndpoint(registry, torrent)) return false;
        using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
        if (!config.IsOperationCurrent() || !HistoricalEndpoint(registry, torrent)) return false;
        const string resolution = "The original native endpoint is no longer configured; its protection evidence remains retained.";
        return await db.OperationalIssues.Where(row => row.Id == issue.Id && row.Code == issue.Code
            && row.ResolvedAt == null && row.LastObserved == issue.LastObserved && row.Occurrences == issue.Occurrences
            && row.EvidenceJson == issue.EvidenceJson).ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ResolvedAt, DateTime.UtcNow).SetProperty(row => row.Resolution, resolution), ct) == 1;
    }

    internal static async Task<bool> TryResolveSharedIssueAsync(TorrentarrDbContext db, TorrentarrConfig config,
        OperationalIssue issue, DateTime observed, CancellationToken ct)
    {
        if (!IsSharedIssue(issue.Code) || issue.SubjectType != "preview" || issue.LastObserved >= observed
            || SubjectTorrent(issue.ClientInstance, issue.SubjectId) is not { } torrent) return false;
        return await SqliteWriteRetry.RunAsync(db, "verified shared storage issue recovery", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent()) return false;
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var key = Key(torrent);
            var raw = MaintenancePersistence.ReadRaw(db, key);
            Held state;
            try
            {
                if (raw == null) return false;
                state = Parse(key, raw);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
            if ((issue.Code == IssueCode && (state.WritableConflict || state.Pending)) || issue.Code == PendingCode && state.Pending
                || state.ObservedAt < observed.Ticks) return false;
            var at = DateTime.UtcNow;
            if (at < observed) at = observed;
            var represented = issue.Code == PendingCode && state.WritableConflict;
            var aliasRepresented = false;
            Held? aliasProtection = null;
            if (!state.Pending && !state.Shared)
            {
                try { aliasProtection = Read(db, torrent); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
            }
            if (aliasProtection != null)
            {
                // This per-client row is clear but another alias of the exact native
                // incarnation still protects the write. Never call that independence.
                var aliases = await db.OperationalIssues.AsNoTracking().Where(row => row.ClientInstance != issue.ClientInstance
                    && row.SubjectType == issue.SubjectType && row.SubjectId == issue.SubjectId && row.ResolvedAt == null
                    && row.DismissedAt == null && (row.Code == IssueCode || row.Code == PendingCode)
                    && row.FirstObserved <= at - OperationalIssue.VisibilityGracePeriod).ToArrayAsync(token);
                foreach (var alias in aliases)
                {
                    if (SubjectTorrent(alias.ClientInstance, alias.SubjectId) is not { } nativeAlias
                        || MaintenancePersistence.ReadRaw(db, Key(nativeAlias)) is not { } aliasRaw) continue;
                    Held aliasState;
                    try { aliasState = Parse(Key(nativeAlias), aliasRaw); }
                    catch (Exception ex) when (ex is JsonException or InvalidDataException) { continue; }
                    if (alias.LastObserved != new DateTime(aliasState.ObservedAt, DateTimeKind.Utc)) continue;
                    if (alias.Code == IssueCode && aliasState.WritableConflict || alias.Code == PendingCode && aliasState.Pending)
                    { aliasRepresented = true; break; }
                }
                if (!aliasRepresented) return false;
            }
            if (represented && !await db.OperationalIssues.AsNoTracking().AnyAsync(row => row.Code == IssueCode && row.ClientInstance == issue.ClientInstance
                && row.SubjectType == issue.SubjectType && row.SubjectId == issue.SubjectId && row.ResolvedAt == null && row.DismissedAt == null
                && row.FirstObserved <= at - OperationalIssue.VisibilityGracePeriod && row.LastObserved == new DateTime(state.ObservedAt, DateTimeKind.Utc), token)) return false;
            var resolution = aliasRepresented ? "Consolidated into the verified protection warning for another alias of the same native torrent; conflicting writes remain held."
                : represented ? "Current verification established the shared-storage conflict; conflicting writes remain held."
                : issue.Code == UnreadableCode ? VerifiedReadable : VerifiedIndependent;
            var changed = await db.OperationalIssues.Where(row => row.Id == issue.Id && row.Code == issue.Code
                && row.ResolvedAt == null && row.LastObserved == issue.LastObserved && row.Occurrences == issue.Occurrences
                && row.EvidenceJson == issue.EvidenceJson).ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.ResolvedAt, at).SetProperty(row => row.Resolution, resolution), token);
            // The hold and issue versions are checked inside the same writer transaction.
            // Preserve LastObserved so a delayed new positive observation can still reopen.
            if (changed != 1 || !config.IsOperationCurrent()) return false;
            if (!represented && !aliasRepresented) await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT OR IGNORE INTO torrentarr_operational_repair_attempts (IssueId, StartedAt, FinishedAt, Outcome, Detail)
                VALUES ({issue.Id}, {observed}, {at}, 'verified', {resolution})
                """, token);
            await tx.CommitAsync(token);
            return true;
        }, ct);
    }

    private static Candidate[] Candidates(TorrentInventory inventory, TorrentarrConfig config, IPathMappingService paths,
        IReadOnlyDictionary<string, IReadOnlyList<PathMappingConfig>>? scopeMappings = null) => inventory.Torrents
        .Where(item => item.FilesComplete && TorrentLibraryIdentity.IsBound(item.Torrent)
            && !string.IsNullOrWhiteSpace(item.Torrent.Hash) && !string.IsNullOrWhiteSpace(item.Torrent.ClientInstanceId))
        .GroupBy(item => Key(item.Torrent), StringComparer.Ordinal).Where(group => group.Count() == 1)
        .Select(group => group.Single()).Select(item =>
        {
            var mappings = scopeMappings?.GetValueOrDefault(item.Torrent.ClientInstanceId) ?? config.GetTorrentClient(item.Torrent.ClientInstanceId)?.Maintenance.PathMappings;
            var selected = item.Files.Where(file => file.File.Priority > 0).ToArray();
            var native = item.NativePathReservations.Concat(selected.SelectMany(file => file.PossibleClientPaths ?? [file.ClientPath]))
                .Distinct(StringComparer.Ordinal).ToArray();
            var local = selected.SelectMany(file => file.PossibleLocalPaths ?? new[] { file.LocalPath, file.ExpectedLocalPath }.OfType<string>().ToArray());
            var mapped = mappings == null ? [] : native.Select(path => paths.MapToLocal(path, mappings))
                .Select(path => path != null && inventory.LocalPathReferences.TryGetValue(Path.GetFullPath(path), out var owners) && owners.Contains(item) ? Path.GetFullPath(path) : null).ToArray();
            local = local.Concat(mapped.OfType<string>());
            var allMapped = selected.All(file => file.PossibleClientPaths is { Count: > 0 } possible
                ? file.PossibleLocalPaths is { Count: > 0 } mappedAliases && mappedAliases.Count == possible.Count
                : file.ExpectedLocalPath != null) && mapped.Length == native.Length && mapped.All(path => path != null);
            return new Candidate(item, native.Select(NativeKey).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
                local.Select(Path.GetFullPath).Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray(), allMapped);
        }).ToArray();

    private static string? NativeKey(string path)
    {
        if (!NativeClientPath.TryNormalize(path, out var normalized)) return null;
        var rootLength = normalized.StartsWith("//", StringComparison.Ordinal) ? 2 : 0;
        var rest = normalized[rootLength..];
        while (rest.Contains("//", StringComparison.Ordinal)) rest = rest.Replace("//", "/", StringComparison.Ordinal);
        normalized = normalized[..rootLength] + rest;
        return NativeClientPath.IsWindows(path) ? normalized.ToUpperInvariant() : normalized;
    }

    private static (string? Endpoint, string Hash, long AddedOn) NativeIncarnation(Candidate candidate)
        => (candidate.Item.Torrent.EndpointBinding, candidate.Item.Torrent.Hash.ToUpperInvariant(), candidate.Item.Torrent.AddedOn);

    // Unknown remaining bytes are not evidence of a complete read-only torrent.
    private static bool MayWrite(TorrentInfo torrent) => !TorrentStateCommands.StorageDownloadCompleted(torrent);

    internal static Collision[] Find(TorrentInventory inventory, TorrentarrConfig config, IPathMappingService paths, CancellationToken ct)
    {
        return Find(Candidates(inventory, config, paths), ct, out _);
    }

    private static Collision[] Find(Candidate[] candidates, CancellationToken ct, out bool physicalComplete, bool allowSmb = true, bool inspectPhysical = true)
    {
        var collisions = new Dictionary<TorrentInventoryItem, Collision>();
        void Add(IEnumerable<Candidate> group, string? nativePath = null, string? localPath = null)
        {
            var owners = group.DistinctBy(candidate => candidate.Item).ToArray();
            if (owners.Select(NativeIncarnation).Distinct().Take(2).Count() < 2) return;
            var writable = owners.Any(owner => owner.Item.StorageWriteRisk ?? MayWrite(owner.Item.Torrent));
            foreach (var owner in owners)
            {
                if (!collisions.TryGetValue(owner.Item, out var existing))
                    existing = new(owner.Item, false, new(StringComparer.Ordinal), new(SafeDeletionService.OrphanReferenceComparer));
                if (nativePath != null) existing.NativePaths.Add(nativePath);
                if (localPath != null) existing.LocalPaths.Add(localPath);
                collisions[owner.Item] = existing with { WritableConflict = existing.WritableConflict || writable };
            }
        }
        foreach (var group in candidates.SelectMany(candidate => candidate.Native.Select(path => (candidate, path)))
                     .GroupBy(entry => (entry.candidate.Item.Torrent.EndpointBinding, entry.path)))
            Add(group.Select(entry => entry.candidate), nativePath: group.Key.path);
        foreach (var group in candidates.SelectMany(candidate => candidate.Local.Select(path => (candidate, path)))
                     .GroupBy(entry => SafeDeletionService.OrphanReferenceKey(entry.path), SafeDeletionService.OrphanReferenceComparer))
            Add(group.Select(entry => entry.candidate), localPath: group.Key);

        if (!inspectPhysical) { physicalComplete = false; return collisions.Values.ToArray(); }

        // A single scan-wide physical/parent-entry index also compares future names
        // below an aliased directory. Unknown filesystem evidence cannot clear a hold.
        physicalComplete = true;
        var budget = System.Diagnostics.Stopwatch.StartNew();
        var probe = new MappedPayloadReferences.ReservationScope(candidates.SelectMany(candidate => candidate.Local), ct, PhysicalProofBudget, allowSmb: allowSmb);
        var physical = new Dictionary<string, List<(Candidate Owner, string Path)>>(StringComparer.Ordinal);
        var entries = new Dictionary<string, List<(Candidate Owner, string Path)>>(SafeDeletionService.OrphanReferenceComparer);
        var identities = new Dictionary<string, (string? Object, string? Entry)?>(SafeDeletionService.OrphanReferenceComparer);
        if (probe.HasVerifiedSmbShare)
        {
            // Exact SMB component reads are network round trips. Limit outstanding work
            // to four independent paths; the local probe's parent cache remains serial.
            var paths = candidates.SelectMany(candidate => candidate.Local).Distinct(SafeDeletionService.OrphanReferenceComparer).ToArray();
            var observed = new (string? Object, string? Entry)?[paths.Length];
            Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, (index, state) =>
            {
                if (budget.Elapsed > PhysicalProofBudget) { state.Stop(); return; }
                observed[index] = probe.Inspect(paths[index]);
            });
            for (var index = 0; index < paths.Length; index++) identities[paths[index]] = observed[index];
        }
        foreach (var target in candidates)
        {
            foreach (var path in target.Local)
            {
                ct.ThrowIfCancellationRequested();
                if (budget.Elapsed > PhysicalProofBudget) { physicalComplete = false; break; }
                if (!identities.TryGetValue(path, out var identity))
                    identities[path] = identity = probe.Inspect(path);
                if (identity == null) { physicalComplete = false; continue; }
                AddIdentity(physical, identity.Value.Object);
                AddIdentity(entries, identity.Value.Entry);
                void AddIdentity(Dictionary<string, List<(Candidate Owner, string Path)>> index, string? key)
                {
                    if (key == null) return;
                    if (!index.TryGetValue(key, out var owners)) index[key] = owners = [];
                    owners.Add((target, path));
                }
            }
            if (budget.Elapsed > PhysicalProofBudget) { physicalComplete = false; break; }
        }
        physicalComplete &= probe.IsCurrent();
        foreach (var owners in physical.Values.Concat(entries.Values))
        {
            var candidatesWithReservation = owners.Select(entry => entry.Owner).ToArray();
            if (candidatesWithReservation.Select(NativeIncarnation).Distinct().Take(2).Count() < 2) continue;
            Add(candidatesWithReservation);
            foreach (var (owner, path) in owners) collisions[owner.Item].LocalPaths.Add(path);
        }
        return collisions.Values.ToArray();
    }

    private static async Task<bool> VerifySelectedVectorsAsync(TorrentInventory inventory, ITorrentClientRegistry registry,
        TorrentarrConfig config, CancellationToken ct, TimeSpan? timeBudget = null, Func<string, TorrentInfo, bool>? excludeOwner = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeBudget ?? TimeSpan.FromSeconds(30));
        var token = budget.Token;
        try
        {
            var owners = inventory.Torrents.ToLookup(item => item.Torrent.ClientInstanceId, StringComparer.OrdinalIgnoreCase);
            if (owners.Any(group => !inventory.InspectedEndpointBindings.ContainsKey(group.Key))) return false;
            foreach (var (id, endpoint) in inventory.InspectedEndpointBindings)
            {
                var group = owners[id];
                if (registry.GetClient(id) is not RegisteredTorrentClient client || client.EndpointBinding != endpoint)
                    return false;
                foreach (var batch in group.Chunk(4))
                {
                    var reads = await Task.WhenAll(batch.Select(item => client.GetTorrentFilesAsync(item.Torrent.Hash, token)));
                    for (var index = 0; index < batch.Length; index++)
                    {
                        var item = batch[index];
                        var previous = item.Files.Select(file => file.File).OrderBy(file => file.Index).ToArray();
                        var current = reads[index].OrderBy(file => file.Index).ToArray();
                        if (!TorrentInventoryService.HasUsableFiles(item.Torrent, reads[index]) || previous.Length != current.Length
                            || previous.Concat(current).Any(file => !double.IsFinite(file.Progress) || file.Progress is < 0 or > 1)
                            || previous.Zip(current).Any(pair => pair.First.Index != pair.Second.Index || pair.First.Name != pair.Second.Name
                                || pair.First.Size != pair.Second.Size || pair.First.Priority != pair.Second.Priority || pair.First.IsSeed != pair.Second.IsSeed
                                || (pair.First.Progress == 1) != (pair.Second.Progress == 1))) return false;
                    }
                }
                var layoutOwners = group.Where(item => item.Files.Any(file => NativeFileStoragePaths.RequiresLayout(file.File))).ToArray();
                if (layoutOwners.Length > 0)
                {
                    var layout = await client.GetNativeFileStorageLayoutAsync(token);
                    if (layoutOwners.Any(item => !Equals(item.NativeFileStorageLayout, layout))) return false;
                }
                var latest = await client.GetTorrentsAsync(cancellationToken: token);
                var excluded = inventory.ScopedExcludedReferences.GetValueOrDefault(id) ?? [];
                if (latest.Count != group.Count() + excluded.Count || !ReferenceEquals(registry.GetClient(id), client) || !config.IsOperationCurrent()) return false;
                var byHash = latest.ToLookup(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
                if (excluded.Any(owner => byHash[owner.Hash].ToArray() is not [var current] || !TorrentInventoryService.MatchesPayloadObservation(owner, current)
                    || excludeOwner == null || !excludeOwner(id, current))) return false;
                foreach (var item in group)
                {
                    if (byHash[item.Torrent.Hash].ToArray() is not [var current] || !TorrentInventoryService.MatchesPayloadObservation(item.Torrent, current)
                        || !(item.StorageWriteRisk ?? MayWrite(item.Torrent)) && MayWrite(current)) return false;
                }
            }
            return config.IsOperationCurrent();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    internal static async Task<Collision[]> ReconcileAsync(TorrentarrDbContext db, TorrentInventory inventory, TorrentarrConfig config, IPathMappingService paths, DateTime observed, CancellationToken ct,
        ITorrentClientRegistry? registry = null, IReadOnlyDictionary<string, IReadOnlyList<PathMappingConfig>>? scopeMappings = null, Collision[]? scopedCollisions = null)
    {
        if (!db.Database.IsSqlite()) return [];
        if (observed <= DateTime.UtcNow - MaxObservationAge) throw new IOException("Shared storage observation has expired.");
        var candidates = Candidates(inventory, config, paths, scopeMappings);
        var physicalComplete = false;
        var collisions = !inventory.GlobalOwnershipScope && scopedCollisions != null ? scopedCollisions : Find(candidates, ct, out physicalComplete);
        var current = collisions.ToDictionary(collision => Key(collision.Item.Torrent), StringComparer.Ordinal);
        var presentKeys = candidates.Select(candidate => Key(candidate.Item.Torrent)).ToArray();
        // Positive observations can safely constrain an earlier reservation; negative
        // evidence must also re-read the current selected vectors after enumeration.
        // Perform that bounded second read only when a present stored hold may change.
        var nativeComplete = inventory.GlobalOwnershipScope && (inventory.IsComplete || inventory.OwnershipRequested && inventory.InspectedEndpointBindings.Count > 0
            && config.GetAllTorrentClients().Where(pair => TorrentInventoryService.HasEndpoint(pair.Value))
                .All(pair => inventory.InspectedEndpointBindings.ContainsKey(pair.Key)));
        var activeKeys = await ActiveIssueKeysAsync(ct);
        var needsNegativeProof = false;
        if (nativeComplete && candidates.Length == inventory.Torrents.Count && presentKeys.Length > 0)
        {
            var presentRows = await db.MaintenanceState.AsNoTracking().Where(row => presentKeys.Contains(row.Key))
                .Select(row => new { row.Key, row.Data }).ToArrayAsync(ct);
            needsNegativeProof = presentRows.Any(row => activeKeys.Contains(row.Key) || RequiresNegativeProof(row.Key, row.Data));
        }
        var vectorsVerified = needsNegativeProof && registry != null
            && await VerifySelectedVectorsAsync(inventory, registry, config, ct, VectorProofBudget);
        var fullIndependence = inventory.IsComplete && physicalComplete && candidates.Length == inventory.Torrents.Count
            && candidates.All(candidate => candidate.AllMapped) && vectorsVerified;
        if (current.Count == 0 && !nativeComplete) return collisions;
        var keys = current.Keys.ToArray();
        // Serialize the short durable positive observation with action admission. The
        // expensive file/ownership reads happened before this transaction.
        var (rows, storedFloor) = await SqliteWriteRetry.RunAsync(db, "shared storage reservation evidence", async token =>
        {
            using var admission = ConfigMutationGuard.EnterActionAdmission(token);
            if (!config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending())
                throw new ConfigurationBusyException("Configuration changed before shared storage evidence was saved.");
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var storedFloor = MaintenancePersistence.ReadRaw(db, ObservationFloorKey);
            if (storedFloor != null && (!long.TryParse(storedFloor, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var savedFloor) || savedFloor <= 0))
                throw new InvalidDataException("Invalid shared-storage observation floor.");
            var floor = Math.Max(storedFloor == null ? 0 : long.Parse(storedFloor, System.Globalization.CultureInfo.InvariantCulture),
                (DateTime.UtcNow - MaxObservationAge).Ticks);
            if (observed.Ticks <= floor) throw new IOException("Shared storage observation predates its durable retention fence.");
            if (nativeComplete)
            {
                // The durable floor prevents an older scan from resurrecting an expired
                // negative watermark even after a backward wall-clock adjustment.
                storedFloor = floor.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({ObservationFloorKey}, {storedFloor}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", token);
                // Keep a negative watermark until its exact outstanding warning has
                // been closed; otherwise a failed issue update can strand that warning.
                var protectedKeys = System.Text.Json.JsonSerializer.Serialize(await ActiveIssueKeysAsync(token));
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    DELETE FROM torrentarr_maintenance_state WHERE Key LIKE '%|shared-storage'
                    AND Key NOT IN (SELECT value FROM json_each({protectedKeys}))
                    AND CASE WHEN json_valid(Data) THEN
                        json_type(Data,'$.Shared')='false' AND json_type(Data,'$.WritableConflict')='false'
                        AND (json_type(Data,'$.Pending') IS NULL OR json_type(Data,'$.Pending')='false')
                        AND (json_type(Data,'$.PhysicalPending') IS NULL OR json_type(Data,'$.PhysicalPending')='false')
                        AND (json_type(Data,'$.PendingSince') IS NULL OR json_type(Data,'$.PendingSince')='null')
                        AND (json_type(Data,'$.PhysicalEndpoints') IS NULL OR json_type(Data,'$.PhysicalEndpoints')='null')
                        AND json_type(Data,'$.ObservedAt')='integer' AND json_extract(Data,'$.ObservedAt') BETWEEN 1 AND {floor}
                        AND json_type(Data,'$.AddedOn')='integer' AND json_extract(Data,'$.AddedOn') > 0
                        AND length(json_extract(Data,'$.EndpointBinding'))=64
                        AND json_extract(Data,'$.EndpointBinding') NOT GLOB '*[^0-9A-Fa-f]*'
                        AND substr(Key, -length('|endpoint:' || json_extract(Data,'$.EndpointBinding') || ':' || json_extract(Data,'$.AddedOn') || '|shared-storage'))
                            = '|endpoint:' || json_extract(Data,'$.EndpointBinding') || ':' || json_extract(Data,'$.AddedOn') || '|shared-storage' COLLATE BINARY
                    ELSE 0 END
                    """, token);
            }
            var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.EndsWith(Suffix)
                    && (nativeComplete || keys.Contains(row.Key)))
                .Select(row => new { row.Key, row.Data }).ToDictionaryAsync(row => row.Key, row => row.Data, token);
            foreach (var (key, collision) in current)
            {
                token.ThrowIfCancellationRequested();
                var torrent = collision.Item.Torrent;
                var raw = rows.GetValueOrDefault(key);
                Held? prior = null;
                try { if (raw != null) prior = Parse(key, raw); }
                catch (Exception ex) when (ex is JsonException or InvalidDataException)
                { /* Current positive reservation can safely repair malformed protective evidence. */ }
                if (prior != null && prior.ObservedAt > observed.Ticks) continue;
                var sameTime = prior?.ObservedAt == observed.Ticks;
                var data = JsonConvert.SerializeObject(new Held(torrent.AddedOn, torrent.EndpointBinding!, observed.Ticks,
                    true, collision.WritableConflict || (!fullIndependence || sameTime) && prior?.WritableConflict == true));
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", token);
            }
            if (!config.IsOperationCurrent()) throw new ConfigurationBusyException("Configuration changed before shared storage evidence was saved.");
            if (observed <= DateTime.UtcNow - MaxObservationAge) throw new IOException("Shared storage observation has expired.");
            await transaction.CommitAsync(token);
            return (rows, storedFloor);
        }, ct);
        if (!nativeComplete || !config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return collisions;
        if (candidates.Length != inventory.Torrents.Count) return collisions;
        activeKeys = await ActiveIssueKeysAsync(ct);
        foreach (var (key, raw) in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (current.ContainsKey(key)) continue;
            Held prior;
            try { prior = Parse(key, raw); }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            { continue; /* Unknown evidence is never cleared by an independence scan. */ }
            if ((!prior.Shared && !prior.Pending && !activeKeys.Contains(key)) || prior.ObservedAt >= observed.Ticks
                || !inventory.IsComplete && !prior.Pending) continue;
            var target = candidates.SingleOrDefault(candidate => Key(candidate.Item.Torrent) == key
                && candidate.Item.Torrent.AddedOn == prior.AddedOn);
            // A complete inspection can retire an absent incarnation. A present one needs positive independence proof.
            var independent = false;
            if (target == null)
            {
                // A same-endpoint observation, not an unavailable or renamed endpoint, may retire an absent incarnation.
                independent = inventory.InspectedEndpointBindings.Any(binding => binding.Value == prior.EndpointBinding
                        && key.StartsWith(binding.Key.ToUpperInvariant() + "|", StringComparison.Ordinal))
                    && !inventory.Torrents.Any(item => Key(item.Torrent) == key && item.Torrent.AddedOn == prior.AddedOn);
            }
            else if (prior.Pending)
            {
                // A provisional native reservation is not a proven physical conflict.
                // Full native selected-vector evidence can retire that suspicion.
                var requiresPhysical = prior.PhysicalPending || config.GetTorrentClient(target.Item.Torrent.ClientInstanceId)?.Maintenance.PathMappings.Count > 0;
                independent = requiresPhysical ? fullIndependence && (target.Native.Length == 0 || target.Local.Length > 0) : vectorsVerified;
            }
            else if (target.AllMapped && !target.Item.Files.Any(file => file.File.Priority > 0 && file.NativePathAmbiguous))
            {
                independent = vectorsVerified && (target.Native.Length == 0 || target.Local.Length > 0 && fullIndependence);
            }
            if (independent && config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending())
            {
                // Keep the newer negative watermark: deleting it would let an older scan resurrect a hold.
                var cleared = JsonConvert.SerializeObject(prior with { Shared = false, WritableConflict = false, Pending = false, PhysicalPending = false, PendingSince = null, PhysicalEndpoints = null, ObservedAt = observed.Ticks });
                using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
                if (!config.IsOperationCurrent() || observed <= DateTime.UtcNow - MaxObservationAge) return collisions;
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={cleared} WHERE Key={key} AND Data={raw} AND EXISTS (SELECT 1 FROM torrentarr_maintenance_state WHERE Key={ObservationFloorKey} AND Data={storedFloor})", ct);
            }
        }
        if (inventory.IsComplete && physicalComplete && candidates.Length == inventory.Torrents.Count && candidates.All(candidate => candidate.AllMapped)
            && MappedDiscoveryScope(config, registry) is { } discovery && config.IsOperationCurrent())
        {
            var data = JsonConvert.SerializeObject(new MappedDiscovery(discovery, observed.Ticks));
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (config.IsOperationCurrent() && MappedDiscoveryScope(config, registry) == discovery)
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({MappedDiscoveryKey}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data", ct);
            if (registry != null) await SaveMappedVectorsAsync(db, config, registry, inventory, observed, ct);
        }
        return collisions;

        async Task<HashSet<string>> ActiveIssueKeysAsync(CancellationToken token)
        {
            var activeSubjects = await db.OperationalIssues.AsNoTracking().Where(row => row.ResolvedAt == null && (row.Code == IssueCode || row.Code == UnreadableCode || row.Code == PendingCode)
                && row.SubjectType == "preview").Select(row => new { row.ClientInstance, row.SubjectId }).ToArrayAsync(token);
            return activeSubjects.Select(row => SubjectTorrent(row.ClientInstance, row.SubjectId)).OfType<TorrentInfo>()
                .Select(Key).ToHashSet(StringComparer.Ordinal);
        }
        static bool RequiresNegativeProof(string key, string raw)
        {
            try { return Parse(key, raw) is { Shared: true } or { Pending: true }; }
            catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
        }
    }
}
