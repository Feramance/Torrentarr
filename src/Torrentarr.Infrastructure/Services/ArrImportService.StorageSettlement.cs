using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    private async Task<JArray> ReadSettlementCommandsAsync(IArrImportClient client, ImportPlanReceipt receipt,
        IEnumerable<ImportPlanFile> candidates, CancellationToken ct)
    {
        var files = candidates.ToArray();
        // If the positive response was recorded in the activity ledger but publication of the
        // plan's CommandId failed, recover only that exact accepted submission, never by guessing.
        foreach (var group in files.Where(file => file.SubmissionId != null).GroupBy(file => file.SubmissionId!)
            .Where(group => group.Any(file => file.CommandId == null)))
        {
            var first = group.First();
            if (first.SubmittedAt <= 0 || group.Any(file => file.SubmittedAt != first.SubmittedAt)) continue;
            var matches = await _dbContext.ArrActivityOperations.AsNoTracking().Where(operation => operation.SubmissionId == group.Key
                && operation.Instance == receipt.Instance && operation.Server == receipt.Server && operation.Type == receipt.Type
                && operation.Kind == "import" && operation.SubmittedAt == first.SubmittedAt && operation.CommandId > 0).Take(2).ToArrayAsync(ct);
            if (matches is [var witness] && ExactImportWitness(witness, receipt)
                && group.All(file => file.CommandId == null || file.CommandId == witness.CommandId))
                foreach (var file in group) file.CommandId = witness.CommandId;
        }
        var commands = await client.ReadImportAsync("command", ct) as JArray ?? throw new IOException("Invalid import command evidence.");
        var listedIds = commands.OfType<JObject>().Select(command => command.Value<int?>("id")).ToHashSet();
        var missing = files.Select(file => file.CommandId).OfType<int>().Where(id => id > 0 && !listedIds.Contains(id)).Distinct().Order().ToArray();
        var cursorKey = MaintenancePersistence.Key(receipt.Client, receipt.Hash, "import-settlement-command-cursor");
        string? original = null;
        if (missing.Length > 4)
        {
            var cursor = SharedStorageGuard.ReadRecoveryCursor(_dbContext, cursorKey, out original);
            if (int.TryParse(cursor, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var last))
                missing = missing.Where(id => id > last).Concat(missing.Where(id => id <= last)).ToArray();
        }
        foreach (var id in missing.Take(4))
        {
            if (missing.Length > 4)
            {
                if (!MaintenancePersistence.TryCommitInspectionCursor(_dbContext, cursorKey, original, id.ToString(System.Globalization.CultureInfo.InvariantCulture))) break;
                original = MaintenancePersistence.ReadRaw(_dbContext, cursorKey);
            }
            try
            {
                if (await client.ReadImportAsync($"command/{id}", ct) is JObject command && command.Value<int?>("id") == id)
                    commands.Add(command);
            }
            catch (ArrApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        }
        return commands;
    }

    private static bool ExactImportWitness(ArrActivityOperation witness, ImportPlanReceipt receipt)
        => witness.Instance == receipt.Instance && witness.Server == receipt.Server && witness.Kind == "import"
            && HashMatches(witness.DownloadId, receipt.Hash) && witness.ClientInstance == receipt.Client
            && witness.TorrentAddedOn == receipt.AddedOn && witness.ClientEndpointBinding == receipt.ClientEndpointBinding
            && !witness.IdentityConflict;

    private async Task SettleImportSourcesAsync(TorrentInfo torrent, ImportPlanReceipt receipt, ArrInstanceConfig arr,
        IArrImportClient client, JArray commands, JArray history, DateTimeOffset historyObservedAt, CancellationToken ct,
        string? originalCategory = null)
    {
        var groups = receipt.Files.Where(file => file.SubmissionId != null && file.DispatchMode is "move" or "auto")
            .GroupBy(file => file.SubmissionId!).Where(group => group.Any(file => file.StorageSettlementVersion != 2)
                && group.All(file => file.State is "confirmed" or "failed") && SharedStorageGuard.HasActiveImportSource(_dbContext, group.Key)).Select(group => group.ToArray()).ToArray();
        if (groups.Length == 0) return;
        var observedAt = _rescueClock.GetUtcNow();
        var ids = groups.SelectMany(group => group.Select(file => file.CommandId)).OfType<int>().Where(id => id > 0).Distinct().ToArray();
        var peers = ArrCommandIncarnation.PeerSettings(_config, arr);
        var actual = await _dbContext.ArrActivityOperations.AsNoTracking().Where(operation => operation.Type == receipt.Type
            && operation.Server == receipt.Server && operation.Instance == receipt.Instance && ids.Contains(operation.CommandId)).ToArrayAsync(ct);
        var known = ArrCommandIncarnation.NormalizeKnown(actual.Concat(await ArrActivityCollector.ReadKnownIncarnationsAsync(_dbContext, ids,
            [receipt.Instance], arr, ct, peers: peers))).ToLookup(operation => operation.CommandId);
        foreach (var files in groups)
        {
            var first = files[0];
            if (first.CommandId is not > 0 || first.SubmittedAt <= 0 || files.Any(file => file.CommandId != first.CommandId
                || file.SubmittedAt != first.SubmittedAt || file.DispatchMode != first.DispatchMode)) continue;
            var matches = commands.OfType<JObject>().Where(command => command.Value<int?>("id") == first.CommandId).Take(2).ToArray();
            if (matches.Length != 1) continue;
            var command = matches[0];
            if (!string.Equals(command.Value<string>("name"), "ManualImport", StringComparison.OrdinalIgnoreCase)
                || command.Value<string>("status")?.ToLowerInvariant() is not ("completed" or "failed" or "aborted" or "cancelled" or "canceled")
                || command["body"] is not JObject body || !string.Equals(body.Value<string>("importMode"), first.DispatchMode, StringComparison.OrdinalIgnoreCase)
                || body["files"] is not JArray submitted || submitted.Count != files.Length
                || ArrActivityCollector.ImportEvidenceTime(command["queued"]) is not { } queued
                || ArrActivityCollector.ImportEvidenceTime(command["started"]) is not { } start || start < queued
                || ArrActivityCollector.ImportEvidenceTime(command["ended"]) is not { } end || end < start || end > observedAt
                || queued.ToUnixTimeSeconds() < first.SubmittedAt) continue;
            var paths = files.Select(file => QueuePayloadPath(file.Path)).ToHashSet();
            if (paths.Contains(null) || paths.Count != files.Length || submitted.Any(item => item is not JObject file
                    || !HashMatches(file.Value<string>("downloadId"), receipt.Hash))
                || !paths.SetEquals(submitted.OfType<JObject>().Select(file => QueuePayloadPath(file.Value<string>("path"))))) continue;

            var witness = ArrCommandIncarnation.MatchSubmission(actual, first.CommandId.Value, first.SubmittedAt, first.SubmissionId);
            var witnesses = known[first.CommandId.Value].ToArray();
            var normalized = ArrCommandIncarnation.MatchSubmission(witnesses, first.CommandId.Value, first.SubmittedAt, first.SubmissionId);
            if (witness == null || normalized == null || !ExactImportWitness(witness, receipt) || !ExactImportWitness(normalized, receipt)
                || !ArrCommandIncarnation.CompatibleEvidence(witness, normalized)) continue;
            normalized.NativeQueuedAt ??= witness.NativeQueuedAt;
            normalized.ReusedCommandId |= witness.ReusedCommandId;
            if (!ArrCommandIncarnation.CanObserve(normalized, command, witnesses)) continue;

            var historyConfirmed = files.Where(file => file.MediaIds.Length > 0 && file.MediaIds.All(id => history.OfType<JObject>().Any(item =>
                ArrActivityCollector.ImportEvidenceTime(item["date"]) is { } time && time >= start && time <= end
                && ConfirmsImportFile(item, new ArrActivityOperation
                {
                    Type = receipt.Type,
                    DownloadId = receipt.Hash,
                    SubmittedAt = Math.Max(file.SubmittedAt, file.HistoryNotBefore)
                }, file, id, historyObservedAt)))).ToHashSet();
            if (files.Any(file => file.State == "confirmed" && !historyConfirmed.Contains(file))) continue;
            var moved = historyConfirmed.Where(file => ArrVerifiedMove(receipt, file, commands, history, historyObservedAt, observedAt)).ToHashSet();
            var original = files.Select(file => (File: file, file.NativeOwnedPath, file.MoveSourceConfirmed)).ToArray();
            var proof = await ReadImportPayloadProofAsync(torrent, receipt, ct, moved, [], settlementFiles: files, originalCategory: originalCategory);
            if (proof != ImportPayloadProof.Matches || await HasUnfinishedImportCommandAsync(client, torrent.Hash, ct))
            {
                foreach (var entry in original)
                {
                    entry.File.NativeOwnedPath = entry.NativeOwnedPath;
                    entry.File.MoveSourceConfirmed = entry.MoveSourceConfirmed;
                }
                continue;
            }
            foreach (var file in files)
            {
                if (historyConfirmed.Contains(file))
                {
                    file.State = "confirmed";
                    file.Reason = "Arr history confirmed this file's media import.";
                }
                file.StorageDispatchSettled = true;
                file.StorageSettlementVersion = 2;
            }
        }
    }
}
