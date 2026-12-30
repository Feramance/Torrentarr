using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Torrentarr.Infrastructure.Database;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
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
