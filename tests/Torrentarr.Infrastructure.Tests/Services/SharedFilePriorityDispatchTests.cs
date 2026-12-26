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
    [InlineData("legacy", "v4.2.5", "Movie/Extras/sample.txt", "Movie/Extras/.unwanted/sample.txt", true, false)]
    [InlineData("legacy-root", "v4.1.9", "sample.txt", ".unwanted/sample.txt", true, false)]
    [InlineData("legacy-hotfix", "v4.1.9.1", "Movie/sample.txt", "Movie/.unwanted/sample.txt", true, false)]
    [InlineData("unknown-stock-patch", "v4.2.999", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("modern-exact", "v5.3.2", "Movie/sample.txt", "Movie/sample.txt", true, false)]
    [InlineData("modern-alias", "v5.3.2", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("upgrade-alias", "v4.3.0", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("unknown", "unknown", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("version-outage", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("unbound", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("malformed-endpoint", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("wrong-client", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("unrelated", "v4.2.5", "Movie/sample.txt", "Movie/renamed.txt", false, false)]
    [InlineData("size", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("ambiguous", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("duplicate-alias", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("double-alias", "v4.2.5", "Movie/.unwanted/sample.txt", "Movie/.unwanted/.unwanted/sample.txt", false, false)]
    [InlineData("missing-size", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    [InlineData("late-identity", "v4.2.5", "Movie/sample.txt", "Movie/.unwanted/sample.txt", false, true)]
    public async Task LegacyUnwantedPriorityReceiptRestoresOnlyVerifiedOwnedAlias(string scenario, string version,
        string original, string renamed, bool restore, bool retain)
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
            EndpointBinding = scenario == "unbound" ? null : scenario == "malformed-endpoint" ? "invalid" : new string('A', 64),
            Category = "movies",
            Tags = "",
            State = "downloading",
            Progress = 0,
            AmountLeft = 100
        };
        var originalFile = new TorrentFileRecord { Index = 1, Name = original, Size = 20, Priority = 6 };
        var current = JObject.FromObject(torrent).ToObject<TorrentInfo>()!;
        current.EndpointBinding = torrent.EndpointBinding;
        var liveFiles = new List<TorrentFileRecord> { originalFile };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity(scenario == "wrong-client" ? "other" : "client", "qbittorrent"));
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => current);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => liveFiles);
        client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (scenario == "late-identity") current.AddedOn++;
            if (scenario == "version-outage") throw new IOException("fixture version unavailable");
            return version;
        });
        client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        (await SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, liveFiles, liveFiles, () => true,
            _ => Task.FromResult(true), default)).Should().BeTrue();
        var receipt = SharedFileFilterPriorities.Read(db, torrent);
        receipt.Entries.Should().ContainSingle().Which.Name.Should().Be(original);
        if (scenario == "missing-size")
        {
            receipt.Entries[0] = receipt.Entries[0] with { Size = null };
            MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash,
                "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities"), receipt);
        }
        liveFiles = [new() { Index = 1, Name = renamed, Size = scenario == "size" ? 21 : 20, Priority = 0 }];
        if (scenario is "ambiguous" or "duplicate-alias")
            liveFiles.Add(new() { Index = 2, Name = scenario == "ambiguous" ? original : renamed, Size = 20, Priority = 0 });
        var snapshot = liveFiles.Select(file => new TorrentFileRecord { Index = file.Index, Name = file.Name, Size = file.Size, Priority = file.Priority }).ToList();

        var outcome = await SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, snapshot, [], () => true, null, default);
        outcome.Should().Be(!retain);
        client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.Is<int[]>(ids => ids.SequenceEqual(new[] { 1 })), 6,
            It.IsAny<CancellationToken>()), restore ? Times.Once() : Times.Never());
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(retain ? 1 : 0);
        if (scenario == "modern-exact") client.Verify(c => c.GetVersionAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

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
