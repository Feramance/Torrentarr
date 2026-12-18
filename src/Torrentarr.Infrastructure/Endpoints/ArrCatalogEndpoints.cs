using Torrentarr.Infrastructure.ApiClients.Arr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Endpoints;

/// <summary>Arr catalog browse endpoints (qBitrr 5.12.0 parity): artists, thumbnails, deep links.</summary>
public static class ArrCatalogEndpoints
{
    public static void MapRadarrMoviesEndpoints(this WebApplication app)
    {
        MapRadarrMovies(app, "/web/radarr/{category}/movies");
        MapRadarrMovies(app, "/api/radarr/{category}/movies");
    }

    public static void MapArrCatalogEndpoints(this WebApplication app)
    {
        MapSonarrSeries(app, "/web/sonarr/{category}/series");
        MapSonarrSeries(app, "/api/sonarr/{category}/series");
        MapLidarrArtists(app, "/web/lidarr/{category}/artists");
        MapLidarrArtists(app, "/api/lidarr/{category}/artists");
        MapLidarrArtistDetail(app, "/web/lidarr/{category}/artist/{artistId:int}");
        MapLidarrArtistDetail(app, "/api/lidarr/{category}/artist/{artistId:int}");
        MapThumbnail(app, "/web/lidarr/{category}/artist/{artistId:int}/thumbnail", "lidarr_artist");
        MapThumbnail(app, "/api/lidarr/{category}/artist/{artistId:int}/thumbnail", "lidarr_artist");
        MapReadarrAuthors(app, "/web/readarr/{category}/authors");
        MapReadarrAuthors(app, "/api/readarr/{category}/authors");
        MapReadarrAuthorDetail(app, "/web/readarr/{category}/author/{authorId:int}");
        MapReadarrAuthorDetail(app, "/api/readarr/{category}/author/{authorId:int}");
        MapThumbnail(app, "/web/readarr/{category}/author/{authorId:int}/thumbnail", "readarr_author");
        MapThumbnail(app, "/api/readarr/{category}/author/{authorId:int}/thumbnail", "readarr_author");
        MapThumbnail(app, "/web/radarr/{category}/movie/{id:int}/thumbnail", "radarr");
        MapThumbnail(app, "/api/radarr/{category}/movie/{id:int}/thumbnail", "radarr");
        MapThumbnail(app, "/web/sonarr/{category}/series/{id:int}/thumbnail", "sonarr");
        MapThumbnail(app, "/api/sonarr/{category}/series/{id:int}/thumbnail", "sonarr");
        MapArrOpen(app, "/web/arr/{category}/open/{kind}/{entryId:int}");
        MapArrOpen(app, "/api/arr/{category}/open/{kind}/{entryId:int}");
    }

    public static IQueryable<MoviesFilesModel> FilterRadarrMoviesByReason(IQueryable<MoviesFilesModel> query, string? reason)
    {
        var reasonFilter = string.IsNullOrWhiteSpace(reason) || reason.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null
            : reason.Trim();
        if (reasonFilter is null) return query;
        return reasonFilter.Equals("Not being searched", StringComparison.OrdinalIgnoreCase)
            ? query.Where(m => m.Reason == null || m.Reason == "" || m.Reason == "Not being searched")
            : query.Where(m => m.Reason == reasonFilter);
    }

    public static IQueryable<AlbumFilesModel> FilterLidarrAlbums(IQueryable<AlbumFilesModel> query,
        bool? monitored, bool? hasFile, bool? qualityMet, bool? isRequest)
    {
        if (monitored.HasValue)
            query = query.Where(a => a.Monitored == monitored.Value);
        if (hasFile.HasValue)
            query = query.Where(a => a.HasFile == hasFile.Value);
        if (qualityMet.HasValue)
            query = query.Where(a => a.QualityMet == qualityMet.Value);
        if (isRequest.HasValue)
            query = query.Where(a => a.IsRequest == isRequest.Value);
        return query;
    }

    private static void MapSonarrSeries(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (string category, TorrentarrConfig cfg, TorrentarrDbContext db, CatalogRollupService rollups, int? page, int? page_size, string? q, int? missing, string? reason) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var currentPage = page ?? 0;
            var currentPageSize = page_size ?? 50;
            var skip = Pagination.Offset(currentPage, currentPageSize);

            var query = db.Series.Where(s => keys.Contains(s.ArrInstance));

            var reasonFilter = string.IsNullOrWhiteSpace(reason) || reason.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? null
                : reason.Trim();
            if (missing == 1 || reasonFilter is not null)
            {
                var episodeQuery = db.Episodes.Where(e => keys.Contains(e.ArrInstance));
                if (missing == 1)
                    episodeQuery = episodeQuery.Where(e => e.EpisodeFileId == null || e.EpisodeFileId == 0);
                if (reasonFilter is not null)
                {
                    if (reasonFilter.Equals("Not being searched", StringComparison.OrdinalIgnoreCase))
                        episodeQuery = episodeQuery.Where(e => e.Reason == null || e.Reason == "Not being searched");
                    else
                        episodeQuery = episodeQuery.Where(e => e.Reason == reasonFilter);
                }
                var seriesIdsWithMatchingEpisodes = await episodeQuery
                    .Select(e => e.SeriesId)
                    .Distinct()
                    .ToListAsync();
                query = query.Where(s => seriesIdsWithMatchingEpisodes.Contains(s.EntryId));
            }

            if (!string.IsNullOrEmpty(q))
                query = query.Where(s => s.Title != null && s.Title.Contains(q));

            var total = await query.CountAsync();
            var (episodeRollups, _) = await rollups.GetSonarrRollupsAsync(keys);

            var seriesPage = await query
                .OrderBy(s => s.Title)
                .Skip(skip)
                .Take(currentPageSize)
                .Select(s => new { s.EntryId, s.Title, s.Monitored, s.QualityProfileId, s.QualityProfileName, s.MinCustomFormatScore })
                .ToListAsync();

            var seriesIds = seriesPage.Select(s => s.EntryId).ToList();

            var episodes = await db.Episodes
                .Where(e => keys.Contains(e.ArrInstance) && seriesIds.Contains(e.SeriesId))
                .Select(e => new
                {
                    e.SeriesId,
                    e.SeasonNumber,
                    e.EpisodeNumber,
                    e.Title,
                    e.Monitored,
                    e.EpisodeFileId,
                    e.AirDateUtc,
                    e.Reason,
                    e.CustomFormatScore,
                    e.CustomFormatNames
                })
                .ToListAsync();
            var seasonGroups = episodes.GroupBy(e => new { e.SeriesId, e.SeasonNumber }).Select(g => new
            {
                g.Key.SeriesId,
                g.Key.SeasonNumber,
                TotalCount = g.Count(),
                HasFileCount = g.Count(e => e.EpisodeFileId != null && e.EpisodeFileId != 0),
                MonitoredCount = g.Count(e => e.Monitored == true),
                Episodes = g.Select(e => new
                {
                    episodeNumber = e.EpisodeNumber,
                    title = e.Title,
                    monitored = e.Monitored,
                    hasFile = e.EpisodeFileId != null && e.EpisodeFileId != 0,
                    airDateUtc = e.AirDateUtc,
                    reason = e.Reason,
                    customFormatScore = e.CustomFormatScore,
                    customFormatNames = e.CustomFormatNames
                }).ToArray()
            }).ToList();

            var seriesList = seriesPage.Select(s =>
            {
                var seriesSeasonGroups = seasonGroups.Where(g => g.SeriesId == s.EntryId).ToList();
                var seriesAvailable = seriesSeasonGroups.Sum(g => g.HasFileCount);
                var seriesMonitored = seriesSeasonGroups.Sum(g => g.MonitoredCount);
                var seriesTotal = seriesSeasonGroups.Sum(g => g.TotalCount);

                var seasons = seriesSeasonGroups
                    .ToDictionary(
                        g => g.SeasonNumber.ToString(),
                        g => (object)new
                        {
                            monitored = g.MonitoredCount,
                            available = g.HasFileCount,
                            missing = g.TotalCount - g.HasFileCount,
                            episodes = g.Episodes
                        });

                return new
                {
                    series = new
                    {
                        id = s.EntryId,
                        title = s.Title,
                        monitored = s.Monitored,
                        qualityProfileId = s.QualityProfileId,
                        qualityProfileName = s.QualityProfileName,
                        minCustomFormatScore = s.MinCustomFormatScore
                    },
                    totals = new { available = seriesAvailable, monitored = seriesMonitored, missing = seriesTotal - seriesAvailable },
                    seasons
                };
            }).ToList();

            return Results.Ok(new
            {
                category,
                total,
                page = currentPage,
                page_size = currentPageSize,
                counts = new
                {
                    available = episodeRollups.Available,
                    monitored = episodeRollups.Monitored,
                    missing = episodeRollups.Missing
                },
                series = seriesList
            });
        });
    }

    private static void MapRadarrMovies(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (string category, TorrentarrConfig cfg, TorrentarrDbContext db, CatalogRollupService rollups, int? page, int? page_size, string? q, int? year_min, int? year_max, bool? monitored, bool? has_file, bool? quality_met, bool? is_request, string? reason) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var currentPage = page ?? 0;
            var currentPageSize = page_size ?? 50;
            var skip = Pagination.Offset(currentPage, currentPageSize);

            var query = db.Movies.Where(m => keys.Contains(m.ArrInstance));
            if (!string.IsNullOrEmpty(q))
                query = query.Where(m => m.Title.Contains(q));
            if (year_min.HasValue)
                query = query.Where(m => m.Year >= year_min.Value);
            if (year_max.HasValue)
                query = query.Where(m => m.Year <= year_max.Value);
            if (monitored.HasValue)
                query = query.Where(m => m.Monitored == monitored.Value);
            if (has_file.HasValue)
                query = query.Where(m => has_file.Value ? m.MovieFileId != 0 : m.MovieFileId == 0);
            if (quality_met.HasValue)
                query = query.Where(m => m.QualityMet == quality_met.Value);
            if (is_request.HasValue)
                query = query.Where(m => m.IsRequest == is_request.Value);

            query = FilterRadarrMoviesByReason(query, reason);

            var total = await query.CountAsync();
            var (rollupCounts, _) = await rollups.GetRadarrRollupsAsync(keys);

            var movies = await query
                .OrderBy(m => m.Title)
                .Skip(skip)
                .Take(currentPageSize)
                .Select(m => new
                {
                    id = m.EntryId,
                    title = m.Title,
                    year = m.Year,
                    monitored = m.Monitored,
                    hasFile = m.MovieFileId != 0,
                    qualityMet = m.QualityMet,
                    isRequest = m.IsRequest,
                    upgrade = m.Upgrade,
                    customFormatScore = m.CustomFormatScore,
                    customFormatNames = m.CustomFormatNames,
                    minCustomFormatScore = m.MinCustomFormatScore,
                    customFormatMet = m.CustomFormatMet,
                    reason = m.Reason,
                    qualityProfileId = m.QualityProfileId,
                    qualityProfileName = m.QualityProfileName
                })
                .ToListAsync();

            return Results.Ok(new
            {
                category,
                counts = new
                {
                    available = rollupCounts.Available,
                    monitored = rollupCounts.Monitored,
                    missing = rollupCounts.Missing,
                    quality_met = rollupCounts.QualityMet,
                    requests = rollupCounts.Requests
                },
                total,
                page = currentPage,
                page_size = currentPageSize,
                movies
            });
        });
    }

    private static void MapLidarrArtists(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (
            string category,
            TorrentarrConfig cfg,
            TorrentarrDbContext db,
            CatalogRollupService rollups,
            int? page,
            int? page_size,
            string? q,
            bool? monitored,
            bool? missing,
            string? reason) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var currentPage = page ?? 0;
            var pageSize = Math.Clamp(page_size ?? 50, 1, 1000);
            var missingOnly = missing == true;
            var reasonFilter = string.IsNullOrWhiteSpace(reason) || reason.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? null
                : reason.Trim();
            var (albumCounts, albumTotal, trackCounts) = await rollups.GetLidarrRollupsAsync(keys);

            var query = db.Artists.Where(a => keys.Contains(a.ArrInstance));
            if (!string.IsNullOrWhiteSpace(q))
                query = query.Where(a => a.Title != null && a.Title.Contains(q));
            if (monitored.HasValue)
                query = query.Where(a => a.Monitored == monitored.Value);

            if (missingOnly || reasonFilter is not null)
            {
                var albumQuery = db.Albums.Where(al => keys.Contains(al.ArrInstance));
                if (missingOnly)
                    albumQuery = albumQuery.Where(al => al.Monitored && !al.HasFile);
                if (reasonFilter is not null)
                {
                    if (reasonFilter.Equals("Not being searched", StringComparison.OrdinalIgnoreCase))
                        albumQuery = albumQuery.Where(al => al.Reason == null || al.Reason == "Not being searched");
                    else
                        albumQuery = albumQuery.Where(al => al.Reason == reasonFilter);
                }

                var artistIds = await albumQuery.Select(al => al.ArtistId).Distinct().ToListAsync();
                query = query.Where(a => artistIds.Contains(a.ArrId));
            }

            var total = await query.CountAsync();
            var artists = await query
                .OrderBy(a => a.Title)
                .Skip(Pagination.Offset(currentPage, pageSize))
                .Take(pageSize)
                .ToListAsync();

            if (total == 0 && albumTotal > 0 && (missingOnly || reasonFilter is not null || !string.IsNullOrWhiteSpace(q)))
            {
                var albumFallback = db.Albums.Where(al => keys.Contains(al.ArrInstance)
                    && !db.Artists.Any(a => keys.Contains(a.ArrInstance) && a.ArrId == al.ArtistId));
                if (!string.IsNullOrWhiteSpace(q))
                    albumFallback = albumFallback.Where(al => al.ArtistTitle != null && al.ArtistTitle.Contains(q));
                if (missingOnly)
                    albumFallback = albumFallback.Where(al => al.Monitored && !al.HasFile);
                if (reasonFilter is not null)
                {
                    if (reasonFilter.Equals("Not being searched", StringComparison.OrdinalIgnoreCase))
                        albumFallback = albumFallback.Where(al => al.Reason == null || al.Reason == "Not being searched");
                    else
                        albumFallback = albumFallback.Where(al => al.Reason == reasonFilter);
                }

                var grouped = await albumFallback
                    .GroupBy(al => al.ArtistId)
                    .Select(g => new
                    {
                        ArtistId = g.Key,
                        Title = g.Min(al => al.ArtistTitle) ?? "",
                        Monitored = g.Max(al => al.Monitored ? 1 : 0) == 1
                    })
                    .ToListAsync();

                if (monitored.HasValue)
                    grouped = grouped.Where(g => g.Monitored == monitored.Value).ToList();

                total = grouped.Count;
                artists = grouped
                    .OrderBy(g => g.Title)
                    .Skip(Pagination.Offset(currentPage, pageSize))
                    .Take(pageSize)
                    .Select(g => new ArtistFilesModel
                    {
                        ArrId = g.ArtistId,
                        Title = g.Title,
                        Monitored = g.Monitored,
                        ArrInstance = category
                    })
                    .ToList();
            }

            var artistIdsListed = artists.Select(a => a.ArrId).Distinct().ToList();
            var albumStats = await db.Albums
                .Where(al => keys.Contains(al.ArrInstance) && artistIdsListed.Contains(al.ArtistId))
                .GroupBy(al => al.ArtistId)
                .Select(g => new
                {
                    ArtistId = g.Key,
                    Monitored = g.Count(a => a.Monitored),
                    Available = g.Count(a => a.Monitored && a.HasFile)
                })
                .ToListAsync();

            var statsByArtist = albumStats.ToDictionary(x => x.ArtistId);
            var trackStatsByArtist = await db.Tracks
                .Where(t => keys.Contains(t.ArrInstance))
                .Join(db.Albums.Where(a => keys.Contains(a.ArrInstance)), t => t.AlbumId, a => a.EntryId,
                    (t, a) => new { a.ArtistId, t.Monitored, t.HasFile })
                .Where(x => artistIdsListed.Contains(x.ArtistId))
                .GroupBy(x => x.ArtistId)
                .Select(g => new
                {
                    ArtistId = g.Key,
                    Monitored = g.Count(x => x.Monitored),
                    Available = g.Count(x => x.Monitored && x.HasFile)
                })
                .ToDictionaryAsync(x => x.ArtistId);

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
                counts_tracks = new
                {
                    available = trackCounts.Available,
                    monitored = trackCounts.Monitored,
                    missing = trackCounts.Missing
                },
                album_total = albumTotal,
                total,
                page = currentPage,
                page_size = pageSize,
                artists = artists.Select(a =>
                {
                    statsByArtist.TryGetValue(a.ArrId, out var st);
                    var mon = st?.Monitored ?? 0;
                    var avail = st?.Available ?? 0;
                    trackStatsByArtist.TryGetValue(a.ArrId, out var trackStats);
                    var trackMon = trackStats?.Monitored ?? 0;
                    var trackAvail = trackStats?.Available ?? 0;
                    return new
                    {
                        artist = new
                        {
                            id = a.ArrId,
                            name = a.Title,
                            monitored = a.Monitored,
                            qualityProfileName = a.QualityProfileName,
                            searched = a.Searched,
                            albumsMonitored = mon,
                            albumsAvailable = avail,
                            albumsMissing = Math.Max(mon - avail, 0),
                            tracksMonitored = trackMon,
                            tracksAvailable = trackAvail,
                            tracksMissing = Math.Max(trackMon - trackAvail, 0)
                        }
                    };
                })
            });
        });
    }

    private static bool CoerceQBitrrBoolean(string value) =>
        value.Length > 0 &&
        !value.Equals("0", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("false", StringComparison.OrdinalIgnoreCase) &&
        !value.Equals("none", StringComparison.OrdinalIgnoreCase);

    private static void MapLidarrArtistDetail(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (
            string category,
            int artistId,
            TorrentarrConfig cfg,
            TorrentarrDbContext db,
            CatalogRollupService rollups) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var artist = await db.Artists
                .FirstOrDefaultAsync(a => keys.Contains(a.ArrInstance) && a.ArrId == artistId);
            if (artist is null)
            {
                var lidarr = cfg.ArrInstances.Where(kvp =>
                    string.Equals(kvp.Value.Type, "lidarr", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(kvp.Key, category, StringComparison.OrdinalIgnoreCase)
                        || CategoryPathHelper.CategoryEquals(kvp.Value.Category, category)))
                    .ToDictionary();
                if (lidarr.Count == 0)
                    return Results.NotFound(new { error = "Artist not found" });
                keys = ArrCatalogIdentity.QueryKeys(lidarr, category);
            }

            var albums = await db.Albums
                .Where(al => keys.Contains(al.ArrInstance) && al.ArtistId == artistId)
                .OrderBy(al => al.Title)
                .ToListAsync();
            if (artist is null)
            {
                if (albums.Count == 0)
                    return Results.NotFound(new { error = "Artist not found" });

                // The filtered list can link directly to an artist represented only by cached albums.
                artist = new ArtistFilesModel
                {
                    ArrId = artistId,
                    Title = albums.Select(al => al.ArtistTitle).Min(StringComparer.Ordinal) ?? "",
                    Monitored = albums.Any(al => al.Monitored)
                };
            }

            var (albumCounts, _, trackCounts) = await rollups.GetLidarrRollupsAsync(keys);
            var albumIds = albums.Select(a => a.EntryId).ToList();
            var tracks = await db.Tracks
                .Where(t => keys.Contains(t.ArrInstance) && albumIds.Contains(t.AlbumId))
                .ToListAsync();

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
                counts_tracks = new
                {
                    available = trackCounts.Available,
                    monitored = trackCounts.Monitored,
                    missing = trackCounts.Missing
                },
                artist = new
                {
                    id = artist.ArrId,
                    albumCount = albums.Count,
                    trackTotalCount = tracks.Count,
                    name = artist.Title,
                    monitored = artist.Monitored,
                    qualityProfileName = artist.QualityProfileName,
                    searched = artist.Searched
                },
                albums = albums.Select(al => new
                {
                    album = new
                    {
                        id = al.EntryId,
                        title = al.Title,
                        artistId = al.ArtistId,
                        artistName = al.ArtistTitle,
                        monitored = al.Monitored,
                        hasFile = al.HasFile,
                        foreignAlbumId = al.ForeignAlbumId,
                        releaseDate = al.ReleaseDate,
                        qualityMet = al.QualityMet,
                        reason = al.Reason,
                        qualityProfileId = al.QualityProfileId,
                        qualityProfileName = al.QualityProfileName,
                        customFormatScore = al.CustomFormatScore,
                        minCustomFormatScore = al.MinCustomFormatScore,
                        customFormatNames = al.CustomFormatNames
                    },
                    tracks = tracks.Where(t => t.AlbumId == al.EntryId).Select(t => new
                    {
                        id = t.EntryId,
                        trackNumber = t.TrackNumber,
                        title = t.Title,
                        duration = t.Duration,
                        hasFile = t.HasFile,
                        monitored = t.Monitored
                    })
                })
            });
        });
    }

    private static void MapReadarrAuthors(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (
            string category,
            TorrentarrConfig cfg,
            TorrentarrDbContext db,
            CatalogRollupService rollups,
            HttpRequest request,
            int? page,
            int? page_size,
            string? q,
            bool? missing,
            string? reason) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var currentPage = page ?? 0;
            var pageSize = Math.Clamp(page_size ?? 50, 1, 1000);
            var missingOnly = missing == true;
            var reasonFilter = string.IsNullOrWhiteSpace(reason) || reason.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? null
                : reason.Trim();
            bool? monitored = request.Query.TryGetValue("monitored", out var monitoredValue)
                ? CoerceQBitrrBoolean(monitoredValue.ToString())
                : null;

            var (bookCounts, bookTotal) = await rollups.GetReadarrRollupsAsync(keys);

            var query = db.Authors.Where(a => keys.Contains(a.ArrInstance));
            var authorTotal = await query.CountAsync();
            if (!string.IsNullOrWhiteSpace(q))
                query = query.Where(a => a.Title != null && a.Title.Contains(q));
            if (monitored.HasValue)
                query = query.Where(a => a.Monitored == monitored.Value);

            if (missingOnly || reasonFilter is not null)
            {
                var bookQuery = db.Books.Where(b => keys.Contains(b.ArrInstance));
                if (missingOnly)
                    bookQuery = bookQuery.Where(b => b.Monitored && !b.HasFile);
                if (reasonFilter is not null)
                {
                    if (reasonFilter.Equals("Not being searched", StringComparison.OrdinalIgnoreCase))
                        bookQuery = bookQuery.Where(b => b.Reason == null || b.Reason == "Not being searched");
                    else
                        bookQuery = bookQuery.Where(b => b.Reason == reasonFilter);
                }

                var authorIds = await bookQuery.Select(b => b.AuthorId).Distinct().ToListAsync();
                query = query.Where(a => authorIds.Contains(a.ArrId));
            }

            var total = await query.CountAsync();
            var authors = await query
                .OrderBy(a => a.Title)
                .Skip(Pagination.Offset(currentPage, pageSize))
                .Take(pageSize)
                .ToListAsync();

            var authorArrIds = authors.Select(a => a.ArrId).ToList();
            var bookStats = await db.Books
                .Where(b => keys.Contains(b.ArrInstance) && authorArrIds.Contains(b.ArrAuthorId))
                .GroupBy(b => b.ArrAuthorId)
                .Select(g => new
                {
                    AuthorId = g.Key,
                    Monitored = g.Count(b => b.Monitored),
                    Available = g.Count(b => b.Monitored && b.HasFile)
                })
                .ToListAsync();

            var statsByAuthor = bookStats.ToDictionary(x => x.AuthorId);

            return Results.Ok(new
            {
                category,
                counts = new
                {
                    available = bookCounts.Available,
                    monitored = bookCounts.Monitored,
                    missing = bookCounts.Missing,
                    quality_met = bookCounts.QualityMet,
                    requests = bookCounts.Requests
                },
                author_total = authorTotal,
                book_total = bookTotal,
                total,
                page = currentPage,
                page_size = pageSize,
                authors = authors.Select(a =>
                {
                    statsByAuthor.TryGetValue(a.ArrId, out var st);
                    var mon = st?.Monitored ?? 0;
                    var avail = st?.Available ?? 0;
                    return new
                    {
                        author = new
                        {
                            id = a.EntryId,
                            arrId = a.ArrId,
                            name = a.Title,
                            monitored = a.Monitored,
                            qualityProfileName = a.QualityProfileName,
                            searched = a.Searched,
                            bookCount = a.BookCount,
                            booksMonitored = mon,
                            booksAvailable = avail,
                            booksMissing = Math.Max(mon - avail, 0)
                        }
                    };
                })
            });
        });
    }

    private static void MapReadarrAuthorDetail(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (
            string category,
            int authorId,
            TorrentarrConfig cfg,
            TorrentarrDbContext db,
            CatalogRollupService rollups) =>
        {
            var keys = ArrCatalogIdentity.QueryKeys(cfg, category);
            var author = await db.Authors
                .FirstOrDefaultAsync(a => keys.Contains(a.ArrInstance) && a.EntryId == authorId);
            if (author is null)
                return Results.NotFound(new { error = "Author not found" });

            var (bookCounts, _) = await rollups.GetReadarrRollupsAsync(keys);
            var books = await db.Books
                .Where(b => keys.Contains(b.ArrInstance) && b.ArrAuthorId == author.ArrId)
                .OrderBy(b => b.Title)
                .ToListAsync();

            return Results.Ok(new
            {
                category,
                counts = new
                {
                    available = bookCounts.Available,
                    monitored = bookCounts.Monitored,
                    missing = bookCounts.Missing,
                    quality_met = bookCounts.QualityMet,
                    requests = bookCounts.Requests
                },
                author = new
                {
                    id = author.EntryId,
                    arrId = author.ArrId,
                    name = author.Title,
                    monitored = author.Monitored,
                    qualityProfileName = author.QualityProfileName,
                    searched = author.Searched,
                    bookCount = author.BookCount
                },
                books = books.Select(b => new
                {
                    book = new
                    {
                        id = b.EntryId,
                        title = b.Title,
                        authorId = b.ArrAuthorId,
                        authorName = b.AuthorTitle,
                        monitored = b.Monitored,
                        hasFile = b.HasFile,
                        foreignBookId = b.ForeignBookId,
                        releaseDate = b.ReleaseDate,
                        qualityMet = b.QualityMet,
                        reason = b.Reason,
                        qualityProfileId = b.QualityProfileId,
                        qualityProfileName = b.QualityProfileName,
                        customFormatScore = b.CustomFormatScore,
                        minCustomFormatScore = b.MinCustomFormatScore,
                        customFormatNames = b.CustomFormatNames
                    }
                })
            });
        });
    }

    private static void MapThumbnail(WebApplication app, string pattern, string kind)
    {
        app.MapGet(pattern, async (
            HttpContext httpContext,
            string category,
            ArrThumbnailService thumbnails,
            CancellationToken ct) =>
        {
            if (!httpContext.Request.RouteValues.TryGetValue("id", out var idObj)
                && !httpContext.Request.RouteValues.TryGetValue("artistId", out idObj)
                && !httpContext.Request.RouteValues.TryGetValue("authorId", out idObj))
                return Results.BadRequest();
            if (!int.TryParse(idObj?.ToString(), out var id))
                return Results.BadRequest();

            var result = await thumbnails.GetThumbnailAsync(kind, category, id, ct);
            if (result is null)
                return Results.NotFound();
            var etag = $"\"{result.Value.ETag.Trim().Trim('"')}\"";
            httpContext.Response.Headers["ETag"] = etag;
            if (MatchesIfNoneMatch(httpContext.Request.Headers["If-None-Match"].ToString(), etag))
                return Results.StatusCode(StatusCodes.Status304NotModified);
            return Results.File(result.Value.Bytes, result.Value.ContentType);
        });
    }

    private static bool MatchesIfNoneMatch(string headerValue, string etag)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return false;

        return headerValue.Split(',').Any(candidate =>
        {
            var value = candidate.Trim();
            if (value == "*")
                return true;
            if (value.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                value = value[2..].TrimStart();
            return string.Equals(value, etag, StringComparison.Ordinal);
        });
    }

    private static void MapArrOpen(WebApplication app, string pattern)
    {
        app.MapGet(pattern, async (
            string category,
            string kind,
            int entryId,
            TorrentarrConfig cfg,
            TorrentarrDbContext db,
            HttpContext httpContext,
            IHttpClientFactory httpClientFactory) =>
        {
            var instance = cfg.ArrInstances
                .FirstOrDefault(kvp =>
                    string.Equals(kvp.Key, category, StringComparison.OrdinalIgnoreCase)
                    || CategoryPathHelper.CategoryEquals(kvp.Value.Category, category));
            if (string.IsNullOrEmpty(instance.Key) || string.IsNullOrWhiteSpace(instance.Value.URI))
                return Results.NotFound(new { error = "Unknown section" });

            var keys = ArrCatalogIdentity.QueryKeys(instance);
            var baseUri = instance.Value.URI.TrimEnd('/');
            var arrId = await ResolveOpenArrIdAsync(kind, keys, entryId, db);
            if (arrId is null)
                return Results.NotFound(new { error = "Item not found" });

            kind = kind.ToLowerInvariant();
            var expectedType = kind switch { "movie" => "radarr", "series" => "sonarr", "artist" => "lidarr", "author" => "readarr", _ => null };
            if (!string.Equals(instance.Value.Type, expectedType, StringComparison.OrdinalIgnoreCase))
                return Results.NotFound(new { error = "Item kind does not match section" });

            string? slug;
            try
            {
                using var client = httpClientFactory.CreateClient(instance.Value.SkipTLSVerify ? "ArrOpenSkipTls" : "ArrOpen");
                client.Timeout = TimeSpan.FromSeconds(20);
                var apiVersion = kind == "series"
                    ? (await SonarrApiDiscovery.ResolveAsync(baseUri, instance.Value.APIKey, instance.Value.SkipTLSVerify,
                        httpContext.RequestAborted, client)).ApiVersion
                    : kind == "movie" ? "v3" : "v1";
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUri}/api/{apiVersion}/{kind}/{arrId}");
                request.Headers.Add("X-Api-Key", instance.Value.APIKey);
                using var response = await client.SendAsync(request, httpContext.RequestAborted);
                if (!response.IsSuccessStatusCode)
                    return Results.NotFound(new { error = "Arr item unavailable" });
                using var json = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(httpContext.RequestAborted));
                var field = kind switch { "artist" => "foreignArtistId", "author" => "foreignAuthorId", _ => "titleSlug" };
                slug = json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object && json.RootElement.TryGetProperty(field, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
            }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or Newtonsoft.Json.JsonException or ArrApiException || ex is OperationCanceledException && !httpContext.RequestAborted.IsCancellationRequested)
            {
                return Results.Problem("Unable to resolve Arr item", statusCode: StatusCodes.Status502BadGateway);
            }
            if (string.IsNullOrWhiteSpace(slug))
                return Results.NotFound(new { error = "Arr route identifier unavailable" });
            slug = Uri.EscapeDataString(slug);
            var path = kind switch
            {
                "movie" => $"/movie/{slug}",
                "series" => $"/series/{slug}",
                "artist" => $"/artist/{slug}",
                "author" => $"/author/{slug}",
                _ => null
            };
            if (path is null)
                return Results.BadRequest(new { error = "Unknown kind" });

            var destination = $"{baseUri}{path}";
            return httpContext.Request.Headers.TryGetValue("X-Requested-With", out var requestedWith)
                && string.Equals(requestedWith, "XMLHttpRequest", StringComparison.OrdinalIgnoreCase)
                ? Results.Ok(new { url = destination })
                : Results.Redirect(destination);
        });
    }

    private static async Task<string?> ResolveOpenArrIdAsync(
        string kind,
        List<string> keys,
        int entryId,
        TorrentarrDbContext db)
    {
        return kind.ToLowerInvariant() switch
        {
            "movie" => await db.Movies
                .Where(m => keys.Contains(m.ArrInstance) && m.EntryId == entryId)
                .Select(m => m.ArrId.ToString())
                .FirstOrDefaultAsync(),
            "series" => await db.Series
                .Where(s => keys.Contains(s.ArrInstance) && s.EntryId == entryId)
                .Select(s => s.ArrId.ToString())
                .FirstOrDefaultAsync(),
            "artist" => await db.Artists
                .Where(a => keys.Contains(a.ArrInstance) && a.ArrId == entryId)
                .Select(a => a.ArrId.ToString())
                .FirstOrDefaultAsync(),
            "author" => await db.Authors
                .Where(a => keys.Contains(a.ArrInstance) && a.EntryId == entryId)
                .Select(a => a.ArrId.ToString())
                .FirstOrDefaultAsync(),
            _ => null
        };
    }
}
