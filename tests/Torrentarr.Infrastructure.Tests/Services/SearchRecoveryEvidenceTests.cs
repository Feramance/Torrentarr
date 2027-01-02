using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SearchRecoveryEvidenceTests
{
    [Fact]
    public async Task ExactPartialProofSurvivesRestartButCannotCertifyChangedEvidenceOrScope()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var config = new ArrInstanceConfig { URI = "http://localhost:8686", Type = "lidarr", Category = "music" };
        var failed = new OperationalIssue
        {
            Code = "worker.search",
            ArrInstance = "Lidarr",
            SubjectType = "loop",
            SubjectId = "search",
            LastObserved = DateTime.UtcNow.AddMinutes(-1),
            EvidenceJson = "{\"Operations\":[\"Metadata\",\"Missing\"]}"
        };
        var started = failed.LastObserved.AddSeconds(5);
        await using (var db = new TorrentarrDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.OperationalIssues.Add(failed);
            await db.SaveChangesAsync();
            await SearchRecoveryEvidence.WriteAsync(db, "Lidarr", failed, SearchRecoveryEvidence.For(failed, config, 8, failed.LastObserved, false), default);
            (await SearchRecoveryEvidence.ReadAsync(db, "Lidarr", failed, config, default)).Should().BeNull();
            await SearchRecoveryEvidence.WriteAsync(db, "Lidarr", failed, SearchRecoveryEvidence.For(failed, config, 8, started, false), default);
        }
        await using var restarted = new TorrentarrDbContext(options);
        var row = await restarted.OperationalIssues.SingleAsync();
        var proof = await SearchRecoveryEvidence.ReadAsync(restarted, "Lidarr", row, config, default);
        proof.Should().NotBeNull();
        proof!.Verified.Should().Be(8);
        var configuration = new TorrentarrConfig(); configuration.ArrInstances["Lidarr"] = config;
        await SearchRecoveryEvidence.DescribeProgressAsync(restarted, configuration, [row], default);
        row.RepairProgress!.VerifiedOperations.Should().Equal("Metadata");
        row.RepairProgress.PendingOperations.Should().Equal("Missing");
        await SearchRecoveryEvidence.WriteAsync(restarted, "Lidarr", row, SearchRecoveryEvidence.For(row, config, 64, started.AddSeconds(5), true), default);
        proof = await SearchRecoveryEvidence.ReadAsync(restarted, "Lidarr", row, config, default);
        proof!.Verified.Should().Be(72);
        proof.CurrentHealthOnly.Should().BeTrue();
        proof.VerificationStartedTicks.Should().Be(started.Ticks);

        row.EvidenceJson = "{\"Operations\":[\"Missing\"]}";
        await restarted.SaveChangesAsync();
        row.RepairProgress = null;
        await SearchRecoveryEvidence.DescribeProgressAsync(restarted, configuration, [row], default);
        row.RepairProgress.Should().BeNull();
        (await SearchRecoveryEvidence.ReadAsync(restarted, "Lidarr", row, config, default)).Should().BeNull();
        row.EvidenceJson = failed.EvidenceJson;
        row.Occurrences++;
        await restarted.SaveChangesAsync();
        (await SearchRecoveryEvidence.ReadAsync(restarted, "Lidarr", row, config, default)).Should().BeNull();
        row.Occurrences--;
        await restarted.SaveChangesAsync();
        config.APIKey = "other-fixture";
        (await SearchRecoveryEvidence.ReadAsync(restarted, "Lidarr", row, config, default)).Should().BeNull();
    }
}
