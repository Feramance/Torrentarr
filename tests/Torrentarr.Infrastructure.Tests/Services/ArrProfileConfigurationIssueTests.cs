using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ArrProfileConfigurationIssueTests
{
    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task EmptyCatalogReportsMissingNamesAndOnlyVerifiedInventoryCanResolveThem(string type)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        var config = new TorrentarrConfig();
        var arr = new ArrInstanceConfig { Type = type, URI = $"http://127.0.0.1:{port}", Category = "test", APIKey = "test" };
        arr.Search.QualityProfileMappings["Old Main"] = "Old Temp";
        config.ArrInstances["Test"] = arr;
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var issues = new Mock<IOperationalIssueReporter>();
        var missing = new List<OperationalIssueReport>();
        var resolved = new List<OperationalIssueReport>();
        // Simulate the real reporter's busy-database pending state for Sonarr; the other cases persist the report.
        var pending = new List<PendingOperationalIssue>();
        issues.SetupGet(i => i.Pending).Returns(() => pending);
        issues.Setup(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.profile.configuration"), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, CancellationToken>((report, _) => missing.Add(report)).Returns(Task.CompletedTask);
        issues.Setup(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.profile.configuration"),
                It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<OperationalIssueReport, DateTime, string, CancellationToken>((report, _, _, _) => resolved.Add(report)).Returns(Task.CompletedTask);
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, config, db, new DatabaseRestartCoordinator(), null, null, issues.Object);

        var inventoryReply = new InventoryReply(200, "null");
        var requests = 0;
        using var shutdown = new CancellationTokenSource();
        var server = RespondAsync();
        try
        {
            await SyncWithInventory(200, "null", true);
            await SyncWithInventory(200, """[{"id":7,"name":"Old Main"},{"id":8,"name":"Old Temp"}]""");
            missing.Should().BeEmpty();
            resolved.Should().BeEmpty();

            await SyncWithInventory(200, "[]");
            var report = missing.Should().ContainSingle().Subject;
            report.ArrInstance.Should().Be("Test");
            report.Severity.Should().Be("error");
            report.Category.Should().Be("system");
            report.Evidence!.Detail.Should().Contain("Missing main profiles: 'Old Main'").And.Contain("Missing temporary profiles: 'Old Temp'");
            if (type == "sonarr") pending.Add(new(report, false, DateTime.UtcNow));
            else
            {
                db.OperationalIssues.Add(new() { Code = report.Code, ArrInstance = report.ArrInstance, Category = report.Category });
                await db.SaveChangesAsync();
            }

            await SyncWithInventory(401, "[]", true);
            await SyncWithInventory(200, """[{"id":"7","name":"Old Main"},{"id":8,"name":"Old Temp"}]""", true);
            missing.Should().ContainSingle();
            resolved.Should().BeEmpty();
            await SyncWithInventory(200, """[{"id":7,"name":"Old Main"},{"id":8,"name":"Old Temp"},{"id":9,"name":"OLD TEMP"}]""");
            missing.Should().HaveCount(2);
            missing[1].Evidence!.Detail.Should().Contain("Ambiguous temporary profiles: 'Old Temp'");
            resolved.Should().BeEmpty();

            arr.Search.QualityProfileMappings.Clear();
            arr.Search.QualityProfileMappings["New Main"] = "New Temp";
            await SyncWithInventory(200, """[{"id":7,"name":"New Main"},{"id":8,"name":"New Temp"}]""");
            resolved.Should().ContainSingle().Which.ArrInstance.Should().Be("Test");
        }
        finally
        {
            shutdown.Cancel();
            listener.Close();
            await server;
        }

        async Task SyncWithInventory(int status, string payload, bool throwsOnFailure = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Volatile.Write(ref inventoryReply, new InventoryReply(status, payload));
            var before = Volatile.Read(ref requests);
            if (throwsOnFailure && status != 200)
                await FluentActions.Awaiting(() => sync.SyncAsync("Test", timeout.Token)).Should().ThrowAsync<ArrApiException>();
            else if (throwsOnFailure)
                await FluentActions.Awaiting(() => sync.SyncAsync("Test", timeout.Token)).Should().ThrowAsync<IOException>();
            else
                await sync.SyncAsync("Test", timeout.Token);
            (Volatile.Read(ref requests) - before).Should().Be(1, "the catalog reads the profile inventory only once");
        }

        async Task RespondAsync()
        {
            while (true)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch (Exception ex) when (shutdown.IsCancellationRequested && (ex is HttpListenerException or ObjectDisposedException)) { return; }
                var path = ctx.Request.Url!.AbsolutePath;
                var profiles = path.EndsWith("/qualityprofile", StringComparison.OrdinalIgnoreCase);
                if (profiles) Interlocked.Increment(ref requests);
                var reply = Volatile.Read(ref inventoryReply);
                var response = profiles ? reply.Payload
                    : path == "/api" ? """{"current":"v3"}"""
                    : path.EndsWith("/system/status", StringComparison.OrdinalIgnoreCase) ? """{"version":"4.0.20.3014"}"""
                    : "[]";
                var bytes = Encoding.UTF8.GetBytes(response);
                ctx.Response.StatusCode = profiles ? reply.Status : 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

    }

    private sealed record InventoryReply(int Status, string Payload);
}
