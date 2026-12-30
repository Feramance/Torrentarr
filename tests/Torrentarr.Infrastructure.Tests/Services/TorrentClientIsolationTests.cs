using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TorrentClientIsolationTests
{
    private static Mock<ITorrentClient> Client(bool login = true)
    {
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.LoginAsync(It.IsAny<CancellationToken>())).ReturnsAsync(login);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fake-1");
        return client;
    }

    [Fact]
    public async Task IndependentAdapter_IsAccepted_AndConcurrentConnectIsSingle()
    {
        var client = Client();
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        var cfg = new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" };
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => manager.InitializeAsync("one", cfg)));
        (await manager.GetClient("ONE")!.GetVersionAsync()).Should().Be("fake-1");
        manager.GetClient("ONE").Should().BeSameAs(manager.GetAllClients()["one"]);
        factory.Verify(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()), Times.Once);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("password")]
    [InlineData("username")]
    [InlineData("tls")]
    [InlineData("port")]
    [InlineData("type")]
    public async Task ConnectionChange_ReplacesClient(string changed)
    {
        var oldClient = Client(); var newClient = Client();
        newClient.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync("fake-2");
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.SetupSequence(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()))
            .Returns(oldClient.Object).Returns(newClient.Object);
        var otherFactory = new Mock<ITorrentClientFactory>();
        otherFactory.SetupGet(f => f.Type).Returns("other");
        otherFactory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(newClient.Object);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object, otherFactory.Object]);
        var cfg = new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" };
        await manager.InitializeAsync("one", cfg);
        switch (changed)
        {
            case "host": cfg.Host = "new"; break;
            case "password": cfg.Password = "new"; break;
            case "username": cfg.UserName = "new"; break;
            case "tls": cfg.SkipTLSVerify = true; break;
            case "port": cfg.Port++; break;
            case "type": cfg.Type = "other"; break;
        }
        await manager.ReconcileAsync(new Dictionary<string, TorrentClientInstanceConfig> { ["one"] = cfg });
        (await manager.GetClient("one")!.GetVersionAsync()).Should().Be("fake-2");
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("disabled")]
    [InlineData("placeholder")]
    [InlineData("failed")]
    public async Task ObsoleteClient_IsRemoved(string changed)
    {
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.SetupSequence(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()))
            .Returns(Client().Object).Returns(Client(false).Object);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        var cfg = new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" };
        await manager.InitializeAsync("one", cfg);
        if (changed == "disabled") cfg.Disabled = true;
        if (changed == "placeholder") cfg.Host = "CHANGE_ME";
        if (changed == "failed") cfg.Host = "new";
        await manager.ReconcileAsync(changed == "removed" ? [] : new Dictionary<string, TorrentClientInstanceConfig> { ["one"] = cfg });
        manager.IsConnected("one").Should().BeFalse();
        manager.GetConnectionInfo().Should().BeEmpty();
    }

    [Fact]
    public async Task SameHashAndRemotePath_HaveIndependentDurableScanState()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var path = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fixture-movie"));
        var binding = new string('A', 64);
        db.TorrentLibrary.Add(new()
        {
            Hash = "abc",
            QbitInstance = "one",
            ClientEndpointBinding = binding,
            TorrentAddedOn = 1,
            ImportScanPath = ImportScanIdentity.PathKey(path),
            ImportScanAtTicks = DateTimeOffset.UtcNow.UtcTicks
        });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var one = new TorrentInfo { Hash = "ABC", ClientInstanceId = "ONE", AddedOn = 1, EndpointBinding = binding };
        (await ImportScanIdentity.PathClaimsAsync(db, one, path, default)).Should().ContainSingle();
        one.ClientInstanceId = "two";
        (await ImportScanIdentity.PathClaimsAsync(db, one, path, default)).Should().BeEmpty();
        one.ClientInstanceId = "one"; one.EndpointBinding = new string('B', 64);
        (await ImportScanIdentity.PathClaimsAsync(db, one, path, default)).Should().BeEmpty();
    }

    [Fact]
    public void IgnoreAndMetadataCaches_AreScopedByClient()
    {
        var cache = new TorrentCacheService(NullLogger<TorrentCacheService>.Instance);
        cache.AddToIgnoreCache("one", "abc", TimeSpan.FromHours(1));
        cache.SetCategory("one", "abc", "movies"); cache.SetName("one", "abc", "name");
        cache.IsInIgnoreCache("ONE", "ABC").Should().BeTrue();
        cache.IsInIgnoreCache("two", "abc").Should().BeFalse();
        cache.GetCategory("two", "abc").Should().BeNull(); cache.GetName("two", "abc").Should().BeNull();
        cache.MarkFileFiltered("one", "abc"); cache.IsFileFiltered("ONE", "ABC").Should().BeTrue();
    }

    [Fact]
    public void CanonicalAndLegacyCategories_ResolveTheSameSettings()
    {
        var cfg = new TorrentarrConfig();
        var legacy = new TorrentClientInstanceConfig
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            MatchSubcategories = true,
            CategorySeeding = new() { StalledDelay = 40, IgnoreTorrentsYoungerThan = 900 }
        };
        cfg.TorrentClients["one"] = legacy;
        var before = CategoryOwnershipHelper.GetQBitOnlyManagedCategories(cfg);
        var torrent = new TorrentInfo { ClientInstanceId = "one", Category = "movies/4k" };
        var settings = TorrentProcessor.ResolveStalledSettings(cfg, torrent, null);
        cfg.TorrentClients.Remove("one"); cfg.TorrentClients["one"] = legacy;
        CategoryOwnershipHelper.GetQBitOnlyManagedCategories(cfg).Should().BeEquivalentTo(before);
        CategoryOwnershipHelper.ResolveOwningCategory(cfg, "movies/4k", "one").Should().Be("movies");
        TorrentProcessor.ResolveStalledSettings(cfg, torrent, null).Should().Be(settings);
    }
    [Fact]
    public void DisabledLegacyClient_DoesNotDisableCanonicalPolicy()
    {
        var cfg = new TorrentarrConfig();
        cfg.TorrentClients["qBit"] = new() { Disabled = true };
        cfg.TorrentClients["other"] = new()
        {
            Host = "fixture",
            ManagedCategories = ["movies"],
            Trackers = [new() { SortTorrents = true, Priority = 4, AddTags = ["priority"] }]
        };
        TorrentPolicyHelper.EnableTrackerSort(cfg).Should().BeTrue();
        TorrentPolicyHelper.GetAllMonitoredPolicyCategories(cfg).Should().Contain("movies");
        TorrentPolicyHelper.MergeGlobalTrackerTagToPriorityMax(cfg)["priority"].Should().Be(4);
    }

    [Fact]
    public async Task ConfigSaveReconciliation_RevokesWithoutNetworkLogin()
    {
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(Client().Object);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        var cfg = new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" };
        await manager.InitializeAsync("one", cfg);
        cfg.Host = "new";
        await manager.ReconcileAsync(new Dictionary<string, TorrentClientInstanceConfig> { ["one"] = cfg }, connect: false);
        manager.GetClient("one").Should().BeNull();
        factory.Verify(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()), Times.Once);
        await manager.EnsureAllConnectedAsync(new Dictionary<string, TorrentClientInstanceConfig> { ["one"] = cfg });
        manager.IsConnected("one").Should().BeTrue();
        factory.Verify(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>()), Times.Exactly(2));
    }
    [Fact]
    public async Task ExactScanRetirementDoesNotClearAnotherClientOrNewerReceipt()
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var binding = new string('A', 64); var now = DateTimeOffset.UtcNow.UtcTicks;
        foreach (var client in new[] { "one", "two" }) db.TorrentLibrary.Add(new()
        {
            Hash = "abc",
            QbitInstance = client,
            ClientEndpointBinding = binding,
            TorrentAddedOn = 1,
            ImportScanPath = "fixture-path",
            ImportScanAtTicks = now
        });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        var old = await db.TorrentLibrary.AsNoTracking().SingleAsync(row => row.QbitInstance == "one");
        await db.TorrentLibrary.Where(row => row.QbitInstance == "one").ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ImportScanAtTicks, now + 1));
        (await ImportScanIdentity.ClearExactAsync(db, old, true, default)).Should().BeFalse();
        var current = await db.TorrentLibrary.AsNoTracking().SingleAsync(row => row.QbitInstance == "one");
        (await ImportScanIdentity.ClearExactAsync(db, current, true, default)).Should().BeTrue();
        (await db.TorrentLibrary.AsNoTracking().SingleAsync(row => row.QbitInstance == "one")).ImportScanAtTicks.Should().BeNull();
        (await db.TorrentLibrary.AsNoTracking().SingleAsync(row => row.QbitInstance == "two")).ImportScanAtTicks.Should().Be(now);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconciliation_RevokesReferencesButWaitsForActiveRequests(bool requestFails)
    {
        var client = Client();
        var disposable = client.As<IDisposable>();
        var pending = new TaskCompletionSource<List<TorrentInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.GetTorrentsAsync(null, null, It.IsAny<CancellationToken>())).Returns(pending.Task);
        var factory = new Mock<ITorrentClientFactory>();
        factory.SetupGet(f => f.Type).Returns("fake");
        factory.Setup(f => f.Create(It.IsAny<string>(), It.IsAny<TorrentClientInstanceConfig>())).Returns(client.Object);
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance, [factory.Object]);
        await manager.InitializeAsync("one", new TorrentClientInstanceConfig { Type = "fake", Host = "fixture" });
        var retained = manager.GetAllClients()["one"];
        var active = retained.GetTorrentsAsync();
        await manager.ReconcileAsync([], connect: false);
        manager.GetClient("one").Should().BeNull();
        disposable.Verify(c => c.Dispose(), Times.Never);
        await FluentActions.Awaiting(() => retained.DeleteTorrentsAsync(["abc"], true)).Should().ThrowAsync<Torrentarr.Infrastructure.Http.MutationNotDispatchedException>();
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        if (requestFails)
        {
            pending.SetException(new HttpRequestException());
            await FluentActions.Awaiting(() => active).Should().ThrowAsync<HttpRequestException>();
        }
        else { pending.SetResult([]); await active; }
        disposable.Verify(c => c.Dispose(), Times.Once);
    }

}
