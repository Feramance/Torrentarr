using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class SharedFilePriorityDispatchTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedPriorityDispatchPreservesOnlyNecessaryReceiptUntilFreshState(bool restore, bool refused)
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
            State = "downloading",
            AmountLeft = 100,
            Progress = 0
        };
        var file = new TorrentFileRecord { Index = 1, Name = "sample.txt", Size = 20, Priority = restore ? 0 : 6 };
        var other = new TorrentFileRecord { Index = 2, Name = "keep.mkv", Size = 30, Priority = 1 };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("client", "qbittorrent"));
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([file, other]);
        if (restore) MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash,
            "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities"), new SharedFileFilterPriorities.State
            {
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                Entries = [new(1, file.Name, 6, 20)]
            });
        var attempt = 0;
        client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), restore ? 6 : 0, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (++attempt == 1)
            {
                if (refused) FailureObservation.Record(FailureDiagnostics.Create("qBittorrent", "filePrio", "http-rejected", 400));
                return false;
            }
            file.Priority = restore ? 6 : 0;
            return true;
        });
        Task<bool> Reconcile() => SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, [file, other],
            restore ? [] : [file], () => true, _ => Task.FromResult(true), default);
        var error = (await FluentActions.Awaiting(Reconcile).Should().ThrowAsync<Exception>()).Which;
        if (refused) error.Should().BeAssignableTo<IFailureDiagnostic>().Which.Diagnosis.HttpStatus.Should().Be(400);
        else error.Should().BeOfType<IOException>();
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(restore || !refused ? 1 : 0);
        // If a reply was lost after the native change, the next inventory settles it without replay.
        if (!refused) file.Priority = restore ? 6 : 0;
        (await Reconcile()).Should().BeTrue();
        attempt.Should().Be(refused ? 2 : 1);
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(restore ? 0 : 1);
        other.Priority.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativePriorityFailureDoesNotResolveWorkerItemOrCategoryUntilFreshProof(bool restore)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var config = new TorrentarrConfig { Settings = { Tagless = true } };
        config.TorrentClients.Clear();
        config.TorrentClients["client"] = new() { Host = "fixture", ManagedCategories = ["movies"] };
        config.ArrInstances["Radarr"] = new()
        {
            Category = "movies",
            Type = "radarr",
            Torrent = new()
            {
                FolderExclusionRegex = [],
                FileNameExclusionRegex = ["sample"],
                FileExtensionAllowlist = [],
                MaximumETA = -1
            }
        };
        var torrent = new TorrentInfo
        {
            Hash = "fixture",
            ClientInstanceId = "client",
            AddedOn = 1,
            EndpointBinding = new string('A', 64),
            Category = "movies",
            Tags = "",
            State = "downloading",
            AmountLeft = 100,
            SavePath = "/downloads",
            ContentPath = "/downloads",
            ReportedDownloadPath = "",
            Progress = 0,
            IsPrivate = true
        };
        var file = new TorrentFileRecord { Index = 1, Name = "sample.txt", Size = 20, Priority = restore ? 0 : 6 };
        var other = new TorrentFileRecord { Index = 2, Name = "keep.mkv", Size = 30, Priority = 1 };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("client", "qbittorrent"));
        client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
        client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([torrent]);
        client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([file, other]);
        if (restore) MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash,
            "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities"), new SharedFileFilterPriorities.State
            {
                AddedOn = torrent.AddedOn,
                EndpointBinding = torrent.EndpointBinding,
                Entries = [new(1, file.Name, 6, 20)]
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("client")).Returns(client.Object);
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(s => s.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(!restore);
        seeding.Setup(s => s.RemoveCompletedTorrentsAsync("movies", It.IsAny<CancellationToken>())).ReturnsAsync(new RemovalResult());
        client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), restore ? 6 : 0, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var issues = new Mock<IOperationalIssueReporter>();
        var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), seedingService: seeding.Object, issues: issues.Object);
        await FluentActions.Awaiting(() => processor.ProcessTorrentsAsync("movies")).Should().ThrowAsync<AggregateException>();
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "movies"), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing"), It.IsAny<CancellationToken>()), Times.Never);
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().ContainSingle();
        file.Priority = restore ? 6 : 0;
        await processor.ProcessTorrentsAsync("movies");
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == torrent.Hash), It.IsAny<CancellationToken>()), Times.Once);
        issues.Verify(i => i.ResolveAsync(It.Is<OperationalIssueReport>(r => r.Code == "torrent.processing" && r.SubjectId == "movies"), It.IsAny<CancellationToken>()), Times.Once);
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(restore ? 0 : 1);
        client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("v4.1.9", false, "wanted-unwanted", false)]
    [InlineData("v4.1.9.1", true, "wanted-unwanted", false)]
    [InlineData("v4.2.5", false, "ignored-direct", false)]
    [InlineData("v4.2.5", true, "ignored-direct", false)]
    [InlineData("v4.2.999", false, "wanted-unwanted", false)]
    [InlineData("version unavailable", true, "ignored-direct", false)]
    [InlineData("v4.3.0", false, "wanted-unwanted", true)]
    [InlineData("v5.3.2", true, "ignored-direct", true)]
    [InlineData("v4.2.5", false, "wanted-direct", true)]
    [InlineData("v4.1.9.1", true, "ignored-unwanted", true)]
    [InlineData("v4.2.5", false, "literal-target", false)]
    [InlineData("v4.2.5", true, "literal-target", false)]
    [InlineData("v5.3.2", false, "literal-target", true)]
    [InlineData("v5.3.2", true, "literal-target", true)]
    [InlineData("v4.2.5", false, "late-priority", false)]
    [InlineData("v4.2.5", true, "late-restore-priority", false)]
    [InlineData("v4.2.5", false, "windows-unwanted", false)]
    [InlineData("vv5.3.2", false, "wanted-unwanted", false)]
    public async Task PriorityDispatchCannotRelocateUnrelatedNativeFiles(string version, bool restore, string scenario, bool allowed)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var root = Path.Combine(Path.GetTempPath(), "legacy-priority-vector-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var torrent = new TorrentInfo
            {
                Hash = "fixture",
                ClientInstanceId = "client",
                AddedOn = 1,
                EndpointBinding = new string('A', 64),
                Category = "movies",
                Tags = "",
                State = "downloading",
                Progress = 0,
                SavePath = scenario == "windows-unwanted" ? @"C:\downloads" : "",
                AmountLeft = 100
            };
            var literalTarget = scenario == "literal-target";
            var original = literalTarget ? "Movie/.unwanted/sample.txt" : "Movie/sample.txt";
            var legacy = version.StartsWith("v4.1.", StringComparison.Ordinal) || version.StartsWith("v4.2.", StringComparison.Ordinal);
            var target = restore && legacy ? "Movie/.unwanted/sample.txt" : original;
            var unrelated = scenario == "windows-unwanted" ? @"Movie\.unwanted\keep.mkv"
                : scenario.EndsWith("-unwanted", StringComparison.Ordinal) ? "Movie/.unwanted/keep.mkv" : "Movie/keep.mkv";
            string LocalPath(string name) => Path.Combine(root, scenario == "windows-unwanted" ? name.Replace('\\', '/') : name);
            var unrelatedIgnored = scenario.StartsWith("ignored-", StringComparison.Ordinal);
            var liveFiles = new List<TorrentFileRecord>
            {
                new() { Index = 1, Name = target, Size = 20, Priority = restore ? 0 : 6 },
                new() { Index = 2, Name = unrelated, Size = 30, Priority = unrelatedIgnored ? 0 : 1 }
            };
            foreach (var file in liveFiles)
            {
                var path = LocalPath(file.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, file.Name);
            }
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Identity).Returns(new TorrentClientIdentity("client", "qbittorrent"));
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(torrent);
            client.Setup(c => c.GetTorrentFilesAsync(torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                if (scenario == "late-restore-priority") liveFiles[1].Priority = 0;
                return liveFiles;
            });
            client.Setup(c => c.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => version == "version unavailable"
                ? throw new IOException("fixture version outage") : version);
            client.Setup(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, int[] indexes, int priority, CancellationToken _) =>
                {
                    // Stock qBit 4.1/4.2 applies the full resulting priority vector, even to unrelated files.
                    foreach (var file in liveFiles)
                    {
                        if (indexes.Contains(file.Index)) file.Priority = priority;
                        if (!legacy && version != "version unavailable") continue;
                        var name = scenario == "windows-unwanted" ? file.Name.Replace('\\', '/') : file.Name;
                        var parent = Path.GetDirectoryName(name)!;
                        var unwanted = Path.GetFileName(parent) == ".unwanted";
                        var basename = Path.GetFileName(name);
                        var destination = file.Priority == 0 && !unwanted ? Path.Combine(parent, ".unwanted", basename)
                            : file.Priority > 0 && unwanted ? Path.Combine(Path.GetDirectoryName(parent)!, basename) : name;
                        if (destination == name) continue;
                        var destinationPath = LocalPath(destination);
                        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                        File.Move(LocalPath(file.Name), destinationPath);
                        file.Name = destination;
                    }
                    return true;
                });
            if (restore)
                MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash,
                    "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities"), new SharedFileFilterPriorities.State
                    {
                        AddedOn = torrent.AddedOn,
                        EndpointBinding = torrent.EndpointBinding,
                        Entries = [new(1, original, 6, 20)]
                    });
            var snapshot = liveFiles.Select(file => new TorrentFileRecord
            { Index = file.Index, Name = file.Name, Priority = file.Priority, Size = file.Size }).ToList();

            var protectionChecks = 0;
            var result = await SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, snapshot,
                restore ? [] : [snapshot[0]], () => true, _ =>
                {
                    if (++protectionChecks == 2 && scenario == "late-priority") liveFiles[1].Priority = 0;
                    return Task.FromResult(true);
                }, default);

            File.Exists(LocalPath(unrelated)).Should().BeTrue("the unrelated native file must not move");
            if (!allowed) File.Exists(LocalPath(target)).Should().BeTrue("the target must not move without authorization");
            client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
                allowed ? Times.Once() : Times.Never());
            result.Should().Be(allowed);
            SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(restore == allowed ? 0 : 1);
        }
        finally { Directory.Delete(root, true); }
    }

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
        if (scenario == "double-alias")
        {
            (await SharedFileFilterPriorities.ReconcileAsync(db, client.Object, torrent, liveFiles, liveFiles, () => true,
                _ => Task.FromResult(true), default)).Should().BeFalse();
            MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", torrent.Hash,
                "endpoint:" + torrent.EndpointBinding + "|shared-filter-priorities"), new SharedFileFilterPriorities.State
                {
                    AddedOn = torrent.AddedOn,
                    EndpointBinding = torrent.EndpointBinding,
                    Entries = [new(1, original, 6, 20)]
                });
        }
        else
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
    [InlineData("legacy-missing-after-final-callback")]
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
                || scenario == "legacy-missing-after-final-callback" && checksForLegacyProperties++ < 2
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
        // Missing refreshed evidence now stops before the second callback, rather than passing stale properties.
        checks.Should().Be(scenario == "legacy-missing" ? 1 : 2);
        var allowed = scenario is "unchanged" or "legacy-evidence";
        result.Should().Be(allowed);
        client.Verify(c => c.SetFilePriorityAsync(torrent.Hash, It.IsAny<int[]>(), 0, It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
        SharedFileFilterPriorities.Read(db, torrent).Entries.Should().HaveCount(allowed ? 1 : 0);
    }
}
