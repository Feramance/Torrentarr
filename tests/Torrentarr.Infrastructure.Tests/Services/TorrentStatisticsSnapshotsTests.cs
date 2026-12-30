using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentStatisticsSnapshotsTests : IDisposable
{
    private readonly StatisticsSnapshotFixture _fixture = new();
    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task CompleteSnapshots_AreSharedAcrossConcurrentRequests_AndIntervalsApplyLive()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { TorrentScanIntervalSeconds = 30 };
        config.TorrentClients["two"] = new() { TorrentScanIntervalSeconds = 120 };
        var first = new Mock<ITorrentClient>();
        first.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "same" }]);
        var second = new Mock<ITorrentClient>();
        second.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var snapshots = _fixture.Snapshots;
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => snapshots.GetAsync("one", config, first.Object, default)));
        first.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once);
        var empty = await snapshots.GetAsync("two", config, second.Object, default);
        empty.ObservedAt.Should().NotBeNull();
        empty.Torrents.Should().BeEmpty();
        empty.ScanIntervalSeconds.Should().Be(120);
        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var updated = await snapshots.GetAsync("one", config, first.Object, default);
        updated.ScanIntervalSeconds.Should().Be(5);
        updated.Torrents.Single().QBitInstanceName.Should().Be("one");
        first.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task FailedRefresh_RetainsLastCompleteObservation_AndDoesNotTurnFailureIntoZero()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { TorrentScanIntervalSeconds = 30 };
        var client = new Mock<ITorrentClient>();
        client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "abc" }]).ThrowsAsync(new IOException("offline"));
        var snapshots = _fixture.Snapshots;
        var good = await snapshots.GetAsync("one", config, client.Object, default);
        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var stale = await snapshots.GetAsync("one", config, client.Object, default);
        stale.ObservedAt.Should().Be(good.ObservedAt);
        stale.Torrents.Single().Hash.Should().Be("abc");
        stale.Error.Should().NotBeNull();
        var absent = new Mock<ITorrentClient>();
        absent.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException());
        var unavailable = await snapshots.GetAsync("one", config, absent.Object, default);
        unavailable.ObservedAt.Should().BeNull();
        unavailable.Error.Should().NotBeNull();
    }
    [Fact]
    public async Task DisconnectedSnapshotRemainsBoundToObservedEndpoint()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "original" };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "old" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        var snapshots = _fixture.Snapshots;
        var initial = await snapshots.GetAsync("one", config, client.Object, default);
        snapshots.Unavailable("one", config).ObservedAt.Should().Be(initial.ObservedAt);
        var observations = new Dictionary<string, TorrentStatisticsSnapshots.Observation>();
        await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: snapshots, observations: observations);
        observations["one"].ObservedAt.Should().Be(initial.ObservedAt);
        config.TorrentClients["one"].Host = "replacement";
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: snapshots, observations: observations);
        observations["one"].ObservedAt.Should().BeNull();
    }

    [Fact]
    public async Task CurrentConfigurationReleasesRemovedAndDisabledClientSnapshots()
    {
        var config = new TorrentarrConfig();
        foreach (var name in new[] { "removed", "disabled", "current" })
            config.TorrentClients[name] = new() { Host = name };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "fixture" }]);
        var snapshots = _fixture.Snapshots;
        foreach (var name in config.TorrentClients.Keys)
            await snapshots.GetAsync(name, config, client.Object, default);
        var observed = snapshots.Unavailable("current", config).ObservedAt;
        var next = new TorrentarrConfig();
        next.TorrentClients["current"] = new() { Host = "current" };
        next.TorrentClients["disabled"] = new() { Host = "disabled", Disabled = true };
        config.Apply(next, 1);
        snapshots.Reconcile(config);
        var entries = (System.Collections.IDictionary)typeof(TorrentStatisticsSnapshots)
            .GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(snapshots)!;
        entries.Keys.Cast<string>().Should().Equal("current");
        snapshots.Unavailable("current", config).ObservedAt.Should().Be(observed);
        var removed = await snapshots.GetAsync("removed", config, client.Object, default);
        removed.Torrents.Should().BeEmpty();
        removed.ObservedAt.Should().BeNull();
        entries.Keys.Cast<string>().Should().Equal("current");
    }

    [Fact]
    public async Task RemovingClientDuringSnapshotReadDoesNotRepopulateCache()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        var completion = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).Returns(completion.Task);
        var snapshots = _fixture.Snapshots;
        var read = snapshots.GetAsync("one", config, client.Object, default);
        config.Apply(new TorrentarrConfig(), 1);
        snapshots.Reconcile(config);
        completion.SetResult([new TorrentInfo { Hash = "fixture" }]);
        (await read).ObservedAt.Should().BeNull();
        var entries = (System.Collections.IDictionary)typeof(TorrentStatisticsSnapshots)
            .GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(snapshots)!;
        entries.Count.Should().Be(0);
    }

    [Fact]
    public async Task CombinedOverviewKeepsStaleClientDataSeparateFromFreshEmptyAndRecovery()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["fresh"] = new() { Host = "fresh", ManagedCategories = ["movies"], TorrentScanIntervalSeconds = 30 };
        config.TorrentClients["stale"] = new() { Host = "stale", ManagedCategories = ["movies"], TorrentScanIntervalSeconds = 30 };
        var fresh = new Mock<ITorrentClient>();
        fresh.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "same", Category = "movies" }]).ReturnsAsync([]);
        var stale = new Mock<ITorrentClient>();
        stale.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "same", Category = "movies" }])
            .ThrowsAsync(new IOException("offline"))
            .ReturnsAsync([new TorrentInfo { Hash = "replacement", Category = "movies" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fresh")).Returns(fresh.Object);
        registry.Setup(r => r.GetClient("stale")).Returns(stale.Object);
        var snapshots = _fixture.Snapshots;

        async Task<JsonElement> Overview() => JsonSerializer.SerializeToElement(
            await QbitOverviewBuilder.BuildAsync(config, registry.Object, null, snapshots: snapshots));
        static JsonElement Observation(JsonElement view, string id) => view.GetProperty("observations").GetProperty(id);
        static JsonElement Torrents(JsonElement view, string id) => view.GetProperty("categories").EnumerateArray()
            .Single(category => category.GetProperty("instance").GetString() == id).GetProperty("torrents");

        var initial = await Overview();
        var lastStaleTime = Observation(initial, "stale").GetProperty("ObservedAt").GetDateTimeOffset();
        config.TorrentClients["fresh"].TorrentScanIntervalSeconds = 5;
        config.TorrentClients["stale"].TorrentScanIntervalSeconds = 5;

        var partial = await Overview();
        Observation(partial, "fresh").GetProperty("Error").ValueKind.Should().Be(JsonValueKind.Null);
        Observation(partial, "fresh").GetProperty("ObservedAt").ValueKind.Should().Be(JsonValueKind.String);
        Torrents(partial, "fresh").GetArrayLength().Should().Be(0);
        Observation(partial, "stale").GetProperty("ObservedAt").GetDateTimeOffset().Should().Be(lastStaleTime);
        Observation(partial, "stale").GetProperty("Error").GetString().Should().NotBeNullOrEmpty();
        Torrents(partial, "stale").EnumerateArray().Should().ContainSingle().Which.GetProperty("hash").GetString().Should().Be("same");

        config.TorrentClients["stale"].TorrentScanIntervalSeconds = 10;

        var recovered = await Overview();
        Observation(recovered, "stale").GetProperty("Error").ValueKind.Should().Be(JsonValueKind.Null);
        Torrents(recovered, "stale").EnumerateArray().Should().ContainSingle().Which.GetProperty("hash").GetString().Should().Be("replacement");
        Torrents(recovered, "fresh").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ParentAndChildCategories_DoNotDoubleCount_OrUseTruncatedListTotals()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies", "movies/4k"], MatchSubcategories = true };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Range(0, 600).Select(i => new TorrentInfo { Hash = i.ToString(), Category = "movies/4k" }).ToList());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var data = await QbitOverviewBuilder.BuildAsync(config, registry.Object, "one", snapshots: _fixture.Snapshots);
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(data));
        var categories = json.RootElement.GetProperty("categories").EnumerateArray().ToList();
        categories.Single(c => c.GetProperty("category").GetString() == "movies").GetProperty("torrentCount").GetInt32().Should().Be(0);
        var child = categories.Single(c => c.GetProperty("category").GetString() == "movies/4k");
        child.GetProperty("torrentCount").GetInt32().Should().Be(600);
        child.GetProperty("torrents").GetArrayLength().Should().Be(QbitOverviewBuilder.MaxTorrentsPerCategory);
    }

    [Fact]
    public async Task TorrentOverview_SearchesAndPagesTheFullCategory_AndRetainsStaleRows()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies", "movies/4k"], MatchSubcategories = true };
        config.TorrentClients["two"] = new() { Host = "fixture", ManagedCategories = ["other"] };
        var client = new Mock<ITorrentClient>();
        var torrents = Enumerable.Range(0, 601)
            .Reverse()
            .Select(i => new TorrentInfo
            {
                Hash = $"{i:D4}",
                Name = "Movie",
                Category = "movies/4k",
                Tags = i == 0 ? "fixture-tag" : "",
                Ratio = i == 0 ? 2 : 1,
                SeedingTime = i == 0 ? 120 : 60
            })
            .ToList();
        client.SetupSequence(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(torrents).ThrowsAsync(new IOException("Offline"));
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var snapshots = _fixture.Snapshots;

        var summary = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildAsync(config, registry.Object,
            "one", snapshots: snapshots, summaryOnly: true, search: "fixture-tag"));
        var category = summary.GetProperty("categories").EnumerateArray().Should().ContainSingle().Which;
        category.GetProperty("category").GetString().Should().Be("movies/4k");
        category.GetProperty("torrentCount").GetInt32().Should().Be(1);
        category.GetProperty("avgRatio").GetDouble().Should().Be(2);
        category.GetProperty("avgSeedingTime").GetDouble().Should().Be(120);
        category.GetProperty("torrents").GetArrayLength().Should().Be(0);
        var fullSummary = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildAsync(config, registry.Object,
            "one", snapshots: snapshots, summaryOnly: true));
        var fullCategory = fullSummary.GetProperty("categories").EnumerateArray()
            .Should().ContainSingle(c => c.GetProperty("category").GetString() == "movies/4k").Which;
        fullCategory.GetProperty("torrentCount").GetInt32().Should().Be(601);
        fullCategory.GetProperty("avgRatio").GetDouble().Should().BeApproximately(602d / 601, 0.00001);
        fullCategory.GetProperty("avgSeedingTime").GetDouble().Should().BeApproximately(36120d / 601, 0.00001);
        summary.GetProperty("summaries")[0].GetProperty("torrentCount").GetInt32().Should().Be(601);
        summary.GetProperty("matchingSummaries")[0].GetProperty("torrentCount").GetInt32().Should().Be(1);

        var page = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 11, 50, null, default));
        page.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("0550");
        page.GetProperty("total").GetInt32().Should().Be(601);
        var search = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 20, 50, "fixture-tag", default));
        search.GetProperty("page").GetInt32().Should().Be(0);
        search.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("0000");
        var wrongClient = await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "two", "movies/4k", 0, 50, null, default);
        wrongClient.Should().BeNull();

        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var stale = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots,
            "one", "movies/4k", 11, 50, null, default));
        stale.GetProperty("torrents").GetArrayLength().Should().Be(50);
        stale.GetProperty("observation").GetProperty("Error").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PresentationRowsArePersistedWithoutNativePathsOrTrackerCredentials()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var original = new TorrentInfo
        {
            Hash = "fixture",
            Name = "name",
            Category = "movies",
            Size = 42,
            Ratio = 0.9,
            Progress = 0.5,
            State = "uploading",
            Tracker = "synthetic-private-tracker",
            SavePath = "synthetic-private-path"
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([original]);
        var snapshots = _fixture.Snapshots;
        var first = await snapshots.GetAsync("one", config, client.Object, default);
        original.Name = "mutated after observed";
        var cached = await snapshots.GetAsync("one", config, client.Object, default);
        cached.Torrents.Single().Name.Should().Be("name");
        cached.Torrents.Single().Size.Should().Be(42);
        cached.Torrents.Single().Ratio.Should().Be(0.9);
        cached.ObservedAt.Should().Be(first.ObservedAt);
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var record = db.Set<TorrentStatisticsRecord>().AsNoTracking().Single();
        System.Text.Encoding.UTF8.GetString(record.Data).Should().Be("1");
        db.Set<TorrentStatisticsRow>().AsNoTracking().Single().Data.Should().NotContain("synthetic-private");
        config.Apply(new TorrentarrConfig(), 1);
        snapshots.Reconcile(config);
        db.Set<TorrentStatisticsRecord>().AsNoTracking().Should().BeEmpty();
        db.Set<TorrentStatisticsRow>().AsNoTracking().Should().BeEmpty();
    }

    [Fact]
    public async Task CorruptPresentationPayloadRequiresFreshNativeObservation()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var client = new Mock<ITorrentClient>();
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "old" }]).ReturnsAsync([new TorrentInfo { Hash = "fresh" }]);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, client.Object, default);
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.ExecuteSqlRaw("UPDATE torrentarr_statistics_cache SET Data=X'00'");
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        var current = await snapshots.GetAsync("one", config, client.Object, default);
        current.Torrents.Single().Hash.Should().Be("fresh");
        current.Error.Should().BeNull();
    }
    [Fact]
    public async Task BusyPublicationIsBoundedAndNativeObservationsRemainAvailableAcrossClients()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "one" }; config.TorrentClients["two"] = new() { Host = "two" };
        var client = new Mock<ITorrentClient>(); client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "fixture" }]);
        using var scope = _fixture.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var transaction = db.Database.BeginTransaction();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var first = Task.Run(() => _fixture.Snapshots.GetAsync("one", config, client.Object, default));
        var second = Task.Run(() => _fixture.Snapshots.GetAsync("two", config, client.Object, default));
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(8));
        timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8));
        results.Should().OnlyContain(snapshot => snapshot.ObservedAt != null && snapshot.Torrents.Count == 1);
        transaction.Rollback();
    }

    [Fact]
    public async Task RegisteredSessionRetirementDuringCachedStreamCannotBePresentedAsCurrent()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture" };
        var raw = new Mock<ITorrentClient>(); raw.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "old" }]);
        var current = true;
        using var registered = new RegisteredTorrentClient(raw.Object, isCurrent: () => current);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, registered, default);
        var result = await snapshots.VisitAsync("one", config, registered, _ => current = false, default);
        result.Complete.Should().BeFalse(); result.Observation.Error.Should().NotBeNull();
    }

    [Fact]
    public async Task CorruptOffPageRowCannotProducePartialCountAndRefreshesNativeInventory()
    {
        var config = new TorrentarrConfig(); config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"], TorrentScanIntervalSeconds = 120 };
        var client = new Mock<ITorrentClient>();
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "a", Name = "A", Category = "movies" }, new TorrentInfo { Hash = "b", Name = "B", Category = "movies" }])
            .ReturnsAsync([new TorrentInfo { Hash = "new", Name = "Fresh", Category = "movies" }]);
        var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(x => x.GetClient("one")).Returns(client.Object);
        var snapshots = _fixture.Snapshots;
        var original = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots, "one", "movies", 0, 1, null, default));
        original.GetProperty("total").GetInt32().Should().Be(2);
        using var scope = _fixture.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_statistics_cache_rows SET Data={"{}"} WHERE Ordinal=1");
        var recovered = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object, snapshots, "one", "movies", 0, 1, null, default));
        recovered.GetProperty("total").GetInt32().Should().Be(1);
        recovered.GetProperty("torrents")[0].GetProperty("hash").GetString().Should().Be("new");
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task FailedPersistenceHonorsCadenceAndReturnsExactObservationMetadata()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 30, ManagedCategories = ["movies"] };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "fixture", Category = "movies" }]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("one")).Returns(client.Object);
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_statistics_cache");
        var observations = new Dictionary<string, TorrentStatisticsSnapshots.Observation>();
        var first = await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: _fixture.Snapshots, observations: observations);
        observations["one"].ObservedAt.Should().NotBeNull();
        var category = JsonSerializer.SerializeToElement(first.Single());
        category.GetProperty("observedAt").GetDateTimeOffset().Should().Be(observations["one"].ObservedAt!.Value);
        var second = await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: _fixture.Snapshots, observations: observations);
        second.Should().BeEmpty();
        observations["one"].ObservedAt.Should().BeNull();
        observations["one"].Error.Should().NotBeNull();
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once);
        ManualSqliteMigrations.Apply(db);
        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var recovered = await TorrentClientApiBuilder.CategoriesAsync(config, registry.Object, snapshots: _fixture.Snapshots, observations: observations);
        recovered.Should().ContainSingle();
        observations["one"].Error.Should().BeNull();
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CredentialChangeFencesLateNativeSnapshotAndDisconnectedFallback()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", UserName = "original", Password = "synthetic1" };
        var client = new Mock<ITorrentClient>();
        var completion = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new TorrentInfo { Hash = "original" }]).Returns(completion.Task);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, client.Object, default);
        config.TorrentClients["one"].TorrentScanIntervalSeconds = 5;
        var oldRequest = snapshots.GetAsync("one", config, client.Object, default);
        config.TorrentClients["one"].Password = "synthetic2";
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        completion.SetResult([new TorrentInfo { Hash = "late" }]);
        (await oldRequest).ObservedAt.Should().BeNull();
        var replacement = new Mock<ITorrentClient>();
        replacement.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentInfo { Hash = "current" }]);
        (await snapshots.GetAsync("one", config, replacement.Object, default)).Torrents.Single().Hash.Should().Be("current");
        snapshots.Unavailable("one", config).Torrents.Single().Hash.Should().Be("current");
    }

    [Fact]
    public async Task CachedPagePreservesAllDisplayFieldsAndSentinelValues()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            Name = "é😀",
            Category = "movies",
            State = "uploading",
            Tags = "α, beta",
            Size = 42,
            Progress = 0.75,
            Ratio = -1,
            SeedingTime = -1,
            AddedOn = 20,
            CompletionOn = 30,
            Eta = -1,
            AmountLeft = 0,
            Priority = 3,
            TotalSize = 0,
            Downloaded = 32,
            Uploaded = 55,
            DownloadSpeed = 123,
            UploadSpeed = 456,
            NumSeeds = -1,
            NumLeechs = 2,
            CompletePeers = 3,
            IncompletePeers = 4,
            Availability = -1,
            TimeActive = 25,
            LastActivity = 35,
            RatioLimit = -1,
            SeedingTimeLimit = -1,
            DownloadLimit = -1,
            UploadLimit = 1024
        };
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("one")).Returns(client.Object);
        var first = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object,
            _fixture.Snapshots, "one", "movies", 0, 25, null, default));
        var second = JsonSerializer.SerializeToElement(await QbitOverviewBuilder.BuildTorrentPageAsync(config, registry.Object,
            _fixture.Snapshots, "one", "movies", 0, 25, null, default));
        second.GetRawText().Should().Be(first.GetRawText());
        client.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Once);
    }
    [Fact]
    public async Task CancelledReplacementDoesNotBindOldSnapshotToNewClient()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var original = new Mock<ITorrentClient>();
        original.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentInfo { Hash = "old" }]);
        var replacement = new Mock<ITorrentClient>();
        var pending = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.SetupSequence(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()))
            .Returns(pending.Task).ReturnsAsync([new TorrentInfo { Hash = "new" }]);
        var snapshots = _fixture.Snapshots;
        await snapshots.GetAsync("one", config, original.Object, default);
        using var cancel = new CancellationTokenSource();
        var read = snapshots.GetAsync("one", config, replacement.Object, cancel.Token);
        cancel.Cancel();
        pending.SetCanceled(cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        (await snapshots.GetAsync("one", config, replacement.Object, default)).Torrents.Single().Hash.Should().Be("new");
        replacement.Verify(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
    [Fact]
    public async Task RetiredRegisteredSessionCannotPublishLateObservationAsDisconnectedFallback()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture" };
        var raw = new Mock<ITorrentClient>();
        raw.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync([new TorrentInfo { Hash = "late" }]);
        var checks = 0;
        using var registered = new RegisteredTorrentClient(raw.Object, isCurrent: () => Interlocked.Increment(ref checks) < 3);
        var snapshots = _fixture.Snapshots;
        var result = await snapshots.GetAsync("one", config, registered, default);
        checks.Should().BeGreaterThanOrEqualTo(3);
        result.ObservedAt.Should().BeNull();
        result.Torrents.Should().BeEmpty();
        snapshots.Unavailable("one", config).ObservedAt.Should().BeNull();
        snapshots.Unavailable("one", config).Torrents.Should().BeEmpty();
    }
}
