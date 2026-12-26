using System.Data.Common;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class TagAssignmentDispatchTests
{
    [Theory]
    [InlineData("tracker", "readded", false)]
    [InlineData("tracker", "rule-lost", false)]
    [InlineData("tracker", "unchanged", true)]
    [InlineData("tracker-remove-and-tag", "unchanged", true)]
    [InlineData("tracker-remove-and-tag", "readded", false)]
    [InlineData("tracker-mixed", "unchanged", true)]
    [InlineData("tracker-mixed", "readded", false)]
    [InlineData("seeding", "readded", false)]
    [InlineData("seeding", "ratio-drop", false)]
    [InlineData("seeding", "unchanged", true)]
    [InlineData("processor-seeding-add", "readded", false)]
    [InlineData("processor-seeding-add", "hnr-change", false)]
    [InlineData("processor-seeding-add", "unchanged", true)]
    [InlineData("processor-seeding-remove", "ignored", false)]
    [InlineData("processor-seeding-remove", "hnr-change", false)]
    [InlineData("processor-seeding-remove", "unchanged", true)]
    [InlineData("processor-stalled-add", "readded", false)]
    [InlineData("processor-stalled-add", "free-space", false)]
    [InlineData("processor-stalled-add", "unchanged", true)]
    [InlineData("processor-stalled-remove", "category", false)]
    [InlineData("processor-stalled-remove", "unchanged", true)]
    public async Task RoutineTagDispatchRevalidatesAfterSqliteWriterWait(string operation, string change, bool allowed)
    {
        var root = Directory.CreateTempSubdirectory("torrentarr-tag-dispatch-");
        try
        {
            var cs = $"Data Source={Path.Combine(root.FullName, "tags.db")};Pooling=False;Default Timeout=10";
            var claim = new ClaimObserver();
            var plain = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(cs).Options;
            await using var reviewDb = new TorrentarrDbContext(plain);
            await reviewDb.Database.EnsureCreatedAsync();
            var tagOptions = new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(cs).AddInterceptors(claim).Options;
            using var services = new ServiceCollection().AddScoped(_ => new TorrentarrDbContext(tagOptions)).BuildServiceProvider();
            await using var serviceDb = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var original = new TorrentInfo
            {
                ClientInstanceId = "one",
                Hash = "shared",
                Category = "movies",
                SavePath = "/downloads",
                ContentPath = "/downloads/movie",
                AddedOn = now - 60,
                LastActivity = now - 10,
                State = "uploading",
                Progress = 1,
                AmountLeft = 0,
                IsPrivate = false,
                Ratio = 2,
                SeedingTime = 3600,
                Uploaded = 8,
                Downloaded = 4,
                SuperSeeding = false,
                Tags = "user-tag"
            };
            if (operation == "processor-stalled-add") { original.State = "stalledDL"; original.Progress = .5; original.AmountLeft = 2; }
            if (operation == "processor-stalled-remove") original.Tags += "," + TorrentTags.AllowedStalled;
            if (operation == "processor-seeding-remove") original.Tags += "," + TorrentTags.AllowedSeeding;
            var current = original;
            var trackerPresent = true;
            var shouldRemove = operation == "processor-seeding-remove";
            using var raw = new TagTransport(() => Volatile.Read(ref current), () => Volatile.Read(ref trackerPresent),
                () => Volatile.Write(ref trackerPresent, false));
            using var registered = new RegisteredTorrentClient(raw, scopes: services.GetRequiredService<IServiceScopeFactory>());
            original.EndpointBinding = registered.EndpointBinding;
            current = raw.Snapshot();
            var config = new TorrentarrConfig();
            config.Settings.Tagless = false;
            config.TorrentClients["one"] = new() { Host = "fixture" };
            config.ArrInstances["Radarr"] = new() { Category = "movies", Type = "radarr" };
            config.Settings.CategorySeedingRules = [new() { Category = "movies", MinimumRatio = 1 }];
            if (operation.StartsWith("tracker", StringComparison.Ordinal))
                config.TorrentClients["one"].Trackers = [new()
                {
                    Uri = "tracker.example", RemoveIfExists = operation == "tracker-remove-and-tag",
                    AddTags = operation == "tracker-mixed" ? ["ordinary", "torrentarr-custom"] : ["torrentarr-custom"]
                }];
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("one")).Returns(registered);
            registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["one"] = registered });
            var realSeeding = new SeedingService(NullLogger<SeedingService>.Instance, serviceDb, config, registry.Object);
            var seeding = new Mock<ISeedingService>();
            seeding.Setup(s => s.ShouldRemoveTorrentAsync(It.IsAny<TorrentInfo>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Volatile.Read(ref shouldRemove));
            var processor = new TorrentProcessor(NullLogger<TorrentProcessor>.Instance, registry.Object, serviceDb, config,
                new TorrentCacheService(NullLogger<TorrentCacheService>.Instance), new(), seedingService: seeding.Object);

            await using var blocker = new SqliteConnection(cs);
            await blocker.OpenAsync();
            using var transaction = blocker.BeginTransaction(deferred: false);
            // SQLite performs async commands synchronously; do not queue its blocked writer on the test thread pool.
            var task = Task.Factory.StartNew(async () =>
            {
                if (operation.StartsWith("tracker", StringComparison.Ordinal)) await realSeeding.ApplyTrackerActionsForTorrentAsync(original);
                else if (operation == "seeding") await realSeeding.UpdateSeedingTagsAsync("movies");
                else if (operation.StartsWith("processor-seeding", StringComparison.Ordinal))
                    await (Task)typeof(TorrentProcessor).GetMethod("ResolveLeaveAloneAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(processor, [original, TorrentState.Uploading, config.ArrInstances["Radarr"], CancellationToken.None])!;
                else
                    await (Task)typeof(TorrentProcessor).GetMethod("StalledCheckAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                        .Invoke(processor, [original, operation == "processor-stalled-add" ? TorrentState.StalledDownloading : TorrentState.Uploading,
                            config.ArrInstances["Radarr"], -1, 0, false, now, CancellationToken.None])!;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
            var previouslyAdmitted = operation == "tracker-mixed" ? 1 : 0;
            try
            {
                await Task.WhenAny(claim.Started.Task, task).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(claim.Started.Task.IsCompletedSuccessfully, "The operation finished before attempting its durable tag claim.");
                await Task.Delay(100);
                Assert.False(task.IsCompleted);
                Assert.Equal(previouslyAdmitted, raw.Mutations);
                if (operation == "tracker-remove-and-tag") Assert.False(Volatile.Read(ref trackerPresent));
                var replacement = raw.Snapshot();
                switch (change)
                {
                    case "readded": replacement.AddedOn++; break;
                    case "ignored": replacement.Tags = TorrentTags.Ignored; break;
                    case "ratio-drop": replacement.Ratio = .5; break;
                    case "free-space": replacement.Tags = TorrentTags.FreeSpacePaused; break;
                    case "category": replacement.Category = "other"; break;
                    case "rule-lost": Volatile.Write(ref trackerPresent, false); break;
                    case "hnr-change": Volatile.Write(ref shouldRemove, !shouldRemove); break;
                }
                Volatile.Write(ref current, replacement);
            }
            finally
            {
                transaction.Rollback();
                await task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            Assert.Equal(previouslyAdmitted + (allowed ? 1 : 0), raw.Mutations);
            var row = Assert.Single(await reviewDb.MaintenanceState.AsNoTracking().ToListAsync());
            var receipt = JsonConvert.DeserializeObject<TagAssignmentCommands.Receipt>(row.Data)!;
            Assert.Equal(allowed ? "confirmed" : "not-dispatched", receipt.Stage);
            if (operation == "tracker-mixed") Assert.Contains("ordinary", TorrentTags.Split(current.Tags));
            if (change is not ("ignored" or "free-space")) Assert.Contains("user-tag", TorrentTags.Split(current.Tags));
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class ClaimObserver : DbCommandInterceptor
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO torrentarr_maintenance_state", StringComparison.OrdinalIgnoreCase))
                Started.TrySetResult();
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class TagTransport(Func<TorrentInfo> current, Func<bool> trackerPresent, Action removeTracker)
        : QBittorrentClient("127.0.0.1", 1, "fixture", "fixture", instanceId: "one"), ITorrentClient
    {
        public int Mutations { get; private set; }
        internal TorrentInfo Snapshot()
        {
            var torrent = current();
            var clone = JsonConvert.DeserializeObject<TorrentInfo>(JsonConvert.SerializeObject(torrent))!;
            clone.ClientInstanceId = torrent.ClientInstanceId;
            clone.EndpointBinding = torrent.EndpointBinding;
            return clone;
        }
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default) => Task.FromResult<TorrentInfo?>(Snapshot());
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null, CancellationToken cancellationToken = default)
            => Task.FromResult<List<TorrentInfo>>([Snapshot()]);
        Task<List<TorrentTracker>> ITorrentClient.GetTorrentTrackersAsync(string hash, CancellationToken ct) => Task.FromResult<List<TorrentTracker>>(
            trackerPresent() ? [new() { Url = "https://tracker.example/announce", Status = 2 }] : []);
        Task<bool> ITorrentClient.RemoveTrackersAsync(string hash, List<string> urls, CancellationToken ct)
        {
            removeTracker();
            return Task.FromResult(true);
        }
        Task<List<string>> ITorrentClient.GetTagsAsync(CancellationToken ct) => Task.FromResult<List<string>>([TorrentTags.AllowedSeeding, TorrentTags.AllowedStalled, "torrentarr-custom"]);
        Task<bool> ITorrentClient.AddTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct)
        {
            Mutations++;
            var torrent = current();
            torrent.Tags = string.Join(",", TorrentTags.Split(torrent.Tags).Concat(tags).Distinct(StringComparer.Ordinal));
            return Task.FromResult(true);
        }
        Task<bool> ITorrentClient.RemoveTagsAsync(List<string> hashes, List<string> tags, CancellationToken ct)
        {
            Mutations++;
            var torrent = current();
            torrent.Tags = string.Join(",", TorrentTags.Split(torrent.Tags).Except(tags, StringComparer.Ordinal));
            return Task.FromResult(true);
        }
    }
}
