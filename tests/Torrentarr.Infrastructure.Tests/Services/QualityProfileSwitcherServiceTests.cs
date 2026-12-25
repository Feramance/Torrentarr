using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tests for QualityProfileSwitcherService (§1.2 UseTempForMissing).
/// Focuses on the early-return guard clauses in the three public methods —
/// these paths complete without making any API or DB calls, so no mocking is needed.
/// The "happy path" (actual profile switching) requires a live Arr instance and is
/// covered by live integration tests.
/// </summary>
public class QualityProfileSwitcherServiceTests
{
    private static QualityProfileSwitcherService CreateService(string? dbName = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(dbName ?? Guid.NewGuid().ToString())
            .Options;
        var db = new TorrentarrDbContext(options);
        return new QualityProfileSwitcherService(
            NullLogger<QualityProfileSwitcherService>.Instance, db, new DatabaseRestartCoordinator());
    }

    // ── ForceResetAllTempProfilesAsync ────────────────────────────────────────

    [Fact]
    public async Task ForceResetAll_ForceResetFalse_ReturnsWithoutError()
    {
        var svc = CreateService();
        // ForceResetTempProfiles defaults to false — method should return immediately
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig { ForceResetTempProfiles = false }
        };

        var act = async () => await svc.ForceResetAllTempProfilesAsync("radarr", cfg);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task ForceResetAll_ForceResetFalse_AllArrTypes_ReturnQuickly(string arrType)
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = arrType,
            Search = new SearchConfig { ForceResetTempProfiles = false }
        };

        var act = async () => await svc.ForceResetAllTempProfilesAsync(arrType, cfg);

        await act.Should().NotThrowAsync();
    }

    // ── RestoreTimedOutProfilesAsync ──────────────────────────────────────────

    [Fact]
    public async Task RestoreTimedOut_UseTempForMissingFalse_ReturnWithoutError()
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig { UseTempForMissing = false }
        };

        var act = async () => await svc.RestoreTimedOutProfilesAsync("radarr", cfg);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RestoreTimedOut_KeepTempProfileTrue_ReturnWithoutError()
    {
        var svc = CreateService();
        // KeepTempProfile=true skips immediate restore after search; timeout restore still runs.
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                KeepTempProfile = true
            }
        };

        var act = async () => await svc.RestoreTimedOutProfilesAsync("radarr", cfg);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RestoreTimedOut_TimeoutMinutesZero_ReturnWithoutError()
    {
        var svc = CreateService();
        // TempProfileResetTimeoutMinutes=0 is the "never reset" sentinel
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                KeepTempProfile = false,
                TempProfileResetTimeoutMinutes = 0
            }
        };

        var act = async () => await svc.RestoreTimedOutProfilesAsync("radarr", cfg);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task RestoreTimedOut_TimeoutMinutesNegative_ReturnWithoutError()
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                KeepTempProfile = false,
                TempProfileResetTimeoutMinutes = -1
            }
        };

        var act = async () => await svc.RestoreTimedOutProfilesAsync("radarr", cfg);

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RestoreTimedOut_EmptyDb_AllArrTypes_NoItemsToRestore(string arrType)
    {
        // UseTempForMissing=true, timeout>0, empty DB → query returns empty list → no-op
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = arrType,
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                KeepTempProfile = false,
                TempProfileResetTimeoutMinutes = 30
            }
        };

        var act = async () => await svc.RestoreTimedOutProfilesAsync(arrType, cfg);

        await act.Should().NotThrowAsync();
    }

    // ── SwitchToTempProfilesAsync ─────────────────────────────────────────────

    [Fact]
    public async Task SwitchToTemp_UseTempForMissingFalse_ReturnWithoutError()
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig { UseTempForMissing = false }
        };

        var act = async () => await svc.SwitchToTempProfilesAsync(
            "radarr", cfg, [new SearchCandidate { Reason = "Missing" }]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SwitchToTemp_EmptyQualityProfileMappings_ReturnWithoutError()
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                QualityProfileMappings = []
            }
        };

        var act = async () => await svc.SwitchToTempProfilesAsync(
            "radarr", cfg, [new SearchCandidate { Reason = "Missing" }]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SwitchToTemp_NoCandidatesWithMissingReason_ReturnWithoutError()
    {
        var svc = CreateService();
        // Mappings configured, but no "Missing" candidates — only "Upgrade"
        var cfg = new ArrInstanceConfig
        {
            Type = "radarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                QualityProfileMappings = new Dictionary<string, string> { ["HD-1080p"] = "Any" }
            }
        };
        var candidates = new[] { new SearchCandidate { Reason = "Upgrade" } };

        var act = async () => await svc.SwitchToTempProfilesAsync("radarr", cfg, candidates);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task SwitchToTemp_EmptyCandidatesList_ReturnWithoutError()
    {
        var svc = CreateService();
        var cfg = new ArrInstanceConfig
        {
            Type = "sonarr",
            Search = new SearchConfig
            {
                UseTempForMissing = true,
                QualityProfileMappings = new Dictionary<string, string> { ["HD-1080p"] = "Any" }
            }
        };

        var act = async () => await svc.SwitchToTempProfilesAsync(
            "sonarr", cfg, Enumerable.Empty<SearchCandidate>());

        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("available")]
    [InlineData("unavailable")]
    [InlineData("cancelled")]
    [InlineData("refreshed")]
    public async Task ForceReset_PersistsProfilesBeforeOptionalCatalogNames(string metadata)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var restoreCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(timeout.Token);
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync(timeout.Token);
        var config = new ArrInstanceConfig
        {
            Type = "radarr",
            URI = $"http://127.0.0.1:{port}",
            APIKey = "fixture",
            Search = new SearchConfig { ForceResetTempProfiles = true, ProfileSwitchRetryAttempts = 1 }
        };
        db.Movies.AddRange(new[] { 41, 42 }.Select(id => new Torrentarr.Infrastructure.Database.Models.MoviesFilesModel
        {
            EntryId = id,
            ArrId = id,
            ArrInstance = "Radarr-Movies",
            OriginalProfileId = 7,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(config) + id,
            CurrentProfileId = 99,
            QualityProfileId = 99,
            QualityProfileName = "Temporary",
            Searched = true
        }));
        await db.SaveChangesAsync();

        var service = new QualityProfileSwitcherService(
            NullLogger<QualityProfileSwitcherService>.Instance, db, new DatabaseRestartCoordinator());
        var restore = service.ForceResetAllTempProfilesAsync("Radarr-Movies", config, restoreCancellation.Token);

        var profileReads = 0;
        var restoredMovies = new HashSet<string>();
        while (!restore.IsCompleted)
        {
            var next = listener.GetContextAsync();
            if (await Task.WhenAny(next, restore).WaitAsync(timeout.Token) == restore) break;
            var context = await next;
            var path = context.Request.Url!.AbsolutePath;
            string body;
            if (path == "/api/v3/qualityprofile")
            {
                profileReads++;
                await using var otherDb = new TorrentarrDbContext(options);
                (await otherDb.Movies.AsNoTracking().ToListAsync(timeout.Token)).Should().OnlyContain(movie =>
                    movie.OriginalProfileId == null && movie.CurrentProfileId == 7 && movie.QualityProfileId == 7
                    && movie.QualityProfileName == null && movie.Searched);
                if (metadata == "cancelled")
                {
                    await restoreCancellation.CancelAsync();
                    context.Response.Abort();
                    break;
                }
                if (metadata == "refreshed")
                    await otherDb.Movies.Where(movie => movie.ArrId == 41).ExecuteUpdateAsync(set => set
                        .SetProperty(movie => movie.QualityProfileId, 17)
                        .SetProperty(movie => movie.QualityProfileName, "Newer"), timeout.Token);
                context.Response.StatusCode = metadata == "unavailable" ? 404 : 200;
                body = metadata == "unavailable" ? "" : """[{"id":7,"name":"Original"}]""";
            }
            else
            {
                path.Should().BeOneOf("/api/v3/movie/41", "/api/v3/movie/42");
                if (context.Request.HttpMethod == "PUT")
                {
                    using var reader = new StreamReader(context.Request.InputStream);
                    Newtonsoft.Json.Linq.JObject.Parse(await reader.ReadToEndAsync(timeout.Token))
                        .Value<int>("qualityProfileId").Should().Be(7);
                    restoredMovies.Add(path).Should().BeTrue();
                }
                else context.Request.HttpMethod.Should().Be("GET");
                var id = path.EndsWith("41") ? 41 : 42;
                body = $$"""{"id":{{id}},"tmdbId":{{id}},"title":"dummy","qualityProfileId":99}""";
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, timeout.Token);
            context.Response.Close();
        }
        if (metadata == "cancelled")
        {
            try { await restore; }
            catch (OperationCanceledException) when (restoreCancellation.IsCancellationRequested) { }
        }
        else await restore;
        restoredMovies.Should().HaveCount(2);
        profileReads.Should().Be(1);
        var rows = await db.Movies.AsNoTracking().OrderBy(movie => movie.ArrId).ToListAsync(timeout.Token);
        rows.Should().OnlyContain(movie => movie.OriginalProfileId == null && movie.CurrentProfileId == 7 && movie.Searched);
        rows.Select(movie => movie.QualityProfileId).Should().Equal(metadata == "refreshed" ? 17 : 7, 7);
        rows.Select(movie => movie.QualityProfileName).Should().Equal(
            metadata == "refreshed" ? "Newer" : metadata == "available" ? "Original" : null,
            metadata is "available" or "refreshed" ? "Original" : null);
    }

    [Fact]
    public async Task ForceReset_FailedRestore_KeepsOriginalProfileId()
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new TorrentarrDbContext(options);
        db.Authors.Add(new Torrentarr.Infrastructure.Database.Models.AuthorFilesModel
        {
            EntryId = 1,
            ArrInstance = "Readarr-Books",
            Title = "Ada",
            ArrId = 42,
            OriginalProfileId = 7,
            CurrentProfileId = 99,
            LastProfileSwitchTime = DateTime.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();

        var svc = new QualityProfileSwitcherService(
            NullLogger<QualityProfileSwitcherService>.Instance, db, new DatabaseRestartCoordinator());
        var cfg = new ArrInstanceConfig
        {
            Type = "readarr",
            URI = "http://127.0.0.1:1",
            APIKey = "nope",
            Search = new SearchConfig
            {
                ForceResetTempProfiles = true,
                ProfileSwitchRetryAttempts = 1
            }
        };

        await svc.ForceResetAllTempProfilesAsync("Readarr-Books", cfg);

        var author = await db.Authors.SingleAsync();
        author.OriginalProfileId.Should().Be(7);
        author.CurrentProfileId.Should().Be(99);
    }
}
