using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TransferHistoryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollectorDistinguishesConfigurationDeferralFromActualFailure(bool busy)
    {
        var directory = Directory.CreateTempSubdirectory("transfer-admission-");
        try
        {
            var config = new TorrentarrConfig();
            var snapshot = Path.Combine(directory.FullName, "active-config.json");
            if (busy)
            {
                config.BindPublicationPath(Path.Combine(directory.FullName, "config.toml"));
                File.WriteAllText(snapshot, """{"Revision":1}""");
            }
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            var services = new ServiceCollection();
            services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection));
            using var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope()) scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
            var scoped = new Mock<IServiceScopeFactory>();
            var attempts = 0;
            var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            scoped.Setup(s => s.CreateScope()).Returns(() =>
            {
                if (Interlocked.Increment(ref attempts) == 1 && !busy) throw new IOException("Fixture collection failure");
                retried.TrySetResult();
                return provider.CreateScope();
            });
            var logger = new Mock<ILogger<TransferHistoryCollector>>();
            var logged = new TaskCompletionSource<LogLevel>(TaskCreationOptions.RunContinuationsAsynchronously);
            logger.Setup(l => l.Log(It.IsAny<LogLevel>(), It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
                .Callback(new InvocationAction(call =>
                {
                    if (call.Arguments[2]?.ToString()?.StartsWith("Transfer history collection ", StringComparison.Ordinal) == true)
                        logged.TrySetResult((LogLevel)call.Arguments[0]!);
                }));
            using var collector = new TransferHistoryCollector(scoped.Object, config, Mock.Of<ITorrentClientRegistry>(), logger.Object);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await collector.StartAsync(deadline.Token);
                (await logged.Task.WaitAsync(deadline.Token)).Should().Be(busy ? LogLevel.Debug : LogLevel.Warning);
                if (busy)
                {
                    attempts.Should().Be(0);
                    File.WriteAllText(snapshot, """{"Revision":0}""");
                }
                await retried.Task.WaitAsync(deadline.Token);
            }
            finally { await collector.StopAsync(deadline.Token); }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
    private static readonly string FixtureBinding = TransferHistoryApi.EndpointBinding(new() { Host = "fixture" });
    private static Dictionary<string, string> FixtureBindings(params string[] names) => names.ToDictionary(n => n, _ => FixtureBinding);

    [Fact]
    public async Task Collector_EmptyTicksSkipDatabaseWhileInitialAndHourlyRetentionAndSamplesStillRun()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var provider = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        var oldest = Now.ToUnixTimeSeconds() / 60 / TransferHistoryApi.WeekBucketMinutes
            * TransferHistoryApi.WeekBucketMinutes - TransferHistoryApi.WeekMinutes;
        using (var seed = provider.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.EnsureCreated();
            db.TransferSamples.AddRange(
                new TransferSample { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = oldest - 1, DownloadRate = 1 },
                new TransferSample { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = oldest, DownloadRate = 2 });
            await db.SaveChangesAsync();
        }
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 60 };
        var now = Now;
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            now == Now.AddMinutes(2) ? new TorrentTransferRecord { DownloadSpeed = 123, UploadSpeed = 45 } : null);
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var countedScopes = new Mock<IServiceScopeFactory>();
        countedScopes.Setup(s => s.CreateScope()).Returns(() => provider.CreateScope());
        using var collector = new TransferHistoryCollector(countedScopes.Object, config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance)
        { Clock = clock.Object };
        async Task<long[]> SavedMinutes()
        {
            using var check = provider.CreateScope();
            return await check.ServiceProvider.GetRequiredService<TorrentarrDbContext>().TransferSamples.AsNoTracking()
                .OrderBy(sample => sample.Minute).Select(sample => sample.Minute).ToArrayAsync();
        }

        await collector.CollectAsync(default);
        countedScopes.Verify(s => s.CreateScope(), Times.Once);
        (await SavedMinutes()).Should().Equal(oldest);
        foreach (var seconds in new[] { 1, 2, 59, 60 })
        {
            now = Now.AddSeconds(seconds);
            await collector.CollectAsync(default);
        }
        countedScopes.Verify(s => s.CreateScope(), Times.Once, "neither skipped polls nor due but unavailable samples need a database scope");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector.CollectAsync(cancelled.Token));
        }
        countedScopes.Verify(s => s.CreateScope(), Times.Once);

        now = Now.AddMinutes(2);
        await collector.CollectAsync(default);
        countedScopes.Verify(s => s.CreateScope(), Times.Exactly(2));
        (await SavedMinutes()).Should().Equal(oldest, now.ToUnixTimeSeconds() / 60);
        var sampleMinute = now.ToUnixTimeSeconds() / 60;
        now = Now.AddMinutes(59);
        await collector.CollectAsync(default);
        countedScopes.Verify(s => s.CreateScope(), Times.Exactly(2));
        (await SavedMinutes()).Should().Equal(oldest, sampleMinute);
        now = Now.AddMinutes(60);
        await collector.CollectAsync(default);
        countedScopes.Verify(s => s.CreateScope(), Times.Exactly(3), "hourly retention runs even without a sample");
        (await SavedMinutes()).Should().Equal(sampleMinute);
        using var final = provider.CreateScope();
        var saved = await final.ServiceProvider.GetRequiredService<TorrentarrDbContext>().TransferSamples.AsNoTracking().SingleAsync();
        saved.DownloadRate.Should().Be(123);
        saved.UploadRate.Should().Be(45);
        client.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Exactly(5));
    }

    [Fact]
    public async Task Query_BucketsRatesAndPreservesPartialAndMissingCoverageAcrossReopen()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options;
        var minute = Now.ToUnixTimeSeconds() / 60;
        await using (var db = new TorrentarrDbContext(options))
        {
            db.Database.EnsureCreated();
            db.TransferSamples.AddRange(
                new TransferSample { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = minute - 5, DownloadRate = 100, UploadRate = 10 },
                new TransferSample { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = minute - 4, DownloadRate = 300, UploadRate = 30 },
                new TransferSample { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = minute, DownloadRate = 900 });
            await db.SaveChangesAsync();
        }
        await using var reopened = new TorrentarrDbContext(options);
        var result = await TransferHistoryApi.QueryAsync(reopened, FixtureBindings("one", "offline"), "24h", Now);
        result.Series[0].Points.Should().HaveCount(288);
        var last = result.Series[0].Points.Last();
        last.DownloadRate.Should().Be(200);
        last.UploadRate.Should().Be(20);
        last.Samples.Should().Be(2);
        last.ExpectedSamples.Should().Be(5);
        result.Series[0].Points.First().DownloadRate.Should().BeNull();
        result.Series[1].Points.Should().OnlyContain(p => p.DownloadRate == null && p.Samples == 0);
    }

    [Fact]
    public async Task Query_AlreadyPersistedCaseVariantsRemainVisibleBeforeNextCollection()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var minute = Now.ToUnixTimeSeconds() / 60;
        db.TransferSamples.AddRange(
            new TransferSample { ClientInstance = "qBit-ä", EndpointBinding = FixtureBinding, Minute = minute - 2, DownloadRate = 10 },
            new TransferSample { ClientInstance = "qBit-ä", EndpointBinding = FixtureBinding, Minute = minute - 1, DownloadRate = 50 },
            new TransferSample { ClientInstance = "QBIT-Ä", EndpointBinding = FixtureBinding, Minute = minute - 1, DownloadRate = 30 });
        await db.SaveChangesAsync();
        var result = await TransferHistoryApi.QueryAsync(db, FixtureBindings("QBIT-Ä"), "24h", Now);
        var chart = result.Series.Single();
        chart.Instance.Should().Be("QBIT-Ä");
        chart.Points.Last().Samples.Should().Be(2);
        chart.Points.Last().ExpectedSamples.Should().Be(5);
        chart.Points.Last().DownloadRate.Should().Be(20);
        (await db.TransferSamples.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task Query_StreamsWeeklyBucketsWithOrdinalFallbackAndExactEndpointBinding()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var minute = Now.ToUnixTimeSeconds() / 60;
        var alternate = TransferHistoryApi.EndpointBinding(new() { Host = "other" });
        db.TransferSamples.AddRange(
            new TransferSample { ClientInstance = "ab-Ä", EndpointBinding = FixtureBinding, Minute = minute - 1, DownloadRate = 999 },
            new TransferSample { ClientInstance = "AB-ä", EndpointBinding = FixtureBinding, Minute = minute - 1, DownloadRate = 20, UploadRate = 4 },
            new TransferSample { ClientInstance = "Ab-Ä", EndpointBinding = alternate, Minute = minute - 1, DownloadRate = 2000 },
            new TransferSample { ClientInstance = "Ab-Ä", EndpointBinding = FixtureBinding, Minute = minute - 2, DownloadRate = 40, UploadRate = 8 },
            new TransferSample { ClientInstance = "AB-ä", EndpointBinding = FixtureBinding, Minute = minute - 31, DownloadRate = 100 },
            new TransferSample { ClientInstance = "irrelevant", EndpointBinding = FixtureBinding, Minute = minute - 1, DownloadRate = 1000 });
        await db.SaveChangesAsync();
        var result = await TransferHistoryApi.QueryAsync(db,
            new Dictionary<string, string> { ["Ab-Ä"] = FixtureBinding, ["offline"] = alternate }, "7d", Now);
        var points = result.Series[0].Points;
        points[^1].Samples.Should().Be(2);
        points[^1].DownloadRate.Should().Be(30);
        points[^1].UploadRate.Should().Be(6);
        points[^2].Samples.Should().Be(1);
        points[^2].DownloadRate.Should().Be(100);
        result.Series[1].Points.Should().OnlyContain(p => p.Samples == 0 && p.DownloadRate == null && p.UploadRate == null);
    }

    [Theory]
    [InlineData("1h", 60, 1)]
    [InlineData("24h", 288, 5)]
    [InlineData("7d", 336, 30)]
    public async Task Query_ReturnsBoundedAlignedRanges(string range, int count, int bucket)
    {
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var result = await TransferHistoryApi.QueryAsync(db, FixtureBindings("one"), range, Now);
        result.BucketMinutes.Should().Be(bucket);
        result.Series.Single().Points.Should().HaveCount(count);
        result.Series.Single().Points.Last().Timestamp.Should().BeBefore(Now);
    }

    [Fact]
    public async Task Collector_SkipsUnavailableAndDisabledClientsAndPrunesWithoutDuplicateMinutes()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            db.Database.EnsureCreated();
            var oldestMinute = Now.AddDays(-7).ToUnixTimeSeconds() / 60;
            db.TransferSamples.AddRange(
                new() { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = oldestMinute - 1 },
                new() { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = oldestMinute, DownloadRate = 10 });
            await db.SaveChangesAsync();
        }
        var config = new TorrentarrConfig();
        foreach (var name in new[] { "one", "offline", "unsupported", "disabled" })
            config.TorrentClients[name] = new() { Host = "fixture", Disabled = name == "disabled" };
        var registry = new Mock<ITorrentClientRegistry>();
        var one = new Mock<ITorrentClient>();
        one.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentTransferRecord { DownloadSpeed = 123, UploadSpeed = 45 });
        var offline = new Mock<ITorrentClient>();
        offline.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("fixture offline"));
        var unsupported = new Mock<ITorrentClient>();
        registry.Setup(r => r.GetClient("one")).Returns(one.Object);
        registry.Setup(r => r.GetClient("offline")).Returns(offline.Object);
        registry.Setup(r => r.GetClient("unsupported")).Returns(unsupported.Object);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance);
        var clock = new Mock<TimeProvider>();
        var now = Now.AddMinutes(23);
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        collector.Clock = clock.Object;
        await collector.CollectAsync(default);
        now = now.AddSeconds(20);
        await collector.CollectAsync(default);
        using var check = provider.CreateScope();
        var checkDb = check.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var saved = await checkDb.TransferSamples.OrderBy(s => s.Minute).ToListAsync();
        saved.Select(s => s.DownloadRate).Should().Equal(10, 123);
        var history = await TransferHistoryApi.QueryAsync(checkDb, FixtureBindings("one"), "7d", now);
        history.Series.Single().Points[0].DownloadRate.Should().Be(10);
        registry.Verify(r => r.GetClient("disabled"), Times.Never);
    }

    [Fact]
    public async Task Collector_SameNameReplacementStartsNewEndpointHistoryImmediately()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var provider = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture-a", TorrentScanIntervalSeconds = 30 };
        var replacement = new TorrentarrConfig();
        replacement.TorrentClients["one"] = new() { Host = "fixture-b", TorrentScanIntervalSeconds = 30 };
        var first = new Mock<ITorrentClient>();
        first.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentTransferRecord { DownloadSpeed = 123 });
        var second = new Mock<ITorrentClient>();
        second.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentTransferRecord { DownloadSpeed = 456 });
        var registry = new Mock<ITorrentClientRegistry>();
        ITorrentClient current = first.Object;
        registry.Setup(r => r.GetClient("one")).Returns(() => current);
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(Now);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance)
        { Clock = clock.Object };
        await collector.CollectAsync(default);
        config.Apply(replacement, 1);
        current = second.Object;
        await collector.CollectAsync(default);
        second.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        var firstBinding = TransferHistoryApi.EndpointBinding(new() { Host = "fixture-a" });
        var secondBinding = TransferHistoryApi.EndpointBinding(replacement.TorrentClients["one"]);
        db.TransferSamples.AddRange(
            new TransferSample { ClientInstance = "one", EndpointBinding = firstBinding, Minute = Now.ToUnixTimeSeconds() / 60 - 1, DownloadRate = 789 },
            new TransferSample { ClientInstance = "one", Minute = Now.ToUnixTimeSeconds() / 60 - 2, DownloadRate = 999 });
        await db.SaveChangesAsync();
        await using var reopened = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        var history = await TransferHistoryApi.QueryAsync(reopened, new Dictionary<string, string> { ["one"] = secondBinding }, "1h", Now.AddMinutes(1));
        history.Series.Single().Points.Last().DownloadRate.Should().Be(456);
        history.Series.Single().Points.Where(p => p.Samples > 0).Should().ContainSingle();
        var originalHistory = await TransferHistoryApi.QueryAsync(reopened, new Dictionary<string, string> { ["one"] = firstBinding }, "1h", Now.AddMinutes(1));
        originalHistory.Series.Single().Points.Where(p => p.Samples > 0).Select(p => p.DownloadRate).Should().Equal(789, 123);
    }

    [Theory]
    [InlineData("qBit-A", "QBIT-A", "QBIt-A", "qBit-ä")]
    [InlineData("qBit-ä", "QBIT-Ä", "QBIt-Ä", "qBit-a\u0308")]
    public async Task CaseOnlyConfigReloadKeepsHistoryWithoutDoubleCountingLogicalMinutes(
        string originalName, string currentName, string alternateName, string distinctName)
    {
        var directory = Path.Combine(Path.GetTempPath(), "transfer-case-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "config.toml");
            void WriteConfig(string name) => File.WriteAllText(path, $$"""
                [Settings]
                ConfigVersion = "{{ConfigurationLoader.ExpectedConfigVersion}}"
                [TorrentClient."{{name}}"]
                Host = "fixture"
                TorrentScanIntervalSeconds = 15
                [TorrentClient."{{distinctName}}"]
                Host = "fixture"
                [TorrentClient.other-endpoint]
                Host = "fixture-b"
                """);
            WriteConfig(originalName);
            var loader = new ConfigurationLoader(path);
            var config = loader.Load(persistMigrations: false);
            var binding = TransferHistoryApi.EndpointBinding(config.GetTorrentClient(originalName)!);
            var otherBinding = TransferHistoryApi.EndpointBinding(config.GetTorrentClient("other-endpoint")!);
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using var provider = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection))
                .BuildServiceProvider();
            var minute = Now.ToUnixTimeSeconds() / 60;
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                db.Database.EnsureCreated();
                db.TransferSamples.AddRange(
                    new TransferSample { ClientInstance = originalName, EndpointBinding = binding, Minute = minute - 2, DownloadRate = 10, UploadRate = 1 },
                    new TransferSample { ClientInstance = alternateName, EndpointBinding = binding, Minute = minute - 2, DownloadRate = 15, UploadRate = 2 },
                    new TransferSample { ClientInstance = originalName, EndpointBinding = binding, Minute = minute - 1, DownloadRate = 20, UploadRate = 3 },
                    new TransferSample { ClientInstance = currentName, EndpointBinding = binding, Minute = minute - 1, DownloadRate = 30, UploadRate = 4 },
                    new TransferSample { ClientInstance = originalName, EndpointBinding = otherBinding, Minute = minute - 1, DownloadRate = 777 },
                    new TransferSample { ClientInstance = distinctName, EndpointBinding = binding, Minute = minute - 1, DownloadRate = 80 },
                    new TransferSample { ClientInstance = "other-endpoint", EndpointBinding = otherBinding, Minute = minute - 1, DownloadRate = 90 },
                    new TransferSample { ClientInstance = originalName, Minute = minute - 3, DownloadRate = 999 });
                await db.SaveChangesAsync();
            }
            var now = Now;
            var rate = 123L;
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            var client = new Mock<ITorrentClient>();
            client.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
                new TorrentTransferRecord { DownloadSpeed = rate, UploadSpeed = 5 });
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient(It.Is<string>(name => name.Equals(originalName, StringComparison.OrdinalIgnoreCase))))
                .Returns(client.Object);
            using var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config,
                registry.Object, NullLogger<TransferHistoryCollector>.Instance)
            { Clock = clock.Object };
            await collector.CollectAsync(default);

            // The same native endpoint now has a different configured spelling after a file reload.
            WriteConfig(currentName);
            config.Apply(loader.Load(persistMigrations: false), 1);
            config.TorrentClients.Keys.ToArray().Should().Contain(currentName).And.NotContain(originalName);
            TransferHistoryApi.EndpointBinding(config.GetTorrentClient(currentName)!).Should().Be(binding);
            rate = 456;
            now = Now.AddSeconds(20);
            await collector.CollectAsync(default);
            now = Now.AddMinutes(1);
            await collector.CollectAsync(default);
            client.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));

            using var check = provider.CreateScope();
            var saved = check.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
            var rows = await saved.TransferSamples.AsNoTracking().ToListAsync();
            rows.Where(s => s.EndpointBinding == binding && s.Minute == minute
                && s.ClientInstance.Equals(currentName, StringComparison.OrdinalIgnoreCase)).Should().ContainSingle()
                .Which.ClientInstance.Should().Be(originalName);
            rows.Where(s => s.EndpointBinding == binding && s.Minute == minute + 1
                && s.ClientInstance.Equals(currentName, StringComparison.OrdinalIgnoreCase)).Should().ContainSingle()
                .Which.ClientInstance.Should().Be(currentName);
            // No destructive deduplication: both historical spellings remain available on disk.
            rows.Where(s => s.EndpointBinding == binding && s.Minute == minute - 1
                && s.ClientInstance.Equals(currentName, StringComparison.OrdinalIgnoreCase)).Should().HaveCount(2);

            var clients = config.GetAllTorrentClients().ToDictionary(pair => pair.Key, pair => TransferHistoryApi.EndpointBinding(pair.Value));
            var hour = await TransferHistoryApi.QueryAsync(saved, clients, "1h", Now.AddMinutes(2));
            hour.Series.Select(s => s.Instance).Should().Contain(currentName).And.NotContain(originalName);
            var chart = hour.Series.Single(s => s.Instance == currentName).Points.Where(p => p.Samples > 0).ToArray();
            chart.Select(p => p.DownloadRate).Should().Equal(15, 30, 123, 456);
            chart.Select(p => p.UploadRate).Should().Equal(2, 4, 5, 5);
            chart.Should().OnlyContain(p => p.Samples == 1 && p.ExpectedSamples == 1);
            hour.Series.Single(s => s.Instance == distinctName).Points.Where(p => p.Samples > 0)
                .Should().ContainSingle().Which.DownloadRate.Should().Be(80);
            hour.Series.Single(s => s.Instance == "other-endpoint").Points.Where(p => p.Samples > 0)
                .Should().ContainSingle().Which.DownloadRate.Should().Be(90);
            var week = await TransferHistoryApi.QueryAsync(saved, clients, "7d", Now.AddMinutes(30));
            var weekPoints = week.Series.Single(s => s.Instance == currentName).Points;
            weekPoints[^2].DownloadRate.Should().Be(22.5);
            weekPoints[^2].Samples.Should().Be(2);
            weekPoints[^1].DownloadRate.Should().Be(289.5);
            weekPoints[^1].Samples.Should().Be(2);
            weekPoints[^1].ExpectedSamples.Should().Be(30);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Collector_DoesNotPublishObservationAfterClientRename()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["before"] = new() { Host = "fixture" };
        var renamed = new TorrentarrConfig();
        renamed.TorrentClients["after"] = new() { Host = "fixture" };
        var old = new Mock<ITorrentClient>();
        old.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            config.Apply(renamed, 1);
            return new TorrentTransferRecord { DownloadSpeed = 123, UploadSpeed = 45 };
        });
        var current = new Mock<ITorrentClient>();
        current.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TorrentTransferRecord { DownloadSpeed = 456, UploadSpeed = 78 });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("before")).Returns(old.Object);
        registry.Setup(r => r.GetClient("after")).Returns(current.Object);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance);
        await collector.CollectAsync(default);
        await collector.CollectAsync(default);
        using var check = provider.CreateScope();
        var saved = await check.ServiceProvider.GetRequiredService<TorrentarrDbContext>().TransferSamples.ToListAsync();
        saved.Should().ContainSingle();
        saved[0].ClientInstance.Should().Be("after");
        saved[0].DownloadRate.Should().Be(456);
    }

    [Fact]
    public async Task Collector_UsesIndependentClientIntervalsAndAppliesChangesLive()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["fast"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 10 };
        config.TorrentClients["slow"] = new() { Host = "fixture", TorrentScanIntervalSeconds = 60 };
        var fast = new Mock<ITorrentClient>();
        var slow = new Mock<ITorrentClient>();
        foreach (var client in new[] { fast, slow })
            client.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TorrentTransferRecord { DownloadSpeed = 0, UploadSpeed = 0 });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("fast")).Returns(fast.Object);
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance);
        var clock = new Mock<TimeProvider>();
        var now = Now;
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        collector.Clock = clock.Object;
        await collector.CollectAsync(default);
        now = Now.AddSeconds(10);
        await collector.CollectAsync(default);
        fast.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        slow.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Once);
        config.TorrentClients["slow"].TorrentScanIntervalSeconds = 10;
        now = Now.AddSeconds(11);
        await collector.CollectAsync(default);
        slow.Verify(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Collector_PollsHealthyClientsWithoutWaitingBehindTimeout()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection));
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();

        var config = new TorrentarrConfig();
        config.TorrentClients["slow"] = new() { Host = "fixture" };
        config.TorrentClients["healthy"] = new() { Host = "fixture" };
        var slow = new Mock<ITorrentClient>();
        slow.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return null;
            });
        var healthy = new Mock<ITorrentClient>();
        var healthyPolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        healthy.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                healthyPolled.SetResult();
                return new TorrentTransferRecord { DownloadSpeed = 123, UploadSpeed = 45 };
            });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("slow")).Returns(slow.Object);
        registry.Setup(r => r.GetClient("healthy")).Returns(healthy.Object);
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(Now);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance)
        { Clock = clock.Object };

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var collection = collector.CollectAsync(cancellation.Token);
        await healthyPolled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await collection;

        using var check = provider.CreateScope();
        var sample = await check.ServiceProvider.GetRequiredService<TorrentarrDbContext>().TransferSamples.SingleAsync();
        sample.ClientInstance.Should().Be("healthy");
        sample.Minute.Should().Be(Now.ToUnixTimeSeconds() / 60);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(120)]
    public async Task Collector_SlowScanIntervalsStillFillCompletedBuckets(int interval)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var provider = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection))
            .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        db.Database.EnsureCreated();
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Host = "fixture", TorrentScanIntervalSeconds = interval };
        var now = Now;
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(() => now);
        var client = new Mock<ITorrentClient>();
        client.Setup(c => c.GetTransferInfoAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            now = now.AddSeconds(2);
            return now < Now.AddMinutes(5).AddSeconds(2) ? new TorrentTransferRecord { DownloadSpeed = 42 } : null;
        });
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("one")).Returns(client.Object);
        var collector = new TransferHistoryCollector(provider.GetRequiredService<IServiceScopeFactory>(), config, registry.Object,
            NullLogger<TransferHistoryCollector>.Instance)
        { Clock = clock.Object };

        for (var minute = 0; minute < 10; minute++)
        {
            now = Now.AddMinutes(minute).AddSeconds(59);
            await collector.CollectAsync(default);
        }

        var history = await TransferHistoryApi.QueryAsync(db, FixtureBindings("one"), "24h", Now.AddMinutes(10));
        var points = history.Series.Single().Points;
        points[^2].Samples.Should().Be(5);
        points[^2].DownloadRate.Should().Be(42);
        points[^1].Samples.Should().Be(0);
        points[^1].DownloadRate.Should().BeNull();
    }

    [Fact]
    public async Task MigrationPreservesUnboundHistoryWithoutAttributingItToCurrentEndpoint()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        var minute = Now.ToUnixTimeSeconds() / 60 - 1;
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_transfer_samples");
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE torrentarr_transfer_samples (
                ClientInstance TEXT NOT NULL, Minute INTEGER NOT NULL, DownloadRate INTEGER NOT NULL, UploadRate INTEGER NOT NULL,
                PRIMARY KEY (ClientInstance, Minute)
            );
            """);
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_transfer_samples (rowid, ClientInstance, Minute, DownloadRate, UploadRate) VALUES (123, 'one', {minute}, 999, 0)");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var legacy = await db.TransferSamples.AsNoTracking().SingleAsync();
        legacy.EndpointBinding.Should().BeEmpty();
        legacy.DownloadRate.Should().Be(999);
        db.Database.SqlQueryRaw<long>("SELECT rowid AS Value FROM torrentarr_transfer_samples").Single().Should().Be(123);
        db.TransferSamples.Add(new() { ClientInstance = "one", EndpointBinding = FixtureBinding, Minute = minute, DownloadRate = 42 });
        await db.SaveChangesAsync();
        (await db.TransferSamples.CountAsync()).Should().Be(2);
        var result = await TransferHistoryApi.QueryAsync(db, FixtureBindings("one"), "1h", Now);
        result.Series.Single().Points.Last().DownloadRate.Should().Be(42);
        result.Series.Single().Points.Last().Samples.Should().Be(1);
    }

    [Fact]
    public void Migration_CreatesHistoryTableOnExistingDatabaseAndIsRepeatable()
    {
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_transfer_samples");
        ManualSqliteMigrations.Apply(db);
        db.TransferSamples.Add(new() { ClientInstance = "one", Minute = 123 });
        db.SaveChanges();
        ManualSqliteMigrations.Apply(db);
        db.TransferSamples.Single().Minute.Should().Be(123);
    }
}
