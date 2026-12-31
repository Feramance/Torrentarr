using System.Security.Cryptography;
using System.Globalization;
using Microsoft.Data.Sqlite;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

internal sealed class RecycleLedger(IServiceScopeFactory? scopes, TorrentarrConfig? config = null, ITorrentClientRegistry? registry = null)
{
    public static string Key(string client, string destination) => MaintenancePersistence.Key(client, "",
        "recycle:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(OperatingSystem.IsWindows() ? Path.GetFullPath(destination).ToUpperInvariant() : Path.GetFullPath(destination)))));

    // Historical records remain available to history/retention. Only validated terminal
    // destination retirement can remove a row from the hot ownership candidate index.
    internal const string ProtectivePredicate = """
        instr(Key, '|recycle:')>0 AND CASE WHEN json_valid(Data) THEN CASE WHEN
            json_extract(Data,'$.State') IN ('restored','purged')
            AND json_type(Data,'$.DestinationRetiredAt')='integer' AND json_extract(Data,'$.DestinationRetiredAt')>0
            AND json_extract(Data,'$.DestinationWitness.Destination')=json_extract(Data,'$.Destination')
            AND json_extract(Data,'$.DestinationWitness.Root')=json_extract(Data,'$.StorageRoot')
            AND length(json_extract(Data,'$.DestinationWitness.ParentIdentity'))>0
            AND length(json_extract(Data,'$.DestinationWitness.RootIdentity'))>0
            AND length(json_extract(Data,'$.DestinationWitness.MountIdentity'))>0
            AND (json_type(Data,'$.PrivateCopies') IS NULL OR json_type(Data,'$.PrivateCopies')='null'
                OR (json_type(Data,'$.PrivateCopies')='array' AND json_array_length(Data,'$.PrivateCopies')=0))
        THEN 0 ELSE 1 END ELSE 1 END=1
        """;
    private const string RetirementProofPrefix = "monitor:recycle-destination-retired:";
    internal static string RetirementProofKey(string key) => RetirementProofPrefix + Convert.ToHexString(Encoding.UTF8.GetBytes(key));
    // The witness contains the exact validated terminal row, in a disjoint namespace.
    // A malformed or changed row cannot be omitted merely by looking terminal in JSON.
    private const string ExactRetirement = "EXISTS (SELECT 1 FROM torrentarr_maintenance_state proof WHERE proof.Key='"
        + RetirementProofPrefix + "' || hex(candidate.Key) AND proof.Data=candidate.Data)";
    private const string HistoricalQuery = "SELECT candidate.Key, candidate.Data, " + ExactRetirement
        + " AS ExactRetirement FROM torrentarr_maintenance_state candidate WHERE instr(Key,'|recycle:')>0";
    private const string RetiredShape = "instr(Key,'|recycle:')>0 AND NOT (" + ProtectivePredicate + ")";
    // Group exact, validated receipts by the durable directory observation, without
    // transferring or deserialising each historical payload on every ownership check.
    private const string ParentScope = """
        CASE WHEN json_valid(candidate.Data) THEN json_array(
            json_extract(candidate.Data,'$.DestinationWitness.Parent'),
            json_extract(candidate.Data,'$.DestinationWitness.Root'),
            json_extract(candidate.Data,'$.DestinationWitness.ParentIdentity'),
            json_extract(candidate.Data,'$.DestinationWitness.RootIdentity'),
            json_extract(candidate.Data,'$.DestinationWitness.MountIdentity'),
            torrentarr_recycle_origin(json_extract(candidate.Data,'$.DestinationWitness.ParentVersion'))) END
        """;
    private const string ParentScopesQuery = "SELECT MIN(json_extract(candidate.Data,'$.Destination')), " + ParentScope
        + " AS ParentScope FROM torrentarr_maintenance_state candidate WHERE " + RetiredShape + " AND " + ExactRetirement
        + " AND CASE WHEN json_valid(candidate.Data) THEN length(torrentarr_recycle_origin(json_extract(candidate.Data,'$.DestinationWitness.ParentVersion'))) END>0"
        + " AND CASE WHEN json_valid(candidate.Data) THEN length(json_extract(candidate.Data,'$.DestinationWitness.Parent')) END>0"
        + " GROUP BY ParentScope";
    internal const string ProtectiveQuery = """
        WITH stable_scopes AS MATERIALIZED (
            SELECT json_extract(scope.value,'$.Scope') AS Scope, scope.value AS Payload FROM json_each($stable) scope
        ), present_names AS MATERIALIZED (
            SELECT DISTINCT stable.Scope, present.value COLLATE NOCASE AS Name
            FROM stable_scopes stable CROSS JOIN json_each(stable.Payload,'$.Names') present
        )
        SELECT candidate.Key, candidate.Data, 0 AS ExactRetirement FROM torrentarr_maintenance_state candidate WHERE
        """ + " " + ProtectivePredicate + " " + """
         UNION ALL SELECT candidate.Key, candidate.Data, 0 AS ExactRetirement FROM torrentarr_maintenance_state candidate
        LEFT JOIN stable_scopes stable ON stable.Scope=
        """ + " " + ParentScope + " " + """
         LEFT JOIN present_names present ON present.Scope=stable.Scope AND present.Name COLLATE NOCASE=
            CASE WHEN json_valid(candidate.Data) THEN json_extract(candidate.Data,'$.DestinationWitness.DestinationName') END
        WHERE
        """ + " " + RetiredShape + " AND NOT (" + ExactRetirement + """
         AND stable.Scope IS NOT NULL AND present.Name IS NULL AND COALESCE(CASE WHEN json_valid(candidate.Data) THEN
            length(json_extract(candidate.Data,'$.DestinationWitness.DestinationName'))>0
            AND json_extract(candidate.Data,'$.DestinationWitness.DestinationName') NOT GLOB '*[^ -~]*'
            AND json_extract(candidate.Data,'$.DestinationWitness.DestinationName') NOT LIKE '%/%'
            AND json_extract(candidate.Data,'$.Destination')=rtrim(json_extract(candidate.Data,'$.DestinationWitness.Parent'),'/') || '/' || json_extract(candidate.Data,'$.DestinationWitness.DestinationName')
            AND json_extract(candidate.Data,'$.DestinationRetiredAt') <= $now END,0)=1)
        """;

    // Keep the boot and native device/inode provenance, but compare *current*
    // directory names and change versions instead of requiring a historical ctime.
    internal static string? ParentOrigin(string? version)
    {
        if (version?.Split(':') is not { Length: 6 } parts || !Guid.TryParseExact(parts[0], "D", out _)
            || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || !ulong.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var inode) || inode == 0
            || !long.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0
            || !uint.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var nanos) || nanos >= 1_000_000_000) return null;
        return string.Join(":", parts, 0, 4);
    }

    internal static void RegisterParentOrigin(SqliteConnection connection)
        => connection.CreateFunction<string?, string?>("torrentarr_recycle_origin", ParentOrigin, isDeterministic: true);

    private sealed record ParentObservation(string Scope, RecycleDestinationWitness Witness, string[] Names);

    internal static RecycleEntry[] ReadProtectiveEntries(TorrentarrDbContext db, string? excludeKey = null, CancellationToken ct = default,
        Action<Func<CancellationToken, bool>>? captureAbsence = null)
        => ReadRows(db, ProtectiveQuery, excludeKey, ct, protectiveOnly: true, captureAbsence: captureAbsence).ToArray();

    private static List<RecycleEntry> ReadRows(TorrentarrDbContext db, string query, string? excludeKey = null, CancellationToken ct = default, bool protectiveOnly = false, bool verifyRetirements = true, HashSet<string>? unstable = null, Action<Func<CancellationToken, bool>>? captureAbsence = null)
    {
        if (!db.Database.IsSqlite())
            return db.MaintenanceState.AsNoTracking().Where(row => row.Key.Contains("|recycle:") && row.Key != excludeKey)
                .AsEnumerable().Select(row => ReadProtectionEntry(row.Key, row.Data, false)).ToList();
        var connection = db.Database.GetDbConnection();
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen) db.Database.OpenConnection();
        try
        {
            RegisterParentOrigin((SqliteConnection)connection);
            using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            if (db.Database.GetCommandTimeout() is int timeout) command.CommandTimeout = timeout;
            ct.ThrowIfCancellationRequested();
            var verifiedGroups = new List<ParentObservation>();
            if (verifyRetirements)
            {
                command.CommandText = ParentScopesQuery;
                var observations = new Dictionary<(string Parent, string Root), (RecycleDestinationWitness? Witness, string[]? Names)>();
                using var groups = command.ExecuteReader();
                while (groups.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (groups.IsDBNull(0) || groups.IsDBNull(1)) continue;
                    var raw = groups.GetString(1);
                    if (unstable?.Contains(raw) == true) continue;
                    var fields = JsonConvert.DeserializeObject<string?[]>(raw);
                    if (fields is not { Length: 6 } || fields.Any(string.IsNullOrEmpty)) continue;
                    var destination = groups.GetString(0);
                    var expectedOrigin = new RecycleDestinationWitness(destination, fields[1]!, fields[2]!, fields[3]!, fields[4]!, fields[5], fields[0], Path.GetFileName(destination));
                    var key = (expectedOrigin.Parent!, expectedOrigin.Root);
                    if (!observations.TryGetValue(key, out var observation))
                    {
                        var actual = CaptureDestinationWitness(destination, expectedOrigin.Root);
                        observation = (actual, actual is { ParentVersion.Length: > 0 } ? ObserveParentNames(actual, ct) : null);
                        observations.Add(key, observation);
                    }
                    if (observation.Names != null && observation.Witness is { } known
                        && known with
                        {
                            Destination = expectedOrigin.Destination,
                            DestinationName = expectedOrigin.DestinationName,
                            ParentVersion = ParentOrigin(known.ParentVersion)
                        } == expectedOrigin)
                        verifiedGroups.Add(new(raw, known, observation.Names));
                }
            }
            if (protectiveOnly)
            {
                var stable = command.CreateParameter();
                stable.ParameterName = "$stable";
                stable.Value = JsonConvert.SerializeObject(verifiedGroups.Select(group => new { group.Scope, group.Names }));
                command.Parameters.Add(stable);
                var now = command.CreateParameter();
                now.ParameterName = "$now";
                now.Value = DateTime.UtcNow.Ticks;
                command.Parameters.Add(now);
            }
            command.CommandText = excludeKey == null ? query : "SELECT Key, Data, ExactRetirement FROM (" + query + ") WHERE Key<>$exclude";
            if (excludeKey != null)
            {
                var parameter = command.CreateParameter(); parameter.ParameterName = "$exclude"; parameter.Value = excludeKey;
                command.Parameters.Add(parameter);
            }
            var entries = new List<RecycleEntry>();
            var currentGroups = verifiedGroups.ToDictionary(group => group.Witness with
            { Destination = "", DestinationName = null, ParentVersion = ParentOrigin(group.Witness.ParentVersion) });
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = ReadProtectionEntry(reader.GetString(0), reader.GetString(1), verifyRetirements && reader.GetInt64(2) != 0);
                    var current = entry.DestinationRetiredAt != null && entry.DestinationWitness is { DestinationName.Length: > 0 } witness
                        && IsAsciiName(witness.DestinationName)
                        && witness.Parent != null && Path.Combine(witness.Parent, witness.DestinationName) == entry.Destination
                        && currentGroups.TryGetValue(witness with { Destination = "", DestinationName = null, ParentVersion = ParentOrigin(witness.ParentVersion) }, out var group)
                        && Array.BinarySearch(group.Names, witness.DestinationName, StringComparer.OrdinalIgnoreCase) < 0;
                    entries.Add(current ? entry : entry with { DestinationRetiredAt = null });
                }
            }
            // Native directory changes are not covered by the SQLite storage generation.
            // Compare actual names too: filesystem ctime is not a monotonic change counter.
            if (verifyRetirements)
            {
                var changed = verifiedGroups.Where(group => ObserveParentNames(group.Witness, ct) is not { } latest
                    || !latest.SequenceEqual(group.Names, StringComparer.Ordinal)).Select(group => group.Scope).ToHashSet(StringComparer.Ordinal);
                if (changed.Count > 0)
                    return ReadRows(db, query, excludeKey, ct, protectiveOnly, verifyRetirements: unstable == null, unstable: changed, captureAbsence: captureAbsence);
            }
            if (protectiveOnly && captureAbsence != null)
                foreach (var group in verifiedGroups)
                    captureAbsence(CreateAbsenceFence(group.Witness, group.Names));
            return entries;
        }
        finally { if (!wasOpen) db.Database.CloseConnection(); }
    }

    private static Func<CancellationToken, bool> CreateAbsenceFence(RecycleDestinationWitness witness, string[] names)
        => ct => ObserveParentNames(witness, ct) is { } current && current.SequenceEqual(names, StringComparer.Ordinal);

    private static bool IsAsciiName(string name) => name.All(ch => ch is >= ' ' and <= '~');

    private static string[]? ObserveParentNames(RecycleDestinationWitness expected, CancellationToken ct)
    {
        if (expected.Parent == null || CaptureDestinationWitness(expected.Destination, expected.Root) != expected) return null;
        try
        {
            var names = new List<string>();
            foreach (var path in Directory.EnumerateFileSystemEntries(expected.Parent))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                // Fall back to exact-path physical verification for Unicode names;
                // filesystem casefolding may not match SQLite's ASCII NOCASE.
                if (names.Count >= 10000 || !IsAsciiName(name)) return null;
                names.Add(name);
            }
            names.Sort((left, right) =>
            {
                var insensitive = StringComparer.OrdinalIgnoreCase.Compare(left, right);
                return insensitive != 0 ? insensitive : StringComparer.Ordinal.Compare(left, right);
            });
            return CaptureDestinationWitness(expected.Destination, expected.Root) == expected ? names.ToArray() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    private static RecycleEntry ReadProtectionEntry(string key, string data, bool exactRetirement)
    {
        var entry = ReadEntry(key, data);
        return entry.DestinationRetiredAt != null && !exactRetirement ? entry with { DestinationRetiredAt = null } : entry;
    }

    private static void WriteRetirementProof(TorrentarrDbContext db, RecycleEntry entry)
    {
        var key = RetirementProofKey(entry.Key);
        if (entry.DestinationRetiredAt != null && entry.DestinationWitness is { ParentVersion.Length: > 0 } witness
            && CaptureDestinationWitness(entry) == witness)
        {
            var data = JsonConvert.SerializeObject(entry);
            _ = ReadEntry(entry.Key, data); // Only a fully validated terminal row can publish an exclusion witness.
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({key}, {data}) ON CONFLICT(Key) DO UPDATE SET Data=excluded.Data");
        }
        else db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={key}");
    }

    internal List<RecycleEntry> ReadProtectiveEntries(string? excludeKey = null, CancellationToken ct = default,
        Action<Func<CancellationToken, bool>>? captureAbsence = null)
    {
        using var scope = Scope();
        return ReadProtectiveEntries(scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>(), excludeKey, ct, captureAbsence).ToList();
    }

    // The conflict query already proves grouped settled receipts absent. Read
    // individual omitted rows only when an open issue needs its exact retirement proof.
    internal List<RecycleEntry> ReadForInspection(string client, CancellationToken ct, Action<Func<CancellationToken, bool>>? captureAbsence = null,
        ISet<string>? issueTargets = null)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var entries = ReadProtectiveEntries(db, ct: ct, captureAbsence: captureAbsence).ToList();
        var present = entries.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var allTargets = db.OperationalIssues.AsNoTracking().Where(row => row.Code == RecyclePreviewEvidence.Code
                && row.ResolvedAt == null && (row.SubjectType == RecyclePreviewEvidence.Subject || row.SubjectType == "preview"))
            .AsEnumerable().Where(row => ClientIdentityQuery.Matches(row.ClientInstance, client))
            .SelectMany(RecyclePreviewEvidence.ExactTargetKeys).Distinct(StringComparer.Ordinal).ToArray();
        if (issueTargets != null) issueTargets.UnionWith(allTargets);
        var targets = allTargets.Where(key => !present.Contains(key)).ToArray();
        if (targets.Length == 0) return entries;
        foreach (var row in db.MaintenanceState.AsNoTracking().Where(row => targets.Contains(row.Key)).AsEnumerable())
        {
            ct.ThrowIfCancellationRequested();
            entries.Add(ReadProtectionEntry(row.Key, row.Data, exactRetirement: false));
        }
        return entries;
    }

    internal string[] DiscoveryIssuePaths(string client, CancellationToken ct)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        return db.OperationalIssues.AsNoTracking().Where(row => row.Code == RecyclePreviewEvidence.Code
                && row.ResolvedAt == null && row.SubjectType == RecyclePreviewEvidence.DiscoverySubject)
            .AsEnumerable().Where(row => { ct.ThrowIfCancellationRequested(); return ClientIdentityQuery.Matches(row.ClientInstance, client); })
            .Select(RecyclePreviewEvidence.DiscoveryPath).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    }

    // Legacy adoption needs the set of every recorded pathname, not all historical
    // JSON receipts or their individually re-observed filesystem evidence.
    internal HashSet<string> RecordedDestinationKeys(CancellationToken ct)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        IEnumerable<string> paths = db.Database.IsSqlite()
            ? db.Database.SqlQueryRaw<string>("SELECT json_extract(Data,'$.Destination') AS Value FROM torrentarr_maintenance_state WHERE instr(Key,'|recycle:')>0")
            : ReadRows(db, HistoricalQuery, ct: ct).Select(entry => entry.Destination);
        var keys = new HashSet<string>(SafeDeletionService.OrphanReferenceComparer);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            keys.Add(SafeDeletionService.OrphanReferenceKey(Path.GetFullPath(path)));
        }
        return keys;
    }

    public List<RecycleEntry> Read()
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        return ReadRows(db, HistoricalQuery);
    }

    internal static RecycleEntry ReadEntry(string key, string json)
    {
        var entry = JsonConvert.DeserializeObject<RecycleEntry>(json) ?? throw new InvalidDataException("Invalid recycle evidence; purge blocked.");
        if (string.IsNullOrWhiteSpace(entry.ClientInstanceId) || !Path.IsPathFullyQualified(entry.Destination)
            || entry.StorageRoot is { } root && !Path.IsPathFullyQualified(root)
            || entry.RecycledAt == default || entry.Key != key || entry.Key != Key(entry.ClientInstanceId, entry.Destination)
            || entry.PrivateCopies?.Any(path => !ValidPrivateCopy(entry, path)) == true
            || entry.PrivateCopyParents?.Any(pair => entry.PrivateCopies?.Contains(pair.Key, StringComparer.Ordinal) != true || string.IsNullOrEmpty(pair.Value)) == true
            || entry.State is not ("preparing" or "committed" or "needs-recovery" or "restored" or "purged")
            || entry.DestinationWitness is { } witness && (witness.Destination != entry.Destination || witness.Root != entry.StorageRoot
                || string.IsNullOrEmpty(witness.ParentIdentity) || string.IsNullOrEmpty(witness.RootIdentity) || string.IsNullOrEmpty(witness.MountIdentity)
                || witness.Parent != null && witness.Parent != Path.GetDirectoryName(entry.Destination)
                || witness.DestinationName != null && witness.DestinationName != Path.GetFileName(entry.Destination))
            || entry.DestinationRetiredAt is { } retired && (retired <= 0 || retired > DateTime.UtcNow.Ticks
                || entry.DestinationWitness == null || entry.State is not ("restored" or "purged")))
            throw new InvalidDataException("Invalid recycle identity or timestamp; purge blocked.");
        return entry;
    }

    private static bool ValidPrivateCopy(RecycleEntry entry, string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return false;
        return new[] { entry.Source, entry.Destination }.Any(destination => path.StartsWith(destination + ".", StringComparison.Ordinal)
            && path.EndsWith(".partial", StringComparison.Ordinal) && path.Length == destination.Length + 1 + 32 + ".partial".Length
            && Guid.TryParseExact(path.Substring(destination.Length + 1, 32), "N", out _));
    }

    public bool ReservePrivateCopy(string key, string path, CancellationToken ct)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var generation = SharedStorageGuard.StorageGeneration(db);
        var raw = MaintenancePersistence.ReadRaw(db, key);
        if (raw == null || !ValidPrivateCopy(ReadEntry(key, raw), path)) return false;
        if (config != null && registry != null && db.Database.IsSqlite())
        {
            var reserved = SharedStorageGuard.LocalProjectionProtection(db, config, registry)
                .Concat(ReadReservationPaths(db, ct, excludeKey: key)).ToArray();
            if (Overlaps([path], reserved, ct)) return false;
        }
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (db.Database.IsSqlite() && generation != SharedStorageGuard.StorageGeneration(db)) return false;
        var entry = ReadEntry(key, raw);
        var updated = JsonConvert.SerializeObject(entry with { PrivateCopies = (entry.PrivateCopies ?? []).Append(path).Distinct(StringComparer.Ordinal).ToArray() });
        if (db.Database.IsRelational())
        {
            if (db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={updated} WHERE Key={key} AND Data={raw}") != 1) return false;
        }
        else MaintenancePersistence.Write(db, key, JsonConvert.DeserializeObject<RecycleEntry>(updated)!);
        if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
        tx?.Commit(); return true;
    }

    public bool BindPrivateCopyParent(string key, string path, string parentIdentity)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (MaintenancePersistence.ReadRaw(db, key) is not { } raw) return false;
        var entry = ReadEntry(key, raw);
        if (entry.PrivateCopies?.Contains(path, StringComparer.Ordinal) != true || string.IsNullOrEmpty(parentIdentity)) return false;
        var parents = entry.PrivateCopyParents ?? new Dictionary<string, string>(StringComparer.Ordinal);
        if (parents.TryGetValue(path, out var previous) && previous != parentIdentity) return false;
        parents[path] = parentIdentity;
        MaintenancePersistence.Write(db, key, entry with { PrivateCopyParents = parents });
        tx?.Commit(); return true;
    }

    private static RecycleEntry WithoutPrivateCopy(RecycleEntry entry, string path)
    {
        var retained = entry.PrivateCopies?.Where(value => value != path).ToArray() ?? [];
        var parents = entry.PrivateCopyParents?.Where(pair => pair.Key != path).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return entry with { PrivateCopies = retained.Length == 0 ? null : retained, PrivateCopyParents = parents?.Count > 0 ? parents : null };
    }

    public void ReleasePrivateCopy(string key, string path)
    {
        using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var tx = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        if (MaintenancePersistence.ReadRaw(db, key) is not { } raw) return;
        var entry = ReadEntry(key, raw);
        if (entry.PrivateCopies?.Contains(path, StringComparer.Ordinal) != true) return;
        MaintenancePersistence.Write(db, key, WithoutPrivateCopy(entry, path));
        if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
        tx?.Commit();
    }

    public RecycleEntry Prepare(string client, string source, string destination, string storageRoot, string? hash = null,
        string? proofGeneration = null, bool verifyGeneration = false, CancellationToken ct = default)
    {
        var entry = new RecycleEntry(Key(client, destination), client, source, destination, DateTimeOffset.UtcNow, "preparing", hash) { StorageRoot = storageRoot };
        CreateEntries([entry], proofGeneration, verifyGeneration, ct); return entry;
    }

    internal void PrepareBatch(IReadOnlyList<RecycleEntry> entries, string? proofGeneration, CancellationToken ct = default)
        => CreateEntries(entries, proofGeneration, verifyGeneration: true, ct);

    public bool Contains(string client, string destination)
    {
        using var scope = Scope();
        var key = Key(client, destination);
        return scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().MaintenanceState.Any(row => row.Key == key);
    }

    public void Create(RecycleEntry entry, string? proofGeneration = null, bool verifyGeneration = false, CancellationToken ct = default)
        => CreateEntries([entry], proofGeneration, verifyGeneration, ct);

    private void CreateEntries(IReadOnlyList<RecycleEntry> entries, string? proofGeneration, bool verifyGeneration, CancellationToken ct)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        if (entries.Count == 0) return;
        ct.ThrowIfCancellationRequested();
        if (entries.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count() != entries.Count)
            throw new IOException("Recycle batch has duplicate destinations.");
        if (db.Database.IsRelational())
        {
            var generation = SharedStorageGuard.StorageGeneration(db);
            if (db.Database.IsSqlite() && verifyGeneration && generation != proofGeneration)
                throw new FileReferenceInspectionDeferredException("Storage reservations changed after reference verification; retry with fresh file-reference evidence.");
            if (config != null && registry != null && db.Database.IsSqlite())
            {
                var local = entries.SelectMany(RecycleReservationReferences.ActivePaths).ToArray();
                var reserved = SharedStorageGuard.LocalProjectionProtection(db, config, registry)
                    .Concat(ReadReservationPaths(db, ct)).ToArray();
                if (Overlaps(local, reserved, ct) || BatchOverlaps(entries, ct))
                    throw new FileReferenceInspectionDeferredException("Recycle paths overlap or cannot be verified independent of another storage reservation.");
            }
            var witnesses = new Dictionary<string, RecycleDestinationWitness?>(StringComparer.Ordinal);
            foreach (var entry in entries) { ct.ThrowIfCancellationRequested(); witnesses.Add(entry.Key, CaptureDestinationWitness(entry)); }
            using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
            if (db.Database.IsSqlite() && generation != SharedStorageGuard.StorageGeneration(db))
                throw new FileReferenceInspectionDeferredException("Storage reservations changed before recycle admission; retry with fresh file-reference evidence.");
            var created = new List<(string Key, string Data)>();
            foreach (var entry in entries)
            {
                var json = JsonConvert.SerializeObject(entry with { DestinationWitness = witnesses.GetValueOrDefault(entry.Key), DestinationRetiredAt = null });
                if (db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({entry.Key}, {json}) ON CONFLICT(Key) DO NOTHING") != 1)
                {
                    // Preserve the competing receipt, but retire only this unstarted batch's exact inserts.
                    foreach (var inserted in created)
                        db.Database.ExecuteSqlInterpolated($"DELETE FROM torrentarr_maintenance_state WHERE Key={inserted.Key} AND Data={inserted.Data}");
                    if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
                    transaction?.Commit();
                    throw new IOException("Recycle destination is already recorded; retry with a new destination.");
                }
                created.Add((entry.Key, json));
            }
            if (db.Database.IsSqlite()) SharedStorageGuard.AdvanceProjectionGeneration(db);
            transaction?.Commit();
            return;
        }
        db.MaintenanceState.AddRange(entries.Select(entry => new Torrentarr.Infrastructure.Database.Models.MaintenanceState { Key = entry.Key, Data = JsonConvert.SerializeObject(entry) }));
        db.SaveChanges();
    }

    internal static IEnumerable<string> ReadReservationPaths(TorrentarrDbContext db, CancellationToken ct, string? excludeKey = null)
    {
        var entries = ReadProtectiveEntries(db, excludeKey, ct);
        return entries.SelectMany(RecycleReservationReferences.ActivePaths)
            .Concat(SafeDeletionService.ResidualRecyclePaths(entries, new PathMappingService(), ct));
    }

    private static bool Overlaps(string[] first, string[] second, CancellationToken ct, TimeSpan? budget = null)
        => MappedPayloadReferences.ReservationsOverlap(first, second, ct, timeBudget: budget, allowSmb: true) != false;

    private static bool BatchOverlaps(IReadOnlyList<RecycleEntry> entries, CancellationToken ct)
    {
        if (entries.Count < 2) return false;
        var groups = entries.Select(entry => RecycleReservationReferences.ActivePaths(entry).ToArray()).ToArray();
        var budget = TimeSpan.FromSeconds(30);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var probe = new MappedPayloadReferences.ReservationScope(groups.SelectMany(paths => paths), ct, budget, allowSmb: true);
        var lexical = new Dictionary<string, int>(SafeDeletionService.OrphanReferenceComparer);
        var objects = new Dictionary<string, int>(StringComparer.Ordinal);
        var physical = new Dictionary<string, int>(SafeDeletionService.OrphanReferenceComparer);
        static bool Conflicts(Dictionary<string, int> seen, string key, int owner)
            => seen.TryGetValue(key, out var previous) ? previous != owner : !seen.TryAdd(key, owner);
        // Batches are files, not directory registrations. Inspect each exact name once,
        // rather than repeating NlogN native identity probes on large multifile torrents.
        for (var owner = 0; owner < groups.Length; owner++)
            foreach (var path in groups[owner])
            {
                ct.ThrowIfCancellationRequested();
                if (clock.Elapsed > budget || Conflicts(lexical, SafeDeletionService.OrphanReferenceKey(Path.GetFullPath(path)), owner)
                    || probe.Inspect(path) is not { Entry: not null } identity
                    || identity.Object != null && Conflicts(objects, identity.Object, owner)
                    || Conflicts(physical, identity.Entry, owner)) return true;
            }
        foreach (var (entry, owner) in physical)
            for (var split = entry.IndexOf('/'); split >= 0; split = entry.IndexOf('/', split + 1))
                if (physical.TryGetValue(entry[..split], out var ancestor) && ancestor != owner) return true;
        return clock.Elapsed > budget || !probe.IsCurrent();
    }

    private static RecycleDestinationWitness? CaptureDestinationWitness(RecycleEntry entry)
        => CaptureDestinationWitness(entry.Destination, entry.StorageRoot);

    private static RecycleDestinationWitness? CaptureDestinationWitness(string destination, string? root)
    {
        try
        {
            var parent = Path.GetDirectoryName(destination);
            if (parent == null || root == null || new PathMappingService().ValidateLocalPath(destination, root) != null) return null;
            var parentId = RecycleFileIdentity.ReadBackupIdentity(parent, directory: true);
            var rootId = RecycleFileIdentity.ReadBackupIdentity(root, directory: true);
            var mount = FreeSpaceService.StorageIdentity(parent, distinguishMounts: true);
            return string.IsNullOrEmpty(parentId) || string.IsNullOrEmpty(rootId) || string.IsNullOrEmpty(mount)
                ? null : new(destination, root, parentId, rootId, mount, RootHardlinkInspector.ReadDirectoryChangeVersion(parent), parent, Path.GetFileName(destination));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }

    // A retirement is only reusable when the same native parent/root/mount
    // remains unchanged around a positively verified absence observation.
    private static RecycleDestinationWitness? ObserveDestinationAbsence(RecycleEntry entry, CancellationToken ct)
    {
        if (entry.DestinationWitness is not { } witness || CaptureDestinationWitness(entry) is not { ParentVersion.Length: > 0 } before
            || ParentOrigin(witness.ParentVersion) is not { } origin || ParentOrigin(before.ParentVersion) != origin
            || before with { ParentVersion = null, Parent = null, DestinationName = null } != witness with { ParentVersion = null, Parent = null, DestinationName = null }) return null;
        var probe = new MappedPayloadReferences.ReservationScope([entry.Destination], ct, TimeSpan.FromSeconds(15), allowSmb: true);
        return probe.Inspect(entry.Destination) is { Object: null, Entry: not null } && probe.IsCurrent()
            && CaptureDestinationWitness(entry) == before ? before : null;
    }

    internal static bool MatchesDestinationOrigin(RecycleEntry entry)
        => entry.DestinationWitness is not { } witness || CaptureDestinationWitness(entry) is { } current
            && (witness.ParentVersion == null || ParentOrigin(witness.ParentVersion) is { } origin && ParentOrigin(current.ParentVersion) == origin)
            && current with { ParentVersion = null, Parent = null, DestinationName = null } == witness with { ParentVersion = null, Parent = null, DestinationName = null };

    public void Write(RecycleEntry entry)
    {
        using var scope = Scope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var generation = SharedStorageGuard.StorageGeneration(db);
        var original = MaintenancePersistence.ReadRaw(db, entry.Key);
        var witness = original == null ? null : ReadEntry(entry.Key, original).DestinationWitness;
        var retirement = entry.State is "restored" or "purged" && witness != null
            ? ObserveDestinationAbsence(entry with { DestinationWitness = witness }, CancellationToken.None) : null;
        using var transaction = db.Database.IsSqlite() ? db.Database.BeginTransaction() : null;
        // A caller may still hold the original entry from before private-copy admission.
        // Lifecycle transitions must not discard a durable copy reservation.
        if (MaintenancePersistence.ReadRaw(db, entry.Key) is { } raw)
        {
            var current = ReadProtectionEntry(entry.Key, raw, MaintenancePersistence.ReadRaw(db, RetirementProofKey(entry.Key)) == raw);
            var retainedWitness = current.DestinationWitness is { } saved && saved.Destination == entry.Destination && saved.Root == entry.StorageRoot
                ? saved : null;
            entry = entry with
            {
                PrivateCopies = current.PrivateCopies,
                PrivateCopyParents = current.PrivateCopyParents,
                DestinationWitness = retainedWitness == witness && generation == SharedStorageGuard.StorageGeneration(db) && retirement != null
                    ? retirement : retainedWitness,
                DestinationRetiredAt = retainedWitness == witness && generation == SharedStorageGuard.StorageGeneration(db) && retirement != null
                    ? DateTime.UtcNow.Ticks : null
            };
        }
        _ = ReadEntry(entry.Key, JsonConvert.SerializeObject(entry));
        MaintenancePersistence.Write(db, entry.Key, entry);
        if (db.Database.IsSqlite())
        {
            WriteRetirementProof(db, entry);
            SharedStorageGuard.AdvanceProjectionGeneration(db);
        }
        transaction?.Commit();
    }
    internal static async Task RecoverRetiredDestinationsAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        // Other platforms still inspect the exact current destination; without
        // a native directory change witness this background index cannot retire it.
        if (!db.Database.IsSqlite() || !OperatingSystem.IsLinux()) return;
        const string key = "monitor:recycle-destination-retirement-cursor:v1";
        var cursor = SharedStorageGuard.ReadRecoveryCursor(db, key, out var original);
        Task<Torrentarr.Infrastructure.Database.Models.MaintenanceState[]> Page(string after) => db.MaintenanceState.FromSqlInterpolated($"""
            SELECT candidate.Key, candidate.Data FROM torrentarr_maintenance_state candidate WHERE Key > {after} AND instr(Key,'|recycle:')>0
                AND CASE WHEN json_valid(Data) THEN json_extract(Data,'$.State') END IN ('restored','purged')
                AND CASE WHEN json_valid(Data) THEN json_type(Data,'$.DestinationWitness') END='object'
                AND NOT EXISTS (SELECT 1 FROM torrentarr_maintenance_state proof
                    WHERE proof.Key={RetirementProofPrefix} || hex(candidate.Key) AND proof.Data=candidate.Data)
            ORDER BY Key LIMIT 8
            """).AsNoTracking().ToArrayAsync(ct);
        var rows = await Page(cursor);
        if (rows.Length == 0 && cursor.Length > 0) rows = await Page("");
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var row in rows)
        {
            if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, key, original, row.Key)) break;
            original = MaintenancePersistence.ReadRaw(db, key);
            try
            {
                var entry = ReadEntry(row.Key, row.Data);
                var generation = SharedStorageGuard.StorageGeneration(db);
                // Current grouped reads validate exact historical companions without
                // rewriting them merely because unrelated names changed the parent ctime.
                if (MaintenancePersistence.ReadRaw(db, RetirementProofKey(row.Key)) == row.Data) continue;
                if (ObserveDestinationAbsence(entry, ct) is not { } retirement) continue;
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                if (generation != SharedStorageGuard.StorageGeneration(db)) continue;
                var retired = entry with { DestinationWitness = retirement, DestinationRetiredAt = DateTime.UtcNow.Ticks };
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(retired)} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
                    WriteRetirementProof(db, retired);
                    SharedStorageGuard.AdvanceProjectionGeneration(db);
                }
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.Data.Common.DbException) { }
        }
    }

    internal static async Task RecoverRetiredPrivateCopiesAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        const string cursorKey = "monitor:recycle-private-copy-cursor:v1";
        var cursor = SharedStorageGuard.ReadRecoveryCursor(db, cursorKey, out var original);
        Task<Torrentarr.Infrastructure.Database.Models.MaintenanceState[]> Page(string after) => db.MaintenanceState.FromSqlInterpolated($"""
            SELECT Key, Data FROM torrentarr_maintenance_state
            WHERE Key > {after} AND instr(Key,'|recycle:')>0 AND instr(Data,'"PrivateCopyParents"')>0
            ORDER BY Key LIMIT 8
            """).AsNoTracking().ToArrayAsync(ct);
        var rows = await Page(cursor);
        if (rows.Length == 0 && cursor.Length > 0) rows = await Page("");
        var budget = System.Diagnostics.Stopwatch.StartNew();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, cursorKey, original, row.Key)) break;
            original = MaintenancePersistence.ReadRaw(db, cursorKey);
            try
            {
                var entry = ReadEntry(row.Key, row.Data);
                // Preparing/recovery entries can still be in use. A terminal receipt plus the
                // exact original parent and verified absence is required to retire a stale copy.
                if (entry.State is not ("committed" or "restored" or "purged") || entry.PrivateCopyParents == null) continue;
                var current = entry;
                var pathCursorKey = cursorKey + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Key)));
                var pathCursor = SharedStorageGuard.ReadRecoveryCursor(db, pathCursorKey, out var pathOriginal);
                var paths = entry.PrivateCopyParents.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
                foreach (var (path, identity) in paths.Where(pair => string.CompareOrdinal(pair.Key, pathCursor) > 0)
                    .Concat(paths.Where(pair => string.CompareOrdinal(pair.Key, pathCursor) <= 0)).Take(8))
                {
                    if (budget.Elapsed > TimeSpan.FromSeconds(15) || !MaintenancePersistence.TryCommitInspectionCursor(db, pathCursorKey, pathOriginal, path)) break;
                    pathOriginal = MaintenancePersistence.ReadRaw(db, pathCursorKey);
                    var parent = Path.GetDirectoryName(path);
                    if (parent == null || RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) != identity) continue;
                    try { _ = File.GetAttributes(path); continue; }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
                    if (RecycleFileIdentity.ReadBackupIdentity(parent, directory: true) == identity) current = WithoutPrivateCopy(current, path);
                }
                if (current == entry) continue;
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var hadRetirementProof = entry.DestinationRetiredAt != null && entry.DestinationWitness is { ParentVersion.Length: > 0 } witness
                    && CaptureDestinationWitness(entry) == witness && MaintenancePersistence.ReadRaw(db, RetirementProofKey(row.Key)) == row.Data;
                if (!hadRetirementProof) current = current with { DestinationRetiredAt = null };
                if (await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={JsonConvert.SerializeObject(current)} WHERE Key={row.Key} AND Data={row.Data}", ct) == 1)
                {
                    WriteRetirementProof(db, current);
                    SharedStorageGuard.AdvanceProjectionGeneration(db);
                    if (current.PrivateCopyParents == null) await MaintenancePersistence.DeleteAsync(db, pathCursorKey, ct);
                }
                await tx.CommitAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or System.Data.Common.DbException) { }
        }
    }

    private IServiceScope Scope() => scopes?.CreateScope() ?? throw new InvalidOperationException("Durable recycle storage is unavailable; content is preserved.");
}
