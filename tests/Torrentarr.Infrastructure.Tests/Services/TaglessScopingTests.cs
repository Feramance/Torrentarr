using System.Reflection;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

/// <summary>
/// Tagless mode must scope TorrentLibrary reads/writes by (Hash, QbitInstance).
/// </summary>
public class TaglessScopingTests
{
    private static TorrentarrDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TorrentarrDbContext(options);
    }

    private static bool InvokeHasTag(object service, TorrentInfo torrent, string tag)
    {
        var method = service.GetType().GetMethod("HasTag", BindingFlags.NonPublic | BindingFlags.Instance);
        method.Should().NotBeNull();
        return (bool)method!.Invoke(service, [torrent, tag])!;
    }

    [Fact]
    public async Task TorrentProcessor_HasTag_ReadsFreeSpacePausedPerQbitInstance()
    {
        await using var db = CreateDb();
        db.TorrentLibrary.AddRange(
            new TorrentLibrary { Hash = "abc", Category = "radarr", QbitInstance = "qBit", FreeSpacePaused = true },
            new TorrentLibrary { Hash = "abc", Category = "radarr", QbitInstance = "qBit-seedbox", FreeSpacePaused = false });
        await db.SaveChangesAsync();

        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance),
            db,
            config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            new DatabaseRestartCoordinator());

        var seedboxTorrent = new TorrentInfo { Hash = "abc", QBitInstanceName = "qBit-seedbox" };
        var primaryTorrent = new TorrentInfo { Hash = "abc", QBitInstanceName = "qBit" };

        InvokeHasTag(processor, seedboxTorrent, TorrentTags.FreeSpacePaused).Should().BeFalse();
        InvokeHasTag(processor, primaryTorrent, TorrentTags.FreeSpacePaused).Should().BeTrue();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("radarr/4k")]
    public async Task SeedingService_HasTag_ReadsAllowedSeedingPerQbitInstance(string nativeCategory)
    {
        await using var db = CreateDb();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.ArrInstances["Arr"] = new() { Type = "radarr", URI = "http://arr.invalid", Category = "radarr", MatchSubcategories = true };
        var primaryTorrent = new TorrentInfo { Hash = "abc", Category = nativeCategory, QBitInstanceName = "qBit", AddedOn = 1, EndpointBinding = new string('A', 64) };
        var seedboxTorrent = new TorrentInfo { Hash = "abc", Category = nativeCategory, QBitInstanceName = "qBit-seedbox", AddedOn = 1, EndpointBinding = new string('B', 64) };
        var primary = new TorrentLibrary { Hash = "abc", QbitInstance = "qBit", AllowedSeeding = true };
        var seedbox = new TorrentLibrary { Hash = "abc", QbitInstance = "qBit-seedbox", AllowedSeeding = false };
        TorrentLibraryIdentity.Bind(primary, primaryTorrent, config);
        TorrentLibraryIdentity.Bind(seedbox, seedboxTorrent, config);
        primary.Category.Should().Be("radarr");
        primary.ClientCategory.Should().Be(nativeCategory);
        db.TorrentLibrary.AddRange(primary, seedbox);
        await db.SaveChangesAsync();
        var svc = new SeedingService(
            NullLogger<SeedingService>.Instance,
            db,
            config,
            new QBittorrentConnectionManager(NullLogger<QBittorrentConnectionManager>.Instance));

        InvokeHasTag(svc, seedboxTorrent, TorrentTags.AllowedSeeding).Should().BeFalse();
        InvokeHasTag(svc, primaryTorrent, TorrentTags.AllowedSeeding).Should().BeTrue();
        primaryTorrent.Category = "radarr/other";
        InvokeHasTag(svc, primaryTorrent, TorrentTags.AllowedSeeding).Should().BeFalse();
        primaryTorrent.Category = nativeCategory;
        primaryTorrent.EndpointBinding = null;
        InvokeHasTag(svc, primaryTorrent, TorrentTags.AllowedSeeding).Should().BeFalse();
    }
}
