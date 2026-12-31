using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

internal static class TorrentLibraryIdentity
{
    internal static bool IsBound(TorrentInfo torrent) => torrent.AddedOn > 0
        && torrent.EndpointBinding is { Length: 64 } binding && binding.All(Uri.IsHexDigit);

    internal static (string Category, string Arr, string? Server) ResolveProcessingScope(TorrentarrConfig config, TorrentInfo torrent)
    {
        var category = CategoryRoutingHelper.ResolveProcessingCategory(config, torrent.Category, torrent.ClientInstanceId) ?? torrent.Category;
        var arr = CategoryRoutingHelper.FindArrForProcessingCategory(config, category) ?? "";
        return (category, arr, config.ArrInstances.TryGetValue(arr, out var settings) ? ArrBinding(ArrActivityTracking.ServerKey(settings), settings.Type) : null);
    }

    internal static string ArrBinding(string server, string type) => server + ":" + type.ToLowerInvariant();

    internal static bool MatchesIncarnation(TorrentLibrary row, TorrentInfo torrent) => IsBound(torrent)
        && row.Hash.Equals(torrent.Hash, StringComparison.OrdinalIgnoreCase)
        && row.QbitInstance.Equals(torrent.ClientInstanceId, StringComparison.OrdinalIgnoreCase)
        && row.ClientEndpointBinding == torrent.EndpointBinding && row.TorrentAddedOn == torrent.AddedOn;

    internal static bool Matches(TorrentLibrary row, TorrentInfo torrent, TorrentarrConfig config)
    {
        var owner = ResolveProcessingScope(config, torrent);
        return MatchesIncarnation(row, torrent) && row.ClientCategory == torrent.Category
            && CategoryPathHelper.CategoryEquals(row.Category, owner.Category) && row.ArrInstance == owner.Arr
            && row.ArrServerBinding == owner.Server;
    }

    internal static IQueryable<TorrentLibrary> Rows(TorrentarrDbContext db, string hash, string client)
    {
        ClientIdentityQuery.Prepare(db);
        var hashKey = hash.ToUpperInvariant();
        return db.TorrentLibrary.Where(row => row.Hash.ToUpper() == hashKey && ClientIdentityQuery.Matches(row.QbitInstance, client));
    }

    internal static IQueryable<TorrentLibrary> UniqueRows(TorrentarrDbContext db, string hash, string client)
    {
        var rows = Rows(db, hash, client);
        // Historical case variants can coexist under SQLite's binary unique index. Never choose one arbitrarily.
        if (rows.OrderBy(row => row.Id).Take(2).Count() > 1) throw new IOException("Ambiguous torrent library identity; preserve all rows until reconciled.");
        return rows;
    }

    internal static IQueryable<TorrentLibrary> BoundRows(TorrentarrDbContext db, TorrentInfo torrent, TorrentarrConfig config)
    {
        var owner = ResolveProcessingScope(config, torrent);
        var rows = UniqueRows(db, torrent.Hash, torrent.ClientInstanceId);
        if (!IsBound(torrent)) return rows.Where(_ => false);
        return rows.Where(row => row.ClientEndpointBinding == torrent.EndpointBinding && row.TorrentAddedOn == torrent.AddedOn
            && row.ClientCategory == torrent.Category && row.Category == owner.Category && row.ArrInstance == owner.Arr
            && row.ArrServerBinding == owner.Server);
    }

    // Legacy claims are safety holds, not evidence that an import completed on this endpoint.
    internal static bool UnverifiedImportClaim(TorrentLibrary row, TorrentInfo torrent) => row.ClientEndpointBinding == null
        && (row.TorrentAddedOn is null or <= 0 || row.TorrentAddedOn == torrent.AddedOn)
        && (row.Imported || row.ImportSubmittedAt.HasValue || row.AutoDeletePendingAddedOn.HasValue);

    internal static IQueryable<TorrentLibrary> UnverifiedImportRows(TorrentarrDbContext db, TorrentInfo torrent)
    {
        return UniqueRows(db, torrent.Hash, torrent.ClientInstanceId).Where(row => row.ClientEndpointBinding == null && (row.TorrentAddedOn == null || row.TorrentAddedOn <= 0 || row.TorrentAddedOn == torrent.AddedOn)
            && (row.Imported || row.ImportSubmittedAt.HasValue || row.AutoDeletePendingAddedOn.HasValue));
    }

    internal static void Bind(TorrentLibrary row, TorrentInfo torrent, TorrentarrConfig config)
    {
        var owner = ResolveProcessingScope(config, torrent);
        row.Category = owner.Category;
        row.ArrInstance = owner.Arr;
        row.ArrServerBinding = owner.Server;
        row.ClientCategory = torrent.Category;
        row.ClientEndpointBinding = torrent.EndpointBinding;
        row.TorrentAddedOn = torrent.AddedOn;
    }

    internal static void ClearScan(TorrentLibrary row)
    {
        row.ImportScanPath = null;
        row.ImportScanAtTicks = null;
    }

    internal static void ClearImport(TorrentLibrary row)
    {
        row.Imported = false;
        row.ImportSubmittedAt = null;
        row.AutoDeletePendingAddedOn = null;
        ClearScan(row);
    }
}
