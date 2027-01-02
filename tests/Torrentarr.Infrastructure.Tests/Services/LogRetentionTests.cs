using FluentAssertions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Logging;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class LogRetentionTests
{
    [Theory]
    [InlineData("all-20261104.log", true, 3)]
    [InlineData("all-20261104_001.log", true, 3)]
    [InlineData("all-20261104_001.log", false, 1)]
    public void Search_IncludesNumberedSizeRotationsWithoutOtherStreams(string selected, bool includeRotated, int expected)
    {
        var directory = Directory.CreateTempSubdirectory("log-search-rotation-");
        try
        {
            foreach (var name in new[] { "all-20261104.log", "all-20261104_001.log", "all-20261104.log.1", "all-20261103.log", "worker-one-20261104.log" })
                File.WriteAllText(Path.Combine(directory.FullName, name), "marker\n");
            var result = Torrentarr.Infrastructure.Endpoints.LogFileApi.Search(directory.FullName, selected,
                "marker", null, null, includeRotated ? "true" : "false", 10, 0);
            var value = ((Microsoft.AspNetCore.Http.IValueHttpResult)result).Value;
            var json = System.Text.Json.JsonSerializer.SerializeToElement(value);
            json.GetProperty("matches").GetArrayLength().Should().Be(expected);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("Host", "torrentarr")]
    [InlineData("WebUI", "webui")]
    [InlineData("Worker", "worker-Test")]
    public void FileLogging_HonorsDisabledStartupAndLiveChangesWhileOtherSinksContinue(string processType, string filePrefix)
    {
        var directory = Directory.CreateTempSubdirectory("log-switch-");
        try
        {
            var console = new RecordingSink();
            var config = new TorrentarrConfig();
            config.Settings.Logging = false;
            using (var file = new ServiceLogSink(directory.FullName, processType, waitForConfiguration: true))
            using (var log = new LoggerConfiguration().WriteTo.Sink(file).WriteTo.Sink(console)
                .Enrich.WithProperty("ProcessInstance", processType == "Worker" ? "Test" : "").CreateLogger())
            {
                log.Information("fixture-bootstrap");
                file.AttachConfiguration(config);
                log.Information("fixture-startup-disabled");
                Directory.GetFiles(directory.FullName, "*.log").Should().BeEmpty();

                using var oldOperation = config.BeginOperation();
                config.Apply(new TorrentarrConfig(), revision: 1);
                log.Information("fixture-enabled");
                var disabled = new TorrentarrConfig();
                disabled.Settings.Logging = false;
                config.Apply(disabled, revision: 2);
                log.Information("fixture-reloaded-disabled");
            }

            var logs = Directory.GetFiles(directory.FullName, "*.log");
            logs.Select(Path.GetFileName).Should().ContainSingle(name => name!.StartsWith("all-", StringComparison.Ordinal))
                .And.ContainSingle(name => name!.StartsWith(filePrefix + "-", StringComparison.Ordinal));
            foreach (var path in logs)
                File.ReadAllText(path).Should().Contain("fixture-enabled")
                    .And.NotContain("fixture-bootstrap").And.NotContain("fixture-startup-disabled").And.NotContain("fixture-reloaded-disabled");
            console.Messages.Should().Equal("fixture-bootstrap", "fixture-startup-disabled", "fixture-enabled", "fixture-reloaded-disabled");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class RecordingSink : ILogEventSink
    {
        public List<string> Messages { get; } = [];
        public void Emit(LogEvent logEvent) => Messages.Add(logEvent.RenderMessage());
    }

    [Fact]
    public void HostLoggingRetiresExpiredDatedWorkerFilesButNotRecentOrLegacyFiles()
    {
        var directory = Directory.CreateTempSubdirectory("log-retired-worker-");
        try
        {
            var oldDate = DateTime.Today.AddDays(-10).ToString("yyyyMMdd");
            var recent = DateTime.Today.AddDays(-1).ToString("yyyyMMdd");
            string Fixture(string name, bool old)
            {
                var path = Path.Combine(directory.FullName, name);
                File.WriteAllText(path, "fixture");
                if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-10));
                return path;
            }
            var retired = Fixture($"worker-Retired-{oldDate}.log", true);
            var rotated = Fixture($"worker-Retired-{oldDate}_001.log", true);
            var activeWrite = Fixture($"worker-Active-{oldDate}.log", false);
            var recentWorker = Fixture($"worker-Current-{recent}.log", false);
            var legacy = Fixture("Main.log", true);
            var foreign = Fixture($"foreign-{oldDate}.log", true);
            using (var sink = new ServiceLogSink(directory.FullName, "Host"))
                sink.Emit(new LogEvent(DateTimeOffset.Now, LogEventLevel.Information, null,
                    new MessageTemplateParser().Parse("fixture event"), []));
            File.Exists(retired).Should().BeFalse();
            File.Exists(rotated).Should().BeFalse();
            File.Exists(activeWrite).Should().BeTrue();
            File.Exists(recentWorker).Should().BeTrue();
            File.Exists(legacy).Should().BeTrue();
            File.Exists(foreign).Should().BeTrue();
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void SizeRotation_BoundsHistoryAndKeepsAggregateAndServiceRecordsConsistent()
    {
        var directory = Directory.CreateTempSubdirectory("log-retention-");
        try
        {
            using (var sink = new ServiceLogSink(directory.FullName, "Host", 256))
                for (var index = 0; index < 40; index++)
                    sink.Emit(new LogEvent(DateTimeOffset.Now, LogEventLevel.Information, null,
                        new MessageTemplateParser().Parse($"event-{index:D2}-{new string('x', 120)}"), []));
            var aggregate = Directory.GetFiles(directory.FullName, "all-*.log");
            var service = Directory.GetFiles(directory.FullName, "torrentarr-*.log");
            aggregate.Should().HaveCount(8);
            service.Should().HaveCount(8);
            aggregate.Concat(service).Should().OnlyContain(path => new FileInfo(path).Length <= 512,
                "one complete event may cross the size rotation threshold");
            aggregate.SelectMany(File.ReadAllLines).Should().BeEquivalentTo(service.SelectMany(File.ReadAllLines));
        }
        finally { directory.Delete(recursive: true); }
    }
}
