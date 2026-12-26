using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class WorkerSetupTests
{
    [Fact]
    public void ReleaseSourceWorker_UsesReleaseBuildAndPreservesHostWorkingDirectory()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TORRENTARR_WORKER_PATH"))) return;
        var root = Path.Combine(Path.GetTempPath(), $"torrentarr-worker-resolution-{Guid.NewGuid():N}");
        var hostDirectory = Path.Combine(root, "src", "Torrentarr.Host", "bin", "Release", "net10.0");
        var workerDll = Path.Combine(root, "src", "Torrentarr.Workers", "bin", "Release", "net10.0", "Torrentarr.Workers.dll");
        Directory.CreateDirectory(hostDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(workerDll)!);
        File.WriteAllText(workerDll, "test");
        File.WriteAllText(Path.Combine(hostDirectory, OperatingSystem.IsWindows() ? "Torrentarr.Workers.exe" : "Torrentarr.Workers"), "orphan apphost");
        File.WriteAllText(Path.Combine(hostDirectory, "Torrentarr.Workers.runtimeconfig.json"), "{}");
        try
        {
            var info = WorkerProcessSupervisor.ResolveWorkerStartInfo("Radarr", hostDirectory);
            info.FileName.Should().Be("dotnet");
            info.ArgumentList[0].Should().Be(workerDll);
            info.WorkingDirectory.Should().Be(Directory.GetCurrentDirectory());
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Setup_PropagatesRejectedCategoryAndTagCreation(bool accepted)
    {
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(x => x.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory>());
        client.Setup(x => x.CreateCategoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        client.Setup(x => x.GetTagsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new List<string>());
        client.Setup(x => x.CreateTagsAsync(It.IsAny<List<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(accepted);
        var unselected = new Mock<ITorrentClient>();
        unselected.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client.Object });
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new TorrentClientInstanceConfig { DownloadPath = "/downloads" };
        config.TorrentClients["other"] = new();
        config.Trackers = [new() { ClientIds = ["qBit"], AddTags = ["tracker-tag"] }];
        var categories = new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object);
        (await categories.EnsureCategoryOnAllInstancesAsync("radarr")).Should().Be(accepted);
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>
        { ["qBit"] = client.Object, ["other"] = unselected.Object });
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);
        (await seeding.EnsureAllTrackerTagsExistAsync()).Should().Be(accepted);
        client.Verify(c => c.CreateTagsAsync(It.Is<List<string>>(tags => tags.SequenceEqual(new[] { "tracker-tag" })), It.IsAny<CancellationToken>()), Times.Once);
        unselected.Verify(c => c.GetTagsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
    [Fact]
    public async Task CategoriesUseEachClientsRoot_AndPreserveExistingCategoryPaths()
    {
        var config = new TorrentarrConfig();
        var clients = new Dictionary<string, ITorrentClient>();
        foreach (var id in new[] { "one", "two" })
        {
            config.TorrentClients[id] = new() { DownloadPath = "/remote/" + id };
            var client = new Mock<ITorrentClient>();
            client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
            client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory>
            { ["existing"] = new() { Name = "existing", SavePath = "/custom/" + id } });
            client.Setup(c => c.CreateCategoryAsync("movies", "/remote/" + id + "/movies", It.IsAny<CancellationToken>())).ReturnsAsync(true);
            clients[id] = client.Object;
        }
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(clients);
        var service = new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object);
        (await service.EnsureCategoryOnAllInstancesAsync("movies")).Should().BeTrue();
        (await service.EnsureCategoryOnAllInstancesAsync("existing")).Should().BeTrue();
        foreach (var (id, client) in clients)
        {
            Mock.Get(client).Verify(c => c.CreateCategoryAsync("movies", "/remote/" + id + "/movies", It.IsAny<CancellationToken>()), Times.Once);
            Mock.Get(client).Verify(c => c.CreateCategoryAsync("existing", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Theory]
    [InlineData("/remote/downloads", "/remote/downloads", "/custom/existing", "/custom/existing")]
    [InlineData("/remote/one\\literal/", "/remote/one\\literal", "/custom/one\\literal", "/custom/one\\literal")]
    [InlineData(@"D:\downloads\", "D:/downloads", @"E:\existing\", "E:/existing")]
    [InlineData(@"\\server\share\downloads", "//server/share/downloads", @"\\server\other\existing", "//server/other/existing")]
    public async Task CategoriesJoinNativeClientPathsForBothConfiguredAndInheritedRoots(
        string configured, string expectedConfigured, string inherited, string expectedInherited)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { DownloadPath = configured };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var categories = new Dictionary<string, TorrentClientCategory>
        { ["existing"] = new() { Name = "existing", SavePath = inherited } };
        client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(categories);
        client.Setup(c => c.CreateCategoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var service = new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object);

        (await service.EnsureCategoryOnAllInstancesAsync("movies/child")).Should().BeTrue();
        (await service.EnsureCategoryOnAllInstancesAsync("existing/child/grandchild")).Should().BeTrue();

        client.Verify(c => c.CreateCategoryAsync("movies", expectedConfigured + "/movies", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.CreateCategoryAsync("movies/child", expectedConfigured + "/movies/child", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.CreateCategoryAsync("existing", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.CreateCategoryAsync("existing/child", expectedInherited + "/child", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.CreateCategoryAsync("existing/child/grandchild", expectedInherited + "/child/grandchild", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PosixCategoryRetainsLiteralBackslashInItsNameAndSavePath()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { DownloadPath = "/remote" };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<string, TorrentClientCategory>());
        client.Setup(c => c.CreateCategoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var service = new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object);

        (await service.EnsureCategoryOnAllInstancesAsync(@"movies\literal/child")).Should().BeTrue();
        client.Verify(c => c.CreateCategoryAsync(@"movies\literal", @"/remote/movies\literal", It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.CreateCategoryAsync(@"movies\literal/child", @"/remote/movies\literal/child", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("relative", null, "movies")]
    [InlineData("/remote/../downloads", null, "movies")]
    [InlineData(@"D:relative", null, "movies")]
    [InlineData(@"\\server", null, "movies")]
    [InlineData("/remote/downloads", "relative", "existing/child")]
    [InlineData("/remote/downloads", "/custom/../existing", "existing/child")]
    [InlineData("/remote/downloads", null, "movies/../child")]
    [InlineData("/remote/downloads", null, "movies/./child")]
    [InlineData(@"D:\downloads", null, @"movies\child")]
    [InlineData(@"D:\downloads", null, "movies/child?")]
    [InlineData(@"D:\downloads", null, "movies/child.")]
    [InlineData(@"D:\downloads", null, @"movies/child\literal")]
    public async Task CategoriesHoldInvalidNativePathsWithoutCreatingPartialHierarchy(string configured, string? inherited, string category)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["client"] = new() { DownloadPath = configured };
        var client = new Mock<ITorrentClient>();
        client.SetupGet(c => c.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        var categories = new Dictionary<string, TorrentClientCategory>();
        if (inherited != null) categories["existing"] = new() { Name = "existing", SavePath = inherited };
        client.Setup(c => c.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(categories);
        client.Setup(c => c.CreateCategoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["client"] = client.Object });
        var service = new QBitCategoryEnsureService(NullLogger<QBitCategoryEnsureService>.Instance, config, registry.Object);

        (await service.EnsureCategoryOnAllInstancesAsync(category)).Should().BeFalse();
        client.Verify(c => c.CreateCategoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void CachePruningUsesMappedRootsOnce_AndSkipsDisabledClients()
    {
        var root = Path.Combine(Directory.GetCurrentDirectory(), "storage-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var config = new TorrentarrConfig();
            foreach (var id in new[] { "one", "two" })
                config.TorrentClients[id] = new()
                {
                    DownloadPath = "/remote",
                    Maintenance = new()
                    { PathMappings = [new() { ClientPath = "/remote", LocalPath = root }] }
                };
            config.TorrentClients["disabled"] = new() { Disabled = true, DownloadPath = root + "-other" };
            var tracker = new Mock<Torrentarr.Core.Services.IImportPathTracker>();
            ClientDownloadPaths.PruneCache(config, tracker.Object);
            tracker.Verify(t => t.PruneMissingPathsUnder(root), Times.Once);
            tracker.VerifyNoOtherCalls();
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void CachePruningPreservesUnrelatedFoldersAndExpiresMissingImportPaths()
    {
        var root = Directory.CreateDirectory(Path.Combine(TestPaths.TempPath, $"torrentarr-import-path-{Guid.NewGuid():N}"));
        try
        {
            var empty = Directory.CreateDirectory(Path.Combine(root.FullName, "unrelated", "empty"));
            var missing = Path.Combine(root.FullName, "previous-import");
            var tracker = new ImportPathTracker();
            tracker.MarkScanned("client", missing, "old");
            tracker.MarkScanned("client", empty.FullName, "present");
            var config = new TorrentarrConfig();
            config.TorrentClients["client"] = new() { DownloadPath = root.FullName };

            ClientDownloadPaths.PruneCache(config, tracker);

            Directory.Exists(empty.FullName).Should().BeTrue();
            tracker.IsHashAlreadyScanned("client", "present").Should().BeTrue();
            tracker.IsPathAlreadyScanned("client", missing).Should().BeFalse();
            tracker.IsHashAlreadyScanned("client", "old").Should().BeFalse();
        }
        finally { root.Delete(recursive: true); }
    }

}
