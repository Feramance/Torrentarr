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

    [Fact]
    public async Task FailedSafeReleaseIsRetriedAtAdmissionWithoutClearingAnAmbiguousHold()
    {
        var retries = new SonarrSearchHolds.ReleaseRetries();
        var rejected = Plan("SeriesSearch", 1, null, 20);
        Guid ambiguousId;
        Guid rejectedId;
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var ambiguous = await SonarrSearchHolds.ClaimAsync(first, "one", Server, Plan("SeriesSearch", 2, null, 21), default);
            ambiguousId = ambiguous.Claim!.Id;
            var admitted = await SonarrSearchHolds.ClaimAsync(first, "one", Server, rejected, default);
            rejectedId = admitted.Claim!.Id;
            await first.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER fail_hold_cleanup BEFORE UPDATE ON torrentarr_maintenance_state
                BEGIN SELECT RAISE(ABORT, 'simulated failed hold cleanup'); END;
                """);

            // Existing caller only requests this cleanup after definitive rejection or recorded progress.
            await SonarrSearchHolds.TryReleaseAsync(first, admitted, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, retries);
            (await SonarrSearchHolds.ListAsync(first)).Select(hold => hold.Id).Should().BeEquivalentTo(new[] { ambiguousId, rejectedId });
            await first.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_hold_cleanup");
        }

        await using var reopened = Open();
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, rejected, default)).Claim.Should().BeNull(
            "without the worker's proof, even this hold must remain closed");
        var fresh = await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, rejected, default, retries);
        fresh.Claim.Should().NotBeNull();
        fresh.Claim!.Id.Should().NotBe(rejectedId);
        (await SonarrSearchHolds.ListAsync(reopened)).Select(hold => hold.Id).Should().BeEquivalentTo(new[] { ambiguousId, fresh.Claim.Id });
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 2, 1, 21), default, retries))
            .Claim.Should().BeNull();
    }

    [Theory]
    [InlineData("SeriesSearch")]
    [InlineData("SeasonSearch")]
    public async Task LargeBroadHoldsUseBoundedProofAndCannotMissAnOverlap(string command)
    {
        var covered = Enumerable.Range(1, 10001).Select(episode => new SearchCandidate
        { SeriesId = 1, SeasonNumber = 2, ArrId = episode }).ToList();
        var broad = new SonarrSearchPlan(covered[0], command, covered, covered.Count, covered.Count);
        Guid original;
        await using (var first = Open())
        {
            await first.Database.EnsureCreatedAsync();
            var ordinary = await SonarrSearchHolds.ClaimAsync(first, "one", Server,
                broad with { Covered = covered.GetRange(0, 10000) }, default);
            ordinary.Claim!.Scope.EndpointWide.Should().BeFalse();
            ordinary.Claim.Scope.KnownIds.Should().HaveCount(10000);
            (await SonarrSearchHolds.ReleaseOfflineAsync(first, ordinary.Claim.Id)).Should().BeTrue();
            var admitted = await SonarrSearchHolds.ClaimAsync(first, "one", Server, broad, default);
            admitted.Claim!.Scope.EndpointWide.Should().BeTrue();
            var row = await first.MaintenanceState.AsNoTracking().SingleAsync();
            row.Data.Length.Should().BeLessThan(512);
            original = admitted.Claim.Id;
        }

        await using var reopened = Open();
        // Contradictory series/season metadata for the last covered ID must not permit a different command.
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 10, 4, 10001), default))
            .Claim.Should().BeNull();
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", null, null, 20000), default))
            .Claim.Should().BeNull();
        (await SonarrSearchHolds.ReleaseOfflineAsync(reopened, original)).Should().BeTrue();
        (await SonarrSearchHolds.ClaimAsync(reopened, "one", Server, Plan("EpisodeSearch", 10, 4, 10001), default))
            .Claim.Should().NotBeNull();
        await Assert.ThrowsAsync<InvalidDataException>(() => SonarrSearchHolds.ClaimAsync(reopened, "one", Server,
            broad with { Command = "EpisodeSearch" }, default));
    }

    public void Dispose() => _root.Delete(true);
}
