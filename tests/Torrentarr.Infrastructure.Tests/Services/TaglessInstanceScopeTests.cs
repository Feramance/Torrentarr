using System.Reflection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tagless mode stores per-qBit-instance state in TorrentLibrary (Hash, QbitInstance).
/// HasTag reads must match the instance on the torrent, not any row with the same hash.
/// </summary>
public sealed class TaglessInstanceScopeTests
{
    private static TorrentarrDbContext CreateDbWithDuplicateHashRows(long? primaryAddedOn = null)
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var db = new TorrentarrDbContext(options);
        db.TorrentLibrary.AddRange(
            new TorrentLibrary
            {
                Hash = "abc123",
                Category = "radarr",
                QbitInstance = "qBit",
                AllowedSeeding = true,
                FreeSpacePaused = true,
                Imported = true,
                TorrentAddedOn = primaryAddedOn
            },
            new TorrentLibrary
            {
                Hash = "abc123",
                Category = "radarr",
                QbitInstance = "qBit-seedbox",
                AllowedSeeding = false,
                FreeSpacePaused = false,
                Imported = false
            });
        db.SaveChanges();
        return db;
    }

    private static TorrentInfo BoundTorrent(string name, long addedOn = 1) => new()
    {
        Hash = "abc123",
        QBitInstanceName = name,
        Category = "radarr",
        AddedOn = addedOn,
        EndpointBinding = new string(name == "qBit" ? 'A' : 'B', 64)
    };

    private static void BindInstanceRows(TorrentarrDbContext db, TorrentarrConfig config)
    {
        foreach (var row in db.TorrentLibrary) TorrentLibraryIdentity.Bind(row, BoundTorrent(row.QbitInstance), config);
        db.SaveChanges();
    }

    [Theory]
    [InlineData(typeof(TorrentProcessor), TorrentTags.AllowedSeeding)]
    [InlineData(typeof(TorrentProcessor), TorrentTags.FreeSpacePaused)]
    [InlineData(typeof(FreeSpaceService), TorrentTags.FreeSpacePaused)]
    [InlineData(typeof(SeedingService), TorrentTags.AllowedSeeding)]
    [InlineData(typeof(SeedingService), TorrentTags.FreeSpacePaused)]
    public void HasTag_TaglessMode_ReadsStateForTorrentQbitInstance(Type serviceType, string tag)
    {
        using var db = CreateDbWithDuplicateHashRows();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        BindInstanceRows(db, config);
        var torrent = BoundTorrent("qBit-seedbox");

        var hasTag = InvokeHasTag(serviceType, db, config, torrent, tag);

        hasTag.Should().BeFalse($"tag {tag} should reflect the seedbox row, not qBit");
    }

    [Fact]
    public void HasTag_TaglessMode_WhenInstanceRowHasFlag_ReturnsTrue()
    {
        using var db = CreateDbWithDuplicateHashRows();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        BindInstanceRows(db, config);
        var torrent = BoundTorrent("qBit");
        MaintenancePersistence.Write(db, FreeSpacePauseGuard.Key(torrent), new PauseOwnership
        { Owned = true, AddedOn = torrent.AddedOn, EndpointBinding = torrent.EndpointBinding, PauseObserved = true });

        InvokeHasTag(typeof(TorrentProcessor), db, config, torrent, TorrentTags.AllowedSeeding)
            .Should().BeTrue();
        InvokeHasTag(typeof(FreeSpaceService), db, config, torrent, TorrentTags.FreeSpacePaused)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("qBitrr-ignored, other")]
    [InlineData("torrentarr-ignored, other")]
    public void HasTag_TaglessMode_HonorsLiveIgnoreTag(string tags)
    {
        using var db = CreateDbWithDuplicateHashRows();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        var torrent = new TorrentInfo
        {
            Hash = "abc123",
            QBitInstanceName = "qBit-seedbox",
            Tags = tags
        };

        InvokeHasTag(typeof(TorrentProcessor), db, config, torrent, TorrentTags.Ignored).Should().BeTrue();
        InvokeHasTag(typeof(SeedingService), db, config, torrent, TorrentTags.Ignored).Should().BeTrue();

        torrent.Tags = "other";
        InvokeHasTag(typeof(TorrentProcessor), db, config, torrent, TorrentTags.Ignored).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, true, 0, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(true, false, null, false)]
    [InlineData(true, true, null, false)]
    [InlineData(true, true, -1, true)]
    public async Task IsReadyForImportAsync_ScopesClientAndImportedStateByInstance(
        bool primaryComplete, bool knownAddition, int? storedAdditionOffset, bool primaryReady)
    {
        const string hash = "abc123";
        var completionOn = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();

        var addedOn = completionOn - 60;

        await using var db = CreateDbWithDuplicateHashRows(addedOn + storedAdditionOffset);
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["Radarr"] = new() { Category = "radarr", Type = "radarr" };
        var primary = db.TorrentLibrary.Single(t => t.QbitInstance == "qBit");
        if (storedAdditionOffset.HasValue) TorrentLibraryIdentity.Bind(primary, BoundTorrent("qBit", addedOn + storedAdditionOffset.Value), config);
        TorrentLibraryIdentity.Bind(db.TorrentLibrary.Single(t => t.QbitInstance == "qBit-seedbox"), BoundTorrent("qBit-seedbox", addedOn), config);
        db.SaveChanges();
        var manager = new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance);
        RegisterStubClient(manager, "qBit", new TorrentInfo
        {
            Hash = hash,
            Category = "radarr",
            Progress = primaryComplete ? 1.0 : 0.5,
            AmountLeft = primaryComplete ? 0 : 100,
            State = primaryComplete ? "stalledUP" : "stalledDL",
            AddedOn = knownAddition ? addedOn : 0,
            EndpointBinding = new string('A', 64),
            CompletionOn = primaryComplete ? completionOn : 0
        });
        RegisterStubClient(manager, "qBit-seedbox", new TorrentInfo
        {
            Hash = hash,
            Category = "radarr",
            Progress = 1.0,
            AmountLeft = 0,
            State = "stalledUP",
            AddedOn = addedOn,
            EndpointBinding = new string('B', 64),
            CompletionOn = completionOn
        });

        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            manager,
            db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            new DatabaseRestartCoordinator());

        (await processor.IsReadyForImportAsync(hash, "qBit-seedbox"))
            .Should().BeTrue("the seedbox copy is complete and its database row is unimported");
        (await processor.IsReadyForImportAsync(hash, "qBit"))
            .Should().Be(primaryReady, "an unknown addition is held, and only an import bound to the current known addition counts");
    }

    private static void RegisterStubClient(
        QBittorrentConnectionManager manager,
        string instanceName,
        TorrentInfo torrent)
    {
        var clientsField = typeof(QBittorrentConnectionManager)
            .GetField("_clients", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var clients = (Dictionary<string, Torrentarr.Core.Interfaces.ITorrentClient>)clientsField.GetValue(manager)!;
        clients[instanceName] = new StubQBittorrentClient([torrent]);
    }

    private sealed class StubQBittorrentClient : QBittorrentClient
    {
        private readonly List<TorrentInfo> _torrents;

        public StubQBittorrentClient(List<TorrentInfo> torrents)
            : base("127.0.0.1", 1, "u", "p") => _torrents = torrents;

        public override Task<List<TorrentInfo>> GetTorrentsAsync(
            string? category = null,
            string? sort = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_torrents);

        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(_torrents.SingleOrDefault(torrent => torrent.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool InvokeHasTag(
        Type serviceType,
        TorrentarrDbContext db,
        TorrentarrConfig config,
        TorrentInfo torrent,
        string tag)
    {
        object service = serviceType.Name switch
        {
            nameof(TorrentProcessor) => new TorrentProcessor(
                NullLogger<TorrentProcessor>.Instance,
                new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
                db,
                config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
                new DatabaseRestartCoordinator()),
            nameof(FreeSpaceService) => new FreeSpaceService(
                NullLogger<FreeSpaceService>.Instance,
                config,
                new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
                db),
            nameof(SeedingService) => new SeedingService(
                NullLogger<SeedingService>.Instance,
                db,
                config,
                new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance)),
            _ => throw new ArgumentOutOfRangeException(nameof(serviceType))
        };

        if (serviceType == typeof(FreeSpaceService))
        {
            var client = Moq.Mock.Of<Torrentarr.Core.Interfaces.ITorrentClient>(c => c.Capabilities == TorrentClientCapabilities.QBittorrent);
            return ((Task<bool>)serviceType.GetMethod("HasMarker", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(service, [new FreeSpaceTorrent(torrent.QBitInstanceName, client, torrent), CancellationToken.None])!).GetAwaiter().GetResult();
        }
        var method = serviceType.GetMethod("HasTag", BindingFlags.NonPublic | BindingFlags.Instance);
        method.Should().NotBeNull();
        var arguments = new object[] { torrent, tag };
        return (bool)method!.Invoke(service, arguments)!;
    }
}
