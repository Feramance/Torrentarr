using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class RecycleIssueRename
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static async Task MovePersistedAsync(DbConnection connection, DbTransaction transaction, string source, string destination,
        IReadOnlyDictionary<string, (RecycleEntry Old, RecycleEntry New)> moves, CancellationToken ct)
    {
        if (connection is SqliteConnection sqlite) ClientIdentityQuery.Prepare(sqlite);
        var rows = new List<(long Id, string Client, string SubjectType, string SubjectId, string? Evidence)>();
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT rowid, ClientInstance, SubjectType, SubjectId, EvidenceJson FROM torrentarr_operational_issues
                WHERE Code=$code AND ((torrentarr_client_id_equals(ClientInstance,$source) AND SubjectType=$exact AND SubjectId<>$root)
                    OR (torrentarr_client_id_equals(ClientInstance,$destination) AND SubjectType='preview'))
                """;
            Add(read, "$code", RecyclePreviewEvidence.Code); Add(read, "$source", source); Add(read, "$destination", destination);
            Add(read, "$exact", RecyclePreviewEvidence.Subject); Add(read, "$root", RecyclePreviewEvidence.Root);
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        }
        var legacyByPath = moves.Values.ToDictionary(move => move.Old.Destination, Paths);
        foreach (var row in rows)
        {
            var exact = row.SubjectType == RecyclePreviewEvidence.Subject;
            var historical = exact && !moves.ContainsKey(row.SubjectId);
            var subject = exact && !historical ? moves[row.SubjectId].New.Key : row.SubjectId;
            var type = historical ? RecyclePreviewEvidence.HistoricalSubject : row.SubjectType;
            var client = historical ? row.Client : destination;
            var raw = row.Evidence;
            var stored = new OperationalIssue { EvidenceJson = raw };
            if (!historical && stored.TryReadVerificationEvidence(out var evidence) && evidence?.Files is { } files)
            {
                try
                {
                    JsonArray? edited = null;
                    JsonObject? root = null;
                    for (var index = 0; index < files.Length; index++)
                    {
                        var sample = files[index];
                        var move = exact ? moves[row.SubjectId] : sample.LocalPath != null && legacyByPath.TryGetValue(sample.LocalPath, out var byPath) ? byPath : default;
                        if (move.Old == null || !Matches(sample, move.Old.Source, move.Old.Destination, move.Old.TorrentHash)) continue;
                        var updated = Rebase(sample, move.Old.Source, move.New);
                        if (updated == sample) continue;
                        if (root == null)
                        {
                            root = JsonNode.Parse(raw!)!.AsObject();
                            edited = root[nameof(IssueEvidence.Files)]!.AsArray();
                        }
                        edited![index]![nameof(MaintenanceDiagnosticExample.LocalPath)] = updated.LocalPath;
                        if (sample.ClientPath != updated.ClientPath) edited[index]![nameof(MaintenanceDiagnosticExample.ClientPath)] = updated.ClientPath;
                    }
                    if (root != null) raw = root.ToJsonString();
                }
                catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                { /* Preserve ambiguous raw evidence rather than rewriting parsed lookalikes. */ }
            }
            if (client == row.Client && type == row.SubjectType && subject == row.SubjectId && raw == row.Evidence) continue;
            await using var update = connection.CreateCommand(); update.Transaction = transaction;
            update.CommandText = """
                UPDATE torrentarr_operational_issues SET ClientInstance=$newClient, SubjectType=$newType, SubjectId=$newSubject, EvidenceJson=$newEvidence
                WHERE rowid=$id AND Code=$code AND torrentarr_client_id_equals(ClientInstance,$client)
                    AND SubjectType=$type AND SubjectId=$oldSubject AND EvidenceJson IS $oldEvidence
                """;
            Add(update, "$newClient", client); Add(update, "$newType", type); Add(update, "$newSubject", subject); Add(update, "$newEvidence", raw); Add(update, "$id", row.Id);
            Add(update, "$code", RecyclePreviewEvidence.Code); Add(update, "$client", row.Client); Add(update, "$type", row.SubjectType);
            Add(update, "$oldSubject", row.SubjectId); Add(update, "$oldEvidence", row.Evidence);
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Recycle issue evidence changed during rename recovery.");
        }
    }

    // Only the exact retained ledger alias can rebind an observation buffered before a rename.
    internal static async Task<OperationalIssueReport?> RebindPendingAsync(TorrentarrDbContext db, TorrentarrConfig config,
        OperationalIssueReport report, string destination, CancellationToken ct)
    {
        if (config.GetTorrentClient(destination) is not { } client) return null;
        var endpoint = TransferHistoryApi.EndpointBinding(client);
        var prefix = destination.ToUpperInvariant() + "||recycle:";
        var rows = await db.MaintenanceState.AsNoTracking().Where(row => row.Key.StartsWith(prefix)).ToListAsync(ct);
        var matches = new List<(RecycleRenameAlias Alias, RecycleEntry Entry)>();
        foreach (var row in rows)
        {
            try
            {
                var entry = RecycleLedger.ReadEntry(row.Key, row.Data);
                if (!ClientIdentityQuery.Matches(entry.ClientInstanceId, destination)) continue;
                foreach (var alias in entry.RenameAliases ?? [])
                {
                    if (alias == null || string.IsNullOrWhiteSpace(alias.ClientInstanceId) || !ConfigValidationHelper.IsPersistedClientIdSafe(alias.ClientInstanceId)
                        || !Path.IsPathFullyQualified(alias.Destination) || !QueueReceiptEndpointScope.Known(alias.EndpointBinding)
                        || RecycleLedger.Key(alias.ClientInstanceId, alias.Destination) != alias.Key) return null;
                    if (alias.Key == report.SubjectId && ClientIdentityQuery.Matches(alias.ClientInstanceId, report.ClientInstance)
                        && alias.EndpointBinding == endpoint) matches.Add((alias, entry));
                }
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException or ArgumentException or NotSupportedException or PathTooLongException)
            { return null; } // Unreadable ledger scope cannot establish a unique alias.
        }
        if (matches.Count != 1) return null;
        var (old, current) = matches[0];
        var mappedEvidence = report.Evidence;
        if (mappedEvidence?.Files is { } files)
            mappedEvidence = mappedEvidence with
            {
                Files = files.Select(file => file != null && Matches(file, old.Source, old.Destination, current.TorrentHash)
                ? Rebase(file, old.Source, current) : file!).ToArray()
            };
        return report with { ClientInstance = destination, SubjectId = current.Key, Evidence = mappedEvidence };
    }

    private static bool Matches(MaintenanceDiagnosticExample sample, string source, string destination, string? hash) =>
        Paths.Equals(sample.LocalPath, destination) && (sample.ClientPath == null || Paths.Equals(sample.ClientPath, source))
        && (sample.TorrentHash == null || string.Equals(sample.TorrentHash, hash, StringComparison.OrdinalIgnoreCase));

    private static MaintenanceDiagnosticExample Rebase(MaintenanceDiagnosticExample sample, string source, RecycleEntry entry) => sample with
    { LocalPath = entry.Destination, ClientPath = sample.ClientPath != null && Paths.Equals(sample.ClientPath, source) ? entry.Source : sample.ClientPath };

    private static void Add(DbCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
    }
}
