using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class MaintenanceHistoryTests
{
    [Fact]
    public void DatabaseHistoryMigratesLegacyAndReplaysPendingIdempotently()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-db-test-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var first = new MaintenanceRunSummary { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2), CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Result = "success" };
            var pending = new MaintenanceRunSummary { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CompletedAt = DateTimeOffset.UtcNow, Result = "partial" };
            var legacyPath = Path.Combine(directory.FullName, "maintenance-history.jsonl");
            var pendingPath = Path.Combine(directory.FullName, "maintenance-history.pending.jsonl");
            MaintenanceCoordinator.WriteHistory(legacyPath, first);
            MaintenanceCoordinator.WriteHistory(pendingPath, pending);
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            store.Read(500).Select(run => run.RunId).Should().Equal(pending.RunId, first.RunId);
            store.Last()!.RunId.Should().Be(pending.RunId);
            File.Exists(legacyPath).Should().BeTrue(); File.Exists(pendingPath).Should().BeFalse();
            var restarted = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            restarted.Append(pending); restarted.Read(500).Select(run => run.RunId).Should().Equal(pending.RunId, first.RunId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void UndeletableReplayedJournalCannotResurrectPrunedRun()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-replay-test-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var start = DateTimeOffset.UtcNow.AddDays(-1);
            var pending = new MaintenanceRunSummary { StartedAt = start, CompletedAt = start.AddSeconds(1), Result = "success" };
            var path = Path.Combine(directory.FullName, "maintenance-history.pending.jsonl");
            MaintenanceCoordinator.WriteHistory(path, pending);
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName, _ => throw new IOException("fixture cannot delete"));
            store.Read(500).Select(run => run.RunId).Should().Equal(pending.RunId);
            string? last = null;
            for (var index = 1; index <= 501; index++)
            {
                var run = new MaintenanceRunSummary { StartedAt = start.AddMinutes(index), CompletedAt = start.AddMinutes(index).AddSeconds(1), Result = "success" };
                store.Append(run); last = run.RunId;
            }
            var restarted = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            restarted.Read(500).Select(run => run.RunId).Should().NotContain(pending.RunId).And.HaveCount(500);
            restarted.Last()!.RunId.Should().Be(last);
            File.Exists(path).Should().BeFalse();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void UnreadableLegacyHistoryDoesNotBlockNewRunsAndLaterMigrationPreservesOrder()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-migration-test-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var legacyPath = Path.Combine(directory.FullName, "maintenance-history.jsonl");
            Directory.CreateDirectory(legacyPath); // a regular-file read must fail, even under root.
            var oldest = new MaintenanceRunSummary { StartedAt = DateTimeOffset.UtcNow.AddHours(-2), CompletedAt = DateTimeOffset.UtcNow.AddHours(-1), Result = "success" };
            var newest = new MaintenanceRunSummary { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1), CompletedAt = DateTimeOffset.UtcNow, Result = "success" };
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            store.Append(newest); store.Read(500).Select(run => run.RunId).Should().Equal(newest.RunId);
            Directory.Delete(legacyPath); MaintenanceCoordinator.WriteHistory(legacyPath, oldest);
            store.Read(500).Select(run => run.RunId).Should().Equal(newest.RunId, oldest.RunId);
            store.Last()!.RunId.Should().Be(newest.RunId);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PrivatePreviewRoundTripPreservesAllReviewedProofAndConsumesOnlyOnce()
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
        using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        var store = new MaintenancePreviewStore(scopes, NullLogger.Instance);
        var plan = new MaintenancePlan
        {
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
            ConfigurationFingerprint = "fixture",
            InspectionCursors = new() { ["cursor"] = ("prior", "next") },
            Actions = [new MaintenanceAction
            {
                Kind = MaintenanceActionKind.DeleteExpiredRecycleItem, ClientInstanceId = "fixture", ReviewedOrphanIdentity = "orphan",
                ReviewedRecycleFiles = [new RecycleFileSnapshot("/fixture/file", 2, 3) { ReviewedIdentity = "file-proof" }],
                ReviewedRecycleDirectories = new Dictionary<string, string> { ["/fixture"] = "directory-proof" },
                ReviewedTorrentTarget = (4, "endpoint", "category"), ReviewedRecoveryEscalation = "recovery-proof"
            }]
        };
        await store.SaveAsync(plan, default);
        var publicJson = JsonConvert.SerializeObject(plan); publicJson.Should().NotContain("file-proof").And.NotContain("recovery-proof").And.NotContain("InspectionCursors");
        var peer = new MaintenancePreviewStore(scopes, NullLogger.Instance);
        await peer.PruneAsync(default);
        (await peer.ReadAsync(plan.PlanId, default)).Should().BeNull();
        var first = (await store.ReadAsync(plan.PlanId, default))!;
        var stale = (await store.ReadAsync(plan.PlanId, default))!;
        first.Plan.InspectionCursors["cursor"].Should().Be(("prior", "next"));
        var action = first.Plan.Actions.Single();
        action.ReviewedOrphanIdentity.Should().Be("orphan"); action.ReviewedRecycleFiles.Single().ReviewedIdentity.Should().Be("file-proof");
        action.ReviewedRecycleDirectories!["/fixture"].Should().Be("directory-proof");
        action.ReviewedTorrentTarget.Should().Be((4L, "endpoint", "category")); action.ReviewedRecoveryEscalation.Should().Be("recovery-proof");
        (await store.ConsumeAsync(first, default)).Should().BeTrue();
        (await store.ConsumeAsync(stale, default)).Should().BeFalse();
        (await store.ReadAsync(plan.PlanId, default))!.Plan.Consumed.Should().BeTrue();
        var restarted = new MaintenancePreviewStore(scopes, NullLogger.Instance);
        (await restarted.ReadAsync(plan.PlanId, default)).Should().BeNull();
        await restarted.PruneAsync(default);
        (await store.ReadAsync(plan.PlanId, default)).Should().BeNull();
    }

    [Theory]
    [InlineData("missing-consumed")]
    [InlineData("null-consumed")]
    [InlineData("string-consumed")]
    [InlineData("duplicate-consumed")]
    [InlineData("missing-expiry")]
    [InlineData("null-expiry")]
    [InlineData("string-expiry")]
    [InlineData("invalid-epoch")]
    [InlineData("invalid-digest")]
    [InlineData("nul-epoch")]
    [InlineData("nul-digest")]
    public async Task MalformedPreviewEnvelopeCannotAuthorizeAndDoesNotEvictPeer(string malformed)
    {
        using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
        using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        var store = new MaintenancePreviewStore(scopes, NullLogger.Instance);
        var peer = new MaintenancePreviewStore(scopes, NullLogger.Instance);
        var plan = new MaintenancePlan { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), ConfigurationFingerprint = "fixture" };
        var sibling = new MaintenancePlan { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5), ConfigurationFingerprint = "fixture-peer" };
        await store.SaveAsync(plan, default);
        await peer.SaveAsync(sibling, default);
        var saved = await db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key.EndsWith(":" + plan.PlanId));
        var envelope = JObject.Parse(saved.Data);
        switch (malformed)
        {
            case "missing-consumed": envelope.Remove("Consumed"); break;
            case "null-consumed": envelope["Consumed"] = JValue.CreateNull(); break;
            case "string-consumed": envelope["Consumed"] = "false"; break;
            case "duplicate-consumed": envelope["consumed"] = false; break;
            case "missing-expiry": envelope.Remove("ExpiresAtTicks"); break;
            case "null-expiry": envelope["ExpiresAtTicks"] = JValue.CreateNull(); break;
            case "string-expiry": envelope["ExpiresAtTicks"] = envelope["ExpiresAtTicks"]!.ToString(); break;
            case "invalid-epoch": envelope["Epoch"] = new string('G', 32); break;
            case "invalid-digest": envelope["Digest"] = new string('G', 64); break;
            case "nul-epoch": envelope["Epoch"] = new string('A', 31) + "\0"; break;
            case "nul-digest": envelope["Digest"] = new string('A', 64) + "\0suffix"; break;
        }
        var invalid = envelope.ToString(Formatting.None);
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Data={invalid} WHERE Key={saved.Key}");
        Func<Task> read = async () => await store.ReadAsync(plan.PlanId, default);
        await read.Should().ThrowAsync<InvalidDataException>();
        await peer.PruneAsync(default);
        (await store.ReadAsync(plan.PlanId, default)).Should().BeNull();
        (await peer.ReadAsync(sibling.PlanId, default)).Should().NotBeNull();
    }

    [Fact]
    public void ANewFallbackReceiptDuringReplaySurvivesAndReplaysExactlyOnce()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-race-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.EnsureCreated();
            var first = new MaintenanceRunSummary { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1), Result = "success" };
            var second = new MaintenanceRunSummary { Result = "failed", CompletedAt = DateTimeOffset.UtcNow };
            var pending = Path.Combine(directory.FullName, "maintenance-history.pending.jsonl");
            MaintenanceCoordinator.WriteHistory(pending, first);
            var peer = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName, path =>
            {
                db.Database.ExecuteSqlRaw("CREATE TRIGGER reject_history BEFORE INSERT ON torrentarr_maintenance_history BEGIN SELECT RAISE(ABORT, 'fixture'); END;");
                peer.Append(second);
                db.Database.ExecuteSqlRaw("DROP TRIGGER reject_history");
                File.Delete(path);
            });
            store.Read(500).Select(run => run.RunId).Should().Equal(first.RunId);
            new DirectoryInfo(Path.Combine(directory.FullName, MaintenanceHistoryStore.PendingDirectoryName)).GetFiles("*.jsonl").Should().ContainSingle();
            peer.Read(500).Select(run => run.RunId).Should().BeEquivalentTo([first.RunId, second.RunId]);
            peer.Read(500).Select(run => run.RunId).Should().BeEquivalentTo([first.RunId, second.RunId]);
            new DirectoryInfo(Path.Combine(directory.FullName, MaintenanceHistoryStore.PendingDirectoryName)).GetFiles("*.jsonl").Should().BeEmpty();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void ReplayBoundsItsBatchAndPreservesIncompleteReceiptWithoutBlockingHealthyPeers()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-backlog-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var pending = Directory.CreateDirectory(Path.Combine(directory.FullName, MaintenanceHistoryStore.PendingDirectoryName));
            File.WriteAllText(Path.Combine(pending.FullName, "invalid.jsonl"), "{}");
            var good = Enumerable.Range(0, 70).Select(_ => new MaintenanceRunSummary { Result = "success", CompletedAt = DateTimeOffset.UtcNow }).ToArray();
            foreach (var run in good) File.WriteAllText(Path.Combine(pending.FullName, run.RunId + ".jsonl"), JsonConvert.SerializeObject(run));
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName);
            store.Read(500).Count.Should().BeLessThan(70);
            store.Read(500).Select(run => run.RunId).Should().BeEquivalentTo(good.Select(run => run.RunId));
            File.ReadAllText(Path.Combine(pending.FullName, "invalid", "invalid.jsonl")).Should().Be("{}");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void UndeletableReceiptsCannotStarveLaterHealthyReceipts()
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-fairness-");
        try
        {
            using var connection = new SqliteConnection("Data Source=:memory:"); connection.Open();
            using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(options => options.UseSqlite(connection)).BuildServiceProvider();
            var scopes = services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var pending = Directory.CreateDirectory(Path.Combine(directory.FullName, MaintenanceHistoryStore.PendingDirectoryName));
            var runs = Enumerable.Range(0, 65).Select(_ => new MaintenanceRunSummary { Result = "success", CompletedAt = DateTimeOffset.UtcNow }).ToArray();
            for (var i = 0; i < runs.Length; i++)
                File.WriteAllText(Path.Combine(pending.FullName, $"{i:D4}.jsonl"), JsonConvert.SerializeObject(runs[i]));
            var store = new MaintenanceHistoryStore(scopes, NullLogger.Instance, directory.FullName, path =>
            {
                if (Path.GetFileName(path) != "0064.jsonl") throw new IOException("fixture cannot delete");
                File.Delete(path);
            });
            store.Read(500).Select(run => run.RunId).Should().NotContain(runs[^1].RunId).And.HaveCount(64);
            store.Read(500).Select(run => run.RunId).Should().Contain(runs[^1].RunId).And.HaveCount(65);
            pending.GetFiles("*.jsonl").Should().HaveCount(64);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadableRecordsSurviveATornAppend(bool rotate)
    {
        var directory = Directory.CreateTempSubdirectory("torrentarr-history-test-");
        try
        {
            var path = Path.Combine(directory.FullName, "history.jsonl");
            var first = new MaintenanceRunSummary();
            var recent = new MaintenanceRunSummary();
            File.WriteAllText(path, JsonConvert.SerializeObject(first) + Environment.NewLine + "{\"Run");
            MaintenanceCoordinator.WriteHistory(path, recent, rotate ? 1 : long.MaxValue);

            var recovered = MaintenanceCoordinator.ReadHistory(path, NullLogger.Instance);
            Assert.Equal(new[] { first.RunId, recent.RunId }, recovered.Select(run => run.RunId));
            Assert.Single(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }
}
