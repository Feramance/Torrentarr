using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

public static class LidarrCatalogEndpoints
{
    public static void MapLidarrCatalogEndpoints(this WebApplication app, bool legacyWebAlbumPaging = false)
    {
        MapAlbums(app, "/web/lidarr/{category}/albums", legacyWebAlbumPaging);
        MapAlbums(app, "/api/lidarr/{category}/albums", false);
        MapTracks(app, "/web/lidarr/{category}/tracks");
        MapTracks(app, "/api/lidarr/{category}/tracks");
    }

    private static void MapAlbums(WebApplication app, string pattern, bool legacyDefault)
    {
        app.MapGet(pattern, async (string category, TorrentarrConfig cfg, TorrentarrDbContext db, CatalogRollupService rollups,
            int? page, int? pageSize, int? page_size, string? q, bool? monitored, bool? has_file, bool? quality_met, bool? is_request, bool? flat_mode) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var legacyPaging = legacyDefault && !page_size.HasValue && flat_mode != true;
            var currentPage = page ?? (legacyPaging ? 1 : 0);
            var currentPageSize = Math.Clamp(page_size ?? pageSize ?? 50, 1, 1000);
            var skip = Pagination.Offset(currentPage, currentPageSize, oneBased: legacyPaging);
            var query = db.Albums.Where(a => keys.Contains(a.ArrInstance));
            var search = CatalogTitleSearch.Prepare(db, q);
            if (search is not null)
                query = query.Where(a => CatalogTitleSearch.Matches(a.Title, search) || CatalogTitleSearch.Matches(a.ArtistTitle, search));
            query = ArrCatalogEndpoints.FilterLidarrAlbums(query, monitored, has_file, quality_met, is_request);
            if (flat_mode == true)
            {
                var tracks = db.Tracks.Where(t => keys.Contains(t.ArrInstance));
                if (search is not null || monitored.HasValue || has_file.HasValue || quality_met.HasValue || is_request.HasValue)
                    tracks = tracks.Where(t => query.Select(a => a.EntryId).Contains(t.AlbumId));
                return await TrackPageAsync(category, keys, db, rollups, tracks, currentPage, currentPageSize, skip);
            }
            var total = await query.CountAsync();
            var (albumCounts, _, trackCounts) = await rollups.GetLidarrRollupsAsync(keys);
            var ordered = legacyPaging ? query.OrderByDescending(a => a.EntryId) : query.OrderBy(a => a.Title).ThenBy(a => a.EntryId);
            var albumPage = await ordered.Skip(skip).Take(currentPageSize).Select(a => new
            {
                id = a.EntryId,
                a.Title,
                a.ArtistId,
                artistName = a.ArtistTitle,
                a.ReleaseDate,
                a.Monitored,
                a.HasFile,
                a.Reason,
                a.QualityProfileId,
                a.QualityProfileName,
                a.QualityMet,
                a.CustomFormatMet,
                a.CustomFormatScore,
                a.CustomFormatNames,
                a.MinCustomFormatScore,
                a.IsRequest,
                a.Upgrade,
                a.Searched,
                a.ArrId,
                a.ArrInstance,
                a.ForeignAlbumId
            }).ToListAsync();
            var albumIds = albumPage.Select(a => a.id).ToList();
            var tracksForPage = await db.Tracks.Where(t => keys.Contains(t.ArrInstance) && albumIds.Contains(t.AlbumId))
                .OrderBy(t => t.TrackNumber).ThenBy(t => t.EntryId).Select(t => new
                {
                    albumId = t.AlbumId,
                    id = t.EntryId,
                    trackNumber = t.TrackNumber,
                    title = t.Title,
                    hasFile = t.HasFile,
                    duration = t.ArrId > 0 ? t.Duration : null,
                    monitored = t.Monitored,
                    trackFileId = t.TrackFileId
                }).ToListAsync();
            var byAlbum = tracksForPage.ToLookup(t => t.albumId);
            var albums = albumPage.Select(album => new
            {
                album,
                totals = new
                {
                    available = byAlbum[album.id].Count(t => t.monitored && t.hasFile),
                    monitored = byAlbum[album.id].Count(t => t.monitored),
                    missing = byAlbum[album.id].Count(t => t.monitored && !t.hasFile)
                },
                tracks = byAlbum[album.id].ToList()
            }).ToList();
            return Results.Ok(new
            {
                category,
                counts = new
                {
                    available = albumCounts.Available,
                    monitored = albumCounts.Monitored,
                    missing = albumCounts.Missing,
                    quality_met = albumCounts.QualityMet,
                    requests = albumCounts.Requests
                },
                counts_tracks = new { available = trackCounts.Available, monitored = trackCounts.Monitored, missing = trackCounts.Missing },
                total,
                page = currentPage,
                page_size = currentPageSize,
                albums
            });
        });
    }

    private static void MapTracks(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (string category, TorrentarrConfig cfg, TorrentarrDbContext db, CatalogRollupService rollups,
            int? page, int? page_size, string? q) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var currentPage = page ?? 0;
            var currentPageSize = Math.Clamp(page_size ?? 50, 1, 1000);
            var query = db.Tracks.Where(t => keys.Contains(t.ArrInstance));
            var search = CatalogTitleSearch.Prepare(db, q);
            if (search is not null) query = query.Where(t => CatalogTitleSearch.Matches(t.Title, search));
            return await TrackPageAsync(category, keys, db, rollups, query, currentPage, currentPageSize, Pagination.Offset(currentPage, currentPageSize));
        });
    }

    private static async Task<IResult> TrackPageAsync(string category, List<string> keys, TorrentarrDbContext db,
        CatalogRollupService rollups, IQueryable<TrackFilesModel> query, int page, int pageSize, int skip)
    {
        var total = await query.CountAsync();
        var (_, _, counts) = await rollups.GetLidarrRollupsAsync(keys);
        var tracks = await (from track in query
                            join album in db.Albums.Where(a => keys.Contains(a.ArrInstance)) on track.AlbumId equals album.EntryId into albums
                            from album in albums.DefaultIfEmpty()
                            orderby track.TrackNumber, track.EntryId
                            select new
                            {
                                id = track.EntryId,
                                trackNumber = track.TrackNumber,
                                title = track.Title,
                                hasFile = track.HasFile,
                                duration = track.ArrId > 0 ? track.Duration : null,
                                monitored = track.Monitored,
                                trackFileId = track.TrackFileId,
                                albumId = track.AlbumId,
                                albumTitle = album != null ? album.Title : null,
                                artistTitle = album != null ? album.ArtistTitle : null,
                                artistId = album != null ? (int?)album.ArtistId : null
                            }).Skip(skip).Take(pageSize).ToListAsync();
        return Results.Ok(new
        {
            category,
            counts = new { available = counts.Available, monitored = counts.Monitored, missing = counts.Missing },
            total,
            page,
            page_size = pageSize,
            tracks
        });
    }
}
