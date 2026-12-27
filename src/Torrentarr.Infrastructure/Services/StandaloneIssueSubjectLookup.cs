using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

// Standalone does not run torrent automation. Give legacy issue rows one bounded,
// read-only lookup per observation tick without doing I/O in the Issues endpoint.
public sealed class StandaloneIssueSubjectLookup(TorrentarrConfig config, ITorrentClientRegistry registry)
{
    private sealed record Entry(DateTimeOffset Until, long Revision, ITorrentClient Client, TorrentSubjectDisplay? Display);
    private readonly ConcurrentDictionary<(string Client, string Hash), Entry> _recent = new();
    private long _after;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    internal TorrentSubjectDisplay? Get(string client, string hash) =>
        _recent.TryGetValue(Key(client, hash), out var entry)
        && entry.Revision == config.LatestRevision && entry.Until > Clock.GetUtcNow()
        && ReferenceEquals(entry.Client, registry.GetClient(client)) ? entry.Display : null;

    internal async Task WarmAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        var now = Clock.GetUtcNow();
        var revision = config.Revision;
        foreach (var (key, entry) in _recent)
            if (entry.Until <= now || entry.Revision != revision) _recent.TryRemove(key, out _);
        if (_recent.Count >= 256) return;

        var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.Id > _after && i.ResolvedAt == null
            && i.SubjectType == "torrent" && i.ClientInstance != "").OrderBy(i => i.Id).Take(32).ToListAsync(ct);
        if (rows.Count == 0) _after = 0;
        foreach (var issue in rows)
        {
            _after = issue.Id;
            var id = issue.ClientInstance;
            var hash = issue.SubjectId;
            var key = Key(id, hash);
            if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit) || _recent.ContainsKey(key)
                || (issue.EvidenceForDisplay?.TorrentSubject is { } display && display.Matches(id, hash))
                || config.GetTorrentClient(id) is not { Disabled: false }
                || registry.GetClient(id) is not { Identity.Type: "qbittorrent" } client) continue;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(2));
                var torrent = await client.GetTorrentAsync(hash, deadline.Token);
                if (revision == config.LatestRevision && ReferenceEquals(client, registry.GetClient(id)))
                {
                    var found = torrent != null && string.Equals(hash, torrent.Hash, StringComparison.OrdinalIgnoreCase);
                    _recent[key] = new(Clock.GetUtcNow().AddMinutes(5), revision, client, found
                        ? new(id, hash, DiagnosticText.Safe(torrent!.Name), DiagnosticText.Safe(torrent.Category)) : null);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                _recent[key] = new(Clock.GetUtcNow().AddMinutes(1), revision, client, null);
            }
            return;
        }
    }

    private static (string Client, string Hash) Key(string client, string hash) =>
        (client.ToUpperInvariant(), hash.ToUpperInvariant());
}
