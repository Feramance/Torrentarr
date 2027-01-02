using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// A bounded scan can only certify the individual torrents whose link counts it actually checked.
internal static class HardlinkPreviewIssues
{
    internal const string DiagnosticCode = "hardlink-inspection-failed";
    internal const string IssueCode = "maintenance.preview." + DiagnosticCode;
    private const string SubjectType = "preview-hardlink";
    private const string AllLegacyTargetsVerified = "Recorded hardlink inspection targets verified.";

    private static string Subject(TorrentInfo torrent) => $"{torrent.Hash.ToUpperInvariant()}|{torrent.EndpointBinding?.ToUpperInvariant()}|{torrent.AddedOn}";

    private static OperationalIssueReport Report(OperationalIssue old) => new(old.Code, old.Category, old.Title, old.Impact,
        old.Remediation, old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target);

    internal static async Task ObserveAsync(MaintenancePlan preview, TorrentarrDbContext db, IOperationalIssueReporter issues,
        DateTime started, TorrentInventory? inventory, ITorrentClientRegistry? registry, CancellationToken ct, Func<bool>? operationCurrent = null)
    {
        bool IsCurrent() => operationCurrent?.Invoke() != false;
        bool CanPublish() => IsCurrent() && DateTime.UtcNow >= started;
        async Task<bool> PublishAsync(Func<Task> write)
        {
            if (!CanPublish()) return false;
            // A processing lease permits publication. Fence only the local evidence write, never native reads.
            using var admission = ConfigMutationGuard.EnterActionAdmission(ct);
            if (!CanPublish()) return false;
            await write();
            return CanPublish();
        }
        async Task<bool> ContinueAfterLegacyWriteAsync(Func<Task> write)
        {
            try { return await PublishAsync(write); }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or DbUpdateException)
            {
                // The old scope remains unconfirmed; report any new failure separately and continue independent verification.
                ct.ThrowIfCancellationRequested();
                return CanPublish();
            }
        }
        if (!IsCurrent() || !preview.Operations.Contains(MaintenanceOperation.HardlinkAudit)) return;
        var previous = await db.OperationalIssues.AsNoTracking().Where(i => i.Code == IssueCode && i.ResolvedAt == null
            && i.LastObserved < started).ToListAsync(ct);
        var clients = preview.OperationResults.Where(r => r.Operation == MaintenanceOperation.HardlinkAudit && r.State != "disabled")
            .Select(r => r.ClientInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var observation in preview.HardlinkObservations.Where(o => o.Failure != null))
        {
            var torrent = observation.Torrent;
            var clientRows = previous.Where(i => ClientIdentityQuery.Matches(i.ClientInstance, torrent.ClientInstanceId)).ToArray();
            // Refresh the existing precise legacy scope rather than counting a known member twice. The
            // observation watermark prevents an overlapping older healthy scan from clearing this new failure.
            if (!clientRows.Any(i => i.SubjectType == SubjectType && i.SubjectId == Subject(torrent)))
            {
                var represented = false;
                foreach (var old in clientRows.Where(i => i.SubjectType == "preview"
                    && KnownLegacyTargets(i)?.Contains(torrent.Hash, StringComparer.OrdinalIgnoreCase) == true
                    && LegacyFileMatches(i, observation)))
                {
                    var at = DateTime.UtcNow;
                    if (at < started) return;
                    var updated = 0;
                    if (!await ContinueAfterLegacyWriteAsync(async () => updated = await db.OperationalIssues.Where(i => i.Id == old.Id && i.ResolvedAt == null
                        && i.LastObserved == old.LastObserved && i.EvidenceJson == old.EvidenceJson)
                        .ExecuteUpdateAsync(set => set.SetProperty(i => i.LastObserved, at).SetProperty(i => i.Occurrences, i => i.Occurrences + 1), ct))) return;
                    if (updated == 1)
                    {
                        represented = true;
                        old.LastObserved = at;
                    }
                }
                if (represented) continue;
            }
            if (!await PublishAsync(() => issues.ReportAsync(new(IssueCode, "automation", observation.Failure!, observation.Failure!,
                "Check file access, library coverage, and platform hardlink inspection support.", ClientInstance: torrent.ClientInstanceId,
                SubjectType: SubjectType, SubjectId: Subject(torrent), Severity: "warning", Target: "maintenance",
                Evidence: new(Operations: [nameof(MaintenanceOperation.HardlinkAudit)], AffectedTorrents: 1,
                    TorrentHashes: [torrent.Hash], Files: [new(torrent.Hash, torrent.Name, observation.File?.ClientPath, observation.File?.LocalPath)])), ct))) return;
        }
        if (!IsCurrent() || registry == null || inventory == null) return;

        foreach (var clientName in clients)
        {
            var client = registry.GetClient(clientName);
            if (client == null || !inventory.InspectedClients.Contains(clientName)) continue;
            var oldRows = previous.Where(i => ClientIdentityQuery.Matches(i.ClientInstance, clientName)).ToArray();
            if (oldRows.Length == 0) continue;
            var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var legacyVerified = new Dictionary<string, HardlinkPreviewObservation>(StringComparer.OrdinalIgnoreCase);
            var observations = preview.HardlinkObservations.Where(o => ClientIdentityQuery.Matches(o.Torrent.ClientInstanceId, clientName)).ToArray();
            foreach (var observation in observations.Where(o => o.Failure == null))
            {
                var torrent = observation.Torrent;
                if (!oldRows.Any(i => i.SubjectId == Subject(torrent) || i.SubjectType == "preview"
                    && KnownLegacyTargets(i)?.Contains(torrent.Hash, StringComparer.OrdinalIgnoreCase) == true)) continue;
                if (!IsCurrent()) return;
                if (observations.Count(o => o.Torrent.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)) != 1) continue;
                var checkedCurrent = await VerifyCurrentAsync(client, observation, ct);
                if (!IsCurrent()) return;
                if (!checkedCurrent) continue;
                verified.Add(Subject(torrent));
                legacyVerified[torrent.Hash] = observation;
            }
            // A successful complete native list at the same endpoint can establish exact absence, unlike a filtered scan.
            if (client is RegisteredTorrentClient registered && QueueReceiptEndpointScope.Known(registered.EndpointBinding))
            {
                foreach (var old in oldRows.Where(i => i.SubjectType == SubjectType))
                {
                    var parts = old.SubjectId.Split('|');
                    if (parts.Length != 3 || !long.TryParse(parts[2], out var addedOn) || addedOn <= 0
                        || !string.Equals(parts[1], registered.EndpointBinding, StringComparison.OrdinalIgnoreCase)
                        || inventory.Torrents.Any(t => ClientIdentityQuery.Matches(t.Torrent.ClientInstanceId, clientName)
                            && t.Torrent.Hash.Equals(parts[0], StringComparison.OrdinalIgnoreCase)
                            && (t.Torrent.AddedOn <= 0 || t.Torrent.AddedOn == addedOn))) continue;
                    try
                    {
                        if (!IsCurrent()) return;
                        var current = await client.GetTorrentAsync(parts[0], ct);
                        if (!IsCurrent()) return;
                        if (current != null && (!current.Hash.Equals(parts[0], StringComparison.OrdinalIgnoreCase)
                            || current.AddedOn <= 0 || current.AddedOn == addedOn
                            || !string.Equals(current.EndpointBinding, parts[1], StringComparison.OrdinalIgnoreCase))) continue;
                        registered.RequireCurrentInventory();
                        verified.Add(old.SubjectId);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException) { }
                }
            }
            foreach (var aliases in MaintenanceCoordinator.GroupPreviewIssues(oldRows))
            {
                if (!IsCurrent()) return;
                var old = aliases[0];
                if (old.SubjectType == SubjectType)
                {
                    if (verified.Contains(old.SubjectId) && aliases.All(a => a.TryReadVerificationEvidence(out var evidence)
                        && evidence is { AffectedTorrents: 1 } && evidence.TorrentHashes is { Length: 1 } hashes
                        && string.Equals(hashes[0], old.SubjectId.Split('|')[0], StringComparison.OrdinalIgnoreCase)))
                        if (!await PublishAsync(() => issues.ResolveVerifiedAsync(Report(old), started, "Verified by hardlink inspection", ct))) return;
                    continue;
                }
                if (old.SubjectType != "preview" || !old.SubjectId.Split(',').Contains(nameof(MaintenanceOperation.HardlinkAudit))) continue;
                // Older aggregate reports have no exact native endpoint/incarnation, so only a live positive link count
                // can clear a known member; no inferred absence or sampled/malformed scope can clear the group.
                var targets = aliases.Select(KnownLegacyTargets).ToArray();
                if (targets.Any(t => t == null)) continue;
                bool LegacyVerified(OperationalIssue row, string hash) => legacyVerified.TryGetValue(hash, out var proof)
                    && LegacyFileMatches(row, proof);
                if (targets.Select((t, i) => t!.All(hash => LegacyVerified(aliases[i], hash))).All(v => v))
                {
                    if (!await PublishAsync(() => issues.ResolveVerifiedAsync(Report(old), started, "Verified by hardlink inspection", ct))) return;
                    continue;
                }
                for (var index = 0; index < aliases.Length; index++)
                {
                    var row = aliases[index];
                    var remaining = targets[index]!.Where(hash => !LegacyVerified(row, hash)).ToArray();
                    if (remaining.Length == targets[index]!.Length) continue;
                    var evidence = row.Evidence! with
                    {
                        TorrentHashes = remaining,
                        AffectedTorrents = remaining.Length,
                        Files = row.Evidence!.Files?.Where(file => file.TorrentHash != null && remaining.Contains(file.TorrentHash, StringComparer.OrdinalIgnoreCase)).ToArray(),
                        Detail = remaining.Length == 0 ? AllLegacyTargetsVerified : row.Evidence!.Detail
                    };
                    // A concurrent newer observation or another preview owns its own evidence. Never overwrite it.
                    if (!await ContinueAfterLegacyWriteAsync(() => db.OperationalIssues.Where(i => i.Id == row.Id && i.ResolvedAt == null && i.LastObserved == row.LastObserved
                        && i.EvidenceJson == row.EvidenceJson).ExecuteUpdateAsync(set => set.SetProperty(i => i.EvidenceJson,
                            JsonSerializer.Serialize(evidence)), ct))) return;
                }
            }
        }
    }

    private static bool LegacyFileMatches(OperationalIssue row, HardlinkPreviewObservation observation)
        => row.Evidence!.Files?.Where(file => string.Equals(file.TorrentHash, observation.Torrent.Hash, StringComparison.OrdinalIgnoreCase))
            .All(file => string.IsNullOrEmpty(file.ClientPath) || file.ClientPath == observation.File?.ClientPath) != false;

    private static string[]? KnownLegacyTargets(OperationalIssue row)
    {
        if (!row.TryReadVerificationEvidence(out var evidence)) return null;
        if (evidence is { AffectedTorrents: 0, TorrentHashes.Length: 0, Detail: AllLegacyTargetsVerified }) return [];
        var hashes = TorrentAutomationService.KnownAffectedHashes(evidence);
        return hashes != null && hashes.Length == evidence?.AffectedTorrents ? hashes : null;
    }

    internal static string? ReadFileIdentity(string? path)
    {
        if (path == null) return null;
        try { return RecycleFileIdentity.ReadBackupIdentity(path, directory: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task<bool> VerifyCurrentAsync(ITorrentClient client, HardlinkPreviewObservation observation, CancellationToken ct)
    {
        var expected = observation.Torrent;
        if (observation.File?.LocalPath is not { } path || observation.FileIdentity == null || expected.AddedOn <= 0
            || !expected.HasObservedCategory || !QueueReceiptEndpointScope.Known(expected.EndpointBinding)) return false;
        try
        {
            bool Matches(TorrentInfo? current) => current != null && current.AddedOn == expected.AddedOn
                && current.Hash.Equals(expected.Hash, StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.EndpointBinding, expected.EndpointBinding, StringComparison.OrdinalIgnoreCase)
                && current.SavePath == expected.SavePath && current.ContentPath == expected.ContentPath
                && current.ReportedDownloadPath == expected.ReportedDownloadPath && current.HasObservedCategory && current.Category == expected.Category
                && !current.State.Equals("moving", StringComparison.OrdinalIgnoreCase) && current.ReportedHasMetadata != false;
            if (!Matches(await client.GetTorrentAsync(expected.Hash, ct))) return false;
            var files = await client.GetTorrentFilesAsync(expected.Hash, ct);
            static (int Index, string Name, long Size, int Priority) Identity(TorrentFileRecord file) => (file.Index, file.Name, file.Size, file.Priority);
            if (!files.Select(Identity).OrderBy(f => f.Index).ThenBy(f => f.Name, StringComparer.Ordinal)
                .SequenceEqual(observation.Item.Files.Select(f => Identity(f.File)).OrderBy(f => f.Index).ThenBy(f => f.Name, StringComparer.Ordinal))) return false;
            if (!Matches(await client.GetTorrentAsync(expected.Hash, ct))) return false;
            if (client is RegisteredTorrentClient registered) registered.RequireCurrentInventory();
            return ReadFileIdentity(path) == observation.FileIdentity;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return false; }
    }
}
