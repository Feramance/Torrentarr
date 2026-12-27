using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using Moq;
using Torrentarr.Core.Interfaces;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Services;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

[CollectionDefinition(nameof(ConfigReloaderTests), DisableParallelization = true)]
public sealed class ConfigReloaderTestsCollection;

/// <summary>
/// Tests for ConfigReloader.
/// Each test uses a dedicated temp directory so tests are isolated from each
/// other and from the developer's real config file.  The TORRENTARR_CONFIG
/// environment variable is saved/restored around each test.
/// </summary>
[Collection(nameof(ConfigReloaderTests))]
public sealed class ConfigReloaderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;
    private readonly string? _originalEnvVar;

    public ConfigReloaderTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"torrentarr-cfg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.toml");

        // Snapshot original env var so we can restore it in Dispose
        _originalEnvVar = Environment.GetEnvironmentVariable("TORRENTARR_CONFIG");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(
            "TORRENTARR_CONFIG", _originalEnvVar);

        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    /// <summary>
    /// Sets TORRENTARR_CONFIG and constructs a ConfigReloader so its
    /// constructor sees the env var value.
    /// </summary>
    private ConfigReloader CreateReloader(string envPath)
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", envPath);
        return new ConfigReloader(NullLogger<ConfigReloader>.Instance);
    }

    // Minimal TOML that ConfigurationLoader.Load() accepts without error.
    private const string MinimalToml = "[Settings]\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaseOnlyTomlEditPreservesArrProfileRecoveryIdentity(bool restart)
    {
        using var listener = LoopbackHttpListener.Start(out var port);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var loader = new ConfigurationLoader(_configPath);
        var original = new TorrentarrConfig();
        const string oldName = "Radarr-Movies", editedName = "radarr-movies";
        original.ArrInstances[oldName] = new()
        {
            Type = "radarr",
            URI = $"http://127.0.0.1:{port}",
            APIKey = "fixture",
            Category = "movies",
            Search = new() { ForceResetTempProfiles = true, ProfileSwitchRetryAttempts = 1 }
        };
        loader.SaveConfig(original);
        var live = loader.Load();
        using (var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, live, loader))
        {
            host.Apply(live).Should().BeTrue();
            File.WriteAllText(_configPath, File.ReadAllText(_configPath).Replace(oldName, editedName, StringComparison.Ordinal)
                .Replace("fixture", "fixture-new", StringComparison.Ordinal));
            loader.Load().ArrInstances.Keys.Should().Contain(editedName);
            if (!restart) host.ReloadConfig().Should().BeTrue();
        }
        if (restart)
        {
            live = loader.Load();
            ArrIdentityPersistence.RestorePublishedSpelling(live, loader.ConfigPath).Should().BeNull();
            live.ArrInstances.Keys.Should().Contain(oldName);
            using var restarted = new ConfigReloader(NullLogger<ConfigReloader>.Instance, live, loader);
            restarted.Apply(live).Should().BeTrue();
        }
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(timeout.Token);
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync(timeout.Token);
        db.Movies.Add(new()
        {
            EntryId = 41,
            ArrId = 41,
            ArrInstance = oldName,
            OriginalProfileId = 7,
            ProfileRecoveryBinding = QualityProfileSwitcherService.BindingPrefix(original.ArrInstances[oldName]) + 41,
            CurrentProfileId = 99,
            QualityProfileId = 99,
            QualityProfileName = "Temporary",
            Searched = true
        });
        await db.SaveChangesAsync(timeout.Token);
        var active = live.ArrInstances.Single();
        active.Value.APIKey.Should().Be("fixture-new", "only identity spelling is retained from the publication");
        var service = new QualityProfileSwitcherService(NullLogger<QualityProfileSwitcherService>.Instance, db, new DatabaseRestartCoordinator());
        var restoring = service.ForceResetAllTempProfilesAsync(active.Key, active.Value, timeout.Token);
        var restored = false;
        while (!restoring.IsCompleted)
        {
            var next = listener.GetContextAsync();
            if (await Task.WhenAny(next, restoring).WaitAsync(timeout.Token) == restoring) break;
            var context = await next;
            context.Request.Headers["X-Api-Key"].Should().Be("fixture-new");
            string body;
            if (context.Request.Url!.AbsolutePath == "/api/v3/qualityprofile") body = """[{"id":7,"name":"Original"}]""";
            else
            {
                context.Request.Url.AbsolutePath.Should().Be("/api/v3/movie/41");
                if (context.Request.HttpMethod == "PUT")
                {
                    using var reader = new StreamReader(context.Request.InputStream);
                    Newtonsoft.Json.Linq.JObject.Parse(await reader.ReadToEndAsync(timeout.Token)).Value<int>("qualityProfileId").Should().Be(7);
                    restored = true;
                }
                body = """{"id":41,"tmdbId":41,"title":"dummy","qualityProfileId":99}""";
            }
            var bytes = System.Text.Encoding.UTF8.GetBytes(body);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, timeout.Token);
            context.Response.Close();
        }
        await restoring;
        restored.Should().BeTrue("case-only edits must not strand the stored original profile");
        var row = await db.Movies.AsNoTracking().SingleAsync(timeout.Token);
        row.ArrInstance.Should().Be(oldName);
        row.OriginalProfileId.Should().BeNull();
        row.CurrentProfileId.Should().Be(7);
        active.Key.Should().Be(oldName);
        loader.Load().ArrInstances.Keys.Should().Contain(editedName, "the raw user edit must not be rewritten");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecasingAnArrAndChangingEndpointDoesNotAdoptItsHistory(bool restart)
    {
        var loader = new ConfigurationLoader(_configPath);
        var original = new TorrentarrConfig();
        original.ArrInstances["Radarr-Movies"] = new() { Type = "radarr", URI = "http://first.example", Category = "movies" };
        loader.SaveConfig(original);
        var live = loader.Load();
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, live, loader);
        host.Apply(live).Should().BeTrue();
        var published = File.ReadAllText(host.SnapshotPath);
        File.WriteAllText(_configPath, File.ReadAllText(_configPath).Replace("Radarr-Movies", "radarr-movies", StringComparison.Ordinal)
            .Replace("http://first.example", "http://second.example", StringComparison.Ordinal));
        if (restart)
        {
            var candidate = loader.Load();
            ArrIdentityPersistence.RestorePublishedSpelling(candidate, loader.ConfigPath).Should().Contain("spelling and endpoint");
            candidate.ArrInstances.Keys.Should().Contain("radarr-movies");
        }
        else
        {
            host.ReloadConfig().Should().BeFalse();
            host.GetStatus().Error.Should().Contain("spelling and endpoint");
            live.ArrInstances.Keys.Should().Contain("Radarr-Movies");
        }
        File.ReadAllText(host.SnapshotPath).Should().Be(published);
    }

    [Theory]
    [InlineData("Radarr-Movies", "radarr")]
    [InlineData("Sonarr-TV", "sonarr")]
    [InlineData("Lidarr-Music", "lidarr")]
    [InlineData("Readarr-Books", "readarr")]
    public async Task LegacyCategoryCatalogRowsDoNotPreventStartup(string name, string type)
    {
        var category = name.ToLowerInvariant();
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        switch (type)
        {
            case "radarr":
                db.Movies.Add(new() { ArrInstance = category, ArrId = 41 });
                db.MovieQueue.Add(new() { ArrInstance = category, QueueId = 42 });
                break;
            case "sonarr":
                db.Series.Add(new() { ArrInstance = category, ArrId = 41 });
                db.Episodes.Add(new() { ArrInstance = category, ArrId = 42 });
                db.EpisodeQueue.Add(new() { ArrInstance = category, QueueId = 43 });
                break;
            case "lidarr":
                db.Artists.Add(new() { ArrInstance = category, ArrId = 41 });
                db.Albums.Add(new() { ArrInstance = category, ArrId = 42 });
                db.Tracks.Add(new() { ArrInstance = category, ArrId = 43 });
                db.AlbumQueue.Add(new() { ArrInstance = category, QueueId = 44 });
                break;
            case "readarr":
                db.Authors.Add(new() { ArrInstance = category, ArrId = 41 });
                db.Books.Add(new() { ArrInstance = category, ArrId = 42 });
                db.BookQueue.Add(new() { ArrInstance = category, QueueId = 43 });
                break;
        }
        db.TorrentLibrary.Add(new() { Hash = "fixture", QbitInstance = "fixture", ArrInstance = category, Category = category, Imported = true });
        db.FilesQueued.Add(new() { ArrInstance = category, FileId = 1 });
        await db.SaveChangesAsync();
        var loader = new ConfigurationLoader(_configPath);
        var config = new TorrentarrConfig();
        config.ArrInstances[name] = new() { Type = type, URI = "http://fixture.example", Category = category };
        loader.SaveConfig(config);
        var loaded = loader.Load();
        ArrCatalogIdentity.QueryKeys(loaded, name).Should().Equal(name, category);
        ArrIdentityPersistence.EnsureSafe(db, loaded);
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, loaded, loader,
            scopes: services.GetRequiredService<IServiceScopeFactory>());
        reloader.ReloadConfig().Should().BeTrue();
        loaded.ArrInstances.Keys.Should().ContainSingle().Which.Should().Be(name);
        var legacy = await db.TorrentLibrary.AsNoTracking().SingleAsync();
        legacy.ArrInstance.Should().Be(category);
        legacy.Imported.Should().BeTrue();
        legacy.ClientEndpointBinding.Should().BeNull();
        (await db.FilesQueued.AsNoTracking().SingleAsync()).ArrInstance.Should().Be(category);
        File.Exists(reloader.SnapshotPath).Should().BeTrue();
    }

    [Theory]
    [InlineData("unconfigured-category")]
    [InlineData("different-exact-case")]
    [InlineData("ambiguous-category")]
    [InlineData("section-name-category-collision")]
    [InlineData("wrong-arr-type")]
    [InlineData("profile-binding")]
    [InlineData("original-profile")]
    [InlineData("child-profile")]
    [InlineData("client-binding")]
    [InlineData("arr-binding")]
    [InlineData("incarnation")]
    [InlineData("client-category")]
    [InlineData("other-category")]
    [InlineData("pending-import")]
    [InlineData("pending-delete")]
    [InlineData("import-receipt")]
    [InlineData("stalled-receipt")]
    [InlineData("search-receipt")]
    [InlineData("search-retry")]
    [InlineData("activity")]
    public async Task LegacyCategoryExemptionDoesNotHideUncertainIdentity(string state)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        const string canonical = "Readarr-Books", category = "readarr-books";
        var config = new TorrentarrConfig();
        config.ArrInstances[canonical] = new() { Type = "readarr", URI = "http://fixture.example", Category = category };
        db.Books.Add(new() { ArrInstance = category, ArrId = 41 }); // A legitimate row cannot mask another unsafe row with the same spelling.
        var library = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary { Hash = "fixture", QbitInstance = "fixture", ArrInstance = category, Category = category };
        switch (state)
        {
            case "unconfigured-category": config.ArrInstances[canonical].Category = "books"; break;
            case "different-exact-case": db.Books.Add(new() { ArrInstance = "READARR-BOOKS", ArrId = 42 }); break;
            case "ambiguous-category": config.ArrInstances["Readarr-Other"] = new() { Type = "readarr", Category = category, URI = "http://other.example" }; break;
            case "section-name-category-collision":
                config.ArrInstances[canonical].Category = "books";
                config.ArrInstances["Readarr-Other"] = new() { Type = "readarr", Category = category, URI = "http://other.example" };
                break;
            case "wrong-arr-type": db.Movies.Add(new() { ArrInstance = category, ArrId = 42 }); break;
            case "profile-binding": db.Authors.Add(new() { ArrInstance = category, ArrId = 42, ProfileRecoveryBinding = "readarr:fixture:identity" }); break;
            case "original-profile": db.Authors.Add(new() { ArrInstance = category, ArrId = 42, OriginalProfileId = 7 }); break;
            case "child-profile": db.Books.Add(new() { ArrInstance = category, ArrId = 42, OriginalProfileId = 7 }); break;
            case "client-binding": library.ClientEndpointBinding = new string('A', 64); db.TorrentLibrary.Add(library); break;
            case "arr-binding": library.ArrServerBinding = "fixture:readarr"; db.TorrentLibrary.Add(library); break;
            case "incarnation": library.TorrentAddedOn = 1; db.TorrentLibrary.Add(library); break;
            case "client-category": library.ClientCategory = category; db.TorrentLibrary.Add(library); break;
            case "other-category": library.Category = "unrelated"; db.TorrentLibrary.Add(library); break;
            case "pending-import": library.ImportSubmittedAt = 1; db.TorrentLibrary.Add(library); break;
            case "pending-delete": library.AutoDeletePendingAddedOn = 1; db.TorrentLibrary.Add(library); break;
            case "import-receipt": db.MaintenanceState.Add(new() { Key = "CLIENT|HASH|import-plan", Data = """{"Instance":"readarr-books"}""" }); break;
            case "stalled-receipt": db.MaintenanceState.Add(new() { Key = "CLIENT|HASH|stalled-queue", Data = """{"Arr":"readarr-books"}""" }); break;
            case "search-receipt": db.MaintenanceState.Add(new() { Key = "OTHER-ARR-SEARCH|fixture", Data = """{"Instance":"readarr-books"}""" }); break;
            case "search-retry": db.SonarrSearchRetries.Add(new() { ArrInstance = category, DownloadId = "fixture" }); break;
            case "activity": db.ArrActivityOperations.Add(new() { Instance = category, CommandId = 1 }); break;
        }
        await db.SaveChangesAsync();
        ArrIdentityPersistence.Error(db, config).Should().Contain("historical state under a different exact spelling");
        var verify = () => ArrIdentityPersistence.EnsureSafe(db, config);
        verify.Should().Throw<InvalidDataException>();
        (await db.Books.AsNoTracking().SingleAsync(book => book.ArrId == 41)).ArrInstance.Should().Be(category);
        if (state == "ambiguous-category") return; // Config validation independently rejects the duplicate owner.
        var loader = new ConfigurationLoader(_configPath);
        loader.SaveConfig(config);
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, new TorrentarrConfig(), loader,
            scopes: services.GetRequiredService<IServiceScopeFactory>());
        reloader.ReloadConfig().Should().BeFalse();
        reloader.GetStatus().Error.Should().Contain("historical state under a different exact spelling");
        File.Exists(reloader.SnapshotPath).Should().BeFalse();
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("receipt")]
    public async Task MissingPublishedIdentityNeverAdoptsUnknownHistoricalCase(string state)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Torrentarr.Infrastructure.Database.TorrentarrDbContext>().UseSqlite(connection).Options;
        await using var db = new Torrentarr.Infrastructure.Database.TorrentarrDbContext(options);
        await db.Database.EnsureCreatedAsync();
        const string historical = "Radarr-Movies";
        if (state == "catalog") db.Movies.Add(new() { EntryId = 41, ArrId = 41, ArrInstance = historical, OriginalProfileId = 7 });
        else db.MaintenanceState.Add(new() { Key = "CLIENT|HASH|import-plan", Data = """{"Instance":"Radarr-Movies"}""" });
        await db.SaveChangesAsync();
        var loader = new ConfigurationLoader(_configPath);
        var candidate = new TorrentarrConfig();
        candidate.ArrInstances["radarr-movies"] = new() { Type = "radarr", URI = "http://other.example", Category = "movies" };
        loader.SaveConfig(candidate);
        var loaded = loader.Load();
        ArrIdentityPersistence.RestorePublishedSpelling(loaded, loader.ConfigPath).Should().BeNull();
        ArrIdentityPersistence.Error(db, loaded).Should().Contain("historical state under a different exact spelling");
        var verify = () => ArrIdentityPersistence.EnsureSafe(db, loaded);
        verify.Should().Throw<InvalidDataException>();
        using var services = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, new TorrentarrConfig(), loader,
            scopes: services.GetRequiredService<IServiceScopeFactory>());
        reloader.ReloadConfig().Should().BeFalse();
        reloader.GetStatus().Error.Should().Contain("historical state under a different exact spelling");
        File.Exists(reloader.SnapshotPath).Should().BeFalse();
        loaded.ArrInstances = new() { [historical] = loaded.ArrInstances["radarr-movies"] };
        ArrIdentityPersistence.Error(db, loaded).Should().BeNull();
        if (state == "catalog") (await db.Movies.SingleAsync()).OriginalProfileId.Should().Be(7);
        else (await db.MaintenanceState.SingleAsync()).Data.Should().Be("""{"Instance":"Radarr-Movies"}""");
    }

    [Fact]
    public void Publication_InvalidatesPinnedOperationWithoutChangingItsSnapshot()
    {
        var config = new TorrentarrConfig();
        config.Apply(new TorrentarrConfig { Settings = new() { LoopSleepTimer = 5 } }, 1);
        using (config.BeginOperation())
        {
            var changed = config.GetConfigurationChangedToken();
            config.Apply(new TorrentarrConfig { Settings = new() { LoopSleepTimer = 30 } }, 2);
            changed.IsCancellationRequested.Should().BeTrue();
            config.Revision.Should().Be(1);
            config.Settings.LoopSleepTimer.Should().Be(5);
        }
        config.Revision.Should().Be(2);
        config.Settings.LoopSleepTimer.Should().Be(30);
        config.GetConfigurationChangedToken().IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void SaveAndWorkerPublicationCanonicalizeLegacyMaintenanceEnablementWithoutChangingEffectivePolicy()
    {
        var loader = new ConfigurationLoader(_configPath);
        var candidate = new TorrentarrConfig();
        candidate.TorrentClients["fixture"] = new()
        {
            Host = "127.0.0.1",
            Maintenance = new()
            {
                Enabled = true,
                ErrorRecovery = new() { Enabled = true },
                Operations = new() { ["OrphanScan"] = new() { Enabled = false } }
            }
        };
        loader.SaveConfig(candidate);
        var original = candidate.TorrentClients["fixture"].Maintenance;
        original.Operations.Should().ContainSingle();
        var saved = loader.Load().TorrentClients["fixture"].Maintenance;
        var live = new TorrentarrConfig();
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, live, loader);
        host.Apply(candidate).Should().BeTrue();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, new TorrentarrConfig(), loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        var snapshot = Newtonsoft.Json.JsonConvert.DeserializeObject<ConfigurationSnapshot>(File.ReadAllText(host.SnapshotPath))!;
        var published = snapshot.Config.TorrentClients["fixture"].Maintenance;
        published.Operations.Should().BeEquivalentTo(saved.Operations);
        live.TorrentClients["fixture"].Maintenance.Operations.Should().BeEquivalentTo(saved.Operations);
        published.Operations["ErrorRecovery"].Enabled.Should().BeTrue();
        published.Operations["ErrorRecovery"].Schedule.Should().Be("*/5 * * * *");
        published.Operations["OrphanScan"].Enabled.Should().BeFalse();
        published.ErrorRecovery.Enabled.Should().BeFalse();
        saved.ErrorRecovery.Enabled.Should().BeFalse();
        original.ErrorRecovery.Enabled.Should().BeTrue();
        original.Operations.Should().ContainSingle();
    }

    [Fact]
    public void RuntimeProgressAndConnectionErrors_DoNotBlockPublication()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        reloader.ReloadConfig().Should().BeTrue();
        reloader.Acknowledge("runtime", 0, "client unavailable");
        reloader.Acknowledge("torrent-policy", 0);
        reloader.GetStatus().State.Should().Be("applied");
        reloader.GetStatus().Components["runtime"].Error.Should().Be("client unavailable");
    }

    private static TorrentarrConfig Copy(TorrentarrConfig config) =>
        Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(
            Newtonsoft.Json.JsonConvert.SerializeObject(config))!;

    [Fact]
    public void WorkerAdmission_RejectsStaleRevisionBeforeWorkerReloadAndReleasesLeaseOnDispatch()
    {
        var loader = new ConfigurationLoader(_configPath);
        var hostConfig = new TorrentarrConfig();
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, hostConfig, loader);
        host.Apply(hostConfig).Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (workerConfig.BeginOperation())
        {
            var dispatched = ConfigMutationGuard.AdmitAction<Task>(() => pending.Task);
            var candidate = Copy(hostConfig);
            candidate.Settings.LoopSleepTimer = 30;
            host.Apply(candidate).Should().BeTrue("the dispatched task must not retain the publication lease");
            dispatched.IsCompleted.Should().BeFalse();
            var called = false;
            Action stale = () => ConfigMutationGuard.AdmitAction(() => { called = true; });
            stale.Should().Throw<ConfigurationBusyException>();
            called.Should().BeFalse();
            pending.SetResult();
            worker.ReloadConfig().Should().BeTrue();
            workerConfig.GetConfigurationChangedToken().IsCancellationRequested.Should().BeTrue();
        }
        using (workerConfig.BeginOperation())
        {
            workerConfig.Settings.LoopSleepTimer.Should().Be(30);
            ConfigMutationGuard.AdmitAction(() => true).Should().BeTrue();
        }
    }

    [Fact]
    public void ArrIdentityWorkerSnapshotRejectsUnsafeNamesWithoutReplacingActiveConfiguration()
    {
        var loader = new ConfigurationLoader(_configPath);
        var hostConfig = new TorrentarrConfig();
        hostConfig.ArrInstances["Radarr"] = new() { URI = "http://fixture", Category = "movies" };
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, hostConfig, loader);
        host.Apply(hostConfig).Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        workerConfig.ArrInstances["Radarr"].Type.Should().Be("radarr");
        var revision = worker.Revision;

        var snapshot = Newtonsoft.Json.JsonConvert.DeserializeObject<ConfigurationSnapshot>(File.ReadAllText(host.SnapshotPath))!;
        snapshot.Config.ArrInstances["Radarr-x/../../active-config"] = new() { Type = "radarr", Category = "other" };
        File.WriteAllText(host.SnapshotPath, Newtonsoft.Json.JsonConvert.SerializeObject(snapshot with { Revision = revision + 1 }));

        worker.ReloadConfig().Should().BeFalse();
        worker.Revision.Should().Be(revision);
        workerConfig.ArrInstances.Keys.Should().ContainSingle().Which.Should().Be("Radarr");
    }

    [Fact]
    public void ScopedWorker_ContinuesForUnrelatedSearchPacingButRejectsItsOwnChangeBeforeDelivery()
    {
        var loader = new ConfigurationLoader(_configPath);
        var hostConfig = new TorrentarrConfig();
        hostConfig.ArrInstances["Radarr"] = new() { URI = "http://fixture", Category = "movies" };
        hostConfig.ArrInstances["Sonarr"] = new() { URI = "http://fixture-tv", Category = "tv" };
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, hostConfig, loader);
        host.Apply(hostConfig).Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        using (workerConfig.BeginOperation("Radarr"))
        {
            var token = workerConfig.GetConfigurationChangedToken();
            var candidate = Copy(hostConfig);
            candidate.ArrInstances["Sonarr"].Search.SearchLimit = 12;
            candidate.WebUI.Theme = "Light";
            host.Apply(candidate).Should().BeTrue();
            ConfigMutationGuard.AdmitAction(() => true).Should().BeTrue();
            worker.ReloadConfig().Should().BeTrue();
            token.IsCancellationRequested.Should().BeFalse();
            workerConfig.IsOperationCurrent().Should().BeTrue();
            candidate = Copy(hostConfig);
            candidate.ArrInstances["Radarr"].Search.SearchLimit = 7;
            host.Apply(candidate).Should().BeTrue();
            Action stale = () => ConfigMutationGuard.AdmitAction(() => { });
            stale.Should().Throw<ConfigurationBusyException>();
            worker.ReloadConfig().Should().BeTrue();
            token.IsCancellationRequested.Should().BeTrue();
            workerConfig.IsOperationCurrent().Should().BeFalse();
        }
        workerConfig.ArrInstances["Radarr"].Search.SearchLimit.Should().Be(7);
    }

    [Fact]
    public async Task WorkerWatcher_DeliversNewRevisionWhilePreviousOperationRemainsActive()
    {
        var loader = new ConfigurationLoader(_configPath);
        var hostConfig = new TorrentarrConfig();
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, hostConfig, loader);
        host.Apply(hostConfig).Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        var old = worker.Revision;
        var delivered = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        worker.ConfigReloaded += (_, args) =>
        {
            if (args.Success && args.Revision > old) delivered.TrySetResult(args.Revision);
        };
        await worker.StartAsync(default);
        try
        {
            using (workerConfig.BeginOperation())
            {
                var candidate = Copy(hostConfig);
                candidate.Settings.LoopSleepTimer = 30;
                host.Apply(candidate).Should().BeTrue();
                (await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(host.Revision);
                workerConfig.Revision.Should().Be(old);
                workerConfig.GetConfigurationChangedToken().IsCancellationRequested.Should().BeTrue();
            }
            workerConfig.Settings.LoopSleepTimer.Should().Be(30);
        }
        finally { await worker.StopAsync(default); }
    }

    [Fact]
    public async Task Admission_AllowsConcurrentReadersAndExcludesPublication()
    {
        var config = new TorrentarrConfig();
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, new ConfigurationLoader(_configPath));
        host.Apply(config).Should().BeTrue();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(async () =>
        {
            using var operation = config.BeginOperation();
            using var admission = ConfigMutationGuard.EnterActionAdmission();
            entered.TrySetResult();
            await release.Task;
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using (config.BeginOperation())
            using (ConfigMutationGuard.EnterActionAdmission())
            {
                Action publish = () => { using var lease = ConfigMutationGuard.EnterPublication(_configPath); };
                publish.Should().Throw<ConfigurationBusyException>();
            }
        }
        finally { release.TrySetResult(); await reader; }
        host.Apply(new TorrentarrConfig { Settings = new() { LoopSleepTimer = 30 } }).Should().BeTrue();
    }

    [Fact]
    public void SnapshotRoundTrip_UsesConfiguredListsInsteadOfAppendingDefaults()
    {
        var config = new TorrentarrConfig();
        config.Settings.PingURLS = ["fixture"];
        config.ArrInstances["Radarr"] = new() { URI = "http://fixture", Category = "movies" };
        config.ArrInstances["Radarr"].Torrent.FileExtensionAllowlist = [".mp4"];
        config.ArrInstances["Radarr"].Torrent.FolderExclusionRegex = [];
        var copy = Copy(config);
        copy.Settings.PingURLS.Should().Equal("fixture");
        copy.ArrInstances["Radarr"].Torrent.FileExtensionAllowlist.Should().Equal(".mp4");
        copy.ArrInstances["Radarr"].Torrent.FolderExclusionRegex.Should().BeEmpty();
        Newtonsoft.Json.JsonConvert.SerializeObject(copy).Should().Be(Newtonsoft.Json.JsonConvert.SerializeObject(config));
    }

    [Fact]
    public void ComponentRevision_RemainsInvalidAfterRelevantChangeIsReverted()
    {
        var original = new TorrentarrConfig();
        original.ArrInstances["Radarr"] = new() { URI = "http://fixture", Category = "movies" };
        var first = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(original), 1);
        var updated = Copy(original);
        updated.ArrInstances["Radarr"].Search.SearchLimit = 12;
        var second = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(updated), 2, first);
        var third = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(original), 3, second);
        third["Radarr"].Revision.Should().Be(3);
        third[string.Empty].Revision.Should().Be(1);
    }

    [Fact]
    public async Task Cycle_ReloadCancelsProcessingButPreservesDispatchedLifetime()
    {
        var config = new TorrentarrConfig();
        using var stop = new CancellationTokenSource();
        using var operation = config.BeginOperation();
        using var cycle = config.BeginCycle(stop.Token);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cycle.Token.Register(() => cancelled.TrySetResult());
        config.Apply(new TorrentarrConfig(), 1);
        cycle.ConfigurationChanged.IsCancellationRequested.Should().BeTrue();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cycle.Token.IsCancellationRequested.Should().BeTrue();
        ConfigMutationGuard.DispatchedActionToken(cycle.Token).IsCancellationRequested.Should().BeFalse();
        stop.Cancel();
        ConfigMutationGuard.DispatchedActionToken(cycle.Token).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void DispatchedActionToken_PreservesLifetimeButNotRevisionCancellation()
    {
        using var lifetime = new CancellationTokenSource();
        using var changed = new CancellationTokenSource();
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, changed.Token);
        using var dispatch = ConfigMutationGuard.PreserveDispatchedActions(cycle.Token, lifetime.Token);
        changed.Cancel();
        cycle.Token.IsCancellationRequested.Should().BeTrue();
        ConfigMutationGuard.DispatchedActionToken(cycle.Token).IsCancellationRequested.Should().BeFalse();
        lifetime.Cancel();
        ConfigMutationGuard.DispatchedActionToken(cycle.Token).IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ValidatedHeartbeats_AcknowledgeWorkerRevisionsWithoutResurrectingRemovedComponents()
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _configPath);
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr"] = new() { URI = "http://fixture", Category = "movies", Managed = true };
        using var reloader = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, new ConfigurationLoader(_configPath));
        reloader.Apply(config).Should().BeTrue();
        var revision = reloader.Revision;
        using var process = Process.GetCurrentProcess();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            _ => throw new InvalidOperationException(), reloader);
        var processes = (Dictionary<string, Process>)typeof(WorkerProcessSupervisor)
            .GetField("_processes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
        processes["Radarr"] = process;
        var paths = (Dictionary<string, string>)typeof(WorkerProcessSupervisor)
            .GetField("_statusFiles", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(supervisor)!;
        var path = paths["Radarr"] = Path.Combine(_tempDir, "heartbeat.json");
        async Task Heartbeat(int pid, long applied, long loaded = 0)
        {
            File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new Torrentarr.Core.Models.WorkerHeartbeat
            { Instance = "Radarr", Pid = pid, Heartbeat = DateTimeOffset.UtcNow, ConfigRevision = applied, LoadedConfigRevision = loaded }, Torrentarr.Core.Models.WorkerHeartbeat.JsonOptions));
            await supervisor.GetProcessStatusAsync();
        }
        await Heartbeat(process.Id + 1, revision);
        reloader.GetStatus().Components["worker:Radarr"].AppliedRevision.Should().Be(0);
        await Heartbeat(process.Id, 0);
        reloader.GetStatus().State.Should().Be("pending");
        await Heartbeat(process.Id, 0, revision);
        reloader.GetStatus().State.Should().Be("applied", "worker delivery does not wait for both loops to complete");
        var removed = new TorrentarrConfig();
        using var operation = config.BeginOperation();
        reloader.Apply(removed).Should().BeTrue();
        await Heartbeat(process.Id, reloader.Revision);
        reloader.GetStatus().Components.Should().NotContainKey("worker:Radarr");
    }

    [Fact]
    public async Task Supervisor_DoesNotReapplyHistoricalRenamesToReusedNames()
    {
        if (OperatingSystem.IsWindows()) return;
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _configPath);
        var loader = new ConfigurationLoader(_configPath);
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-A"] = new() { URI = "http://fixture", Category = "a", Managed = true };
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, loader);
        host.Apply(config).Should().BeTrue();
        var launches = new List<ProcessStartInfo>();
        using var supervisor = new WorkerProcessSupervisor(config, NullLogger<WorkerProcessSupervisor>.Instance,
            name =>
            {
                var info = new ProcessStartInfo("/bin/sh")
                { ArgumentList = { "-c", "read command", "--status-path", Path.Combine(_tempDir, name + ".json") }, UseShellExecute = false, RedirectStandardInput = true };
                launches.Add(info);
                return info;
            });
        var orchestrator = (IProcessOrchestrator)supervisor;
        await orchestrator.StartAsync();
        TorrentarrConfig Copy() => Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        try
        {
            var originalPid = (await supervisor.GetProcessStatusAsync())["Radarr-A"].ProcessId;
            var candidate = Copy();
            candidate.ArrInstances["Radarr-B"] = candidate.ArrInstances["Radarr-A"];
            candidate.ArrInstances.Remove("Radarr-A");
            host.Apply(candidate, new() { ["Radarr-A"] = "Radarr-B" }).Should().BeTrue();
            await supervisor.ReconcileConfigurationAsync();
            (await supervisor.GetProcessStatusAsync())["Radarr-B"].ProcessId.Should().Be(originalPid);
            candidate = Copy();
            candidate.ArrInstances["Radarr-A"] = new() { URI = "http://fixture", Category = "new-a", Managed = true };
            host.Apply(candidate).Should().BeTrue();
            await supervisor.ReconcileConfigurationAsync();
            var newPid = (await supervisor.GetProcessStatusAsync())["Radarr-A"].ProcessId;
            newPid.Should().NotBe(originalPid);
            launches.Should().HaveCount(2);
            launches[0].ArgumentList.Last().Should().NotBe(launches[1].ArgumentList.Last(), "the renamed worker still owns its original heartbeat path");
            await supervisor.ReconcileConfigurationAsync();
            var status = await supervisor.GetProcessStatusAsync();
            status["Radarr-A"].ProcessId.Should().Be(newPid);
            status["Radarr-B"].ProcessId.Should().Be(originalPid);
            candidate = Copy();
            candidate.ArrInstances["Radarr-C"] = candidate.ArrInstances["Radarr-B"];
            candidate.ArrInstances.Remove("Radarr-B");
            host.Apply(candidate, new() { ["Radarr-B"] = "Radarr-C" }).Should().BeTrue();
            await supervisor.ReconcileConfigurationAsync();
            status = await supervisor.GetProcessStatusAsync();
            status["Radarr-A"].ProcessId.Should().Be(newPid);
            status["Radarr-C"].ProcessId.Should().Be(originalPid);
        }
        finally { await orchestrator.StopAsync(); }
    }

    [Fact]
    public void RenameHistory_IsScopedToWorkerStartingRevisionWhenNamesAreReused()
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _configPath);
        var loader = new ConfigurationLoader(_configPath);
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-A"] = new() { Category = "a" };
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, loader);
        host.Apply(config).Should().BeTrue();
        var originalRevision = host.Revision;
        var candidate = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        candidate.ArrInstances["Radarr-B"] = candidate.ArrInstances["Radarr-A"];
        candidate.ArrInstances.Remove("Radarr-A");
        host.Apply(candidate, new() { ["Radarr-A"] = "Radarr-B" }).Should().BeTrue();
        candidate = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        candidate.ArrInstances["Radarr-A"] = new() { Category = "new-a" };
        host.Apply(candidate).Should().BeTrue();
        var newWorkerRevision = host.Revision;
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        worker.ResolveInstanceName("Radarr-A", originalRevision).Should().Be("Radarr-B");
        worker.ResolveInstanceName("Radarr-A", newWorkerRevision).Should().Be("Radarr-A");
        candidate = Newtonsoft.Json.JsonConvert.DeserializeObject<TorrentarrConfig>(Newtonsoft.Json.JsonConvert.SerializeObject(config))!;
        candidate.ArrInstances["Radarr-C"] = candidate.ArrInstances["Radarr-B"];
        candidate.ArrInstances.Remove("Radarr-B");
        host.Apply(candidate, new() { ["Radarr-B"] = "Radarr-C" }).Should().BeTrue();
        worker.ReloadConfig().Should().BeTrue();
        worker.ResolveInstanceName("Radarr-A", originalRevision).Should().Be("Radarr-C");
        worker.ResolveInstanceName("Radarr-A", newWorkerRevision).Should().Be("Radarr-A");
    }

    [Fact]
    public void ReloadConfig_SnapshotCanBeAppliedByWorker()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        reloader.ReloadConfig().Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance,
            workerConfig, new ConfigurationLoader(_configPath), worker: true);

        worker.ReloadConfig().Should().BeTrue();

        workerConfig.Revision.Should().Be(reloader.Revision);
        workerConfig.Settings.ConfigVersion.Should().Be(ConfigurationLoader.ExpectedConfigVersion);
        var status = worker.GetStatus();
        status.AcceptedRevision.Should().Be(reloader.Revision);
        status.State.Should().Be("applied");
        status.Components["configuration"].AppliedRevision.Should().Be(reloader.Revision);
    }

    [Fact]
    public async Task WorkerSnapshot_ChangesAtTheNextOperationBoundary()
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _configPath);
        var loader = new ConfigurationLoader(_configPath);
        var hostConfig = ConfigurationLoader.GenerateDefaultConfig();
        hostConfig.TorrentClients["one"] = new() { Maintenance = new() { PathMappings = [new() { ClientPath = "/old", LocalPath = _tempDir }] } };
        loader.SaveConfig(hostConfig);
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, hostConfig, loader);
        host.ReloadConfig().Should().BeTrue();
        var workerConfig = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, workerConfig, loader, worker: true);
        worker.ReloadConfig().Should().BeTrue();
        var revision = workerConfig.Revision;
        using (workerConfig.BeginOperation())
        using (ConfigMutationGuard.EnterProcessing(_configPath))
        {
            var updated = loader.Load();
            updated.TorrentClients["one"].Maintenance.PathMappings[0].ClientPath = "/new";
            loader.SaveConfig(updated);
            host.Apply(updated).Should().BeTrue();
            Task reload;
            using (ExecutionContext.SuppressFlow()) reload = Task.Run(() => worker.ReloadConfig().Should().BeTrue());
            await reload;
            workerConfig.TorrentClients["one"].Maintenance.PathMappings[0].ClientPath.Should().Be("/old");
            workerConfig.Revision.Should().Be(revision);
        }
        workerConfig.TorrentClients["one"].Maintenance.PathMappings[0].ClientPath.Should().Be("/new");
        workerConfig.Revision.Should().BeGreaterThan(revision);
    }

    [Fact]
    public void WorkerSnapshotReloadsArrAvailabilityStallSettings()
    {
        File.WriteAllText(_configPath, MinimalToml + "[Sonarr-TV.Torrent]\n");
        using var host = CreateReloader(_configPath);
        host.ReloadConfig().Should().BeTrue();
        var config = new TorrentarrConfig();
        using var worker = new ConfigReloader(NullLogger<ConfigReloader>.Instance, config, new ConfigurationLoader(_configPath), worker: true);
        worker.ReloadConfig().Should().BeTrue();
        config.ArrInstances["Sonarr-TV"].Torrent.StallCheckAvailability.Should().BeTrue();

        var loader = new ConfigurationLoader(_configPath);
        var updated = loader.Load();
        updated.ArrInstances["Sonarr-TV"].Torrent.StallCheckAvailability = false;
        updated.ArrInstances["Sonarr-TV"].Torrent.StallMinimumDownloadSpeed = 24.5;
        loader.SaveConfig(updated);
        host.Apply(updated).Should().BeTrue();
        worker.ReloadConfig().Should().BeTrue();
        config.ArrInstances["Sonarr-TV"].Torrent.StallCheckAvailability.Should().BeFalse();
        config.ArrInstances["Sonarr-TV"].Torrent.StallMinimumDownloadSpeed.Should().Be(24.5);
    }

    [Fact]
    public void SnapshotPublicationFailure_PreservesActiveRevisionAndReportsTheSavedFileSeparately()
    {
        Environment.SetEnvironmentVariable("TORRENTARR_CONFIG", _configPath);
        var loader = new ConfigurationLoader(_configPath);
        var current = ConfigurationLoader.GenerateDefaultConfig();
        loader.SaveConfig(current);
        using var host = new ConfigReloader(NullLogger<ConfigReloader>.Instance, current, loader);
        host.ReloadConfig().Should().BeTrue();
        var previousRevision = host.Revision;
        var updated = loader.Load();
        updated.TorrentClients["one"] = new() { Maintenance = new() { PathMappings = [new() { ClientPath = "/downloads", LocalPath = _tempDir }] } };
        File.Delete(host.SnapshotPath);
        Directory.CreateDirectory(host.SnapshotPath);
        loader.SaveConfig(updated);
        host.Apply(updated).Should().BeFalse();
        host.Revision.Should().Be(previousRevision);
        current.TorrentClients.Should().NotContainKey("one");
        loader.Load().TorrentClients["one"].Maintenance.PathMappings.Should().ContainSingle();
        host.GetStatus().State.Should().Be("error");
    }

    // ── ConfigPath resolution ─────────────────────────────────────────────────

    [Fact]
    public void ConfigPath_WhenEnvVarPointsToExistingFile_ReturnsEnvPath()
    {
        File.WriteAllText(_configPath, MinimalToml);

        using var reloader = CreateReloader(_configPath);

        reloader.ConfigPath.Should().Be(_configPath);
    }

    [Fact]
    public void ConfigPath_WhenEnvVarPointsToNonExistentFile_StillUsesEnvPath()
    {
        // Matches ConfigurationLoader.GetDefaultConfigPath(): TORRENTARR_CONFIG wins even if missing.
        var bogus = "/does/not/exist/config.toml";
        using var reloader = CreateReloader(bogus);

        reloader.ConfigPath.Should().Be(bogus);
    }

    [Fact]
    public void ReloadConfig_WhenEnvVarPointsToNonExistentFile_ReturnsFalse()
    {
        using var reloader = CreateReloader("/does/not/exist/config.toml");

        var result = reloader.ReloadConfig();

        result.Should().BeFalse();
    }

    // ── ReloadConfig – failure paths ──────────────────────────────────────────

    [Fact]
    public void ReloadConfig_WhenConfigFileMissing_ReturnsFalse()
    {
        // _configPath does not exist yet → ConfigurationLoader.Load() throws
        // FileNotFoundException → caught internally → returns false.
        using var reloader = CreateReloader(_configPath);

        var result = reloader.ReloadConfig();

        result.Should().BeFalse();
    }

    [Fact]
    public void ReloadConfig_WhenConfigFileMissing_FiresEventWithSuccessFalse()
    {
        using var reloader = CreateReloader(_configPath);
        ConfigReloadedEventArgs? captured = null;
        reloader.ConfigReloaded += (_, args) => captured = args;

        reloader.ReloadConfig();

        captured.Should().NotBeNull();
        captured!.Success.Should().BeFalse();
    }

    [Fact]
    public void ReloadConfig_WhenConfigFileMissing_EventHasErrorMessage()
    {
        using var reloader = CreateReloader(_configPath);
        ConfigReloadedEventArgs? captured = null;
        reloader.ConfigReloaded += (_, args) => captured = args;

        reloader.ReloadConfig();

        captured!.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    // ── ReloadConfig – success paths ──────────────────────────────────────────

    [Fact]
    public void ReloadConfig_PersistsMigrationsAndBackup_AndReleasesWriterBeforeEvent()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        var notified = false;
        reloader.ConfigReloaded += (_, args) =>
        {
            args.Success.Should().BeTrue();
            ConfigMutationGuard.OwnsMutation(_configPath).Should().BeFalse();
            using var processing = ConfigMutationGuard.EnterProcessing(_configPath);
            notified = true;
        };

        reloader.ReloadConfig().Should().BeTrue();

        notified.Should().BeTrue();
        File.ReadAllText(_configPath + ".bak").Should().Be(MinimalToml);
        File.ReadAllText(_configPath).Should().Contain(ConfigurationLoader.ExpectedConfigVersion);
    }

    [Fact]
    public void ReloadConfig_WhileProcessing_PublishesAndPersistsMigrations()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        using var processing = ConfigMutationGuard.EnterProcessing(_configPath);

        reloader.ReloadConfig().Should().BeTrue();

        File.ReadAllText(_configPath).Should().Contain(ConfigurationLoader.ExpectedConfigVersion);
        File.ReadAllText(_configPath + ".bak").Should().Be(MinimalToml);
    }

    [Fact]
    public void ReloadConfig_WhenConfigFileExists_ReturnsTrue()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);

        var result = reloader.ReloadConfig();

        result.Should().BeTrue();
    }

    [Fact]
    public void ReloadConfig_WhenConfigFileExists_FiresEventWithSuccessTrue()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        ConfigReloadedEventArgs? captured = null;
        reloader.ConfigReloaded += (_, args) => captured = args;

        reloader.ReloadConfig();

        captured.Should().NotBeNull();
        captured!.Success.Should().BeTrue();
    }

    [Fact]
    public void ReloadConfig_EventArgs_ReloadedAt_IsRecent()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);
        ConfigReloadedEventArgs? captured = null;
        reloader.ConfigReloaded += (_, args) => captured = args;

        var before = DateTime.UtcNow.AddSeconds(-1);
        reloader.ReloadConfig();

        captured!.ReloadedAt.Should().BeOnOrAfter(before);
    }

    [Fact]
    public void ReloadConfig_CanBeCalledMultipleTimes()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);

        var first = reloader.ReloadConfig();
        var second = reloader.ReloadConfig();

        first.Should().BeTrue();
        second.Should().BeTrue();
    }

    // ── StartWatching / StopWatching ──────────────────────────────────────────

    [Fact]
    public void StartWatching_DoesNotThrow()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);

        var act = () => reloader.StartWatching();

        act.Should().NotThrow();
        reloader.StopWatching();
    }

    [Fact]
    public void StopWatching_DoesNotThrow()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);

        var act = () => reloader.StopWatching();

        act.Should().NotThrow();
    }

    [Fact]
    public void StartAndStopWatching_CanBeToggled()
    {
        File.WriteAllText(_configPath, MinimalToml);
        using var reloader = CreateReloader(_configPath);

        reloader.StartWatching();
        reloader.StopWatching();
        reloader.StartWatching();
        reloader.StopWatching();
    }

    // ── Dispose ───────────────────────────────────────────────────────────────

    [Fact]
    public void Dispose_DoesNotThrow()
    {
        var reloader = CreateReloader(_configPath);

        var act = () => reloader.Dispose();

        act.Should().NotThrow();
    }

    [Fact]
    public void Dispose_CanBeCalledMultipleTimes()
    {
        var reloader = CreateReloader(_configPath);

        var act = () =>
        {
            reloader.Dispose();
            reloader.Dispose();
        };

        act.Should().NotThrow();
    }
}
