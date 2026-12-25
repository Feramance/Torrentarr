using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SharedFilePriorityDispatchTests
{
    [Theory]
    [InlineData("replacement")]
    [InlineData("endpoint")]
    [InlineData("category")]
    [InlineData("replaced-file")]
    [InlineData("priority")]
    [InlineData("counter")]
    [InlineData("superseeding")]
    [InlineData("unchanged")]
    [InlineData("legacy-evidence")]
    [InlineData("legacy-missing")]
    public async Task FinalProtectionCallbackCannotAuthorizeAChangedPriorityTarget(string scenario)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "client",
            AddedOn = 1,
            EndpointBinding = new string('A', 64),
            Category = "movies",
            Tags = "",
            State = "uploading",
            Progress = 1,
            AmountLeft = 0,
            Uploaded = 10,
            Downloaded = 20,
            Ratio = 1,
            SeedingTime = 500,
            IsPrivate = false
        };
        var current = JObject.FromObject(torrent).ToObject<TorrentInfo>()!;
        current.EndpointBinding = torrent.EndpointBinding;
        var file = new TorrentFileRecord { Index = 1, Name = "fixture.txt", Priority = 1, Size = 20 };
        var files = new List<TorrentFileRecord> { file };
        var liveFiles = new List<TorrentFileRecord> { new() { Index = 1, Name = file.Name, Priority = file.Priority, Size = file.Size } };
        var checksForLegacyProperties = 0;
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (!scenario.StartsWith("legacy-", StringComparison.Ordinal)) return current;
            var legacy = JObject.FromObject(current).ToObject<TorrentInfo>()!;
            legacy.EndpointBinding = current.EndpointBinding;
            legacy.IsPrivate = null;
            legacy.SeedingTime = -1;
            return legacy;
        });
        client.Setup(c => c.GetTorrentPropertiesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            scenario == "legacy-evidence" || scenario == "legacy-missing" && checksForLegacyProperties++ == 0
                ? new TorrentPropertiesRecord { AdditionDate = torrent.AddedOn, IsPrivate = false, SeedingTime = 500 }
                : null);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => liveFiles);
        client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var checks = 0;
        Task<bool> Protection(TorrentInfo observed)
        {
            if (scenario.StartsWith("legacy-", StringComparison.Ordinal))
            {
                observed.IsPrivate = false;
                observed.SeedingTime = 500;
            }
            if (++checks == 2)
            {
                current = JObject.FromObject(torrent).ToObject<TorrentInfo>()!;
                current.EndpointBinding = torrent.EndpointBinding;
                switch (scenario)
                {
                    case "replacement": current.AddedOn++; break;
                    case "endpoint": current.EndpointBinding = new string('B', 64); break;
                    case "category": current.Category = "other"; break;
                    case "replaced-file": liveFiles[0].Name = "another.txt"; break;
                    case "priority": liveFiles[0].Priority = 4; break;
                    case "counter": current.Uploaded = 1; break;
                    case "superseeding": current.SuperSeeding = true; break;
                }
            }
            return Task.FromResult(true);
        }
        var result = await SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, files, files, () => true, Protection, default);
        checks.Should().Be(2);
        var allowed = scenario is "unchanged" or "legacy-evidence";
        result.Should().Be(allowed);
        client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(allowed ? 1 : 0);
    }
}
