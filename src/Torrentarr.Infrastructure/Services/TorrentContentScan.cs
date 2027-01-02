using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using Torrentarr.Core.Configuration;
using Newtonsoft.Json;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Durable, incarnation-specific content evidence. Never authorizes a native write or deletion.</summary>
internal static partial class TorrentContentScan
{
    private const string Kind = "content-scan:v1";
    internal const string IssueCode = "media.content-scan-unverified";
    internal const int CurrentProbeRevision = 2; // Self-contained demuxer whitelist. Older proof is revalidated only when used.
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(3);
    internal sealed record FileEvidence(int Index, string Name, long Size, int Priority, bool Downloaded,
        string? LocalPath, long? LastWriteTicks, string? Verdict, string? LocalExclusion, string? SharedExclusion, string? NativeVersion = null,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] string? UnverifiedReason = null,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] long? ObservedLength = null,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] int UnverifiedObservations = 0,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] int ProbeRevision = 0);
    internal sealed record Scan(string Endpoint, long AddedOn, string Layout, string Policy, string? Lease, long LeaseUntil,
        long? CheckedAt, FileEvidence[] Files, bool FilterApplied = false, long UpdatedAt = 0, long RetryAfter = 0, bool ProbeAvailable = true,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] long UnverifiedAt = 0,
        [property: JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] PreliminaryProbe? Early = null);

    internal static string Policy(TorrentarrConfig config, TorrentInfo torrent, TorrentConfig? cfg, SharedFileFilterService.View? shared)
    {
        var payload = JsonConvert.SerializeObject(new
        {
            cfg?.FileExtensionAllowlist,
            cfg?.FileNameExclusionRegex,
            cfg?.FolderExclusionRegex,
            cfg?.CaseSensitiveMatches,
            cfg?.AutoDelete,
            cfg?.SharedFileFilters,
            Shared = shared?.Lists.Select(list => new { list.Name, list.Source, list.ContentHash }),
            Mappings = config.GetTorrentClient(torrent.ClientInstanceId)?.Maintenance.PathMappings
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    internal enum ImportVerdict { NotRequired, Pending, Valid, Invalid }

    // Import approval belongs to the exact selected native file and its current storage version.
    // Non-probe Arr-recognized formats retain their existing import rules.
    internal static ImportVerdict ForImport(Scan? scan, TorrentFileRecord file, string? localPath)
    {
        if (!MediaValidationService.RequiresProbe(file.Name)) return ImportVerdict.NotRequired;
        if (scan?.Files.FirstOrDefault(e => e.Index == file.Index) is not { } item || file.Priority <= 0 || file.Progress != 1
            || item.Name != file.Name || item.Size != file.Size || item.Priority != file.Priority || !item.Downloaded
            || localPath == null || item.LocalPath == null || !SameLocalPath(item.LocalPath, localPath)
            || item.ProbeRevision != CurrentProbeRevision || item.LastWriteTicks == null || item.NativeVersion == null || Version(localPath, file.Size) != item.LastWriteTicks
            || NativeVersion(localPath) != item.NativeVersion) return ImportVerdict.Pending;
        return item.Verdict switch
        {
            "valid" => ImportVerdict.Valid,
            "invalid" when item.NativeVersion != null => ImportVerdict.Invalid,
            _ => ImportVerdict.Pending
        };
    }

    internal static Task InvalidateAsync(TorrentarrDbContext db, TorrentInfo torrent, Scan scan, CancellationToken ct)
    {
        var key = Key(torrent);
        var expected = JsonConvert.SerializeObject(scan);
        var updated = JsonConvert.SerializeObject(scan with { CheckedAt = null, FilterApplied = false, RetryAfter = 0 });
        return SqliteWriteRetry.RunAsync(db, "invalidate changed content scan", async token =>
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={updated} WHERE Key={key} AND Data={expected}", token) == 1, ct);
    }

    private static string Key(TorrentInfo torrent) => MaintenancePersistence.Key(torrent.ClientInstanceId, torrent.Hash, Kind);
    private static string Layout(TorrentInfo torrent) => JsonConvert.SerializeObject(new
    {
        torrent.SavePath,
        torrent.ContentPath,
        torrent.ReportedDownloadPath,
        torrent.CompletionOn,
        torrent.Size,
        torrent.ObservedTotalSize
    });
    private static Scan? Parse(string? raw)
    {
        if (raw == null) return null;
        try { return JsonConvert.DeserializeObject<Scan>(raw) is { Files: not null } scan && scan.Files.Select(file => file.Index).Distinct().Count() == scan.Files.Length ? scan : null; }
        catch (JsonException) { return null; }
    }
    private static bool SameIncarnation(Scan state, TorrentInfo torrent) => state.Endpoint == torrent.EndpointBinding && state.AddedOn == torrent.AddedOn;
    internal static bool Complete(TorrentInfo torrent) => TorrentLibraryIdentity.IsBound(torrent) && torrent.Progress == 1
        && torrent.ObservedAmountLeft == 0 && torrent.ReportedHasMetadata != false
        && !string.IsNullOrWhiteSpace(torrent.SavePath) && !string.IsNullOrWhiteSpace(torrent.ContentPath)
        && torrent.State.ToLowerInvariant() is "uploading" or "stalledup" or "pausedup" or "stoppedup" or "queuedup" or "forcedup";

    internal static Scan? ReadSettled(TorrentarrDbContext db, TorrentInfo torrent, string policy, IReadOnlyList<TorrentFileRecord>? observed = null)
    {
        if (!db.Database.IsSqlite() || !Complete(torrent)) return null;
        var state = Parse(MaintenancePersistence.ReadRaw(db, Key(torrent)));
        return state is { Lease: null } && SameIncarnation(state, torrent) && state.Layout == Layout(torrent) && state.Policy == policy
            && (observed == null || VectorMatches(state, observed)) ? state : null;
    }

    internal static Scan? ReadChecked(TorrentarrDbContext db, TorrentInfo torrent, string policy, IReadOnlyList<TorrentFileRecord>? observed = null)
        => ReadSettled(db, torrent, policy, observed) is { CheckedAt: not null } state ? state : null;

    internal static async Task<Scan?> InspectAsync(TorrentarrDbContext db, TorrentInfo torrent, ITorrentClient client,
        IMediaValidationService media, string policy, Func<string, string> resolvePath, Func<string, (string? Local, string? Shared)> classify, Func<CancellationToken, Task<bool>> current,
        CancellationToken ct, IReadOnlyList<TorrentFileRecord>? observedFiles = null, TimeProvider? clock = null)
    {
        if (!db.Database.IsSqlite() || !Complete(torrent)) return null;
        if (ReadChecked(db, torrent, policy, observedFiles) is { } checkedScan) return checkedScan;
        var key = Key(torrent);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        var previous = Parse(raw);
        var probeAvailable = media.IsFFprobeAvailable;
        DateTime Now() => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        if (previous != null && SameIncarnation(previous, torrent) && (previous.LeaseUntil > Now().Ticks
            || previous.Policy == policy && previous.Layout == Layout(torrent) && previous.ProbeAvailable == probeAvailable
                && previous.RetryAfter > Now().Ticks)) return null;
        if (!await current(ct)) return null;
        var lease = Guid.NewGuid().ToString("N");
        // A new incarnation can never inherit a completed result or a former claim.
        var state = new Scan(torrent.EndpointBinding!, torrent.AddedOn, Layout(torrent), policy, lease,
            Now().Add(LeaseDuration).Ticks, null, previous != null && SameIncarnation(previous, torrent) ? previous.Files : [], UpdatedAt: Now().Ticks, ProbeAvailable: probeAvailable,
            UnverifiedAt: previous != null && SameIncarnation(previous, torrent) ? previous.UnverifiedAt : 0,
            Early: previous != null && SameIncarnation(previous, torrent) ? previous.Early : null);
        if (!await Replace(raw, state, ct)) return null;
        var owned = JsonConvert.SerializeObject(state);
        try
        {
            var files = observedFiles ?? await client.GetTorrentFilesAsync(torrent.Hash, ct);
            if (!TorrentInventoryService.HasUsableFiles(torrent, files) || !TorrentInventoryService.TryResolveStorageRoot(torrent, files, out _)
                || !await current(ct)) return null;
            var prior = state.Files.ToDictionary(file => file.Index);
            var evidence = new List<FileEvidence>(files.Count);
            foreach (var file in files.OrderBy(file => file.Index))
            {
                ct.ThrowIfCancellationRequested();
                var classification = classify(file.Name);
                var item = new FileEvidence(file.Index, file.Name, file.Size, file.Priority, file.Progress == 1, null, null, null,
                    classification.Local, classification.Shared);
                if (!double.IsFinite(file.Progress) || file.Progress is < 0 or > 1 || file.Priority > 0 && !item.Downloaded)
                { evidence.Add(item); continue; }
                if (!item.Downloaded || !MediaValidationService.RequiresProbe(file.Name))
                    item = item with { Verdict = item.Downloaded ? "not-media" : "not-downloaded" };
                else
                {
                    string? path = null;
                    try { path = resolvePath(file.Name); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException) { }
                    if (path != null && Version(path, file.Size) is { } version)
                    {
                        var nativeVersion = NativeVersion(path);
                        item = item with { LocalPath = path, LastWriteTicks = version, NativeVersion = nativeVersion };
                        var reusable = prior.TryGetValue(file.Index, out var saved) && saved.Name == file.Name && saved.Size == item.Size
                            && SameLocalPath(saved.LocalPath, path) && saved.LastWriteTicks == version && saved.NativeVersion == nativeVersion
                            && saved.ProbeRevision == CurrentProbeRevision && saved.Verdict is "valid" or "invalid";
                        if (reusable)
                            item = item with { Verdict = saved!.Verdict, ProbeRevision = saved.ProbeRevision };
                        else if (probeAvailable)
                        {
                            var result = await media.ValidateFileAsync(path, ct);
                            if (!await current(ct) || Version(path, file.Size) != version || NativeVersion(path) != nativeVersion) return null;
                            if (result.Failure?.Cause == "media-rejected") item = item with { Verdict = "invalid", ProbeRevision = CurrentProbeRevision };
                            else if (result.Failure == null && result.IsValid && result.IsMediaFile) item = item with { Verdict = "valid", ProbeRevision = CurrentProbeRevision };
                        }
                        if (nativeVersion == null && file.Priority > 0 && item.Verdict is "valid" or "invalid")
                        {
                            // Preserve the probe result to avoid repeating the same work, but never
                            // use it as definitive native evidence without a non-user-settable file version.
                            item = item with
                            {
                                UnverifiedReason = "native-version-unavailable",
                                ObservedLength = file.Size,
                                UnverifiedObservations = reusable && saved!.UnverifiedReason == "native-version-unavailable"
                                    && previous is { Lease: null } && previous.Layout == state.Layout && previous.Policy == policy ? 2 : 1
                            };
                        }
                    }
                    else if (file.Priority == 0) item = item with { Verdict = "not-downloaded" };
                    else
                    {
                        // A missing/unmapped path or a physical length different from the native manifest is not a media rejection.
                        // Record the same independent observation twice before exposing a persistent, actionable discrepancy.
                        var actualLength = path == null ? null : ObservedLength(path);
                        var reason = actualLength.HasValue && actualLength.Value != file.Size ? "native-length-mismatch" : "native-storage-unverified";
                        var repeated = previous is { Lease: null } && SameIncarnation(previous, torrent)
                            && previous.Layout == state.Layout && previous.Policy == policy
                            && prior.TryGetValue(item.Index, out var previousFile) && previousFile.Name == item.Name
                            && previousFile.Size == item.Size && previousFile.Priority == item.Priority
                            && previousFile.Downloaded == item.Downloaded && previousFile.LocalPath == path
                            && previousFile.UnverifiedReason == reason && previousFile.ObservedLength == actualLength;
                        item = item with
                        {
                            LocalPath = path,
                            ObservedLength = actualLength,
                            UnverifiedReason = reason,
                            UnverifiedObservations = repeated ? 2 : 1
                        };
                    }
                }
                evidence.Add(item);
                // Keep terminal probe results if a later file is unavailable or the worker restarts.
                if (item.Verdict is "valid" or "invalid" && (!prior.TryGetValue(item.Index, out var savedEvidence) || savedEvidence != item)
                    || state.LeaseUntil < Now().AddMinutes(1).Ticks)
                {
                    if (item.Verdict is "valid" or "invalid") prior[item.Index] = item;
                    state = state with { Files = prior.Values.ToArray(), LeaseUntil = Now().Add(LeaseDuration).Ticks, UpdatedAt = Now().Ticks };
                    if (!await Replace(owned, state, ct)) return null;
                    owned = JsonConvert.SerializeObject(state);
                }
            }
            if (!await current(ct)) return null;
            var latest = await client.GetTorrentFilesAsync(torrent.Hash, ct);
            if (!TorrentInventoryService.HasUsableFiles(torrent, latest) ||
                !files.OrderBy(file => file.Index).Select(Vector).SequenceEqual(latest.OrderBy(file => file.Index).Select(Vector))
                || !await current(ct)) return null;
            state = state with
            {
                Files = evidence.ToArray(),
                Lease = null,
                LeaseUntil = 0,
                CheckedAt = evidence.All(file => file.Verdict != null && file.UnverifiedReason == null) ? Now().Ticks : null,
                UpdatedAt = Now().Ticks,
                RetryAfter = evidence.All(file => file.Verdict != null && file.UnverifiedReason == null) ? 0 : Now().AddMinutes(1).Ticks,
                UnverifiedAt = evidence.Any(file => file.UnverifiedObservations >= 2) ? Now().Ticks : state.UnverifiedAt
            };
            if (!await Replace(owned, state, ct)) return null;
            owned = "";
            return state.CheckedAt.HasValue ? state : null;
        }
        finally
        {
            if (owned.Length != 0)
            {
                // Do not discard another worker's replacement or leave a stale claim after cancellation.
                try
                {
                    await MaintenancePersistence.FinishClaimAsync(db, key, owned,
                    JsonConvert.SerializeObject(state with { Lease = null, LeaseUntil = 0, UpdatedAt = Now().Ticks, RetryAfter = Now().AddMinutes(1).Ticks }));
                }
                catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or OperationCanceledException) { }
            }
        }

        Task<bool> Replace(string? expected, Scan next, CancellationToken token) => SqliteWriteRetry.RunAsync(db, "save torrent content scan", async writeToken =>
        {
            var json = JsonConvert.SerializeObject(next);
            return (expected == null
                ? await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {json}) ON CONFLICT(Key) DO NOTHING", writeToken)
                : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={json} WHERE Key={key} AND Data={expected}", writeToken)) == 1;
        }, token);
    }

    internal static async Task MarkFilterAppliedAsync(TorrentarrDbContext db, TorrentInfo torrent, string policy, CancellationToken ct)
    {
        var scan = ReadChecked(db, torrent, policy);
        if (scan == null || scan.FilterApplied) return;
        var key = Key(torrent);
        var expected = JsonConvert.SerializeObject(scan);
        var updated = JsonConvert.SerializeObject(scan with { FilterApplied = true, UpdatedAt = DateTime.UtcNow.Ticks });
        await SqliteWriteRetry.RunAsync(db, "record completed file filters", async token =>
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={updated} WHERE Key={key} AND Data={expected}", token) == 1, ct);
    }

    internal static string IssueDetail(Scan scan, bool legacy = false)
    {
        var detail = string.Join("; ", scan.Files.Where(file => file.UnverifiedObservations >= 2).Take(5)
            .Select(file => file.ObservedLength is { } length && length != file.Size
                ? $"File {file.Index}: native expected {file.Size} bytes, storage reports {length} bytes"
                : file.UnverifiedReason == "native-version-unavailable" ? $"File {file.Index}: stable native file identity unavailable"
                : $"File {file.Index}: native path or storage evidence unavailable"));
        return $"Native addition {scan.AddedOn}; " + (legacy ? "" : $"endpoint {scan.Endpoint}; ") + detail;
    }

    internal static bool MatchesIssueScope(Torrentarr.Infrastructure.Database.Models.OperationalIssue issue, Scan scan, bool requireLegacyDetail = false)
        => issue.TryReadVerificationEvidence(out var evidence) && evidence?.Detail is { } detail
            && (detail.StartsWith($"Native addition {scan.AddedOn}; endpoint {scan.Endpoint}; ", StringComparison.Ordinal)
                || (requireLegacyDetail ? detail == IssueDetail(scan, legacy: true)
                    : detail.StartsWith($"Native addition {scan.AddedOn}; File ", StringComparison.Ordinal)));

    internal static bool MatchesBoundIssueEndpoint(Torrentarr.Infrastructure.Database.Models.OperationalIssue issue, string endpoint)
    {
        const string prefix = "Native addition ";
        if (!issue.TryReadVerificationEvidence(out var evidence) || evidence?.Detail is not { } detail
            || !detail.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var separator = detail.IndexOf(';', prefix.Length);
        return separator > prefix.Length && long.TryParse(detail.AsSpan(prefix.Length, separator - prefix.Length), out var addedOn)
            && addedOn > 0 && detail.AsSpan(separator).StartsWith($"; endpoint {endpoint}; ", StringComparison.Ordinal);
    }

    internal static async Task ForgetAbsentAsync(TorrentarrDbContext db, string clientId, string endpoint,
        IReadOnlyList<TorrentInfo> inventory, long observedAt, CancellationToken ct, IOperationalIssueReporter? issues = null)
    {
        if (!db.Database.IsSqlite() || inventory.Any(torrent => string.IsNullOrWhiteSpace(torrent.Hash))) return;
        var retained = inventory.Select(KeyForHash).Distinct().ToArray();
        var prefix = clientId.ToUpperInvariant() + "|";
        var suffix = "|" + Kind;
        var cutoff = DateTimeOffset.FromUnixTimeSeconds(observedAt).UtcTicks;
        // Only a successful complete inventory of this exact endpoint can retire a lifetime scan.
        await SqliteWriteRetry.RunAsync(db, "prune absent torrent content scans", async token =>
        {
            var candidates = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix)
                && row.Key.EndsWith(suffix) && !retained.Contains(row.Key)).ToArrayAsync(token);
            foreach (var row in candidates)
            {
                var scan = Parse(row.Data);
                if (scan == null || scan.Endpoint != endpoint || scan.UpdatedAt >= cutoff || scan.LeaseUntil >= cutoff
                    || scan.AddedOn >= observedAt) continue;
                var hash = row.Key[prefix.Length..^suffix.Length];
                ClientIdentityQuery.Prepare(db);
                var outstanding = await db.OperationalIssues.AsNoTracking().Where(issue => issue.Code == IssueCode
                    && issue.SubjectType == "torrent" && issue.ResolvedAt == null
                    && issue.SubjectId.ToUpper() == hash && ClientIdentityQuery.Matches(issue.ClientInstance, clientId)).ToListAsync(token);
                var pending = issues?.Pending?.Any(issue => !issue.Resolved && issue.Report.Code == IssueCode
                    && issue.Report.SubjectType == "torrent" && ClientIdentityQuery.Matches(issue.Report.ClientInstance, clientId)
                    && issue.Report.SubjectId.Equals(hash, StringComparison.OrdinalIgnoreCase)) == true;
                if (pending) continue;
                // Keep the receipt until an exact, older same-incarnation issue has
                // been durably reconciled. A new endpoint, new issue, or failed CAS is not clearance.
                var allResolved = true;
                foreach (var issue in outstanding)
                {
                    if (issues == null || !MatchesIssueScope(issue, scan, requireLegacyDetail: true)
                        || issue.LastObserved.Ticks >= cutoff
                        || MaintenancePersistence.ReadRaw(db, row.Key) != row.Data
                        || !await issues.TryResolveExactVerifiedAsync(new(issue.Code, issue.Category, issue.Title, issue.Impact,
                            issue.Remediation, issue.ArrInstance, issue.ClientInstance, issue.SubjectType, issue.SubjectId,
                            issue.Severity, issue.Target), new(issue.Id, issue.ArrInstance, issue.LastObserved, issue.Occurrences, issue.EvidenceJson),
                            new DateTime(cutoff, DateTimeKind.Utc), "Confirmed torrent absence from current complete native endpoint inventory", token))
                    {
                        allResolved = false;
                        break;
                    }
                }
                if (allResolved)
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM torrentarr_maintenance_state WHERE Key={row.Key} AND Data={row.Data}", token);
            }
            return true;
        }, ct);
        string KeyForHash(TorrentInfo torrent) => MaintenancePersistence.Key(clientId, torrent.Hash, Kind);
    }

    internal static bool VectorMatches(Scan scan, IReadOnlyList<TorrentFileRecord> files) => scan.Files.OrderBy(file => file.Index)
        .Select(file => (file.Index, file.Name, file.Size, file.Priority, file.Downloaded)).SequenceEqual(files.OrderBy(file => file.Index).Select(Vector));

    internal static async Task<bool> VerifyNegativeEvidenceAsync(TorrentarrDbContext db, TorrentInfo torrent, ITorrentClient client,
        Scan scan, Func<string, string> resolvePath, CancellationToken ct)
    {
        var files = await client.GetTorrentFilesAsync(torrent.Hash, ct);
        if (!TorrentInventoryService.HasUsableFiles(torrent, files)) return false;
        if (!VectorMatches(scan, files)) { await InvalidateAsync(db, torrent, scan, ct); return false; }
        foreach (var file in scan.Files.Where(file => file.Verdict == "invalid" && file.Priority > 0 && file.LocalExclusion == null && file.SharedExclusion == null))
        {
            var path = resolvePath(file.Name);
            if (file.ProbeRevision == CurrentProbeRevision && file.NativeVersion != null && SameLocalPath(path, file.LocalPath) && Version(path, file.Size) == file.LastWriteTicks
                && NativeVersion(path) == file.NativeVersion) continue;
            // Changed or unverifiable payload evidence cannot authorize cleanup. A subsequent scan may repair the receipt.
            await InvalidateAsync(db, torrent, scan, ct);
            return false;
        }
        return true;
    }

    internal static bool VerifyRejectedVersions(Scan scan, Func<string, string?> resolvePath)
    {
        var rejected = scan.Files.Where(file => file.Verdict == "invalid" && file.Priority > 0 && file.LocalExclusion == null && file.SharedExclusion == null).ToArray();
        return rejected.Length > 0 && rejected.All(file =>
        {
            var path = resolvePath(file.Name);
            return file.ProbeRevision == CurrentProbeRevision && file.NativeVersion != null && path != null && SameLocalPath(path, file.LocalPath)
                && Version(path, file.Size) == file.LastWriteTicks && NativeVersion(path) == file.NativeVersion;
        });
    }

    internal static bool VerifySourceVersion(Scan scan, string path)
    {
        var rejected = scan.Files.Where(file => file.Verdict == "invalid" && file.Priority > 0 && file.LocalExclusion == null && file.SharedExclusion == null
            && file.LocalPath != null && SameLocalPath(file.LocalPath, path));
        return rejected.All(file => file.ProbeRevision == CurrentProbeRevision && file.NativeVersion != null && Version(path, file.Size) == file.LastWriteTicks
            && NativeVersion(path) == file.NativeVersion);
    }

    private static bool SameLocalPath(string? left, string? right)
    {
        if (left == null || right == null || !Path.IsPathFullyQualified(left) || !Path.IsPathFullyQualified(right)) return false;
        try { return SafeDeletionService.OrphanReferenceComparer.Equals(Path.GetFullPath(left), Path.GetFullPath(right)); }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return false; }
    }

    private static string? NativeVersion(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (!OperatingSystem.IsLinux()) return RecycleFileIdentity.ReadVersionedIndependentFile(path);
            var mounts = FreeSpaceService.ReadLinuxStorageMounts().ToArray();
            if (SmbStorageProof.FindMount(path, mounts) is not { IsSmb: true }) return RecycleFileIdentity.ReadVersionedIndependentFile(path);
            var share = SmbStorageProof.RequireSingleShare(path, mounts);
            // File version evidence is not removal permission. Exact alias and shared-file checks remain in SafeDeletionService.
            var identity = RootHardlinkInspector.ReadOrphanIdentity(path, directory: false, includeFileChangeTime: true, smb: true);
            if (SmbStorageProof.RequireSingleShare(path, FreeSpaceService.ReadLinuxStorageMounts().ToArray()) != share) return null;
            return $"{share.Id}:{share.Device}:{identity}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    private static (int Index, string Name, long Size, int Priority, bool Downloaded) Vector(TorrentFileRecord file) =>
        (file.Index, file.Name, file.Size, file.Priority, file.Progress == 1);

    private static long? ObservedLength(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 ? file.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static long? Version(string path, long size)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length == size && (file.Attributes & FileAttributes.ReparsePoint) == 0 ? file.LastWriteTimeUtc.Ticks : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
