using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;

namespace Torrentarr.Infrastructure.Services;

internal sealed record FailedTorrentReceipt(long AddedOn, string Server, string ClientHost, string OwnerCategory, string Source,
    string Destination, string SavePath, string ContentPath, string Stage, int[] QueueIds,
    bool Blocklist, bool Replace, SearchCandidate[] Candidates, int[]? AttemptedQueueIds = null, int[]? ConfirmedQueueIds = null, Dictionary<int, string>? QueueEvidence = null, string? ActionId = null,
    bool UnregisteredDownload = false, bool ConfiguredQueueRejection = false, string? NativeEndpointBinding = null)
{
    internal static string Key(TorrentInfo torrent) => QueueReceiptEndpointScope.Key(torrent, "failed-parking");

    internal static IQueryable<Database.Models.MaintenanceState> Rows(TorrentarrDbContext db, TorrentInfo torrent)
    {
        var legacy = QueueReceiptEndpointScope.LegacyKey(torrent, "failed-parking");
        var prefix = QueueReceiptEndpointScope.ScopedPrefix(torrent);
        return db.MaintenanceState.AsNoTracking().Where(row => row.Key == legacy
            || row.Key.StartsWith(prefix) && row.Key.EndsWith("|failed-parking"));
    }

    internal static IEnumerable<(string Key, string Data, FailedTorrentReceipt Receipt)> Applicable(
        IEnumerable<Database.Models.MaintenanceState> rows, TorrentInfo torrent) => rows
        .Select(row => (row.Key, row.Data, Receipt: Parse(row.Data, row.Key)))
        .Where(row => !QueueReceiptEndpointScope.Different(row.Receipt.NativeEndpointBinding, torrent));

    internal static FailedTorrentReceipt Parse(string raw, string? key = null)
    {
        var value = JsonConvert.DeserializeObject<FailedTorrentReceipt>(raw);
        if (value == null || value.AddedOn <= 0 || string.IsNullOrEmpty(value.Server) || string.IsNullOrEmpty(value.ClientHost)
            || string.IsNullOrEmpty(value.OwnerCategory) || string.IsNullOrEmpty(value.Source) || string.IsNullOrEmpty(value.Destination)
            || string.IsNullOrEmpty(value.SavePath) || string.IsNullOrEmpty(value.ContentPath)
            || value.Stage is not ("moving" or "queue" or "done") || value.QueueIds == null || value.Candidates == null
            || value.NativeEndpointBinding != null && !QueueReceiptEndpointScope.Known(value.NativeEndpointBinding)
            || key != null && !QueueReceiptEndpointScope.KeyMatches(key, value.NativeEndpointBinding))
            throw new InvalidDataException("Failed torrent routing receipt is incomplete.");
        return value;
    }

    internal static bool BlocksRemoval(TorrentarrDbContext db, TorrentInfo torrent)
    {
        try
        {
            return Applicable(Rows(db, torrent).AsEnumerable(), torrent).Any(row =>
                row.Receipt.Stage != "done" || torrent.AddedOn <= 0 || row.Receipt.AddedOn == torrent.AddedOn);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return true; }
    }
}

public partial class ArrImportService
{
    private sealed record ParkingQueueRow(int Id, string? Hash, string? OutputPath, SearchCandidate[] Candidates,
        string? DownloadClient, int? VerifiedClientId = null, bool CrossMounted = false,
        string? Status = null, string? TrackedStatus = null, string? State = null, List<StatusMessage>? Messages = null);
    private sealed record ParkingQueue(IArrActivityClient Adapter, Func<CancellationToken, Task<ParkingQueueRow[]>> Read,
        Func<int, bool, CancellationToken, Task<bool>> Remove) : IDisposable
    {
        public void Dispose() => Adapter.Dispose();
    }

    internal static bool CanDeferParkingIssue(TorrentarrDbContext db, TorrentInfo torrent)
    {
        if (TorrentStateCommands.PendingCommand(db, torrent)?.Kind == TorrentStateCommands.Park) return false;
        try
        {
            return FailedTorrentReceipt.Applicable(FailedTorrentReceipt.Rows(db, torrent).AsEnumerable(), torrent)
                .Where(row => row.Receipt.Stage != "done" || torrent.AddedOn <= 0 || row.Receipt.AddedOn == torrent.AddedOn)
                .All(row => (!QueueReceiptEndpointScope.Known(torrent.EndpointBinding) || QueueReceiptEndpointScope.Known(row.Receipt.NativeEndpointBinding))
                    && (row.Receipt.Stage == "done" || row.Receipt.Stage == "moving" && row.Receipt.QueueEvidence != null
                        && row.Receipt.AttemptedQueueIds is not { Length: > 0 } && row.Receipt.ConfirmedQueueIds is not { Length: > 0 }));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return false; }
    }

    public Task ParkFailedTorrentAsync(TorrentInfo expected, string category, bool blocklist, bool replace,
        CancellationToken ct = default) => ParkFailedTorrentAsync(expected, category, blocklist, replace, TorrentRemovalIntent.RejectedByAllowlist, ct);

    public Task ParkFailedTorrentAsync(TorrentInfo expected, string category, bool blocklist, bool replace,
        TorrentRemovalIntent intent, CancellationToken ct = default) =>
        ParkFailedTorrentWithProofAsync(expected, category, blocklist, replace, intent, ct);

    private async Task ParkFailedTorrentWithProofAsync(TorrentInfo expected, string category, bool blocklist, bool replace,
        TorrentRemovalIntent intent, CancellationToken ct, Func<CancellationToken, Task<bool>>? verify = null)
    {
        if (expected.IsAutomationExcluded()) return;
        using var snapshot = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr) || !FailedTorrentRouting.Enabled(arr)) return;
        var issue = ParkingIssue(instance, expected.ClientInstanceId, expected.Hash);
        using var timeout = _config.BeginCycle(ct, SharedStorageGuard.ActionBudget(_config, _qbitManager, expected.ClientInstanceId, TimeSpan.FromSeconds(20)));
        var token = timeout.Token;
        try
        {
            var settings = _config.GetTorrentClient(expected.ClientInstanceId);
            var client = _qbitManager.GetClient(expected.ClientInstanceId);
            var destination = arr.Torrent.FailedTorrentDestinations.SingleOrDefault(row =>
                row.Client.Equals(expected.ClientInstanceId, StringComparison.OrdinalIgnoreCase))?.Category;
            if (!_dbContext.Database.IsSqlite() || settings == null || !FailedTorrentRouting.InScope(settings)
                || client == null || !client.Capabilities.Categories || !client.Capabilities.AutomaticManagement)
                throw new IOException("A supported, connected qBittorrent client and durable database are required.");
            if (string.IsNullOrWhiteSpace(destination)) throw new IOException("No destination is configured for this client.");
            if (FailedTorrentRouting.DestinationError(_config, arr, expected.ClientInstanceId, destination) is { } invalid)
                throw new IOException(invalid);
            if (ImportRescueReceipt.BlocksRemoval(_dbContext, expected, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: verify != null))
                throw new IOException("An import rescue already owns this download.");

            if (verify != null && !await verify(token)) return;
            using var queue = OpenParkingQueue(arr);
            var current = await ReadParkingTorrentAsync(expected.ClientInstanceId, expected.Hash, token);
            if (!SameParkingPayload(expected, current) || expected.EndpointBinding != current!.EndpointBinding
                || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, current))
                throw new IOException("The source torrent, its processing route, or its payload changed.");
            if (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current!))
                return;
            if (!SeedingService.SameRemovalCandidate(expected, current!))
                throw new IOException("The source torrent, its processing route, or its payload changed.");
            Task RecordRoutineProtectionWaitAsync() => WorkerHistory.RecordAsync(new()
            {
                Type = "torrent-removal",
                SubjectType = "torrent",
                SubjectId = expected.Hash,
                ClientInstance = expected.ClientInstanceId,
                Outcome = "waiting",
                Summary = "Arr rejection parking deferred until HnR clearance"
            });
            async Task<bool> AllowsParkingAsync(TorrentInfo item, bool unregistered) => _seedingService != null && (unregistered
                ? (await _seedingService.EvaluateRemovalAsync(item, TorrentRemovalIntent.UnregisteredDownload, token))?.Allowed == true
                : await _seedingService.HnrAllowsDeleteAsync(item, "failed torrent parking", token));
            if (!await AllowsParkingAsync(current!, intent == TorrentRemovalIntent.UnregisteredDownload))
            {
                if (verify != null && _seedingService != null)
                {
                    await RecordRoutineProtectionWaitAsync();
                    return;
                }
                throw new IOException("HnR obligations must clear before moving a torrent out of its monitored category.");
            }
            var categories = await client.GetCategoriesAsync(token);
            if (!categories.Keys.Contains(destination, StringComparer.Ordinal))
                throw new IOException("The configured destination does not exist on this client.");
            var key = FailedTorrentReceipt.Key(expected);
            var rows = await FailedTorrentReceipt.Rows(_dbContext, expected).ToListAsync(token);
            var applicable = FailedTorrentReceipt.Applicable(rows, expected)
                .Where(row => row.Receipt.Stage != "done" || row.Receipt.AddedOn == expected.AddedOn).ToArray();
            if (applicable.Length > 1) throw new IOException("Multiple unresolved move receipts require verification.");
            var previous = applicable.Length == 1 ? applicable[0].Data : await ReadParkingReceiptAsync(key, token);
            var receipt = applicable.Length == 1 ? applicable[0].Receipt : previous == null ? null : FailedTorrentReceipt.Parse(previous, key);
            if (applicable.Length == 1) key = applicable[0].Key;
            var server = ArrActivityTracking.ServerKey(arr);
            var ownerCategory = CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant();
            var clientHost = ParkingClientIdentity(settings);
            if (receipt != null && !ParkingReceiptEndpointMatches(receipt, current!, settings))
                throw new IOException("An earlier move has unverified torrent-client endpoint evidence.");
            if (receipt != null && previous != null && receipt.NativeEndpointBinding == null
                && QueueReceiptEndpointScope.Known(current!.EndpointBinding))
            {
                receipt = receipt with { NativeEndpointBinding = current.EndpointBinding };
                if (!await StoreParkingAsync(key, receipt, previous, token)) return;
                previous = JsonConvert.SerializeObject(receipt);
            }
            if (receipt != null && receipt.AddedOn == expected.AddedOn && receipt.Stage == "done") return;
            if (receipt != null && receipt.Stage != "done" && (receipt.AddedOn != expected.AddedOn
                || receipt.Server != server || receipt.OwnerCategory != ownerCategory || receipt.Source != expected.Category
                || receipt.ConfiguredQueueRejection != (verify != null)
                || receipt.Destination != destination || receipt.SavePath != current!.SavePath
                || receipt.ContentPath != current.ContentPath))
                throw new IOException("An earlier move has unresolved or changed evidence.");
            var legacyMove = receipt is { Stage: "moving", QueueEvidence: null };
            var freshMove = receipt == null || receipt.Stage == "done";
            if (receipt == null || receipt.Stage == "done" || legacyMove)
            {
                if (legacyMove && (receipt!.AttemptedQueueIds is { Length: > 0 } || receipt.ConfirmedQueueIds is { Length: > 0 }))
                    throw new IOException("An older move has an uncertain Arr outcome and requires review.");
                var (matches, _, otherRows) = await ReadAttributedQueueAsync(queue, current!, removed: false, token);
                var queueIds = matches.Select(row => row.Id).ToArray();
                if (otherRows || matches.Length == 0 || queueIds.Any(id => id <= 0) || queueIds.Distinct().Count() != matches.Length
                    || legacyMove && !queueIds.ToHashSet().SetEquals(receipt!.QueueIds)
                    || OtherEndpointHasUnconfirmedQueueRows(expected, server, queueIds))
                    throw new IOException("The Arr queue entries for this move could not be verified.");
                if (legacyMove)
                {
                    blocklist = receipt!.Blocklist;
                    replace = receipt.Replace;
                }
                if (blocklist && replace && matches.Any(row => row.Candidates.Length == 0))
                    throw new IOException("Replacement requires verified Arr media identity.");
                receipt = new(expected.AddedOn, server, clientHost, ownerCategory, expected.Category, destination, current!.SavePath, current.ContentPath,
                    "moving", queueIds, blocklist, blocklist && replace,
                    matches.SelectMany(row => row.Candidates).DistinctBy(candidate => candidate.ArrId).ToArray(),
                    QueueEvidence: matches.ToDictionary(row => row.Id, QueueRowEvidence), ActionId: Guid.NewGuid().ToString("N"),
                    UnregisteredDownload: intent == TorrentRemovalIntent.UnregisteredDownload, ConfiguredQueueRejection: verify != null,
                    NativeEndpointBinding: QueueReceiptEndpointScope.Known(current.EndpointBinding) ? current.EndpointBinding : null);
                await using var claim = await _dbContext.Database.BeginTransactionAsync(token);
                if (ImportRescueReceipt.BlocksRemoval(_dbContext, expected, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: verify != null)
                    || !await StoreParkingAsync(key, receipt, previous, token)) return;
                await claim.CommitAsync(token);
            }
            if (receipt.Stage != "moving") throw new IOException("The category no longer agrees with the saved move.");
            var moveClaim = freshMove || legacyMove ? JsonConvert.SerializeObject(receipt) : previous!;
            if (!_config.IsOperationCurrent()) return;
            // Re-read after recording the intent. A manually managed torrent retains its storage path on category change.
            current = await ReadParkingTorrentAsync(expected.ClientInstanceId, expected.Hash, token);
            if (!SameParkingPayload(expected, current) || current!.Category != receipt.Source)
                throw new IOException("The torrent changed before the category update.");
            if (FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current)) return;
            if (!SeedingService.SameRemovalCandidate(expected, current))
                throw new IOException("The torrent changed before the category update.");
            if (!await AllowsParkingAsync(current!, receipt.UnregisteredDownload || intent == TorrentRemovalIntent.UnregisteredDownload))
            {
                if (verify != null && _seedingService != null)
                {
                    await RecordRoutineProtectionWaitAsync();
                    return;
                }
                throw new IOException("HnR clearance changed before the category update; preserving the source category.");
            }
            if (verify != null && !await verify(token)) return;
            if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()) return;
            var command = TorrentStateCommands.TryDispatch(_dbContext, current!, TorrentStateCommands.Park, destination);
            if (command == null) return;
            var projection = new SharedStorageGuard.ProjectionTicket(command.Receipt.ActionId, "placement", destination);
            var projectionOutcome = "not-dispatched";
            using var failure = FailureObservation.Begin();
            bool accepted;
            var dispatched = false;
            try
            {
                // The command claim can wait behind a database writer. Recheck protection and
                // the exact original target after admission, including after the asynchronous proof.
                var parkingIntent = receipt.UnregisteredDownload ? TorrentRemovalIntent.UnregisteredDownload : intent;
                var final = await ReadParkingTorrentAsync(expected.ClientInstanceId, expected.Hash, token);
                if (final == null || !await SharedStorageGuard.VerifyPlacementAsync(_dbContext, _config, _qbitManager, client, final, destination, token, projection)) return;
                final = await ReadParkingTorrentAsync(expected.ClientInstanceId, expected.Hash, token);
                if (!SameParkingPayload(expected, final) || !SeedingService.SameRemovalCandidate(current!, final!)
                    || verify != null && !await verify(token)
                    || !await AllowsParkingAsync(final!, parkingIntent == TorrentRemovalIntent.UnregisteredDownload)) return;
                final = await SeedingService.ReadRemovalTargetAsync(_config, _qbitManager, client, final!, parkingIntent,
                    registrationLossRetirement: false, token);
                if (final == null || !SameParkingPayload(expected, final) || final.Category != receipt.Source
                    || !CategoryRoutingHelper.MatchesArrProcessingRoute(_config, arr, final)
                    || FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, final)
                    || SharedStorageGuard.IsShared(_dbContext, final)
                    || MaintenanceRecovery.HasPendingRecheck(_dbContext, final)
                    || ImportRescueReceipt.BlocksRemoval(_dbContext, final, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: verify != null)
                    || TorrentStateCommands.PendingCommand(_dbContext, final) != command.Receipt
                    || MaintenancePersistence.ReadRaw(_dbContext, key)
                        != moveClaim
                    || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                    || !ReferenceEquals(_qbitManager.GetClient(expected.ClientInstanceId), client)) return;
                token.ThrowIfCancellationRequested();
                dispatched = true;
                projectionOutcome = "uncertain";
                accepted = await client.SetCategoryAsync([expected.Hash], destination, token);
                projectionOutcome = accepted ? "accepted" : TorrentStateCommands.IsDefinitiveRejection(failure.Failure) ? "rejected" : "uncertain";
            }
            catch (Exception ex)
            {
                if (ex is MutationNotDispatchedException) { dispatched = false; projectionOutcome = "not-dispatched"; }
                else if (dispatched) TorrentStateCommands.RecordOutcome(_dbContext, command, "uncertain");
                throw;
            }
            finally
            {
                try
                {
                    if (!dispatched)
                    {
                        // Only this positively unsent command can abandon its newly staged move.
                        // Never erase a previous moving/queue receipt with unknown external effects.
                        await using var release = await _dbContext.Database.BeginTransactionAsync(CancellationToken.None);
                        if (TorrentStateCommands.TryRecordOutcome(_dbContext, command, "not-dispatched") != null && freshMove)
                            await MaintenancePersistence.FinishClaimAsync(_dbContext, key, moveClaim, previous);
                        await release.CommitAsync(CancellationToken.None);
                    }
                }
                finally { await SharedStorageGuard.FinishProjectionSafelyAsync(_dbContext, projection, projectionOutcome); }
            }
            TorrentStateCommands.RecordOutcome(_dbContext, command, accepted ? "awaiting-observation"
                : TorrentStateCommands.IsDefinitiveRejection(failure.Failure) ? "rejected" : "uncertain");
            if (!accepted) throw new IOException("The client did not confirm the category update.");
            await FinishParkingAsync(key, instance, arr, expected.ClientInstanceId, expected.Hash, receipt, queue, token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            if (_issues != null) await _issues.ReportAsync(issue.WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "failed torrent routing")), ct);
            _logger.LogWarning("Failed torrent category operation held for {Client}/{Hash}: {Reason}",
                expected.ClientInstanceId, expected.Hash, DiagnosticText.Error(ex));
        }
    }

    public async Task ReconcileFailedTorrentMovesAsync(string category, CancellationToken ct = default)
    {
        if (!_dbContext.Database.IsSqlite()) return;
        using var snapshot = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var instance = CategoryRoutingHelper.FindArrForProcessingCategory(_config, category);
        if (instance == null || !_config.ArrInstances.TryGetValue(instance, out var arr)) return;
        var server = ArrActivityTracking.ServerKey(arr);
        var ownerCategory = CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant();
        var cursorKey = MaintenancePersistence.Key("", "", $"cursor:failed-parking:{server}:{ownerCategory}");
        var cursor = MaintenancePersistence.Read<ScanCursor>(_dbContext, cursorKey);
        var rows = await _dbContext.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE substr(Key, -15) = '|failed-parking'
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Server') END = {server}
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.OwnerCategory') END = {ownerCategory}
                AND CASE WHEN json_valid(Data) THEN json_extract(Data, '$.Stage') END IN ('moving', 'queue')
            ORDER BY CASE WHEN Key > {cursor.Position} THEN 0 ELSE 1 END, Key
            LIMIT 50
            """).AsNoTracking().ToListAsync(ct);
        using var budget = _config.BeginCycle(ct, TimeSpan.FromSeconds(30));
        foreach (var row in rows)
        {
            if (budget.IsCancellationRequested || !_config.IsOperationCurrent()) break;
            cursor.Position = row.Key;
            var separator = row.Key.IndexOf('|');
            if (separator <= 0 || row.Key.Length <= separator + 16) continue;
            var clientId = _config.GetAllTorrentClients().Keys.FirstOrDefault(id =>
                id.Equals(row.Key[..separator], StringComparison.OrdinalIgnoreCase)) ?? row.Key[..separator];
            var hashEnd = row.Key.IndexOf('|', separator + 1);
            if (hashEnd <= separator + 1) continue;
            var hash = row.Key[(separator + 1)..hashEnd].ToLowerInvariant();
            try
            {
                var receipt = FailedTorrentReceipt.Parse(row.Data, row.Key);
                var observedAt = DateTime.UtcNow.Ticks;
                var current = await ReadParkingTorrentAsync(clientId, hash, budget.Token);
                if (current?.IsAutomationExcluded() == true || receipt.Stage == "moving" && current?.Category == receipt.Source) continue;
                if (current == null || QueueReceiptEndpointScope.Different(receipt.NativeEndpointBinding, current)) continue;
                TorrentStateCommands.Reconcile(_dbContext, current, observedAt, TorrentStateCommands.Park);
                using var queue = OpenParkingQueue(arr);
                await FinishParkingAsync(row.Key, instance, arr, clientId, current.Hash, receipt, queue, budget.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_issues != null)
                    await _issues.ReportAsync(ParkingIssue(instance, clientId, hash).WithEvidence(DiagnosticText.Error(ex)).WithFailure(DatabaseFailureDiagnostics.FromException(ex, "Arr", "failed torrent routing")), ct);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (rows.Count > 0 && _config.Revision == _config.LatestRevision)
            MaintenancePersistence.Write(_dbContext, cursorKey, cursor);
    }

    private async Task FinishParkingAsync(string key, string instance, ArrInstanceConfig arr, string clientId, string hash,
        FailedTorrentReceipt receipt, ParkingQueue queue, CancellationToken ct)
    {
        var expected = new TorrentInfo
        {
            Hash = hash,
            ClientInstanceId = clientId,
            AddedOn = receipt.AddedOn,
            SavePath = receipt.SavePath,
            ContentPath = receipt.ContentPath,
            EndpointBinding = receipt.NativeEndpointBinding
        };
        var observedAt = DateTime.UtcNow.Ticks;
        var current = await ReadParkingTorrentAsync(clientId, hash, ct);
        if (current != null && (current.IsAutomationExcluded() || FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, current))) return;
        if (current != null) TorrentStateCommands.Reconcile(_dbContext, current, observedAt, TorrentStateCommands.Park);
        var settings = _config.GetTorrentClient(clientId);
        if (!SameParkingPayload(expected, current) || current!.Category != receipt.Destination
            || settings == null || !ParkingReceiptEndpointMatches(receipt, current!, settings)
            || FailedTorrentRouting.DestinationError(_config, arr, clientId, receipt.Destination) != null
            || ImportRescueReceipt.BlocksRemoval(_dbContext, current!, TorrentRemovalIntent.RejectedByAllowlist, configuredQueueRejection: receipt.ConfiguredQueueRejection))
            throw new IOException("The moved torrent's identity, processing route or retained payload could not be verified.");
        var raw = await ReadParkingReceiptAsync(key, ct) ?? throw new IOException("The move receipt disappeared.");
        var saved = FailedTorrentReceipt.Parse(raw, key);
        if (saved.Stage == "done") return;
        if (saved.QueueEvidence == null)
            throw new IOException("An older move has no verified Arr queue evidence and requires review.");
        if (!ParkingReceiptEndpointMatches(saved, current!, settings)
            || saved.AddedOn != receipt.AddedOn || saved.Source != receipt.Source
            || saved.Destination != receipt.Destination || saved.Server != receipt.Server
            || saved.ConfiguredQueueRejection != receipt.ConfiguredQueueRejection
            || saved.OwnerCategory != CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant())
            throw new IOException("The move receipt changed.");
        receipt = saved;
        if (receipt.Stage == "moving" || receipt.NativeEndpointBinding == null && QueueReceiptEndpointScope.Known(current!.EndpointBinding))
        {
            receipt = receipt with
            {
                Stage = "queue",
                NativeEndpointBinding = QueueReceiptEndpointScope.Known(current!.EndpointBinding)
                ? current.EndpointBinding : null,
                AttemptedQueueIds = receipt.Stage == "moving" ? receipt.AttemptedQueueIds ?? [] : receipt.AttemptedQueueIds
            };
            if (!await StoreParkingAsync(key, receipt, raw, ct)) return;
            raw = JsonConvert.SerializeObject(receipt);
        }
        var parkedClient = _qbitManager.GetClient(clientId) ?? throw new IOException("The retained torrent client is unavailable.");
        var parkedTarget = new TorrentInfo
        {
            Hash = hash,
            ClientInstanceId = clientId,
            AddedOn = receipt.AddedOn,
            Category = receipt.Destination,
            SavePath = receipt.SavePath,
            ContentPath = receipt.ContentPath,
            EndpointBinding = current!.EndpointBinding
        };
        bool ParkedTargetAllowed(TorrentInfo? live) => SameParkingPayload(parkedTarget, live)
            && live!.Category == receipt.Destination && _config.IsOperationCurrent() && !ConfigMutationGuard.IsRenamePending()
            && ReferenceEquals(_qbitManager.GetClient(clientId), parkedClient)
            && _config.GetTorrentClient(clientId) is { } configured && FailedTorrentRouting.InScope(configured)
            && ParkingReceiptEndpointMatches(receipt, live, configured)
            && ArrActivityTracking.ServerKey(arr) == receipt.Server
            && CategoryPathHelper.NormalizeCategory(arr.Category).ToUpperInvariant() == receipt.OwnerCategory
            && FailedTorrentRouting.DestinationError(_config, arr, clientId, receipt.Destination) == null
            && !FreeSpacePauseGuard.IsOwnedOrMarked(_dbContext, live)
            && !MaintenanceRecovery.HasPendingRecheck(_dbContext, live)
            && !ImportRescueReceipt.BlocksRemoval(_dbContext, live, TorrentRemovalIntent.RejectedByAllowlist,
                configuredQueueRejection: receipt.ConfiguredQueueRejection);

        // The persisted uppercase owner is only a lookup key. New actions still need
        // exact native source ownership; observing a previous outcome does not.
        bool SourceStillOwned() => CategoryRoutingHelper.MatchesArrCategoryRoute(_config, arr, receipt.Source, clientId);

        async Task<(ParkingQueueRow[] Rows, TorrentInfo? Live)> ReadVerifiedRowsAsync()
        {
            var (rows, live, otherRows) = await ReadAttributedQueueAsync(queue, parkedTarget, removed: false, ct);
            if (!ParkedTargetAllowed(live)) return ([], null);
            if (otherRows || rows.Any(row => row.Id <= 0) || rows.Select(row => row.Id).Distinct().Count() != rows.Length
                || receipt.QueueEvidence == null || rows.Any(row =>
                    !receipt.QueueEvidence.TryGetValue(row.Id, out var savedRow) || !MatchesQueueRowEvidence(row, savedRow))
                || rows.Any(row => receipt.ConfirmedQueueIds?.Contains(row.Id) == true)
                || OtherEndpointHasUnconfirmedQueueRows(parkedTarget, receipt.Server, rows.Select(row => row.Id)))
                throw new IOException("Arr queue identity could not be verified after the move.");
            return (rows, live);
        }

        Task<bool> ConfiguredRejectionStillValidAsync(TorrentInfo live, ParkingQueueRow[] matches)
            => !receipt.ConfiguredQueueRejection ? Task.FromResult(true) : VerifyConfiguredRejectionAsync(live, matches);

        async Task<bool> VerifyConfiguredRejectionAsync(TorrentInfo live, ParkingQueueRow[] matches) =>
            !arr.Torrent.RescueBlockedImports && !HasUnsettledQueueRejectionImport(live)
            && matches.All(row => IsConfiguredQueueRejection(arr, row)) && await IsImportInactiveAsync(_config, arr, live, ct, registry: _qbitManager)
            && await ConfirmedImportStillAllowsRemovalAsync(_dbContext, parkedClient, _config, live, ct, _sharedFilters,
                _qbitManager, configuredQueueRejection: true, originalCategory: receipt.Source)
            && await ReconciledQueueRejectionHistoryStillClearAsync(arr, live, matches.Select(row => row.OutputPath), ct);

        static bool SameRows(ParkingQueueRow[] before, ParkingQueueRow[] after)
        {
            if (before.Length != after.Length) return false;
            var evidence = before.ToDictionary(row => row.Id);
            return after.All(row => evidence.TryGetValue(row.Id, out var old)
                && QueueRowEvidence(row) == QueueRowEvidence(old)
                && QueuePayloadPath(row.OutputPath) == QueuePayloadPath(old.OutputPath)
                && row.Status == old.Status && row.TrackedStatus == old.TrackedStatus && row.State == old.State);
        }

        while (true)
        {
            var (matches, liveTorrent) = await ReadVerifiedRowsAsync();
            if (liveTorrent == null) return;
            // Older queue-only receipts had no sent/unsent journal. Only verified
            // absence of every original row can reconcile such a receipt safely.
            if (!receipt.Blocklist && receipt.AttemptedQueueIds == null)
            {
                var snapshot = await queue.Read(ct);
                if (snapshot.Any(row => row.Id <= 0 || receipt.QueueIds.Contains(row.Id))
                    || !ParkedTargetAllowed(await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, parkedClient, parkedTarget, ct)))
                    throw new IOException("An older queue removal has an unverified outcome. Verify the Arr queue before retrying.");
                receipt = receipt with
                {
                    AttemptedQueueIds = [],
                    ConfirmedQueueIds = (receipt.ConfirmedQueueIds ?? []).Concat(receipt.QueueIds).Distinct().ToArray()
                };
                var recovered = JsonConvert.SerializeObject(receipt);
                if (!await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, recovered)) return;
                raw = recovered;
                continue;
            }

            var pending = (receipt.AttemptedQueueIds ?? []).Except(receipt.ConfirmedQueueIds ?? []).ToArray();
            if (pending.Length > 0)
            {
                if (receipt.Blocklist)
                    throw new IOException("An earlier blocklist response is uncertain. Verify the Arr blocklist before retrying.");
                // A queue-only removal has no blocklist side effect. A complete raw
                // queue read can verify absence, but never retry a still-present row.
                var snapshot = await queue.Read(ct);
                if (snapshot.Any(row => row.Id <= 0 || pending.Contains(row.Id))
                    || !ParkedTargetAllowed(await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, parkedClient, parkedTarget, ct)))
                    throw new IOException("An earlier queue removal response is uncertain. Verify the Arr queue before retrying.");
                receipt = receipt with { ConfirmedQueueIds = [.. receipt.ConfirmedQueueIds ?? [], .. pending] };
                var recovered = JsonConvert.SerializeObject(receipt);
                if (!await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, recovered)) return;
                raw = recovered;
                continue;
            }
            if (matches.Length == 0)
            {
                if (receipt.Blocklist && receipt.QueueIds.Except(receipt.ConfirmedQueueIds ?? []).Any())
                    throw new IOException("The Arr queue cleared before all blocklist actions were confirmed.");
                break;
            }
            if (!SourceStillOwned())
                throw new IOException("The originally parked category is no longer owned by this Arr integration.");
            if (!await ConfiguredRejectionStillValidAsync(liveTorrent, matches) || !_config.IsOperationCurrent() || !SourceStillOwned()) return;

            var rowId = matches[0].Id;
            var beforeAttempt = receipt;
            receipt = receipt with { AttemptedQueueIds = [.. receipt.AttemptedQueueIds ?? [], rowId] };
            if (!await StoreParkingAsync(key, receipt, raw, ct)) return;
            raw = JsonConvert.SerializeObject(receipt);
            var dispatched = false;
            ParkingQueueRow[] finalRows;
            try
            {
                // A durable claim can wait behind a writer. Re-read the exact row,
                // route and retained payload before admitting the external DELETE.
                var (freshRows, freshTorrent) = await ReadVerifiedRowsAsync();
                if (freshTorrent == null || !SameRows(matches, freshRows)
                    || !await ConfiguredRejectionStillValidAsync(freshTorrent, freshRows)) return;
                if (receipt.ConfiguredQueueRejection)
                {
                    var (latestRows, latestTorrent) = await ReadVerifiedRowsAsync();
                    if (latestTorrent == null || !SameRows(freshRows, latestRows)
                        || latestRows.Any(row => !IsConfiguredQueueRejection(arr, row))) return;
                    freshRows = latestRows;
                }
                if (await ReadParkingReceiptAsync(key, ct) != raw) return;
                var finalTorrent = await SeedingService.ReadMutationTargetAsync(_config, _qbitManager, parkedClient, parkedTarget, ct);
                if (!ParkedTargetAllowed(finalTorrent) || !SourceStillOwned()
                    || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
                    || !ReferenceEquals(_qbitManager.GetClient(clientId), parkedClient)) return;
                ct.ThrowIfCancellationRequested();
                finalRows = freshRows;
                dispatched = true;
                if (!await queue.Remove(rowId, receipt.Blocklist, ct))
                    throw new IOException("Arr did not confirm the queue-only removal.");
            }
            catch (Exception ex) when (ex is MutationNotDispatchedException || ex is ArrApiException
            {
                StatusCode: System.Net.HttpStatusCode.BadRequest
                    or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
            })
            {
                dispatched = false;
                if (ex is MutationNotDispatchedException) return;
                throw;
            }
            finally
            {
                if (!dispatched)
                    await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, JsonConvert.SerializeObject(beforeAttempt));
            }

            receipt = receipt with { ConfirmedQueueIds = ConfirmBlocklistRows(queue, finalRows, receipt.ConfirmedQueueIds ?? []) };
            var confirmed = JsonConvert.SerializeObject(receipt);
            if (!await MaintenancePersistence.FinishClaimAsync(_dbContext, key, raw, confirmed)) return;
            raw = confirmed;
            if ((await queue.Read(ct)).Any(row => row.Id == rowId))
                throw new IOException("Arr still reports the queue row after removal.");
        }

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        receipt = receipt with { Stage = "done", ActionId = receipt.ActionId ?? Guid.NewGuid().ToString("N") };
        if (!await StoreParkingAsync(key, receipt, raw, ct)) return;
        if (receipt.Replace && arr.ReSearch && _config.IsOperationCurrent() && SourceStillOwned())
            await SonarrRetryQueue.EnqueueVerifiedAsync(_dbContext, instance, hash, receipt.ActionId,
                receipt.Server, arr.Category, receipt.Candidates, ct);
        await MigrateCompletedQueueReceiptAsync(key, JsonConvert.SerializeObject(receipt), ct);
        await transaction.CommitAsync(ct);
        if (_issues != null) await _issues.ResolveAsync(ParkingIssue(instance, clientId, hash), ct);
        _logger.LogInformation("Retained failed torrent {Client}/{Hash} in {Category} after confirming the Arr queue outcome",
            clientId, hash, DiagnosticText.Safe(receipt.Destination));
    }

    private static bool ParkingReceiptEndpointMatches(FailedTorrentReceipt receipt, TorrentInfo torrent, TorrentClientInstanceConfig settings) =>
        receipt.NativeEndpointBinding == null ? receipt.ClientHost == ParkingClientIdentity(settings)
            : QueueReceiptEndpointScope.AppliesToCurrent(receipt.NativeEndpointBinding, torrent);

    private static string ParkingClientIdentity(TorrentClientInstanceConfig settings) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { settings.Host, settings.Port, settings.Type })));

    private static OperationalIssueReport ParkingIssue(string instance, string client, string hash) => new(
        "torrent.failed-category", "automation", "Failed torrent category move needs attention",
        "The retained torrent and its Arr queue outcome are held for verification.",
        "Check the client category, automatic torrent management, save path and the Arr queue.",
        ArrInstance: instance, ClientInstance: client, SubjectType: "torrent", SubjectId: hash.ToUpperInvariant());

    private static bool HashMatches(string? left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool SameParkingPayload(TorrentInfo expected, TorrentInfo? current) =>
        current != null && !current.IsAutomationExcluded() && HashMatches(current.Hash, expected.Hash)
        && HashMatches(current.ClientInstanceId, expected.ClientInstanceId)
        && (expected.EndpointBinding == null || current.EndpointBinding == expected.EndpointBinding)
        && expected.AddedOn > 0 && current.AddedOn == expected.AddedOn && current.AutoManaged == false
        && current.State?.ToLowerInvariant() is not (null or "" or "unknown" or "moving" or "checkingup" or "checkingdl" or "checkingresumedata")
        && IsAbsoluteParkingPath(expected.SavePath) && IsAbsoluteParkingPath(expected.ContentPath)
        && string.Equals(expected.SavePath, current.SavePath, StringComparison.Ordinal)
        && string.Equals(expected.ContentPath, current.ContentPath, StringComparison.Ordinal);

    private static bool IsAbsoluteParkingPath(string path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Any(char.IsControl)
        && (path.StartsWith('/') || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\');

    private async Task<TorrentInfo?> ReadParkingTorrentAsync(string clientId, string hash, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || _config.GetTorrentClient(clientId) is not { } settings || !FailedTorrentRouting.InScope(settings)
            || _qbitManager.GetClient(clientId) is not { } client
            || client.Identity is { } identity && !HashMatches(identity.InstanceId, clientId))
            throw new IOException("The configured download client is unavailable or changed.");

        // Arr's named client route identifies this client independently. Path-only
        // ambiguity is still checked by ReadAttributedQueueAsync across all clients.
        var match = await client.GetTorrentAsync(hash, ct);
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || !ReferenceEquals(_qbitManager.GetClient(clientId), client))
            throw new IOException("The configured download client changed during verification.");
        if (match == null) return null;
        if (!HashMatches(match.Hash, hash) || match.AddedOn <= 0
            || client is RegisteredTorrentClient registered && (!QueueReceiptEndpointScope.Known(registered.EndpointBinding)
                || match.EndpointBinding != registered.EndpointBinding)
            || match.EndpointBinding != null && (!match.HasObservedCategory || client.Capabilities.Tags && !match.HasObservedTags))
            throw new IOException("The original torrent or native endpoint evidence could not be verified.");
        match.ClientInstanceId = clientId;
        return match;
    }

    private Task<string?> ReadParkingReceiptAsync(string key, CancellationToken ct) =>
        _dbContext.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefaultAsync(ct);

    private async Task<bool> StoreParkingAsync(string key, FailedTorrentReceipt receipt, string? previous, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent()) return false;
        var data = JsonConvert.SerializeObject(receipt);
        return (previous == null
            ? await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO NOTHING
                """, ct)
            : await _dbContext.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key} AND Data={previous}", ct)) == 1;
    }

    private static SearchCandidate[] ParkingCandidates(string type, int? id, int? series = null) =>
        id is > 0 ? [new() { ArrId = id.Value, Type = type, SeriesId = series, Reason = "Retry" }] : [];

    private static SearchCandidate[] ReadarrQueueCandidates(int? bookId, int? authorId) =>
        ResolveReadarrReSearch(bookId is > 0 ? bookId : null, authorId is > 0 ? authorId : null) switch
        {
            ("book", var id) => ParkingCandidates("Book", id),
            ("author", var id) => [new SearchCandidate { Type = "Author", ArrId = id, AuthorId = id, Reason = "Retry" }],
            _ => []
        };

    private static ParkingQueue OpenParkingQueue(ArrInstanceConfig arr, bool allowSeriesFallback = false)
    {
        switch (arr.Type.ToLowerInvariant())
        {
            case "radarr":
                var r = new RadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
                return new(r, async ct => (await r.GetAllQueueAsync(ct)).Select(row =>
                    new ParkingQueueRow(row.Id, row.DownloadId, row.OutputPath, ParkingCandidates("Movie", row.MovieId), row.DownloadClient,
                        Status: row.Status, TrackedStatus: row.TrackedDownloadStatus, State: row.TrackedDownloadState,
                        Messages: row.StatusMessages)).ToArray(),
                    (id, block, ct) => r.DeleteFromQueueAsync(id, false, block, ct, skipRedownload: true, throwOnFailure: true, singleAttempt: true));
            case "sonarr":
                var s = new SonarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
                return new(s, async ct => (await s.GetAllQueueAsync(ct)).Select(row =>
                    new ParkingQueueRow(row.Id, row.DownloadId, row.OutputPath,
                        allowSeriesFallback && row.EpisodeIds.All(id => id <= 0) && row.SeriesId is > 0
                            && arr.Search.SearchBySeries.Equals("series", StringComparison.OrdinalIgnoreCase)
                            ? [new SearchCandidate { Type = "Episode", SeriesId = row.SeriesId, Reason = "Retry" }]
                            : row.EpisodeIds.SelectMany(id => ParkingCandidates("Episode", id, row.SeriesId)).ToArray(), row.DownloadClient,
                        Status: row.Status, TrackedStatus: row.TrackedDownloadStatus, State: row.TrackedDownloadState,
                        Messages: row.StatusMessages)).ToArray(),
                    (id, block, ct) => s.DeleteFromQueueAsync(id, false, block, ct, skipRedownload: true, throwOnFailure: true, singleAttempt: true));
            case "lidarr":
                var l = new LidarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
                return new(l, async ct => (await l.GetAllQueueAsync(ct)).Select(row =>
                    new ParkingQueueRow(row.Id, row.DownloadId, row.OutputPath, ParkingCandidates("Album", row.AlbumId), row.DownloadClient,
                        Status: row.Status, TrackedStatus: row.TrackedDownloadStatus, State: row.TrackedDownloadState,
                        Messages: row.StatusMessages)).ToArray(),
                    (id, block, ct) => l.DeleteFromQueueAsync(id, false, block, ct, skipRedownload: true, throwOnFailure: true, singleAttempt: true));
            case "readarr":
                var b = new ReadarrClient(arr.URI, arr.APIKey, arr.SkipTLSVerify);
                return new(b, async ct => (await b.GetAllQueueAsync(ct)).Select(row =>
                    new ParkingQueueRow(row.Id, row.DownloadId, row.OutputPath,
                        ReadarrQueueCandidates(row.BookId, allowSeriesFallback ? row.AuthorId : null), row.DownloadClient,
                        Status: row.Status, TrackedStatus: row.TrackedDownloadStatus, State: row.TrackedDownloadState,
                        Messages: row.StatusMessages)).ToArray(),
                    (id, block, ct) => b.DeleteFromQueueAsync(id, false, block, ct, skipRedownload: true, throwOnFailure: true, singleAttempt: true));
            default: throw new IOException("This Arr adapter has no verified queue-only removal.");
        }
    }
}
