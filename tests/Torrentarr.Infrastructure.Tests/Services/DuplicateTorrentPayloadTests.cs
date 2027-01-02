using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class DuplicateTorrentPayloadTests
{
    private static TorrentInventoryItem Item(string hash, string path, long length = 8) => new()
    {
        Torrent = new()
        {
            Hash = hash,
            ClientInstanceId = "fixture",
            EndpointBinding = new string('A', 64),
            AddedOn = 1,
            CompletionOn = 2,
            State = "stalledUP",
            Category = "fixture",
            Tags = "",
            Progress = 1,
            AmountLeft = 0,
            TotalSize = length,
            ReportedHasMetadata = true
        },
        Client = new(new("fixture", "qbittorrent"), TorrentClientCapabilities.QBittorrent),
        FilesComplete = true,
        LocalFilesComplete = true,
        Files = [new() { ClientPath = "/downloads/file.bin", LocalPath = path,
            File = new() { Index = 0, Name = "file.bin", Priority = 1, Progress = 1, Size = length, PieceRange = [0, 1] } }]
    };

    private static TorrentPieceEvidence Pieces(TorrentInventoryItem item) => new(item.Torrent.Hash, null, item.Torrent.AddedOn,
        4, item.Torrent.TotalSize, [Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("1234"u8)),
            Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("5678"u8))], [2, 2]);

    [Fact]
    public void CompleteOrderedPieceVectorMayMatchAcrossDifferentHashes()
    {
        var a = Item(new string('A', 40), "/fixture/a");
        var b = Item(new string('B', 40), "/fixture/b");
        DuplicateTorrentPayload.SamePieces(a, Pieces(a), b, Pieces(b)).Should().BeTrue();
    }

    [Theory]
    [InlineData("piece-order")]
    [InlineData("incomplete-piece")]
    [InlineData("partial-file")]
    [InlineData("wrong-boundary")]
    [InlineData("wrong-added-on")]
    [InlineData("wrong-native-hash")]
    [InlineData("different-piece-length")]
    [InlineData("checking")]
    [InlineData("ignored")]
    [InlineData("missing-pieces")]
    public void AmbiguousOrIncompleteNativeEvidenceCannotProveEquality(string scenario)
    {
        var a = Item(new string('A', 40), "/fixture/a");
        var b = Item(new string('B', 40), "/fixture/b");
        var evidence = Pieces(b);
        switch (scenario)
        {
            case "piece-order": evidence = evidence with { Hashes = evidence.Hashes.Reverse().ToArray() }; break;
            case "incomplete-piece": evidence = evidence with { States = [2, 1] }; break;
            case "partial-file": b.Files[0].File.Priority = 0; break;
            case "wrong-boundary": b.Files[0].File.PieceRange = [0, 0]; break;
            case "wrong-added-on": evidence = evidence with { AddedOn = 3 }; break;
            case "wrong-native-hash": evidence = evidence with { V1InfoHash = new string('C', 40) }; break;
            case "different-piece-length": evidence = evidence with { PieceSize = 8 }; break;
            case "checking": b.Torrent.State = "checkingUP"; break;
            case "ignored": b.Torrent.Tags = TorrentInfo.ManualIgnoreTag; break;
            case "missing-pieces": evidence = evidence with { Hashes = [] }; break;
        }
        DuplicateTorrentPayload.SamePieces(a, Pieces(a), b, evidence).Should().BeFalse();
    }

    [SkippableTheory]
    [InlineData("stable", true)]
    [InlineData("changed-selection", false)]
    [InlineData("changed-endpoint", false)]
    public async Task PairProofFencesBothNativeSnapshotsAroundByteComparison(string scenario, bool expected)
    {
        var dir = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-pair-");
        try
        {
            var first = Path.Combine(dir.FullName, "a.bin");
            var second = Path.Combine(dir.FullName, "b.bin");
            await File.WriteAllTextAsync(first, "12345678");
            await File.WriteAllTextAsync(second, "12345678");
            var a = Item(new string('A', 40), first);
            var b = Item(new string('B', 40), second);
            Skip.If(DuplicateTorrentPayload.Capture(a) == null || DuplicateTorrentPayload.Capture(b) == null,
                "The fixture filesystem does not provide verified native identity.");
            var config = new TorrentarrConfig();
            config.TorrentClients["fixture"] = new() { Host = "fixture" };
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
            client.Setup(c => c.GetTorrentAsync(a.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(a.Torrent);
            var observations = 0;
            client.Setup(c => c.GetTorrentAsync(b.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                if (scenario != "changed-endpoint" || ++observations <= 2) return b.Torrent;
                var changed = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentInfo>(Newtonsoft.Json.JsonConvert.SerializeObject(b.Torrent))!;
                changed.EndpointBinding = new string('C', 64);
                return changed;
            });
            client.Setup(c => c.GetTorrentFilesAsync(a.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([a.Files[0].File]);
            var reads = 0;
            client.Setup(c => c.GetTorrentFilesAsync(b.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                scenario == "changed-selection" && ++reads > 1
                    ? [new() { Index = 0, Name = "file.bin", Progress = 1, Priority = 0, Size = 8, PieceRange = [0, 1] }]
                    : [b.Files[0].File]);
            client.Setup(c => c.GetTorrentPieceEvidenceAsync(a.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Pieces(a));
            client.Setup(c => c.GetTorrentPieceEvidenceAsync(b.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Pieces(b));
            var witness = await DuplicateTorrentPayload.VerifyPairAsync(config, registry.Object, a, b, default);
            (witness != null).Should().Be(expected);
            if (witness != null)
            {
                DuplicateTorrentPayload.IsCurrent(witness.Candidate).Should().BeTrue();
                DuplicateTorrentPayload.IsCurrent(witness.Survivor).Should().BeTrue();
                (await DuplicateTorrentPayload.VerifySurvivorItemAsync(config, registry.Object, client.Object, b, witness.SurvivorDigest, default)).Should().BeTrue();
                await Task.Delay(25);
                File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddMinutes(-1));
                DuplicateTorrentPayload.IsCurrent(witness.Survivor).Should().BeFalse();
                (await DuplicateTorrentPayload.VerifySurvivorItemAsync(config, registry.Object, client.Object, b, witness.SurvivorDigest, default)).Should().BeTrue();
                await Task.Delay(25);
                await File.WriteAllTextAsync(second, "12345679");
                (await DuplicateTorrentPayload.VerifySurvivorItemAsync(config, registry.Object, client.Object, b, witness.SurvivorDigest, default)).Should().BeFalse();
            }
        }
        finally { dir.Delete(recursive: true); }
    }

    [SkippableTheory]
    [InlineData("verified", true)]
    [InlineData("candidate-reappears", false)]
    [InlineData("configuration-changed", false)]
    [InlineData("adapter-cancelled", false)]
    public async Task MappedNativeSurvivorRecoveryUsesTheActualInventoryAndRejectsChangedMapping(string scenario, bool settled)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-mapping-");
        try
        {
            var path = Path.Combine(root.FullName, "file.bin");
            await File.WriteAllTextAsync(path, "12345678");
            var a = Item(new string('A', 40), path);
            var b = Item(new string('B', 40), path);
            Skip.If(DuplicateTorrentPayload.Capture(a) == null, "The fixture filesystem does not provide verified native identity.");
            foreach (var item in new[] { a, b })
            {
                item.Torrent.SavePath = "/downloads";
                item.Torrent.ContentPath = "/downloads/file.bin";
                item.Torrent.ReportedDownloadPath = "";
                item.Torrent.IsPrivate = false;
                item.Torrent.SeedingTime = 100;
            }
            var config = new TorrentarrConfig();
            config.TorrentClients["fixture"] = new() { Host = "fixture" };
            config.TorrentClients["fixture"].Maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetNativeFileStorageLayoutAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new NativeFileStorageLayout(NativeUnwantedFolderMode.Direct, false));
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync([a.Torrent, b.Torrent]);
            foreach (var item in new[] { a, b })
            {
                client.Setup(c => c.GetTorrentAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(item.Torrent);
                client.Setup(c => c.GetTorrentFilesAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([item.Files[0].File]);
                client.Setup(c => c.GetTorrentPieceEvidenceAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Pieces(item));
            }
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
            var inventory = new TorrentInventoryService(registry.Object, config, new PathMappingService(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<TorrentInventoryService>.Instance);
            var view = await inventory.CollectAsync(new Dictionary<string, InventoryRequirements>
            {
                ["fixture"] = InventoryRequirements.Metadata | InventoryRequirements.Files | InventoryRequirements.LocalFiles | InventoryRequirements.Properties
            });
            view.Torrents.Should().HaveCount(2);
            var pair = await DuplicateTorrentPayload.VerifyPairAsync(config, registry.Object, view.Torrents[0], view.Torrents[1], default);
            pair.Should().NotBeNull();
            (await DuplicateTorrentPayload.VerifySurvivorAsync(config, registry.Object, b.Torrent, pair!.SurvivorDigest, default)).Should().BeTrue();
            var changed = Directory.CreateDirectory(Path.Combine(root.FullName, "remapped"));
            await File.WriteAllTextAsync(Path.Combine(changed.FullName, "file.bin"), "12345678");
            config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath = changed.FullName;
            (await DuplicateTorrentPayload.VerifySurvivorAsync(config, registry.Object, b.Torrent, pair.SurvivorDigest, default)).Should().BeFalse();

            config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath = root.FullName;
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>(StringComparer.OrdinalIgnoreCase)
            { ["fixture"] = client.Object });
            var reads = 0;
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => scenario == "candidate-reappears" && ++reads >= 3 ? [a.Torrent, b.Torrent] : [b.Torrent]);
            if (scenario == "configuration-changed")
                client.Setup(c => c.GetTorrentPieceEvidenceAsync(b.Torrent.Hash, It.IsAny<CancellationToken>()))
                    .Returns(async (string _, CancellationToken token) =>
                    {
                        config.Apply(new TorrentarrConfig(), config.LatestRevision + 1);
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        return Pieces(b);
                    });
            if (scenario == "adapter-cancelled")
                client.Setup(c => c.GetTorrentPieceEvidenceAsync(b.Torrent.Hash, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new OperationCanceledException("Independent adapter cancellation."));
            var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options =>
                options.UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False"));
            using var provider = services.BuildServiceProvider();
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            using (var stateScope = scopes.CreateScope())
            {
                var db = stateScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                await db.Database.EnsureCreatedAsync();
                var claim = TorrentStateCommands.TryDispatchDuplicatePair(db, a.Torrent, b.Torrent, pair.SurvivorDigest);
                claim.Should().NotBeNull();
                TorrentStateCommands.RecordOutcome(db, claim!.Value.Removal, "awaiting-observation");
            }
            using var coordinator = new MaintenanceCoordinator(config, registry.Object, inventory, new PathMappingService(),
                Mock.Of<IHardlinkInspector>(), Mock.Of<ISafeDeletionService>(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MaintenanceCoordinator>.Instance, scopes);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await coordinator.ReconcileOneDuplicatePairAsync(timeout.Token);
            timeout.IsCancellationRequested.Should().BeFalse("configuration replacement should cancel the proof independently of the caller");
            using var readScope = scopes.CreateScope();
            var state = readScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            (TorrentStateCommands.PendingCommand(state, a.Torrent) == null).Should().Be(settled);
            (TorrentStateCommands.PendingCommand(state, b.Torrent) == null).Should().Be(settled);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("missing-row", false)]
    [InlineData("not-imported", false)]
    [InlineData("old-incarnation", false)]
    [InlineData("other-client", false)]
    [InlineData("pending-retirement", false)]
    [InlineData("imported", true)]
    [InlineData("not-required", true)]
    public async Task DuplicateImportGateUsesOnlyCurrentBoundBooleanStatus(string scenario, bool allowed)
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection(); db.Database.EnsureCreated();
        var config = new TorrentarrConfig(); config.TorrentClients["fixture"] = new() { Host = "fixture" };
        config.ArrInstances["arr-fixture"] = new()
        {
            Type = "radarr",
            Category = "fixture",
            URI = "http://arr.example",
            Torrent = new() { RequireImportConfirmationBeforeRemoval = scenario != "not-required" }
        };
        var item = Item(new string('A', 40), "/not-an-imported-file");
        TorrentLibraryIdentity.ResolveProcessingScope(config, item.Torrent).Arr.Should().Be("arr-fixture");
        if (scenario is not ("missing-row" or "not-required"))
        {
            var row = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
            {
                Hash = item.Torrent.Hash,
                QbitInstance = scenario == "other-client" ? "unrelated" : item.Torrent.ClientInstanceId,
                Imported = scenario != "not-imported"
            };
            TorrentLibraryIdentity.Bind(row, item.Torrent, config);
            if (scenario == "old-incarnation") row.TorrentAddedOn = item.Torrent.AddedOn - 1;
            if (scenario == "pending-retirement") row.AutoDeletePendingAddedOn = item.Torrent.AddedOn;
            db.TorrentLibrary.Add(row); await db.SaveChangesAsync();
        }
        (await SafeDeletionService.DuplicateImportStatusAllowsRemovalAsync(db, config, item.Torrent, default)).Should().Be(allowed);
    }

    [SkippableTheory]
    [InlineData("accepted", true)]
    [InlineData("preview-apply", true)]
    [InlineData("preview-incomplete-peer", false)]
    [InlineData("unknown-response", true)]
    [InlineData("protected", false)]
    [InlineData("late-survivor-selection", false)]
    [InlineData("late-tracker-membership", false)]
    [InlineData("late-inherited-limit", false)]
    public async Task ActualDuplicateConsumerOnlyDispatchesRecordRemovalWithFinalPairProof(string scenario, bool dispatches)
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-consumer-");
        try
        {
            var path = Path.Combine(root.FullName, "file.bin");
            await File.WriteAllTextAsync(path, "12345678");
            var candidate = Item(new string('A', 40), path);
            var survivor = Item(new string('B', 40), path);
            if (scenario.StartsWith("preview-", StringComparison.Ordinal)) candidate.Torrent.AddedOn = 2;
            Skip.If(DuplicateTorrentPayload.Capture(candidate) == null, "The fixture filesystem does not provide verified native identity.");
            foreach (var item in new[] { candidate, survivor })
            {
                item.Torrent.SavePath = "/downloads"; item.Torrent.ContentPath = "/downloads/file.bin";
                item.Torrent.ReportedDownloadPath = ""; item.Torrent.IsPrivate = false;
                item.Torrent.SeedingTime = 100; item.Torrent.Ratio = 1; item.Torrent.Downloaded = 8; item.Torrent.Uploaded = 8;
                item.Torrent.UploadSpeed = 0; item.Torrent.DownloadSpeed = 0; item.Torrent.NumSeeds = 0; item.Torrent.NumLeechs = 0;
                item.Torrent.RatioLimit = -1; item.Torrent.SeedingTimeLimit = -1; item.Torrent.InactiveSeedingTimeLimit = -1;
                item.Torrent.ShareLimitsMode = "MatchAny"; item.Torrent.ShareLimitAction = "Stop";
                item.TrackersComplete = true; item.Trackers.Add(new() { Url = "https://tracker.example/announce", Tier = 0, Status = 2 });
            }
            var config = new TorrentarrConfig(); config.TorrentClients["fixture"] = new() { Host = "fixture" };
            if (scenario == "preview-incomplete-peer") config.TorrentClients["unavailable-peer"] = new() { Host = "unavailable.example" };
            var maintenance = config.TorrentClients["fixture"].Maintenance;
            maintenance.Enabled = true; maintenance.Scope = "all";
            maintenance.Operations[MaintenanceOperation.DuplicateTorrentCleanup.ToString()] = new() { Enabled = true };
            maintenance.PathMappings.Add(new() { ClientPath = "/downloads", LocalPath = root.FullName });
            var client = new Mock<ITorrentClient>(); client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([candidate.Torrent, survivor.Torrent]);
            foreach (var item in new[] { candidate, survivor })
            {
                client.Setup(c => c.GetTorrentAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(item.Torrent);
                client.Setup(c => c.GetTorrentFilesAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync([item.Files[0].File]);
                client.Setup(c => c.GetTorrentPieceEvidenceAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(Pieces(item));
                client.Setup(c => c.GetTorrentTrackersAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(item.Trackers.ToList());
            }
            if (scenario == "late-survivor-selection")
            {
                var reads = 0;
                client.Setup(c => c.GetTorrentFilesAsync(survivor.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                    ++reads > 2 ? [new() { Index = 0, Name = "file.bin", Priority = 0, Progress = 1, Size = 8, PieceRange = [0, 1] }]
                        : [survivor.Files[0].File]);
            }
            if (scenario == "late-tracker-membership")
            {
                var reads = 0;
                client.Setup(c => c.GetTorrentTrackersAsync(candidate.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                    ++reads > 2 ? [new() { Url = "https://different.example/announce", Tier = 0, Status = 2 }] : candidate.Trackers.ToList());
            }
            if (scenario == "late-inherited-limit")
            {
                survivor.Torrent.RatioLimit = -2; survivor.Torrent.ShareLimitsMode = "Default"; survivor.Torrent.ShareLimitAction = "Default";
                var reads = 0;
                client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new Dictionary<string, TorrentClientCategory>
                {
                    ["fixture"] = new()
                    {
                        ShareLimits = ++reads >= 3
                        ? new(1, -1, -1, "MatchAny", "RemoveWithContent") : new(-1, -1, -1, "MatchAny", "Stop")
                    }
                });
            }
            client.Setup(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(scenario != "unknown-response");
            var registry = new Mock<ITorrentClientRegistry>(); registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = client.Object });
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.EvaluateRemovalAsync(It.IsAny<TorrentInfo>(), It.IsAny<TorrentRemovalIntent>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(scenario == "protected" ? new RemovalDecision([new("hnr.fixture", "Protected fixture", "Wait")]) : new RemovalDecision([]));
            seeding.Setup(s => s.HnrAllowsDelete(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>())).Returns(scenario != "protected");
            var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options =>
                options.UseSqlite($"Data Source={Path.Combine(root.FullName, "state.db")};Pooling=False"));
            services.AddSingleton(seeding.Object);
            using var provider = services.BuildServiceProvider(); var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            using (var setup = scopes.CreateScope())
            {
                var setupDb = setup.ServiceProvider.GetRequiredService<TorrentarrDbContext>(); await setupDb.Database.EnsureCreatedAsync();
                if (scenario == "preview-apply")
                {
                    setupDb.MaintenanceState.Add(new() { Key = MaintenancePersistence.Key("fixture", "", "cursor:DuplicateTorrentCleanup"), Data = "{invalid" });
                    await setupDb.SaveChangesAsync();
                }
            }
            var inventory = new TorrentInventory { Torrents = [candidate, survivor], InspectedClients = { "fixture" }, OwnershipComplete = scenario != "preview-incomplete-peer" };
            var inventoryReader = new Mock<ITorrentInventoryService>();
            inventoryReader.Setup(reader => reader.CollectAsync(It.IsAny<IReadOnlyDictionary<string, InventoryRequirements>>(),
                It.IsAny<CancellationToken>(), It.IsAny<string?>())).ReturnsAsync(inventory);
            var service = new SafeDeletionService(registry.Object, inventoryReader.Object, new PathMappingService(), config,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SafeDeletionService>.Instance, scopes);
            SafeDeletionResult result;
            if (scenario.StartsWith("preview-", StringComparison.Ordinal))
            {
                using var coordinator = new MaintenanceCoordinator(config, registry.Object, inventoryReader.Object, new PathMappingService(),
                    Mock.Of<IHardlinkInspector>(), service, Microsoft.Extensions.Logging.Abstractions.NullLogger<MaintenanceCoordinator>.Instance, scopes);
                var plan = await coordinator.PreviewAsync(new() { ClientInstanceIds = ["fixture"], Operations = [MaintenanceOperation.DuplicateTorrentCleanup] });
                plan.CriticalErrors.Should().BeEmpty();
                if (scenario == "preview-incomplete-peer")
                {
                    plan.Actions.Should().BeEmpty();
                    var operationResult = plan.OperationResults.Should().ContainSingle().Subject;
                    operationResult.State.Should().Be("blocked");
                    operationResult.Reason.Should().Contain("Global native inventory is incomplete");
                    client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
                    return;
                }
                var action = plan.Actions.Should().ContainSingle().Subject;
                action.Kind.Should().Be(MaintenanceActionKind.RemoveDuplicateEntry);
                action.TorrentHash.Should().Be(candidate.Torrent.Hash);
                action.BlockedReason.Should().BeNull();
                client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
                var run = await coordinator.ApplyOnceAsync(plan.PlanId);
                run.Skipped.Should().Be(1, string.Join(";", run.SkippedReasons.Concat(run.Errors)));
                run.Applied.Should().Be(0, "an accepted request is still awaiting native verification");
                result = new(false, true, 0, string.Join(";", run.SkippedReasons.Concat(run.Errors)), Deferred: true);
            }
            else result = await service.RemoveDuplicateTorrentAsync(candidate, survivor, inventory);
            result.Deferred.Should().BeTrue();
            client.Verify(c => c.DeleteTorrentsAsync(It.Is<List<string>>(hashes => hashes.SequenceEqual(new[] { candidate.Torrent.Hash })), false, It.IsAny<CancellationToken>()), dispatches ? Times.Once() : Times.Never(), result.Error ?? "Expected exact record-only dispatch.");
            client.Verify(c => c.DeleteTorrentsAsync(It.IsAny<List<string>>(), true, It.IsAny<CancellationToken>()), Times.Never());
            using var verification = scopes.CreateScope();
            var db = verification.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            if (scenario == "preview-apply") MaintenancePersistence.ReadInspectionCursor(db,
                MaintenancePersistence.Key("fixture", "", "cursor:DuplicateTorrentCleanup"), out _).Should().BeEmpty();
            (TorrentStateCommands.PendingCommand(db, candidate.Torrent) != null).Should().Be(dispatches, result.Error);
            (TorrentStateCommands.PendingCommand(db, survivor.Torrent) != null).Should().Be(dispatches, result.Error);
            (await File.ReadAllTextAsync(path)).Should().Be("12345678");
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ChangedVersionFallbackChecksPiecesAcrossFilesAndPartialFinalPiece()
    {
        var root = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-partial-piece-");
        try
        {
            var first = Path.Combine(root.FullName, "a.bin");
            var second = Path.Combine(root.FullName, "b.bin");
            await File.WriteAllTextAsync(first, "123");
            await File.WriteAllTextAsync(second, "4567");
            var a = Item(new string('A', 40), first, 7);
            var b = Item(new string('B', 40), first, 7);
            foreach (var item in new[] { a, b })
            {
                item.Files.Clear();
                item.Files.Add(new()
                {
                    ClientPath = "/downloads/a.bin",
                    LocalPath = first,
                    File = new() { Index = 0, Name = "a.bin", Priority = 1, Progress = 1, Size = 3, PieceRange = [0, 0] }
                });
                item.Files.Add(new()
                {
                    ClientPath = "/downloads/b.bin",
                    LocalPath = second,
                    File = new() { Index = 1, Name = "b.bin", Priority = 1, Progress = 1, Size = 4, PieceRange = [0, 1] }
                });
            }
            Skip.If(DuplicateTorrentPayload.Capture(a) == null, "The fixture filesystem does not provide verified native identity.");
            var config = new TorrentarrConfig();
            config.TorrentClients["fixture"] = new() { Host = "fixture" };
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("fixture")).Returns(client.Object);
            foreach (var item in new[] { a, b })
            {
                client.Setup(c => c.GetTorrentAsync(item.Torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(item.Torrent);
                client.Setup(c => c.GetTorrentFilesAsync(item.Torrent.Hash, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(item.Files.Select(file => file.File).ToList());
                client.Setup(c => c.GetTorrentPieceEvidenceAsync(item.Torrent.Hash, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new TorrentPieceEvidence(item.Torrent.Hash, null, item.Torrent.AddedOn, 4, 7,
                        [Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("1234"u8)),
                            Convert.ToHexString(System.Security.Cryptography.SHA1.HashData("567"u8))], [2, 2]));
            }
            var pair = await DuplicateTorrentPayload.VerifyPairAsync(config, registry.Object, a, b, default);
            pair.Should().NotBeNull();
            await Task.Delay(25);
            File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddMinutes(-1));
            (await DuplicateTorrentPayload.VerifySurvivorItemAsync(config, registry.Object, client.Object, b, pair!.SurvivorDigest, default)).Should().BeTrue();
            await Task.Delay(25);
            await File.WriteAllTextAsync(second, "4568");
            (await DuplicateTorrentPayload.VerifySurvivorItemAsync(config, registry.Object, client.Object, b, pair.SurvivorDigest, default)).Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

    [SkippableFact]
    public async Task ActualTorrentPayloadComparisonRejectsDifferentBytesAndChangedVersions()
    {
        var dir = TestPaths.CreateTempSubdirectory("torrentarr-duplicate-proof-");
        try
        {
            var first = Path.Combine(dir.FullName, "a.bin");
            var second = Path.Combine(dir.FullName, "b.bin");
            await File.WriteAllTextAsync(first, "12345678");
            await File.WriteAllTextAsync(second, "12345678");
            var a = Item(new string('A', 40), first);
            var b = Item(new string('B', 40), second);
            var aw = DuplicateTorrentPayload.Capture(a);
            var bw = DuplicateTorrentPayload.Capture(b);
            Skip.If(aw == null || bw == null, "The test filesystem does not provide verified native identity.");
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(bw!, Pieces(b), default, aw!)).Should().BeTrue();
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(aw!, Pieces(a), default, aw!)).Should().BeTrue();
            await Task.Delay(25);
            await File.WriteAllTextAsync(second, "12345679");
            DuplicateTorrentPayload.IsCurrent(bw!).Should().BeFalse();
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(bw!, Pieces(b), default, aw!)).Should().BeFalse();
            var changed = DuplicateTorrentPayload.Capture(b);
            changed.Should().NotBeNull();
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(changed!, Pieces(b), default, aw!)).Should().BeFalse();
            await File.WriteAllTextAsync(first, "12345679");
            var changedLeft = DuplicateTorrentPayload.Capture(a);
            changedLeft.Should().NotBeNull();
            // Equal native bytes (including a shared object) are not enough if both disagree with the original piece vector.
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(changed!, Pieces(b), default, changedLeft!)).Should().BeFalse();
            (await DuplicateTorrentPayload.VerifyNativePiecesAsync(changed!, Pieces(b), default, changed!)).Should().BeFalse();
        }
        finally { dir.Delete(recursive: true); }
    }
}
