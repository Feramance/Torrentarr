using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

public static class InstanceRenamePersistence
{
    private const string OtherArrSearchPattern = OtherArrSearchReceipt.Prefix + "*";
    private const string RadarrSearchSuffix = "|radarr-search";

    internal sealed record StateMove(string Table, string Column, string Source, string Destination, List<long> Rows, string? ReceiptScope = null);
    internal sealed record DirectoryMove(string Source, string Destination);
    internal sealed record Journal(string OldDigest, string NewDigest, List<StateMove> State, List<DirectoryMove> Directories, string? DatabasePath = null);
    private static readonly (string Table, string Column)[] ArrStateColumns =
        [.. new[] { "torrentlibrary", "moviesfilesmodel", "episodefilesmodel", "seriesfilesmodel",
        "albumfilesmodel", "trackfilesmodel", "artistfilesmodel", "bookfilesmodel", "authorfilesmodel",
        "moviequeuemodel", "episodequeuemodel", "albumqueuemodel", "bookqueuemodel", "filesqueued" }
            .Select(table => (table, "arrinstance")), ("searchactivity", "category"),
            ("torrentarr_sonarr_search_retries", "ArrInstance"), ("torrentarr_operational_issues", "ArrInstance"),
            ("torrentarr_search_decisions", "Instance"), ("torrentarr_arr_operations", "Instance")];
    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    public static void Validate(TorrentarrConfig current, TorrentarrConfig updated, JObject? renames)
    {
        if (ConfigValidationHelper.PersistedClientIdentityError(current) is { } currentError) throw new InvalidDataException(currentError);
        if (ConfigValidationHelper.PersistedClientIdentityError(updated) is { } updatedError) throw new InvalidDataException(updatedError);
        if (renames == null) return;
        var sources = renames.Properties().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rename in renames.Properties())
        {
            if (rename.Value.Type != JTokenType.String) throw new ArgumentException("Invalid configuration rename.");
            var destination = rename.Value.Value<string>()!;
            if (string.IsNullOrWhiteSpace(destination) || destination.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
                throw new ArgumentException("Rename destinations must contain only letters, numbers, underscores or hyphens.");
            if (sources.Contains(destination) || !destinations.Add(destination))
                throw new ArgumentException("Rename chains, cycles and case-only renames are not supported.");
            if (ConfigRenameHelper.RenameScopeError(current, rename.Name, destination) is { } scopeError)
                throw new ArgumentException(scopeError);
            var clients = current.GetAllTorrentClients();
            var newClients = updated.GetAllTorrentClients();
            if (clients.ContainsKey(rename.Name))
            {
                if (clients.ContainsKey(destination) || newClients.ContainsKey(rename.Name) || !newClients.ContainsKey(destination))
                    throw new ArgumentException("A client rename must remove its source and create an unused destination.");
            }
            else if (current.ArrInstances.ContainsKey(rename.Name))
            {
                if (current.ArrInstances.Keys.Contains(destination, StringComparer.OrdinalIgnoreCase)
                    || updated.ArrInstances.Keys.Contains(rename.Name, StringComparer.OrdinalIgnoreCase)
                    || !updated.ArrInstances.ContainsKey(destination)
                    || ArrSectionHelper.ArrTypeFromSectionName(rename.Name) != ArrSectionHelper.ArrTypeFromSectionName(destination))
                    throw new ArgumentException("Invalid Arr rename.");
            }
            else throw new ArgumentException("Rename source does not exist.");
        }
    }

    public static async Task SaveAsync(TorrentarrConfig current, TorrentarrConfig updated, JObject? renames,
        ConfigurationLoader loader, TorrentarrDbContext db, string? configPath = null,
        Func<Task>? suspend = null, CancellationToken ct = default, Action? publish = null)
    {
        var path = Path.GetFullPath(configPath ?? loader.ConfigPath);
        using var ownership = suspend == null && !ConfigMutationGuard.OwnsPublication(path)
            ? HostConfigLease.Acquire(path) : null;
        ct.ThrowIfCancellationRequested();
        using var mutation = renames?.HasValues == true
            ? ConfigMutationGuard.EnterMutation(path) : ConfigMutationGuard.EnterPublication(path);
        Validate(current, updated, renames);
        LegacyClientIdentityGuard.EnsureSafe(db, updated);
        ArrIdentityPersistence.EnsureSafe(db, updated);
        if (renames == null || !renames.HasValues) { loader.SaveConfig(updated, path); publish?.Invoke(); return; }
        // Persist pending client interruption evidence under the old identity before moving timer rows.
        foreach (var rename in renames.Properties().Where(p => current.GetTorrentClient(p.Name) != null))
        {
            if (TorrentStateCommands.ClientHasPendingDuplicatePair(db, rename.Name))
                throw new ConfigurationBusyException("A duplicate torrent record operation is awaiting reconciliation; retry the rename.");
            if (!await PendingAdditionalStallReset.FlushAsync(db, rename.Name, ct, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, null)
                || !await PendingAdditionalStallReset.FlushRetirementAsync(db, rename.Name, ct, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance))
                throw new ConfigurationBusyException("A client stall interruption is awaiting reconciliation; retry the rename.");
        }
        var connection = db.Database.GetDbConnection();
        var close = connection.State != ConnectionState.Open;
        if (close) await connection.OpenAsync(ct);
        var journalPath = path + ".rename.json";
        Journal? journal = null;
        var published = false;
        try
        {
            await using var transaction = await connection.BeginTransactionAsync(ct);
            var state = new List<StateMove>();
            var directories = new List<DirectoryMove>();
            foreach (var rename in renames.Properties())
            {
                var destination = rename.Value.Value<string>()!;
                var client = current.GetTorrentClient(rename.Name);
                foreach (var (table, column) in client != null ? [("torrentlibrary", "qbitinstance"), ("torrentarr_operational_issues", "ClientInstance")] : ArrStateColumns)
                {
                    if (!await TableExistsAsync(connection, transaction, table, ct)) continue;
                    var preserveHistoricalRecycle = client != null && table == "torrentarr_operational_issues";
                    if ((await RowsAsync(connection, transaction, table, column, destination, ct, preserveHistoricalRecycle)).Count != 0)
                        throw new ArgumentException($"Stored state already exists for rename destination '{destination}'.");
                    state.Add(new(table, column, rename.Name, destination,
                        await RowsAsync(connection, transaction, table, column, rename.Name, ct, preserveHistoricalRecycle)));
                }
                if (client == null)
                {
                    var originalArr = current.ArrInstances[rename.Name];
                    var renamedArr = updated.ArrInstances[destination];
                    if (!string.IsNullOrWhiteSpace(originalArr.URI)
                        && string.Equals(originalArr.Type, renamedArr.Type, StringComparison.OrdinalIgnoreCase)
                        && ArrActivityTracking.ServerKey(originalArr) == ArrActivityTracking.ServerKey(renamedArr))
                    {
                        if (await TableExistsAsync(connection, transaction, "torrentarr_arr_samples", ct))
                        {
                            if ((await RowsAsync(connection, transaction, "torrentarr_arr_samples", "Instance", destination, ct)).Count != 0)
                                throw new ArgumentException("Activity history already exists for the renamed integration.");
                            state.Add(new("torrentarr_arr_samples", "Instance", rename.Name, destination,
                                await RowsAsync(connection, transaction, "torrentarr_arr_samples", "Instance", rename.Name, ct)));
                        }
                        if (await TableExistsAsync(connection, transaction, "torrentarr_worker_history", ct))
                            state.Add(new("torrentarr_worker_history", "ReconciliationInstance", rename.Name, destination,
                                await HistoryReconciliationRowsAsync(connection, transaction, rename.Name, ArrActivityTracking.ServerKey(originalArr), originalArr.Type, ct)));
                    }
                }
                if (client == null && await TableExistsAsync(connection, transaction, "torrentarr_maintenance_state", ct))
                {
                    if ((await StateRowsAsync(connection, transaction, destination, ct, "search-rest:")).Count > 0)
                        throw new ArgumentException("Search rest state already exists for the renamed integration.");
                    state.Add(new("torrentarr_maintenance_state", "Key", rename.Name, destination,
                        await StateRowsAsync(connection, transaction, rename.Name, ct, "search-rest:")));
                    foreach (var kind in new[] { SearchSubmissionTiming.CadenceKind, SearchSubmissionTiming.RejectionKind, SearchYearCursor.Kind, SearchRecoveryEvidence.Kind })
                    {
                        if ((await StateRowsAsync(connection, transaction, destination, ct, kind)).Count > 0)
                            throw new ArgumentException("Search timing or pass state already exists for the renamed integration.");
                        state.Add(new("torrentarr_maintenance_state", "Key", rename.Name, destination,
                            await StateRowsAsync(connection, transaction, rename.Name, ct, kind)));
                    }
                    if ((await StateRowsAsync(connection, transaction, destination, ct, RequestProviderEvidence.Kind)).Count > 0)
                        throw new ArgumentException("Request evidence already exists for the renamed integration.");
                    state.Add(new("torrentarr_maintenance_state", "Key", rename.Name, destination,
                        await StateRowsAsync(connection, transaction, rename.Name, ct, RequestProviderEvidence.Kind)));
                    state.Add(new("torrentarr_maintenance_state", "ImportPlanInstance", rename.Name, destination,
                        await ReceiptInstanceRowsAsync(connection, transaction, rename.Name, "*|import-plan", "$.Instance", ct)));
                    state.Add(new("torrentarr_maintenance_state", "ImportRescueInstance", rename.Name, destination,
                        await ReceiptInstanceRowsAsync(connection, transaction, rename.Name, "*|import-rescue", "$.Instance", ct)));
                    state.Add(new("torrentarr_maintenance_state", "StalledQueueInstance", rename.Name, destination,
                        await ReceiptInstanceRowsAsync(connection, transaction, rename.Name, "*|stalled-queue*", "$.Arr", ct)));
                    // The receipt key binds the original endpoint; only its section owner changes.
                    state.Add(new("torrentarr_maintenance_state", "OtherArrSearchInstance", rename.Name, destination,
                        await ReceiptInstanceRowsAsync(connection, transaction, rename.Name, OtherArrSearchPattern, "$.Instance", ct, acceptedOnly: true)));
                    var sourceArr = current.ArrInstances[rename.Name];
                    var destinationArr = updated.ArrInstances[destination];
                    if (sourceArr.Type.Equals(destinationArr.Type, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(sourceArr.URI)
                        && RadarrSearchReceipt.CanonicalEndpoint(sourceArr.URI) == RadarrSearchReceipt.CanonicalEndpoint(destinationArr.URI))
                    {
                        foreach (var command in OtherArrSearchReceipt.CommandsForType(sourceArr.Type))
                        {
                            var scope = $"{OtherArrSearchReceipt.Prefix}{OtherArrSearchReceipt.EndpointHash(sourceArr)}|{command}|";
                            state.Add(new("torrentarr_maintenance_state", "OtherArrPredispatchInstance", rename.Name, destination,
                                await PredispatchOtherArrRowsAsync(connection, transaction, rename.Name, scope, ct), scope));
                        }
                    }
                    if (sourceArr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase)
                        && destinationArr.Type.Equals("radarr", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(sourceArr.URI))
                    {
                        var endpoint = RadarrSearchReceipt.CanonicalEndpoint(sourceArr.URI);
                        if (endpoint == RadarrSearchReceipt.CanonicalEndpoint(destinationArr.URI))
                        {
                            var endpointHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
                            var scope = $"V2-{endpointHash}:";
                            state.Add(new("torrentarr_maintenance_state", "Key", rename.Name, destination,
                                await StateRowsAsync(connection, transaction, rename.Name, ct, receiptScope: scope), scope));
                        }
                    }
                }
                if (client != null)
                {
                    var renamedClient = updated.GetTorrentClient(destination)!;
                    var sameEndpoint = client.Host == renamedClient.Host && client.Port == renamedClient.Port && client.Type == renamedClient.Type;
                    // Preserve the verified endpoint scope in the journal so buffered recycle issues can follow exact ledger aliases.
                    if (sameEndpoint && await TableExistsAsync(connection, transaction, "torrentarr_operational_issues", ct))
                        state.Add(new("torrentarr_operational_issues", "ClientSubject", rename.Name, destination,
                            await ClientSubjectRowsAsync(connection, transaction, rename.Name, ct), TransferHistoryApi.EndpointBinding(client)));
                    if (sameEndpoint && await TableExistsAsync(connection, transaction, "torrentarr_transfer_samples", ct))
                    {
                        if ((await RowsAsync(connection, transaction, "torrentarr_transfer_samples", "ClientInstance", destination, ct)).Count != 0)
                            throw new ArgumentException("Transfer history already exists for the renamed client.");
                        state.Add(new("torrentarr_transfer_samples", "ClientInstance", rename.Name, destination,
                            await RowsAsync(connection, transaction, "torrentarr_transfer_samples", "ClientInstance", rename.Name, ct)));
                    }
                    if (await TableExistsAsync(connection, transaction, "torrentarr_timers", ct))
                    {
                        var sourceKey = rename.Name.ToUpperInvariant();
                        var destinationKey = destination.ToUpperInvariant();
                        if ((await RowsAsync(connection, transaction, "torrentarr_timers", "Client", destinationKey, ct)).Count != 0)
                            throw new ArgumentException("Timer state already exists for the renamed client.");
                        // Timers are evidence from the original endpoint, not merely the section name.
                        if (sameEndpoint)
                            state.Add(new("torrentarr_timers", "Client", sourceKey, destinationKey,
                                await RowsAsync(connection, transaction, "torrentarr_timers", "Client", sourceKey, ct)));
                    }
                    if (await TableExistsAsync(connection, transaction, "torrentarr_maintenance_state", ct))
                    {
                        if ((await StateRowsAsync(connection, transaction, destination, ct)).Count > 0)
                            throw new ArgumentException("Automation state already exists for the renamed client.");
                        state.Add(new("torrentarr_maintenance_state", "Key", rename.Name, destination,
                            await StateRowsAsync(connection, transaction, rename.Name, ct)));
                    }
                    var sourceDirectory = SafeDeletionService.ClientRecycleDirectory(client, rename.Name);
                    var destinationDirectory = SafeDeletionService.ClientRecycleDirectory(client, destination);
                    if (sourceDirectory != null && destinationDirectory != null && Directory.Exists(sourceDirectory))
                    {
                        if (SafeDeletionService.RecycleRootIsShared(current, rename.Name, sourceDirectory)
                            || SafeDeletionService.RecycleRootIsShared(current, rename.Name, destinationDirectory)
                            || SafeDeletionService.RecycleRootIsShared(updated, destination, sourceDirectory)
                            || SafeDeletionService.RecycleRootIsShared(updated, destination, destinationDirectory))
                            throw new IOException("Recycle directories overlap another client's storage; no rename was attempted.");
                        if (!SafeDeletionService.OrphanReferenceComparer.Equals(sourceDirectory, destinationDirectory))
                        {
                            if (!SafeDeletionService.OrphanReferenceComparer.Equals(
                                    SafeDeletionService.ClientRecycleDirectory(updated.GetTorrentClient(destination)!, destination), destinationDirectory))
                                throw new ArgumentException("Rename the client before changing its recycle directory.");
                            ValidateDirectory(sourceDirectory);
                            if (File.Exists(destinationDirectory) || Directory.Exists(destinationDirectory))
                                throw new ArgumentException("The renamed client's recycle directory already exists.");
                            directories.Add(new(sourceDirectory, destinationDirectory));
                        }
                    }
                }
            }
            if (suspend != null) await suspend();
            ct.ThrowIfCancellationRequested();
            journal = new(Digest(File.ReadAllBytes(path)), Digest(Encoding.UTF8.GetBytes(loader.SerializeConfig(updated))), state, directories, string.IsNullOrEmpty(connection.DataSource) || connection.DataSource == ":memory:" ? null : Path.GetFullPath(connection.DataSource));
            ConfigMutationGuard.WriteAtomic(journalPath, JsonSerializer.Serialize(journal));
            foreach (var move in directories) Directory.Move(move.Source, move.Destination);
            await ApplyStateAsync(connection, transaction, journal, ct);
            loader.SaveConfig(updated, path);
            published = true;
            // Once config is published, cancellation must not interrupt the matching DB commit.
            await transaction.CommitAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            publish?.Invoke();
            File.Delete(journalPath);
        }
        catch
        {
            if (!published && journal != null)
            {
                RestoreDirectories(journal);
                File.Delete(journalPath);
            }
            // Published config is recovered at startup before any worker can run.
            throw;
        }
        finally { if (close) await connection.CloseAsync(); }
    }

    public static async Task RecoverAsync(string configPath, string databasePath)
    {
        configPath = Path.GetFullPath(configPath);
        var journalPath = configPath + ".rename.json";
        if (!File.Exists(journalPath)) return;
        using var mutation = ConfigMutationGuard.EnterMutation(configPath, recovery: true);
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(journalPath))
            ?? throw new InvalidOperationException("Invalid rename recovery record.");
        if (journal.State.Any(move => !ConfigValidationHelper.IsPersistedClientIdSafe(move.Source) || !ConfigValidationHelper.IsPersistedClientIdSafe(move.Destination)))
            throw new InvalidDataException("Rename recovery contains an ambiguous persisted identity. Preserve the journal and database for manual reconciliation; no state was moved.");
        if (journal.DatabasePath == null || !Path.GetFullPath(databasePath).Equals(journal.DatabasePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Rename recovery database path does not match the configured database.");
        var digest = Digest(File.ReadAllBytes(configPath));
        if (digest == journal.OldDigest || digest == journal.NewDigest)
            ValidateRecoveryDirectories(configPath, journal, digest == journal.OldDigest);
        if (digest == journal.OldDigest) RestoreDirectories(journal);
        else if (digest == journal.NewDigest)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            foreach (var move in journal.Directories)
            {
                if (Directory.Exists(move.Source) && !Directory.Exists(move.Destination))
                {
                    ValidateDirectory(move.Source);
                    Directory.Move(move.Source, move.Destination);
                }
                else if (Directory.Exists(move.Source) || !Directory.Exists(move.Destination))
                    throw new InvalidOperationException("Conflicting recycle directories during rename recovery.");
                ValidateDirectory(move.Destination);
            }
            await ApplyStateAsync(connection, transaction, journal, CancellationToken.None);
            await transaction.CommitAsync();
        }
        else throw new InvalidOperationException("Config changed during an interrupted rename. Restore the expected config before starting Torrentarr.");
        File.Delete(journalPath);
    }

    private static void ValidateRecoveryDirectories(string configPath, Journal journal, bool oldConfig)
    {
        if (journal.Directories.Count == 0) return;
        // A pre-upgrade journal may contain a directory outside the split root. Only replay
        // moves exactly reconstructible from the verified configuration and client rename.
        var config = new ConfigurationLoader(configPath).Load(persistMigrations: false);
        var clientMoves = journal.State.Where(move => move.Table == "torrentlibrary" && move.Column == "qbitinstance");
        foreach (var directory in journal.Directories)
        {
            if (!Path.IsPathFullyQualified(directory.Source) || !Path.IsPathFullyQualified(directory.Destination)
                || SafeDeletionService.OrphanPathIsReserved([directory.Source], directory.Destination, directory: true))
                throw new IOException("Rename recovery cannot verify distinct recycle directories; no directories were moved.");
            var matches = clientMoves.Where(move =>
            {
                var id = oldConfig ? move.Source : move.Destination;
                var cfg = config.GetTorrentClient(id);
                return cfg != null
                    && SafeDeletionService.OrphanReferenceComparer.Equals(SafeDeletionService.ClientRecycleDirectory(cfg, move.Source), directory.Source)
                    && SafeDeletionService.OrphanReferenceComparer.Equals(SafeDeletionService.ClientRecycleDirectory(cfg, move.Destination), directory.Destination)
                    && !SafeDeletionService.RecycleRootIsShared(config, id, directory.Source)
                    && !SafeDeletionService.RecycleRootIsShared(config, id, directory.Destination);
            }).Count();
            if (matches != 1)
                throw new IOException("Rename recovery cannot verify exclusive recycle directory references; no directories were moved.");
        }
    }

    private static void ValidateDirectory(string path)
    {
        for (var directory = new DirectoryInfo(path); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing a recycle directory with a symlink or reparse-point ancestor.");
    }

    private static void RestoreDirectories(Journal journal)
    {
        foreach (var move in journal.Directories.AsEnumerable().Reverse())
        {
            if (Directory.Exists(move.Destination) && !Directory.Exists(move.Source))
            {
                ValidateDirectory(move.Destination);
                Directory.Move(move.Destination, move.Source);
            }
            else if (Directory.Exists(move.Destination) || !Directory.Exists(move.Source))
                throw new InvalidOperationException("Conflicting recycle directories during rename rollback.");
        }
    }

    private static async Task<bool> TableExistsAsync(DbConnection connection, DbTransaction transaction, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        Add(command, "$name", table);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0;
    }

    private static async Task<List<long>> HistoryReconciliationRowsAsync(DbConnection connection, DbTransaction transaction,
        string instance, string server, string arrType, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT rowid FROM torrentarr_worker_history
            WHERE COALESCE(ReconciliationInstance, Instance) = $instance COLLATE NOCASE
              AND Server = $server AND ArrType = $arrType AND Outcome = 'submitted' AND CommandId IS NOT NULL
            """;
        Add(command, "$instance", instance); Add(command, "$server", server); Add(command, "$arrType", arrType);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task<List<long>> ClientSubjectRowsAsync(DbConnection connection, DbTransaction transaction, string source, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        if (connection is SqliteConnection sqlite) ClientIdentityQuery.Prepare(sqlite);
        command.CommandText = """
            SELECT rowid FROM torrentarr_operational_issues WHERE SubjectType='client'
                AND torrentarr_client_id_equals(ClientInstance, $source) AND torrentarr_client_id_equals(SubjectId, $source)
            """;
        Add(command, "$source", source);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task<List<long>> RowsAsync(DbConnection connection, DbTransaction transaction,
        string table, string column, string instance, CancellationToken ct, bool preserveHistoricalRecycle = false)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        if (connection is SqliteConnection sqlite) ClientIdentityQuery.Prepare(sqlite);
        command.CommandText = $"SELECT rowid FROM {table} WHERE {ClientIdentityQuery.FunctionName}({column}, $instance)";
        if (preserveHistoricalRecycle)
        {
            command.CommandText += " AND NOT (Code=$recycleCode AND SubjectType=$historicalRecycle)";
            Add(command, "$recycleCode", RecyclePreviewEvidence.Code); Add(command, "$historicalRecycle", RecyclePreviewEvidence.HistoricalSubject);
        }
        Add(command, "$instance", instance);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task<List<long>> StateRowsAsync(DbConnection connection, DbTransaction transaction, string client, CancellationToken ct, string? kind = null, string? receiptScope = null)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT rowid FROM torrentarr_maintenance_state WHERE substr(Key,1,length($prefix))=$prefix
                AND ($suffix IS NULL OR substr(Key,-length($suffix))=$suffix)
            """;
        Add(command, "$prefix", client.ToUpperInvariant() + "|" + (receiptScope ?? (kind == null ? "" : "|" + kind)));
        Add(command, "$suffix", receiptScope != null ? RadarrSearchSuffix : (object)DBNull.Value);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task<List<long>> ReceiptInstanceRowsAsync(DbConnection connection, DbTransaction transaction, string instance,
        string pattern, string field, CancellationToken ct, bool acceptedOnly = false)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            SELECT rowid FROM torrentarr_maintenance_state WHERE Key GLOB $pattern
                AND CASE WHEN json_valid(Data) THEN
                    json_extract(Data, $field) = $instance COLLATE NOCASE
                    AND (NOT $acceptedOnly OR (json_type(Data, '$.AcceptedId') = 'integer' AND json_extract(Data, '$.AcceptedId') > 0))
                END
            """;
        Add(command, "$pattern", pattern);
        Add(command, "$acceptedOnly", acceptedOnly);
        Add(command, "$field", field);
        Add(command, "$instance", instance);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task<List<long>> PredispatchOtherArrRowsAsync(DbConnection connection, DbTransaction transaction,
        string instance, string scope, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT rowid, Key, Data FROM torrentarr_maintenance_state WHERE substr(Key,1,length($scope))=$scope";
        Add(command, "$scope", scope);
        var rows = new List<long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            if (OtherArrSearchReceipt.IsPredispatchForInstance(reader.GetString(1), reader.GetString(2), instance, scope)) rows.Add(reader.GetInt64(0));
        return rows;
    }

    private static async Task ApplyStateAsync(DbConnection connection, DbTransaction transaction, Journal journal, CancellationToken ct)
    {
        foreach (var move in journal.State)
        {
            if (move.Table == "torrentarr_maintenance_state" && move.Column == "OtherArrPredispatchInstance")
            {
                foreach (var row in move.Rows)
                {
                    await using var read = connection.CreateCommand(); read.Transaction = transaction;
                    read.CommandText = "SELECT Key, Data FROM torrentarr_maintenance_state WHERE rowid=$row";
                    Add(read, "$row", row);
                    string key; string data;
                    await using (var reader = await read.ExecuteReaderAsync(ct))
                    {
                        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Saved Arr search disappeared during rename recovery.");
                        key = reader.GetString(0); data = reader.GetString(1);
                    }
                    if (move.ReceiptScope == null || (!OtherArrSearchReceipt.IsPredispatchForInstance(key, data, move.Source, move.ReceiptScope)
                        && !OtherArrSearchReceipt.IsPredispatchForInstance(key, data, move.Destination, move.ReceiptScope)))
                        throw new InvalidOperationException("Saved Arr predispatch proof changed during rename recovery.");
                    await using var update = connection.CreateCommand(); update.Transaction = transaction;
                    update.CommandText = "UPDATE torrentarr_maintenance_state SET Data=json_set(Data, '$.Instance', $destination) WHERE rowid=$row AND Key=$key AND Data=$data";
                    Add(update, "$destination", move.Destination); Add(update, "$row", row); Add(update, "$key", key); Add(update, "$data", data);
                    if (await update.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Saved Arr predispatch proof changed during rename recovery.");
                }
                continue;
            }
            if (move.Table == "torrentarr_maintenance_state" && move.Column is "ImportPlanInstance" or "ImportRescueInstance" or "StalledQueueInstance" or "OtherArrSearchInstance")
            {
                var (pattern, field, acceptedOnly) = move.Column switch
                {
                    "ImportPlanInstance" => ("*|import-plan", "$.Instance", false),
                    "ImportRescueInstance" => ("*|import-rescue", "$.Instance", false),
                    "StalledQueueInstance" => ("*|stalled-queue*", "$.Arr", false),
                    _ => (OtherArrSearchPattern, "$.Instance", true)
                };
                foreach (var row in move.Rows)
                {
                    await using var command = connection.CreateCommand(); command.Transaction = transaction;
                    command.CommandText = """
                        UPDATE torrentarr_maintenance_state SET Data=json_set(Data, $field, $destination)
                        WHERE rowid=$row AND Key GLOB $pattern
                            AND CASE WHEN json_valid(Data) THEN
                                json_extract(Data, $field) COLLATE NOCASE IN ($source, $destination)
                                AND (NOT $acceptedOnly OR (json_type(Data, '$.AcceptedId') = 'integer' AND json_extract(Data, '$.AcceptedId') > 0))
                            END
                        """;
                    Add(command, "$source", move.Source); Add(command, "$destination", move.Destination);
                    Add(command, "$pattern", pattern); Add(command, "$acceptedOnly", acceptedOnly);
                    Add(command, "$field", field); Add(command, "$row", row);
                    if (await command.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Saved Arr action owner changed during rename recovery.");
                }
                continue;
            }
            if (move.Table == "torrentarr_maintenance_state" && move.Column == "Key")
            {
                var clientSubjectMove = journal.State.SingleOrDefault(m => m.Table == "torrentarr_operational_issues" && m.Column == "ClientSubject"
                    && m.Source == move.Source && m.Destination == move.Destination);
                var recycleMoves = new Dictionary<string, (RecycleEntry Old, RecycleEntry New)>(StringComparer.Ordinal);
                foreach (var row in move.Rows)
                {
                    await using var read = connection.CreateCommand(); read.Transaction = transaction;
                    read.CommandText = "SELECT Key, Data FROM torrentarr_maintenance_state WHERE rowid=$row";
                    Add(read, "$row", row);
                    string key; string json;
                    await using (var reader = await read.ExecuteReaderAsync(ct))
                    {
                        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Automation state disappeared during rename.");
                        key = reader.GetString(0); json = reader.GetString(1);
                    }
                    var oldPrefix = move.Source.ToUpperInvariant() + "|" + move.ReceiptScope;
                    var newPrefix = move.Destination.ToUpperInvariant() + "|" + move.ReceiptScope;
                    if (move.ReceiptScope != null && !key.EndsWith(RadarrSearchSuffix, StringComparison.Ordinal))
                        throw new InvalidOperationException("Saved Radarr search changed during rename recovery.");
                    if (key.StartsWith(newPrefix, StringComparison.Ordinal)) continue;
                    if (!key.StartsWith(oldPrefix, StringComparison.Ordinal)) throw new InvalidOperationException("Automation owner changed during rename.");
                    var newKey = newPrefix + key[oldPrefix.Length..];
                    var oldRecycle = move.ReceiptScope == null && key.Contains("|recycle:", StringComparison.Ordinal)
                        ? RecycleLedger.ReadEntry(key, json) : null;
                    if (oldRecycle != null && !string.Equals(oldRecycle.ClientInstanceId, move.Source, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Saved recycle entry does not belong to the renamed client.");
                    if (move.ReceiptScope == null && JToken.Parse(json) is JObject data)
                    {
                        if (data.ContainsKey("ClientInstanceId")) data["ClientInstanceId"] = move.Destination;
                        foreach (var directory in journal.Directories)
                            foreach (var field in new[] { "Source", "Destination", "StorageRoot" })
                            {
                                var path = data[field]?.Value<string>();
                                if (path != null && StorageConfigMigration.TryLocalRelativePath(directory.Source, path, out var relative))
                                    data[field] = Path.Combine(directory.Destination, relative);
                            }
                        if (oldRecycle != null)
                        {
                            newKey = RecycleLedger.Key(move.Destination, data["Destination"]!.Value<string>()!);
                            data["Key"] = newKey;
                            data.Remove("DestinationRetiredAt"); // The exact retirement witness is bound to the old receipt key and data.
                            if (oldRecycle.Destination != data["Destination"]!.Value<string>() || oldRecycle.StorageRoot != data["StorageRoot"]?.Value<string>())
                                data.Remove("DestinationWitness");
                            await using var retire = connection.CreateCommand(); retire.Transaction = transaction;
                            retire.CommandText = "DELETE FROM torrentarr_maintenance_state WHERE Key=$key";
                            Add(retire, "$key", RecycleLedger.RetirementProofKey(key));
                            await retire.ExecuteNonQueryAsync(ct);
                            // Alias receipts are attached to this ledger entry only; preparing a new entry at the same path replaces them.
                            if (clientSubjectMove?.ReceiptScope is { } endpoint && QueueReceiptEndpointScope.Known(endpoint))
                            {
                                var aliases = (oldRecycle.RenameAliases ?? []).Where(alias => alias != null
                                    && alias.Key != key && alias.Key != newKey && alias.EndpointBinding == endpoint).ToList();
                                aliases.Add(new(key, oldRecycle.ClientInstanceId, oldRecycle.Source, oldRecycle.Destination, endpoint));
                                data["RenameAliases"] = JArray.FromObject(aliases);
                            }
                            else if (clientSubjectMove == null) data.Remove("RenameAliases");
                        }
                        if (key.EndsWith("|import-plan", StringComparison.Ordinal) || (key.EndsWith("|stalled-queue", StringComparison.Ordinal) || key.Contains("|stalled-queue:", StringComparison.Ordinal)))
                            data["Client"] = move.Destination;
                        json = data.ToString(Newtonsoft.Json.Formatting.None);
                    }
                    // The recorded issue describes this local ledger entry, which moves regardless of native endpoint replacement.
                    if (oldRecycle != null)
                        recycleMoves.Add(key, (oldRecycle, RecycleLedger.ReadEntry(newKey, json)));
                    await using var update = connection.CreateCommand(); update.Transaction = transaction;
                    update.CommandText = "UPDATE torrentarr_maintenance_state SET Key=$key, Data=$data WHERE rowid=$row";
                    Add(update, "$key", newKey); Add(update, "$data", json); Add(update, "$row", row);
                    await update.ExecuteNonQueryAsync(ct);
                }
                if (move.ReceiptScope == null && journal.State.Any(m => m.Table == "torrentarr_operational_issues" && m.Column == "ClientInstance"
                    && m.Source == move.Source && m.Destination == move.Destination))
                    await RecycleIssueRename.MovePersistedAsync(connection, transaction, move.Source, move.Destination, recycleMoves, ct);
                continue;
            }
            if (move.Table == "torrentarr_worker_history" && move.Column == "ReconciliationInstance")
            {
                foreach (var row in move.Rows)
                {
                    await using var command = connection.CreateCommand(); command.Transaction = transaction;
                    command.CommandText = """
                        UPDATE torrentarr_worker_history SET ReconciliationInstance = $destination
                        WHERE rowid = $row AND (COALESCE(ReconciliationInstance, Instance) = $source COLLATE NOCASE
                            OR ReconciliationInstance = $destination COLLATE NOCASE)
                        """;
                    Add(command, "$source", move.Source); Add(command, "$destination", move.Destination); Add(command, "$row", row);
                    if (await command.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Stored history changed during rename recovery.");
                }
                continue;
            }
            if (move.Table == "torrentarr_operational_issues" && move.Column == "ClientSubject")
            {
                foreach (var row in move.Rows)
                {
                    await using var command = connection.CreateCommand(); command.Transaction = transaction;
                    if (connection is SqliteConnection sqlite) ClientIdentityQuery.Prepare(sqlite);
                    // The preceding journal move has already established the destination client. Do not rewrite an unrelated subject.
                    command.CommandText = """
                        UPDATE torrentarr_operational_issues SET SubjectId=$destination WHERE rowid=$row AND SubjectType='client'
                            AND torrentarr_client_id_equals(ClientInstance, $destination)
                            AND (torrentarr_client_id_equals(SubjectId, $source) OR torrentarr_client_id_equals(SubjectId, $destination))
                        """;
                    Add(command, "$source", move.Source); Add(command, "$destination", move.Destination); Add(command, "$row", row);
                    if (await command.ExecuteNonQueryAsync(ct) != 1)
                        throw new InvalidOperationException("Stored client subject changed during rename recovery.");
                }
                continue;
            }
            if (!(ArrStateColumns.Contains((move.Table, move.Column))
                || move.Column == "qbitinstance" && move.Table == "torrentlibrary"
                || move.Column == "Instance" && move.Table == "torrentarr_arr_samples"
                || move.Column == "Client" && move.Table == "torrentarr_timers"
                || move.Column == "ClientInstance" && move.Table is "torrentarr_operational_issues" or "torrentarr_transfer_samples"))
                throw new InvalidOperationException("Invalid rename recovery table.");
            foreach (var row in move.Rows)
            {
                await using var command = connection.CreateCommand(); command.Transaction = transaction;
                if (connection is SqliteConnection sqlite) ClientIdentityQuery.Prepare(sqlite);
                var value = "$destination";
                if (move.Table == "torrentarr_operational_issues" && move.Column == "ClientInstance")
                {
                    // Exact local recycle subjects move only with validated ledger evidence; historical ones never move.
                    value = "CASE WHEN Code=$recycleCode AND (SubjectType=$historicalRecycle OR (SubjectType=$exactRecycle AND SubjectId<>$rootRecycle)) THEN ClientInstance ELSE $destination END";
                    Add(command, "$recycleCode", RecyclePreviewEvidence.Code); Add(command, "$historicalRecycle", RecyclePreviewEvidence.HistoricalSubject);
                    Add(command, "$exactRecycle", RecyclePreviewEvidence.Subject); Add(command, "$rootRecycle", RecyclePreviewEvidence.Root);
                }
                command.CommandText = $"UPDATE {move.Table} SET {move.Column}={value} WHERE rowid=$row AND ({ClientIdentityQuery.FunctionName}({move.Column}, $source) OR {ClientIdentityQuery.FunctionName}({move.Column}, $destination))";
                Add(command, "$source", move.Source); Add(command, "$destination", move.Destination); Add(command, "$row", row);
                if (await command.ExecuteNonQueryAsync(ct) != 1)
                    throw new InvalidOperationException("Stored state changed during rename recovery.");
            }
            if (move.Table == "torrentarr_operational_issues" && move.Column == "ClientInstance"
                && !journal.State.Any(m => m.Table == "torrentarr_maintenance_state" && m.Column == "Key" && m.ReceiptScope == null
                    && m.Source == move.Source && m.Destination == move.Destination))
                await RecycleIssueRename.MovePersistedAsync(connection, transaction, move.Source, move.Destination,
                    new Dictionary<string, (RecycleEntry, RecycleEntry)>(), ct);
        }
    }

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
