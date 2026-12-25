using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class SharedFileFilterServiceTests
{
    [Fact]
    public async Task HostedRefreshUsesStartupConfigAndReplacesChangedSourceWithoutReloadingForPresentation()
    {
        var config = new TorrentarrConfig();
        static TorrentarrConfig Candidate(string source, string theme) => new()
        {
            Settings = new() { SharedFileFilters = [new() { Name = "shared", Source = source }] },
            WebUI = new() { Theme = theme }
        };

        config.Apply(Candidate("first.txt", "light"), 1);
        using var stop = new CancellationTokenSource();
        var reads = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var loaded = System.Threading.Channels.Channel.CreateUnbounded<OperationalIssueReport>();
        var issues = new Mock<IOperationalIssueReporter>();
        issues.Setup(service => service.ResolveAsync(It.IsAny<OperationalIssueReport>(), It.IsAny<CancellationToken>()))
            .Callback((OperationalIssueReport report, CancellationToken _) => loaded.Writer.TryWrite(report))
            .Returns(Task.CompletedTask);
        using var service = new SharedFileFilterService(config, issues.Object, NullLogger<SharedFileFilterService>.Instance);
        var torrent = new TorrentConfig { SharedFileFilters = ["shared"] };
        var loop = service.RunAsync("", (source, _, _) =>
        {
            reads.Enqueue(source);
            return Task.FromResult(source == "first.txt" ? "first" : "second");
        }, stop.Token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await loaded.Reader.ReadAsync(timeout.Token);
            service.Capture(torrent).Lists.Single().Insensitive.Single().ToString().Should().Be("first");
            var startupRead = service.Status.Single().LoadedAt;
            config.Apply(Candidate("first.txt", "dark"), 2);
            // Allow the generation notification to run while the source stays unchanged.
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            reads.Should().Equal("first.txt");
            service.Status.Single().LoadedAt.Should().Be(startupRead);
            config.Apply(Candidate("second.txt", "dark"), 3);
            await loaded.Reader.ReadAsync(timeout.Token);
            reads.Should().Equal("first.txt", "second.txt");
            service.Capture(torrent).Lists.Single().Insensitive.Single().ToString().Should().Be("second");
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task HostedRefreshDoesNotPublishSourceSupersededDuringRead()
    {
        var config = new TorrentarrConfig();
        static TorrentarrConfig Candidate(string source) => new()
        {
            Settings = new() { SharedFileFilters = [new() { Name = "shared", Source = source }] }
        };

        config.Apply(Candidate("old.txt"), 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = new CancellationTokenSource();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var service = new SharedFileFilterService(config, Mock.Of<IOperationalIssueReporter>(), NullLogger<SharedFileFilterService>.Instance);
        var loop = service.RunAsync("", async (source, _, ct) =>
        {
            if (source == "old.txt")
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
                return "old";
            }

            secondStarted.TrySetResult();
            await releaseSecond.Task.WaitAsync(ct);
            return "new";
        }, stop.Token);

        try
        {
            await firstStarted.Task.WaitAsync(timeout.Token);
            config.Apply(Candidate("new.txt"), 2);
            releaseFirst.TrySetResult();
            await secondStarted.Task.WaitAsync(timeout.Token);
            service.Status.Should().BeEmpty();
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RefreshActivatesWholeListForBothInstancesAndRetainsLastValidOnFailure()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "reviewed.txt");
            var config = new TorrentarrConfig();
            config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
            var first = new TorrentConfig { SharedFileFilters = ["reviewed"], FileNameExclusionRegex = ["local-first"] };
            var second = new TorrentConfig { SharedFileFilters = ["reviewed"], FileNameExclusionRegex = ["local-second"] };
            config.ArrInstances["Sonarr-TV"] = new() { Torrent = first };
            config.ArrInstances["Radarr-Movies"] = new() { Torrent = second };
            var issues = new Mock<IOperationalIssueReporter>();
            using var service = new SharedFileFilterService(config, issues.Object, NullLogger<SharedFileFilterService>.Instance);
            service.Available(first).Should().BeFalse();
            await service.RefreshAsync(default, directory);
            service.Available(first).Should().BeFalse();
            issues.Verify(reporter => reporter.ReportAsync(It.IsAny<OperationalIssueReport>(), default), Times.Once);

            await File.WriteAllTextAsync(path, "\\.exe$");
            await service.RefreshAsync(default, directory);
            foreach (var torrent in new[] { first, second })
            {
                service.Available(torrent).Should().BeTrue();
                service.Match("Movie/extra.EXE", torrent).Should().Contain("reviewed");
                service.Match("Movie/video.mkv", torrent).Should().BeNull();
            }
            FileFilterMatcher.LocalReason("Movie/local-first.mkv", first, 0).Should().NotBeNull();
            FileFilterMatcher.LocalReason("Movie/local-second.mkv", second, 0).Should().NotBeNull();
            service.Status.Single().Error.Should().BeNull();
            var loaded = service.Status.Single().LoadedAt;

            await File.WriteAllTextAsync(path, "\\.jpg$\n[");
            await service.RefreshAsync(default, directory);
            service.Status.Single().LoadedAt.Should().Be(loaded);
            service.Status.Single().Error.Should().NotBeNull();
            service.Match("Movie/extra.exe", first).Should().NotBeNull();
            service.Match("Movie/extra.jpg", second).Should().BeNull();

            await File.WriteAllTextAsync(path, "\\.jpg$");
            await service.RefreshAsync(default, directory);
            service.Match("Movie/extra.exe", first).Should().BeNull();
            service.Match("Movie/extra.jpg", second).Should().NotBeNull();
            service.Status.Single().Error.Should().BeNull();

            config.Settings.SharedFileFilters[0].Source = "another.txt";
            service.Available(first).Should().BeFalse();
            await service.RefreshAsync(default, directory);
            service.Available(first).Should().BeFalse();
            service.Status.Single().LoadedAt.Should().BeNull();
        }
        finally { Directory.Delete(directory, true); }
    }
}
