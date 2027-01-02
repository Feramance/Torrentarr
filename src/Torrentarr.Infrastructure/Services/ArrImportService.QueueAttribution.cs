using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.ApiClients.Arr;

namespace Torrentarr.Infrastructure.Services;

public partial class ArrImportService
{
    private async Task RefreshAffectedQueueArrInstancesAsync(OperationalIssue hold, IssueEvidence evidence, DateTime started, CancellationToken ct)
    {
        if (!_config.IsOperationCurrent() || _config.GetTorrentClient(hold.ClientInstance)?.Disabled != false
            || _qbitManager.GetClient(hold.ClientInstance) is not { } target) return;
        var currentScope = QueueAttributionScope(_config);
        var sameScope = evidence.AffectedArrScope == currentScope;
        var sections = _config.ArrInstances.Where(pair => !string.IsNullOrWhiteSpace(pair.Value.URI)
                && pair.Value.URI != "CHANGE_ME" && !string.IsNullOrWhiteSpace(pair.Value.APIKey))
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).ToArray();
        if (sections.Length == 0) return;
        var offset = sameScope ? Math.Max(0, evidence.AffectedArrScanOffset) % sections.Length : 0;
        var observed = 0;
        var affected = (sameScope ? evidence.AffectedArrInstances ?? [] : []).Where(id => _config.ArrInstances.ContainsKey(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (await target.GetTorrentAsync(hold.SubjectId, limit.Token) is { } torrent
                && HashMatches(torrent.Hash, hold.SubjectId) && QueuePayloadPath(torrent.ContentPath) != null)
            {
                var targetIdentity = SnapshotQueueTorrent(torrent)!;
                for (var i = 0; i < Math.Min(4, sections.Length); i++)
                {
                    if (limit.IsCancellationRequested) break;
                    var (section, arr) = sections[(offset + i) % sections.Length];
                    observed++;
                    try
                    {
                        using var queue = OpenParkingQueue(arr);
                        var snapshot = await queue.Read(limit.Token);
                        var rows = snapshot.Where(row => HashMatches(row.Hash, hold.SubjectId)).ToArray();
                        if (rows.Length == 0)
                        {
                            if (snapshot.All(row => !string.IsNullOrWhiteSpace(row.Hash))) affected.Remove(section);
                            continue;
                        }
                        if (rows.Any(row => row.Id <= 0)) continue;
                        var routes = await ReadQueueClientRoutesAsync(queue.Adapter, limit.Token);
                        if (rows.All(row => !string.IsNullOrWhiteSpace(row.DownloadClient)
                            && routes.TryGetValue(row.DownloadClient, out var other)
                            && !other.Instance.Equals(hold.ClientInstance, StringComparison.OrdinalIgnoreCase)))
                        {
                            affected.Remove(section);
                            continue;
                        }
                        var verified = rows.Any(row => !string.IsNullOrWhiteSpace(row.DownloadClient)
                            && routes.TryGetValue(row.DownloadClient, out var route)
                            && route.Instance.Equals(hold.ClientInstance, StringComparison.OrdinalIgnoreCase));
                        if (!verified && rows.Any(row => string.IsNullOrWhiteSpace(row.DownloadClient) && QueuePayloadPath(row.OutputPath) != null))
                        {
                            if (!routes.Values.Any(route => route.Instance.Equals(hold.ClientInstance, StringComparison.OrdinalIgnoreCase))
                                || await ReadQueueTorrentCopiesAsync(hold.ClientInstance, hold.SubjectId, target, targetIdentity, limit.Token)
                                    is not { } inventory) continue;
                            var mappings = await queue.Adapter.ReadActivityAsync("remotepathmapping", limit.Token);
                            verified = rows.Any(row => string.IsNullOrWhiteSpace(row.DownloadClient)
                                && AttributeQueuePath(row.OutputPath, inventory.Copies, mappings) is { } owner
                                && owner.Equals(hold.ClientInstance, StringComparison.OrdinalIgnoreCase));
                            if (verified)
                            {
                                // A mapping response may arrive after an observed copy changes or appears.
                                foreach (var copy in inventory.Observed.OrderBy(copy => copy.Id.Equals(hold.ClientInstance, StringComparison.OrdinalIgnoreCase)))
                                {
                                    if (SnapshotQueueTorrent(await copy.Client.GetTorrentAsync(hold.SubjectId, limit.Token)) == copy.Identity) continue;
                                    verified = false;
                                    break;
                                }
                                verified &= !limit.IsCancellationRequested && inventory.Observed.All(copy =>
                                    ReferenceEquals(_qbitManager.GetClient(copy.Id), copy.Client));
                            }
                        }
                        if (verified) affected.Add(section);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug("Queue attribution unavailable for Arr {Section} ({ErrorType})", section, ex.GetType().Name);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug("Queue attribution unavailable ({ErrorType})", ex.GetType().Name);
        }
        if (!_config.IsOperationCurrent() || ct.IsCancellationRequested) return;
        var updated = System.Text.Json.JsonSerializer.Serialize(evidence with
        {
            AffectedArrInstances = affected.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            AffectedArrCheckedAt = started,
            AffectedArrScanOffset = (offset + Math.Max(1, observed)) % sections.Length,
            AffectedArrScope = currentScope
        });
        // Do not write evidence over a newly observed, resolved, or replaced issue.
        await _dbContext.OperationalIssues.Where(row => row.Id == hold.Id && row.ResolvedAt == null
            && row.ArrInstance == hold.ArrInstance && row.ClientInstance == hold.ClientInstance
            && row.LastObserved == hold.LastObserved && row.EvidenceJson == hold.EvidenceJson)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceJson, updated), ct);
    }

    internal static string QueueAttributionScope(TorrentarrConfig config) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            Arr = config.ArrInstances.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new { pair.Key, pair.Value.Type, Server = ArrActivityTracking.ServerKey(pair.Value) }),
            Clients = config.GetAllTorrentClients().OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new { pair.Key, pair.Value.Disabled, Server = ParkingClientIdentity(pair.Value) })
        })));

    internal sealed record QueueTorrentCopy(string Client, string Host, string Path);

    private sealed record QueueTorrentIdentity(string Hash, long AddedOn, string? Endpoint, string Content, string Save);

    private static QueueTorrentIdentity? SnapshotQueueTorrent(TorrentInfo? copy)
        => copy == null ? null : new(copy.Hash.ToUpperInvariant(), copy.AddedOn, copy.EndpointBinding, copy.ContentPath, copy.SavePath);

    private async Task<(List<QueueTorrentCopy> Copies, List<(string Id, ITorrentClient Client, QueueTorrentIdentity? Identity)> Observed)?>
        ReadQueueTorrentCopiesAsync(string target, string hash, ITorrentClient targetClient, QueueTorrentIdentity targetIdentity, CancellationToken ct)
    {
        var endpoints = _config.GetAllTorrentClients().Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Host)
            && pair.Value.Host != "CHANGE_ME").ToArray();
        if (endpoints.Length is 0 or > 8) return null;
        var copies = new List<QueueTorrentCopy>();
        var observed = new List<(string Id, ITorrentClient Client, QueueTorrentIdentity? Identity)>();
        foreach (var (id, settings) in endpoints)
        {
            if (settings.Disabled || _qbitManager.GetClient(id) is not { } client) return null;
            var isTarget = id.Equals(target, StringComparison.OrdinalIgnoreCase);
            if (isTarget && !ReferenceEquals(client, targetClient)) return null;
            var identity = isTarget ? targetIdentity : SnapshotQueueTorrent(await client.GetTorrentAsync(hash, ct));
            observed.Add((id, client, identity));
            if (identity == null) continue;
            if (!HashMatches(identity.Hash, hash) || QueueClientHost(settings) is not { } host || QueuePayloadPath(identity.Content) == null)
                return null;
            copies.Add(new(id, host, identity.Content));
        }
        return observed.Any(copy => copy.Id.Equals(target, StringComparison.OrdinalIgnoreCase)) ? (copies, observed) : null;
    }

    private static string? QueueClientHost(TorrentClientInstanceConfig settings)
    {
        var url = settings.Host.Contains("://", StringComparison.Ordinal) ? settings.Host : $"http://{settings.Host}";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.IdnHost)
            ? uri.IdnHost.Trim('[', ']') : null;
    }

    internal static string? AttributeQueuePath(string? output, IReadOnlyList<QueueTorrentCopy> copies, JArray mappings)
    {
        if (QueuePayloadPath(output) is not { } path) return null;
        string? match = null;
        var canonical = NormalizeQueueAlias(path);
        var possibleOwners = 0;
        foreach (var copy in copies)
        {
            var aliases = QueuePathAliases(copy, copies, mappings);
            if (aliases == null) return null;
            if (aliases.Any(alias => QueueAliasesOverlap(NormalizeQueueAlias(alias), canonical))
                && ++possibleOwners > 1) return null;
            if (aliases.Contains(path, StringComparer.Ordinal)) match = copy.Client;
        }
        return match;
    }

    // Null means the mapping evidence is invalid/ambiguous, not a proof of a different path.
    private static string[]? QueuePathAliases(QueueTorrentCopy copy, IReadOnlyList<QueueTorrentCopy> copies, JArray mappings)
    {
        var configured = ReadQueuePathMappings(copy.Host, mappings);
        if (configured == null || configured.Length > 0 && copies.Count(other => other.Host.Equals(copy.Host, StringComparison.OrdinalIgnoreCase)) != 1)
            return null;
        return QueuePathAliases(copy.Path, configured);
    }

    private static (string Remote, string Local)[]? ReadQueuePathMappings(string host, JArray mappings)
    {
        if (mappings.Any(row => row is not JObject item || ArrQueuePaging.HasAmbiguousFields(item)
            || row["host"]?.Type != JTokenType.String || row["remotePath"]?.Type != JTokenType.String
            || row["localPath"]?.Type != JTokenType.String)) return null;
        // Validate independently of the Torrentarr host OS: destination is in the Arr container.
        var configured = mappings.OfType<JObject>().Where(entry =>
                entry.Value<string>("host")!.Trim('[', ']').Equals(host, StringComparison.OrdinalIgnoreCase))
            .Select(entry => (Remote: MappingPrefix(entry.Value<string>("remotePath")),
                Local: MappingPrefix(entry.Value<string>("localPath")))).ToArray();
        if (configured.Any(mapping => mapping.Remote == null || mapping.Local == null)) return null;
        return configured.OrderByDescending(mapping => mapping.Remote!.Length)
            .Select(mapping => (mapping.Remote!, mapping.Local!)).ToArray();
    }

    // A configured mapping may start at a filesystem root, even though a root alone cannot prove payload ownership.
    private static string? MappingPrefix(string? path) => NativeClientPath.TryNormalize(path, out var normalized)
        ? NativeClientPath.IsWindows(path) ? normalized.ToUpperInvariant() : normalized : null;

    private static bool SameQueueMappings(string host, JArray first, JArray second)
    {
        var earlier = ReadQueuePathMappings(host, first);
        var current = ReadQueuePathMappings(host, second);
        return earlier != null && current != null && earlier.OrderBy(item => item.Remote, StringComparer.Ordinal).ThenBy(item => item.Local, StringComparer.Ordinal)
            .SequenceEqual(current.OrderBy(item => item.Remote, StringComparer.Ordinal).ThenBy(item => item.Local, StringComparer.Ordinal));
    }

    private static string[]? QueuePathAliases(string path, (string Remote, string Local)[] configured, bool includeMappedRoot = false)
    {
        if (QueuePayloadPath(path) is not { } source) return null;
        (string Remote, string Local)? match = null;
        foreach (var mapping in configured)
        {
            if (NativeClientPath.IsWindows(source) != NativeClientPath.IsWindows(mapping.Remote)
                || source != mapping.Remote && !source.StartsWith(mapping.Remote.EndsWith('/') ? mapping.Remote : mapping.Remote + "/", StringComparison.Ordinal)) continue;
            if (match is { } longest)
            {
                if (mapping.Remote.Length == longest.Remote.Length) return null;
                break;
            }
            match = mapping;
        }
        if (match is not { } prefix) return [source];
        if (TranslateImportPath(path, prefix.Remote, prefix.Local) is { } translated) return [source, translated];
        // A pack mapped to a filesystem root can have exact file aliases, but the root itself only proves possible queue overlap.
        return includeMappedRoot && source == prefix.Remote && QueuePayloadPath(prefix.Local) == null
            ? [source, prefix.Local] : null;
    }
}
