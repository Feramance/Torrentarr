using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SonarrSearchHoldTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sonarr-search-hold-scope-");
    private TorrentarrDbContext Open() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_root.FullName, "state.db")};Pooling=False").Options);
    private static readonly ArrInstanceConfig Server = new() { Type = "sonarr", URI = "http://fixture.test:8080/" };
    private static SonarrSearchPlan Plan(string kind, int? series, int? season, int episode)
    {
        var candidate = new SearchCandidate { SeriesId = series, SeasonNumber = season, ArrId = episode };
        return new(candidate, kind, [candidate], 1, 1);
    }

    [Fact]
    public async Task ExistingSeasonHoldBlocksBroaderAndNarrowerOverlapButNotDisjointPlans()
    {
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var claim = await SonarrSearchHolds.ClaimAsync(first, "one", Server, Plan("SeasonSearch", 1, 2, 20), default);
            claim.Claim.Should().NotBeNull();
        }
        await using var second = Open();
        var canonical = new ArrInstanceConfig { Type = "sonarr", URI = "http://FIXTURE.TEST:8080" };
        (await SonarrSearchHolds.ClaimAsync(second, "alias", canonical, Plan("EpisodeSearch", 1, 2, 21), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("SeriesSearch", 1, null, 30), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", null, null, 99), default)).Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", 1, 3, 30), default)).Claim.Should().NotBeNull();
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("SeriesSearch", 2, null, 40), default)).Claim.Should().NotBeNull();
        var existing = await SonarrSearchHolds.ListAsync(second);
        var originalSeason = existing.Single(h => h.Command == "SeasonSearch");
        (await SonarrSearchHolds.ReleaseOfflineAsync(second, originalSeason.Id)).Should().BeTrue();
        (await SonarrSearchHolds.ListAsync(second)).Select(h => h.Id).Should()
            .BeEquivalentTo(existing.Where(h => h.Id != originalSeason.Id).Select(h => h.Id));
        (await SonarrSearchHolds.ClaimAsync(second, "one", Server, Plan("EpisodeSearch", 1, 2, 21), default)).Claim.Should().NotBeNull();
    }

    [Fact]
    public async Task OverlappingClaimsAreAtomicAcrossIndependentContexts()
    {
        await using (var init = Open()) await init.Database.EnsureCreatedAsync();
        using var entry = new Barrier(2);
        async Task<SonarrSearchHolds.Admission> Race(string kind, int episode)
        {
            await using var db = Open();
            entry.SignalAndWait(TimeSpan.FromSeconds(10)).Should().BeTrue();
            return await SonarrSearchHolds.ClaimAsync(db, "one", Server, Plan(kind, 1, 2, episode), default);
        }
        var results = await Task.WhenAll(Task.Run(() => Race("SeasonSearch", 20)), Task.Run(() => Race("EpisodeSearch", 21)));
        results.Should().ContainSingle(r => r.Claim != null);
        await using var reopened = Open();
        (await SonarrSearchHolds.ListAsync(reopened)).Should().ContainSingle();
    }

    public void Dispose() => _root.Delete(true);
}
