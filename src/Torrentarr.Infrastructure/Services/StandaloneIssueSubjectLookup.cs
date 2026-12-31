using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// Standalone mode has no Host automation inventory. Perform at most one bounded,
// read-only lookup per observation tick without native I/O in the Issues endpoint.
public sealed class StandaloneIssueSubjectLookup(TorrentarrConfig config, ITorrentClientRegistry registry)
{
    private sealed record ConnectionIdentity(string Value);
    private readonly ConditionalWeakTable<ITorrentClient, ConnectionIdentity> _connections = new();
    private readonly string _session = Guid.NewGuid().ToString("N");
    private long _after;
    internal TimeProvider Clock { get; set; } = TimeProvider.System;
    private string Connection(ITorrentClient client) => _connections.GetValue(client, _ => new(Guid.NewGuid().ToString("N"))).Value;

    internal TorrentSubjectDisplay? Get(TorrentarrDbContext db, string client, string hash)
    {
        if (!db.Database.IsSqlite() || config.GetLatestTorrentClient(client) is not { Disabled: false }
            || registry.GetClient(client) is not { } native) return null;
        var key = Key(client, hash);
        var connection = Connection(native);
        var revision = config.LatestRevision;
        var now = Clock.GetUtcNow().UtcTicks;
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("derived issue display cache");
            db.Database.SetCommandTimeout(1);
            var entry = db.Set<StandaloneIssueSubjectRecord>().AsNoTracking().SingleOrDefault(row =>
                row.Client == key.Client && row.Hash == key.Hash && row.Session == _session
                && row.Revision == revision && row.ConnectionToken == connection && row.ExpiresUtcTicks > now);
            return entry is { Found: true } && revision == config.LatestRevision && ReferenceEquals(native, registry.GetClient(client))
                ? new(client, hash, entry.Name, entry.Category) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { return null; }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    internal async Task WarmAsync(TorrentarrDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlite()) return;
        var now = Clock.GetUtcNow();
        var revision = config.Revision;
        var timeout = db.Database.GetCommandTimeout();
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("derived issue display cache");
            db.Database.SetCommandTimeout(1);
            var stale = db.Set<StandaloneIssueSubjectRecord>().Where(row => row.Session != _session
                || row.Revision != revision || row.ExpiresUtcTicks <= now.UtcTicks);
            if (await stale.AnyAsync(ct)) await stale.ExecuteDeleteAsync(ct);
            var current = await db.Set<StandaloneIssueSubjectRecord>().AsNoTracking()
                .Select(row => new { row.Client, row.Hash, row.ConnectionToken }).ToListAsync(ct);
            var configured = config.GetAllTorrentClients().Keys.ToDictionary(id => id.ToUpperInvariant(), id => id);
            var recent = new HashSet<(string Client, string Hash)>();
            foreach (var group in current.GroupBy(row => row.Client))
            {
                var token = configured.TryGetValue(group.Key, out var id) && registry.GetClient(id) is { } native ? Connection(native) : null;
                foreach (var row in group.Where(row => row.ConnectionToken == token)) recent.Add((row.Client, row.Hash));
                if (group.All(row => row.ConnectionToken == token)) continue;
                await db.Set<StandaloneIssueSubjectRecord>().Where(row => row.Client == group.Key
                    && row.Session == _session && row.ConnectionToken != token).ExecuteDeleteAsync(ct);
            }
            if (recent.Count >= 256) return;
            var rows = await db.OperationalIssues.AsNoTracking().Where(i => i.Id > _after && i.ResolvedAt == null
                && i.SubjectType == "torrent" && i.ClientInstance != "").OrderBy(i => i.Id).Take(32).ToListAsync(ct);
            if (rows.Count == 0) _after = 0;
            foreach (var issue in rows)
            {
                _after = issue.Id;
                var id = issue.ClientInstance;
                var hash = issue.SubjectId;
                var key = Key(id, hash);
                if (hash.Length is not (40 or 64) || !hash.All(Uri.IsHexDigit) || recent.Contains(key)
                    || (issue.EvidenceForDisplay?.TorrentSubject is { } display && display.Matches(id, hash))
                    || config.GetTorrentClient(id) is not { Disabled: false }
                    || registry.GetClient(id) is not { Identity.Type: "qbittorrent" } client) continue;
                TorrentSubjectDisplay? observed = null;
                var duration = TimeSpan.FromMinutes(5);
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    deadline.CancelAfter(TimeSpan.FromSeconds(2));
                    var torrent = await client.GetTorrentAsync(hash, deadline.Token);
                    if (torrent != null && string.Equals(hash, torrent.Hash, StringComparison.OrdinalIgnoreCase))
                        observed = new(id, hash, DiagnosticText.Safe(torrent.Name), DiagnosticText.Safe(torrent.Category));
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    duration = TimeSpan.FromMinutes(1);
                }
                if (revision == config.LatestRevision && ReferenceEquals(client, registry.GetClient(id)))
                {
                    var expires = Clock.GetUtcNow().Add(duration).UtcTicks;
                    var token = Connection(client);
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO torrentarr_issue_subject_cache (Client, Hash, Session, ConnectionToken, Revision, ExpiresUtcTicks, Name, Category, Found)
                        VALUES ({key.Client}, {key.Hash}, {_session}, {token}, {revision}, {expires}, {observed?.Name}, {observed?.Category}, {observed != null})
                        ON CONFLICT(Client, Hash) DO UPDATE SET Session=excluded.Session, ConnectionToken=excluded.ConnectionToken,
                            Revision=excluded.Revision, ExpiresUtcTicks=excluded.ExpiresUtcTicks, Name=excluded.Name, Category=excluded.Category, Found=excluded.Found
                        """, ct);
                }
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { /* Derived display cache; retry next tick. */ }
        finally { db.Database.SetCommandTimeout(timeout); }
    }

    private static (string Client, string Hash) Key(string client, string hash) =>
        (client.ToUpperInvariant(), hash.ToUpperInvariant());
}
