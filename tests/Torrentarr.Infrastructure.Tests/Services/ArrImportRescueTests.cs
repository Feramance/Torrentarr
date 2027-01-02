using System.Net;
using System.Text;
using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Http;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ArrImportRescueTests : IAsyncDisposable, IAsyncLifetime
{
    // macOS can expose the system temporary directory through a symlink.
    private string RescueKey(TorrentInfo torrent) => ImportReceiptScope.Key(torrent, ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]), "radarr", "import-rescue");

    private readonly string _directory = Path.Combine(AppContext.BaseDirectory, "rescue-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _server;
    private readonly TorrentarrConfig _config = new();
    private readonly Mock<ITorrentClient> _client = new();
    private readonly Mock<ITorrentClientRegistry> _registry = new();
    private readonly Mock<IOperationalIssueReporter> _issues = new();
    private readonly Mock<ISeedingService> _protection = new();
    private readonly TestClock _clock = new();
    private readonly TorrentarrDbContext _db;
    private readonly ConcurrentQueue<JObject> _commands = new();
    private readonly TorrentInfo _torrent;
    private readonly List<TorrentFileRecord> _files;
    private JArray _queue;
    private JArray? _downloadClients;
    private JArray? _pathMappings;
    private int _routeReads;
    private int _mappingReads;
    private Action? _onMappingRead;
    private Action? _duringMovieFileRead;
    private JArray? _scoreProfiles;
    private JObject? _queueEnvelopeOverride;
    private JArray _preview;
    private JArray _history = [];
    private JArray _commandInventory = [new JObject { ["id"] = 100, ["name"] = "ManualImport", ["status"] = "completed" }];
    private int _movieFileId;
    private int? _installedScore = 1730;
    private JObject? _fileMediaInfo;
    private bool? _installedCutoff;
    private bool? _embeddedCutoff;
    private int? _fileMovieId = 10;
    private int? _embeddedMovieId = 10;
    private JObject? _movieEvidenceOverride;
    private string _serverVersion = "4.0.20.3014";
    private bool _batchUnsupported;
    private bool _emptyMovieCatalog;
    private int _movieCatalogStatus = 200;
    private int _queueReads;
    private Action? _onQueueRead;
    private bool _retainOtherQueueRowsOnDelete;
    private int _previewReads;
    private string? _caseSensitivePreviewId;
    private bool _refreshNormalizesDownloadId;
    private readonly ConcurrentQueue<string?> _previewIds = new();
    private bool _replaceBeforeImportConfirmation;
    private readonly ConcurrentQueue<int[]> _fileBatches = new();
    private int _commandStatus = 201;
    private int _queueDeleteStatus = 200;
    private readonly ConcurrentQueue<(string? RemoveClient, string? Blocklist, string? SkipRedownload)> _queueDeletes = new();
    private TimeSpan _commandDelay;
    private readonly string _warning = ArrImportService.RadarrIdMatchWarning;

    public ArrImportRescueTests()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "Movie"));
        File.WriteAllText(Path.Combine(_directory, "Movie", "video.mkv"), "data");
        _listener = LoopbackHttpListener.Start(out var port);
        var url = $"http://127.0.0.1:{port}";
        _server = ServeAsync();
        _config.TorrentClients["fixture"] = new()
        {
            Host = "fixture",
            Maintenance = new()
            { PathMappings = [new() { ClientPath = "/downloads", LocalPath = _directory }] }
        };
        _config.ArrInstances["Radarr-Movies"] = new()
        {
            Type = "radarr",
            Category = "movies",
            URI = url,
            APIKey = Guid.NewGuid().ToString("N"),
            Torrent = new() { RescueBlockedImports = true }
        };
        _torrent = new()
        {
            Hash = "download",
            ClientInstanceId = "fixture",
            Name = "Movie",
            Category = "movies",
            Tags = "",
            AddedOn = 1,
            CompletionOn = _clock.Now.ToUnixTimeSeconds() - 120,
            Progress = 1,
            AmountLeft = 0,
            State = "uploading",
            SavePath = "/downloads",
            ContentPath = "/downloads/Movie"
        };
        _files = [new() { Index = 0, Name = "Movie/video.mkv", Size = 4, Progress = 1, Priority = 1 }];
        _client.SetupGet(client => client.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [_torrent]);
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _torrent);
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(_client.Object);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = _client.Object });
        _queue = [new JObject { ["id"] = 7, ["movieId"] = 10, ["downloadId"] = _torrent.Hash, ["status"] = "completed",
            ["trackedDownloadStatus"] = "warning", ["trackedDownloadState"] = "importBlocked", ["sizeleft"] = 0,
            ["outputPath"] = _torrent.ContentPath, ["statusMessages"] = new JArray(new JObject { ["title"] = _warning, ["messages"] = new JArray() }) }];
        _preview = [Candidate("/downloads/Movie/video.mkv", 10, 4)];
        _db = OpenDb();
        _db.Database.EnsureCreated();
    }

    private bool HasPendingReceipt(TorrentarrDbContext db)
        => MaintenancePersistence.Read<ImportRescueReceipt>(db, RescueKey(_torrent)).Stage == "pending";

    private TorrentarrDbContext OpenDb() => new(new DbContextOptionsBuilder<TorrentarrDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(_directory, "rescue.db"), Pooling = false }.ToString()).Options);
    private ArrImportService Service(TorrentarrDbContext? db = null, SharedFileFilterService? filters = null) => new(
        NullLogger<ArrImportService>.Instance, _config, _registry.Object, db ?? _db,
        issues: _issues.Object, sharedFilters: filters, clock: _clock, seedingService: _protection.Object);
    private JObject Candidate(string path, int movie, long size) => new()
    {
        ["path"] = path,
        ["movie"] = new JObject { ["id"] = movie },
        ["downloadId"] = _torrent.Hash,
        ["size"] = size,
        ["movieFileId"] = null,
        ["quality"] = new JObject
        {
            ["quality"] = new JObject { ["id"] = 4 },
            ["revision"] = new JObject { ["version"] = 2, ["real"] = 0, ["isRepack"] = false }
        },
        ["languages"] = new JArray(new JObject { ["id"] = 1 }),
        ["rejections"] = new JArray(),
        ["releaseGroup"] = "fixture"
    };

    private void ConfigureLegacyRescueQueueRoute(string? reportedClient)
    {
        _config.TorrentClients["second"] = new() { Host = "second" };
        var second = new Mock<ITorrentClient>();
        second.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        second.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync((TorrentInfo?)null);
        _registry.Setup(registry => registry.GetClient("second")).Returns(second.Object);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient>
        { ["fixture"] = _client.Object, ["second"] = second.Object });
        JObject Route(string label, string host, int id) => new()
        {
            ["id"] = id,
            ["name"] = label,
            ["implementation"] = "QBittorrent",
            ["fields"] = new JArray(new JObject { ["name"] = "host", ["value"] = host },
                new JObject { ["name"] = "port", ["value"] = 8080 }, new JObject { ["name"] = "useSsl", ["value"] = false })
        };
        _downloadClients = [Route("First", "fixture", 10), Route("Second", "second", 11)];
        if (reportedClient != null) _queue[0]!["downloadClient"] = reportedClient;
    }

    [Theory]
    [InlineData("First", true)]
    [InlineData(null, true)]
    [InlineData("Second", false)]
    [InlineData("Unknown", false)]
    public async Task LegacyRescueRequiresOwnedArrQueueRouteEvenWhenOnlyOneClientHasHash(string? reportedClient, bool allowed)
    {
        ConfigureLegacyRescueQueueRoute(reportedClient);
        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed);
    }

    [Theory]
    [InlineData("same-hash", false, false)]
    [InlineData("same-hash", true, false)]
    [InlineData("anonymous", false, false)]
    [InlineData("anonymous", true, false)]
    [InlineData("known-own", false, false)]
    [InlineData("known-own-missing-activity", false, false)]
    [InlineData("unrelated", false, true)]
    [InlineData("unrelated", true, true)]
    public async Task LegacyRescuePendingOwnTerminalCommandCannotIgnoreAnotherActiveImport(string scenario, bool history, bool settled)
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _db.ArrActivityOperations.AsNoTracking().Any(row => row.CommandId == 100 && row.Kind == "import").Should().BeTrue();
        if (history) PublishPositiveRescueHistory();
        else _queue = [];
        var otherCommand = new JObject { ["id"] = 101, ["name"] = "ManualImport", ["status"] = "started" };
        if (scenario is "same-hash" or "unrelated") otherCommand["body"] = new JObject
        { ["downloadId"] = scenario == "same-hash" ? _torrent.Hash : "different-download" };
        _commandInventory = [new JObject { ["id"] = 100, ["name"] = "ManualImport", ["status"] = "completed" }, otherCommand];
        if (scenario == "known-own-missing-activity") await _db.ArrActivityOperations.ExecuteDeleteAsync();
        if (scenario is "known-own" or "known-own-missing-activity")
            _commandInventory = [new JObject { ["id"] = 100, ["name"] = "AnotherCommandName", ["status"] = "started" }];
        _clock.Now = _clock.Now.AddMinutes(16);

        var outcome = await service.TryRescueImportAsync(_torrent, "movies");
        outcome.Should().Be(settled ? history ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Unconfirmed : ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().Be(!settled);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task RescueNeverDispatchesNewManualImportWithoutCurrentMediaVerification()
    {
        var media = new Mock<IMediaValidationService>(); media.SetupGet(m => m.IsFFprobeAvailable).Returns(true);
        var service = new ArrImportService(NullLogger<ArrImportService>.Instance, _config, _registry.Object, _db, _issues.Object,
            clock: _clock, seedingService: _protection.Object, mediaValidation: media.Object);
        await service.TryRescueImportAsync(_torrent, "movies");
        _commands.Should().BeEmpty();
        HasPendingReceipt(_db).Should().BeFalse();
    }

    [Theory]
    [InlineData("media", false)]
    [InlineData("auxiliary", true)]
    [InlineData("deselected", true)]
    public async Task LegacyRescueCannotTreatOnePreviewAsTheEntireEligibleMediaInventory(string sibling, bool allowed)
    {
        var name = sibling == "auxiliary" ? "subtitle.srt" : "second.mkv";
        File.WriteAllText(Path.Combine(_directory, "Movie", name), "data");
        _config.ArrInstances["Radarr-Movies"].Torrent.FileExtensionAllowlist = [];
        _files.Add(new() { Index = 1, Name = "Movie/" + name, Size = 4, Progress = 1, Priority = sibling == "deselected" ? 0 : 1 });

        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed);
    }

    private void AddDeselectedRescueSibling(string scenario)
    {
        var name = scenario == "excluded" ? "subtitle.srt" : "second.mkv";
        File.WriteAllText(Path.Combine(_directory, "Movie", name), "data");
        _files.Add(new() { Index = 1, Name = "Movie/" + name, Size = 4, Progress = 1, Priority = 0 });
        if (scenario == "user") return;
        var key = MaintenancePersistence.Key(_torrent.ClientInstanceId, _torrent.Hash, "shared-filter-priorities");
        MaintenancePersistence.Write(_db, key, new SharedFileFilterPriorities.State
        {
            AddedOn = _torrent.AddedOn,
            EndpointBinding = _torrent.EndpointBinding,
            ReceiptId = "fixture",
            Entries = [new(1, scenario == "unknown" ? "Movie/old.mkv" : "Movie/" + name, 1, 4)]
        });
    }

    [Theory]
    [InlineData("held", false)]
    [InlineData("unknown", false)]
    [InlineData("excluded", true)]
    [InlineData("user", true)]
    public async Task LegacyRescueDistinguishesAutomationHeldMediaFromUserDeselection(string scenario, bool allowed)
    {
        AddDeselectedRescueSibling(scenario);
        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed);
    }

    [Theory]
    [InlineData("held", false)]
    [InlineData("unknown", false)]
    [InlineData("excluded", true)]
    [InlineData("user", true)]
    public async Task ConfirmedLegacyRescueHoldsWholeRemovalForAutomationHeldMedia(string scenario, bool allowed)
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        AddDeselectedRescueSibling(scenario);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().Be(allowed);
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyRescueCannotConfirmWholePayloadWhenSelectedSiblingAppears(bool alreadyConfirmed)
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        if (alreadyConfirmed)
            (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        File.WriteAllText(Path.Combine(_directory, "Movie", "second.mkv"), "data");
        _files.Add(new() { Index = 1, Name = "Movie/second.mkv", Size = 4, Progress = 1, Priority = 1 });

        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().BeFalse();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(alreadyConfirmed ? ImportRescueOutcome.PayloadChanged : ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
        HasPendingReceipt(_db).Should().Be(!alreadyConfirmed);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, false, true)]
    public async Task ConfirmedLegacyRescueDoesNotConfirmReplacementSelection(int replacements, bool missingSource, bool reusedName)
    {
        using var native = BindRescueEndpoint(10001);
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        var saved = MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent));
        _files[0].Priority = 0;
        var originalName = Path.GetFileName(_files[0].Name);
        if (reusedName)
        {
            File.Move(Path.Combine(_directory, "Movie", originalName), Path.Combine(_directory, "Movie", "renamed-original.mkv"));
            _files[0].Name = "Movie/renamed-original.mkv";
        }
        for (var index = 1; index <= replacements; index++)
        {
            var name = reusedName ? originalName : $"replacement-{index}.mkv";
            if (!missingSource) File.WriteAllText(Path.Combine(_directory, "Movie", name), "data");
            _files.Add(new() { Index = index, Name = "Movie/" + name, Size = 4, Progress = 1, Priority = 1 });
        }
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.PayloadChanged);
        (await service.ReadImportStatusAsync(_torrent, "movies", DateTimeOffset.UnixEpoch, default)).Imported.Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, native, _config, _torrent,
            default, registry: _registry.Object)).Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent)).Should().Be(saved);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task LegacyRescueRevalidatesAllSelectedMediaAfterHistoryAndCommandReads()
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        File.WriteAllText(Path.Combine(_directory, "Movie", "second.mkv"), "data");
        var reads = 0;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            ++reads == 1 ? _files : [.. _files, new() { Index = 1, Name = "Movie/second.mkv", Size = 4, Progress = 1, Priority = 1 }]);

        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        reads.Should().BeGreaterThan(1);
        HasPendingReceipt(_db).Should().BeTrue();
        _commands.Should().ContainSingle();
    }

    private void RemovePersistedRescuePayloadProof()
    {
        var key = RescueKey(_torrent);
        var json = JObject.Parse(_db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data);
        json.Remove("Payload");
        var data = json.ToString(Newtonsoft.Json.Formatting.None);
        _db.Database.ExecuteSqlInterpolated($"UPDATE torrentarr_maintenance_state SET Data={data} WHERE Key={key}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyConfirmedSinglePathReceiptNeedsFreshExactHistoryBeforeWholeRemoval(bool history)
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        RemovePersistedRescuePayloadProof();
        if (!history) _history = [];

        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(history ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().Be(history);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task LegacyPendingSinglePathReceiptWithoutCurrentInventoryCannotConfirmWholeImport()
    {
        using var original = BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        RemovePersistedRescuePayloadProof();
        PublishPositiveRescueHistory();
        using var absent = BindRescueEndpoint(10001, present: false);
        _clock.Now = _clock.Now.AddMinutes(16);
        await Service().ReconcileImportRescuesAsync("movies");
        HasPendingReceipt(_db).Should().BeTrue();
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("current", true)]
    [InlineData("unavailable", false)]
    [InlineData("changed-payload", false)]
    public async Task ConfirmedLegacyRescueRequiresFreshExactPayloadProofBeforeWholeRemoval(string scenario, bool allowed)
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        if (scenario == "unavailable") _files.Clear();
        else if (scenario == "changed-payload")
        {
            File.WriteAllText(Path.Combine(_directory, "Movie", "video.mkv"), "changed");
            _files[0].Size = 7;
        }

        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, _client.Object, _config, _torrent,
            default, registry: _registry.Object)).Should().Be(allowed);
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("clear", true)]
    [InlineData("foreign", false)]
    [InlineData("idless", false)]
    public async Task LegacyRescuePendingHistoryCannotUseFilteredForeignQueueAsClearance(string queueState, bool confirmed)
    {
        ConfigureLegacyRescueQueueRoute("First");
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        var prior = MaintenancePersistence.Read<ImportRescueReceipt>(_db, RescueKey(_torrent));
        prior.NativePathKeys = false;
        MaintenancePersistence.Write(_db, RescueKey(_torrent), prior);
        var row = (JObject)_queue[0]!.DeepClone();
        PublishPositiveRescueHistory();
        if (queueState != "clear")
        {
            row["downloadClient"] = "Second";
            if (queueState == "idless") row["downloadId"] = JValue.CreateNull();
            _queue.Add(row);
        }
        _clock.Now = _clock.Now.AddMinutes(16);

        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(confirmed ? ImportRescueOutcome.Confirmed : ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().Be(!confirmed);
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("string-movie")]
    [InlineData("string-size-left")]
    [InlineData("ambiguous-warning")]
    public async Task LegacyRescueDoesNotCoerceMalformedQueueWarningEvidence(string change)
    {
        switch (change)
        {
            case "string-movie": _queue[0]!["movieId"] = "10"; break;
            case "string-size-left": _queue[0]!["sizeleft"] = "0"; break;
            case "ambiguous-warning":
                _queue[0]!["statusMessages"]![0]!["title"] = "other";
                _queue[0]!["statusMessages"]![0]!["Title"] = _warning;
                break;
        }
        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Should().BeEmpty();
        HasPendingReceipt(_db).Should().BeFalse();
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("other-client", false)]
    [InlineData("unknown-client", false)]
    [InlineData("route-reassigned", false)]
    [InlineData("other-movie", false)]
    [InlineData("other-id", false)]
    [InlineData("other-hash", false)]
    [InlineData("healthy", false)]
    [InlineData("active-command", false)]
    [InlineData("gone", false)]
    [InlineData("different-output", false)]
    public async Task LegacyRescueRevalidatesOwnedWarningQueueAfterDurableClaim(string change, bool allowed)
    {
        ConfigureLegacyRescueQueueRoute("First");
        var afterClaim = false;
        _onQueueRead = () =>
        {
            using var observer = OpenDb();
            if (afterClaim || !HasPendingReceipt(observer)) return;
            afterClaim = true;
            switch (change)
            {
                case "other-client": _queue[0]!["downloadClient"] = "Second"; break;
                case "unknown-client": _queue[0]!["downloadClient"] = "Unknown"; break;
                case "route-reassigned": _downloadClients![0]!["fields"]![0]!["value"] = "second"; break;
                case "other-movie": _queue[0]!["movieId"] = 20; break;
                case "other-id": _queue[0]!["id"] = 8; break;
                case "other-hash": _queue[0]!["downloadId"] = "another-download"; break;
                case "healthy":
                    _queue[0]!["trackedDownloadStatus"] = "ok";
                    _queue[0]!["trackedDownloadState"] = "importPending";
                    break;
                case "active-command":
                    _commandInventory = [new JObject { ["id"] = 101, ["name"] = "ManualImport", ["status"] = "started",
                        ["body"] = new JObject { ["downloadId"] = _torrent.Hash } }];
                    break;
                case "gone": _queue = []; break;
                case "different-output": _queue[0]!["outputPath"] = "/downloads/Other"; break;
            }
        };

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed);
        if (!allowed) afterClaim.Should().BeTrue();
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("renamed", false)]
    [InlineData("deselected", false)]
    [InlineData("priority-changed", false)]
    [InlineData("different-index", false)]
    [InlineData("size-changed", false)]
    [InlineData("incomplete", false)]
    [InlineData("duplicate-index", false)]
    [InlineData("duplicate-path", false)]
    [InlineData("unavailable", false)]
    public async Task LegacyRescueRevalidatesSelectedNativeFileAfterDurableClaim(string change, bool allowed)
    {
        File.WriteAllText(Path.Combine(_directory, "Movie", "renamed.mkv"), "data");
        var afterClaim = false;
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (!HasPendingReceipt(observer)) return _files;
            afterClaim = true;
            var current = new TorrentFileRecord
            {
                Index = _files[0].Index,
                Name = _files[0].Name,
                Size = _files[0].Size,
                Progress = _files[0].Progress,
                Priority = _files[0].Priority
            };
            switch (change)
            {
                case "renamed": current.Name = "Movie/renamed.mkv"; break;
                case "deselected": current.Priority = 0; break;
                case "priority-changed": current.Priority = 7; break;
                case "different-index": current.Index++; break;
                case "size-changed": current.Size++; break;
                case "incomplete": current.Progress = 0.5; break;
                case "duplicate-index": return [current, new() { Index = current.Index, Name = "Movie/other.mkv", Priority = 0 }];
                case "duplicate-path": return [current, new() { Index = current.Index + 1, Name = current.Name, Priority = 0 }];
                case "unavailable": return [];
            }
            return [current];
        });

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed, "the exact known-unsent rescue claim must be restored");
        if (!allowed) afterClaim.Should().BeTrue();
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Fact]
    public async Task LegacyRescueDoesNotOverwriteNewerClaimDuringNativeFileVerification()
    {
        var rewritten = false;
        var key = RescueKey(_torrent);
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (HasPendingReceipt(observer))
            {
                var latest = MaintenancePersistence.Read<ImportRescueReceipt>(observer, key);
                latest.SubmittedAt++;
                MaintenancePersistence.Write(observer, key, latest);
                rewritten = true;
            }
            return _files;
        });

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        rewritten.Should().BeTrue();
        _commands.Should().BeEmpty();
        var saved = MaintenancePersistence.Read<ImportRescueReceipt>(_db, key);
        saved.Stage.Should().Be("pending");
        saved.SubmittedAt.Should().Be(_clock.Now.ToUnixTimeSeconds() + 1);
    }

    [Theory]
    [InlineData("selected", true)]
    [InlineData("multi-file", true)]
    [InlineData("deselected", false)]
    [InlineData("duplicate-index", false)]
    [InlineData("over-size-inventory", false)]
    [InlineData("outside-content", false)]
    public async Task LegacyRescueRequiresUsableSelectedFilesWithinExactContentRoot(string scenario, bool allowed)
    {
        switch (scenario)
        {
            case "multi-file":
                _files.Add(new() { Index = 1, Name = "Movie/other.mkv", Size = 4, Progress = 0, Priority = 0 });
                break;
            case "deselected": _files[0].Priority = 0; break;
            case "duplicate-index":
                _files.Add(new() { Index = 0, Name = "Movie/other.mkv", Size = 4, Progress = 0, Priority = 0 });
                break;
            case "over-size-inventory":
                _torrent.TotalSize = 3;
                break;
            case "outside-content":
                _files[0].Name = "Other/video.mkv";
                _config.TorrentClients["fixture"].Maintenance.PathMappings.Add(new()
                { ClientPath = "/downloads/Other", LocalPath = Path.Combine(_directory, "Movie") });
                _queue[0]!["outputPath"] = Path.Combine(_directory, "Movie");
                _preview[0]!["path"] = Path.Combine(_directory, "Movie", "video.mkv");
                break;
        }

        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed);
    }

    [Theory]
    [InlineData("unchanged", true)]
    [InlineData("readded", false)]
    [InlineData("ignored", false)]
    [InlineData("path", false)]
    [InlineData("windows-mapped-case", false)]
    public async Task LegacyRescueRevalidatesExactTargetAfterDurableClaim(string change, bool allowed)
    {
        if (change == "windows-mapped-case" && OperatingSystem.IsWindows()) return;
        if (change == "windows-mapped-case")
        {
            _torrent.SavePath = @"C:\downloads\Main";
            _torrent.ContentPath = @"C:\downloads\Main\Movie";
            _config.TorrentClients["fixture"].Maintenance.PathMappings[0].ClientPath = @"C:\downloads";
            Directory.CreateDirectory(Path.Combine(_directory, "Main", "Movie"));
            File.WriteAllText(Path.Combine(_directory, "Main", "Movie", "video.mkv"), "data");
            _queue[0]!["outputPath"] = Path.Combine(_directory, "Main", "Movie");
            _preview[0]!["path"] = Path.Combine(_directory, "Main", "Movie", "video.mkv");
        }
        var afterClaim = false;
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            using var observer = OpenDb();
            if (!HasPendingReceipt(observer)) return _torrent;
            afterClaim = true;
            var current = CopyRescueTorrent();
            switch (change)
            {
                case "readded": current.AddedOn++; break;
                case "ignored": current.Tags = "torrentarr-ignored"; break;
                case "path": current.ContentPath = "/downloads/Other"; break;
                case "windows-mapped-case":
                    current.SavePath = @"C:\downloads\main";
                    current.ContentPath = @"C:\downloads\main\Movie";
                    break;
            }
            return current;
        });

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Count.Should().Be(allowed ? 1 : 0);
        HasPendingReceipt(_db).Should().Be(allowed, "known-unsent claims are restored, accepted claims are preserved");
        if (!allowed) afterClaim.Should().BeTrue("the direct target must be read after the durable claim");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativePosixSavePathDoesNotAuthorizeItsSlashAlias(bool rescue, bool exact)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_directory, @"A\B", "Movie"));
        Directory.CreateDirectory(Path.Combine(_directory, "A", "B", "Movie"));
        File.WriteAllText(Path.Combine(_directory, @"A\B", "Movie", "video.mkv"), "real");
        File.WriteAllText(Path.Combine(_directory, "A", "B", "Movie", "video.mkv"), "fake");
        _torrent.SavePath = @"/downloads/A\B";
        _torrent.ContentPath = @"/downloads/A\B/Movie";
        _queue[0]!["outputPath"] = _torrent.ContentPath;
        _preview = [Candidate(exact ? @"/downloads/A\B/Movie/video.mkv" : "/downloads/A/B/Movie/video.mkv", 10, 4)];
        _preview[0]!["customFormatScore"] = 750;

        if (rescue) await Service().TryRescueImportAsync(_torrent, "movies");
        else await Service().TriggerImportAsync(_torrent, "movies");

        _commands.Count.Should().Be(exact ? 1 : 0);
        if (exact) _commands.Single()["files"]![0]!["path"]!.Value<string>().Should().Be(@"/downloads/A\B/Movie/video.mkv");
        File.ReadAllText(Path.Combine(_directory, "A", "B", "Movie", "video.mkv")).Should().Be("fake");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativePosixRelativeBackslashCannotAuthorizeSlashAlias(bool rescue)
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_directory, @"Movie\video.mkv"), "real");
        _torrent.ContentPath = "/downloads";
        _queue[0]!["outputPath"] = _torrent.ContentPath;
        _files[0].Name = @"Movie\video.mkv";
        _preview[0]!["customFormatScore"] = 750;

        if (rescue) await Service().TryRescueImportAsync(_torrent, "movies");
        else await Service().TriggerImportAsync(_torrent, "movies");

        _commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NativePosixLocalMappingDoesNotAuthorizeItsSlashAlias(bool rescue, bool exact)
    {
        if (OperatingSystem.IsWindows()) return;
        var mapped = Path.Combine(_directory, @"A\B");
        var alias = Path.Combine(_directory, "A", "B");
        Directory.CreateDirectory(Path.Combine(mapped, "Movie"));
        Directory.CreateDirectory(Path.Combine(alias, "Movie"));
        File.WriteAllText(Path.Combine(mapped, "Movie", "video.mkv"), "real");
        File.WriteAllText(Path.Combine(alias, "Movie", "video.mkv"), "fake");
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath = mapped;
        _queue[0]!["outputPath"] = Path.Combine(mapped, "Movie");
        var path = Path.Combine(exact ? mapped : alias, "Movie", "video.mkv");
        _preview = [Candidate(path, 10, 4)];
        _preview[0]!["customFormatScore"] = 750;

        if (rescue) await Service().TryRescueImportAsync(_torrent, "movies");
        else await Service().TriggerImportAsync(_torrent, "movies");

        _commands.Count.Should().Be(exact ? 1 : 0);
        if (exact) _commands.Single()["files"]![0]!["path"]!.Value<string>().Should().Be(path);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("confirmed")]
    public async Task LegacyRescueWithRawScopeCanVerifyExactNativePathAndHistoryWithoutReplay(string stage)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_directory, @"A\B", "Movie"));
        File.WriteAllText(Path.Combine(_directory, @"A\B", "Movie", "video.mkv"), "real");
        _torrent.SavePath = @"/downloads/A\B";
        _torrent.ContentPath = @"/downloads/A\B/Movie";
        var receipt = new ImportRescueReceipt
        {
            AddedOn = _torrent.AddedOn,
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]),
            OwnerCategory = "MOVIES",
            MovieId = 10,
            SavePath = _torrent.SavePath,
            ContentPath = _torrent.ContentPath,
            Path = @"/downloads/A\B/Movie/video.mkv",
            SubmittedAt = _clock.Now.AddMinutes(-20).ToUnixTimeSeconds(),
            Stage = stage
        };
        MaintenancePersistence.Write(_db, RescueKey(_torrent), receipt);
        PublishPositiveRescueHistory();
        _history[0]!["data"]!["droppedPath"] = receipt.Path;

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        _commands.Should().BeEmpty();
        var saved = MaintenancePersistence.Read<ImportRescueReceipt>(_db, RescueKey(_torrent));
        saved.Stage.Should().Be("confirmed");
        saved.NativePathKeys.Should().BeTrue();
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse();
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("confirmed")]
    public async Task LegacyRescueWithAmbiguousRawScopeCannotConfirmOrExpireFromAliasedHistory(string stage)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_directory, @"A\B", "Movie"));
        File.WriteAllText(Path.Combine(_directory, @"A\B", "Movie", "video.mkv"), "real");
        _torrent.SavePath = @"/downloads/A\B";
        _torrent.ContentPath = @"/downloads/A\B/Movie";
        var receipt = new ImportRescueReceipt
        {
            AddedOn = _torrent.AddedOn,
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]),
            OwnerCategory = "MOVIES",
            MovieId = 10,
            SavePath = _torrent.SavePath,
            ContentPath = _torrent.ContentPath,
            Path = "/downloads/A/B/Movie/video.mkv",
            SubmittedAt = _clock.Now.AddMinutes(-20).ToUnixTimeSeconds(),
            Stage = stage
        };
        MaintenancePersistence.Write(_db, RescueKey(_torrent), receipt);
        PublishPositiveRescueHistory();
        _history[0]!["data"]!["droppedPath"] = receipt.Path;

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().BeEmpty();
        MaintenancePersistence.Read<ImportRescueReceipt>(_db, RescueKey(_torrent)).Stage.Should().Be(stage);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
    }

    [Fact]
    public void NativeImportKeysDistinguishPosixLiteralAndPreserveWindowsCaseSemantics()
    {
        ArrImportService.ClientPathKey(@"/downloads/A\B/video.mkv").Should().Be(@"/downloads/A\B/video.mkv");
        ArrImportService.ClientPathKey(@"/downloads/A\B/video.mkv").Should().NotBe(ArrImportService.ClientPathKey("/downloads/A/B/video.mkv"));
        ArrImportService.ClientPathKey(@"c:\Downloads\Movie.mkv").Should().Be(ArrImportService.ClientPathKey("C:/downloads/movie.mkv"));
    }

    [Fact]
    public void LegacyRejectionAndRescueCannotTreatSlashAliasAsCurrentNativeScope()
    {
        _torrent.SavePath = @"/downloads/A\B";
        _torrent.ContentPath = @"/downloads/A\B/Movie";
        _torrent.EndpointBinding = new string('a', 64);
        var plan = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = _torrent.EndpointBinding,
            AddedOn = _torrent.AddedOn,
            SavePath = "/downloads/A/B",
            ContentPath = "/downloads/A/B/Movie",
            QueueRejectionReconciled = true,
            Files = [new() { State = "blocked" }]
        };
        plan.IsReconciledQueueRejection(_torrent).Should().BeFalse();
        new ImportRescueReceipt
        {
            AddedOn = _torrent.AddedOn,
            ClientEndpointBinding = _torrent.EndpointBinding,
            SavePath = plan.SavePath,
            ContentPath = plan.ContentPath
        }.MatchesTorrentScope(_torrent).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovieSync_UsesExactInstalledFileAndClearsScoreOnReplacement(bool batchUnsupported)
    {
        _batchUnsupported = batchUnsupported;
        _movieFileId = 6755;
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, _config, _db);
        await sync.SyncAsync("Radarr-Movies");
        var movie = await _db.Movies.AsNoTracking().SingleAsync();
        movie.MovieFileId.Should().Be(6755);
        movie.CustomFormatScore.Should().Be(1730);
        movie.CustomFormatNames.Should().Equal("HDR");
        _fileBatches.Should().ContainSingle().Which.Should().Equal(6755);

        _movieFileId = 6756;
        _installedScore = null;
        await sync.SyncAsync("Radarr-Movies");
        movie = await _db.Movies.AsNoTracking().SingleAsync();
        movie.MovieFileId.Should().Be(6756);
        movie.CustomFormatScore.Should().BeNull();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RadarrMovieMetadataUsesVerifiedFileWithLegacyOrStreamMediaInfo(bool streamMetadata, bool batchUnsupported)
    {
        _serverVersion = streamMetadata ? "7.1.2.11103" : "6.4.4.10685";
        _fileMediaInfo = streamMetadata
            ? JObject.Parse("""{"resolution":"1920x1080","audioStreams":[{"codec":"AAC","language":"eng"}],"subtitleStreams":[{"language":"eng"}]}""")
            : JObject.Parse("""{"resolution":"1920x1080","audioCodec":"AAC","audioLanguages":"eng","subtitles":"eng"}""");
        _batchUnsupported = batchUnsupported;
        _movieFileId = 6755;
        _installedCutoff = true;
        _embeddedCutoff = false;
        using var client = new RadarrClient(_config.ArrInstances["Radarr-Movies"].URI, _config.ArrInstances["Radarr-Movies"].APIKey);
        (await client.GetSystemInfoAsync()).Version.Should().Be(_serverVersion);

        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, _config, _db);
        await sync.SyncAsync("Radarr-Movies");
        var movie = await _db.Movies.AsNoTracking().SingleAsync();
        movie.MovieFileId.Should().Be(6755);
        movie.QualityMet.Should().BeFalse("the scoped installed file supersedes the embedded cutoff");
        movie.CustomFormatScore.Should().Be(1730);
        movie.CustomFormatNames.Should().Equal("HDR");
        _fileBatches.Should().ContainSingle().Which.Should().Equal(6755);
    }

    [Fact]
    public async Task RadarrMovieMetadataDoesNotUseContradictoryParents()
    {
        _movieFileId = 6755;
        _installedCutoff = _embeddedCutoff = true;
        _fileMovieId = 11;
        _embeddedMovieId = 12;
        var issues = new Mock<IOperationalIssueReporter>();
        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, _config, _db, null, null, issues.Object);
        await sync.SyncAsync("Radarr-Movies");
        var movie = await _db.Movies.AsNoTracking().SingleAsync();
        movie.MovieFileId.Should().Be(6755);
        movie.QualityMet.Should().BeFalse("unattributed metadata cannot prove the cutoff is met");
        movie.CustomFormatScore.Should().BeNull();
        movie.CustomFormatNames.Should().BeNull();
        movie.Reason.Should().Be(ArrSyncService.MovieFileMetadataUnavailable);
        issues.Verify(i => i.ReportAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.movie-file-metadata"), It.IsAny<CancellationToken>()), Times.Once());
        var arr = _config.ArrInstances["Radarr-Movies"];
        arr.Search.SearchMissing = true;
        await _db.Movies.ExecuteUpdateAsync(query => query.SetProperty(row => row.Monitored, true));
        var executor = new Mock<ISearchExecutor>(MockBehavior.Strict);
        executor.Setup(item => item.ExecuteSearchesAsync("Radarr-Movies",
            It.Is<IEnumerable<SearchCandidate>>(items => !items.Any()), It.IsAny<CancellationToken>())).ReturnsAsync(new SearchResult());
        var media = new ArrMediaService(NullLogger<ArrMediaService>.Instance, _db, _config, executor.Object, sync);
        await media.SearchMissingMediaAsync("movies");
        arr.Search.DoUpgradeSearch = true;
        await media.SearchQualityUpgradesAsync("movies");
        (await media.GetCustomFormatUnmetMediaAsync("movies")).UnmetMedia.Should().BeEmpty();

        _fileMovieId = null; // Earlier/partial compatible resources may omit the parent while the movie links the exact file ID.
        _installedCutoff = true;
        await sync.SyncAsync("Radarr-Movies");
        movie = await _db.Movies.AsNoTracking().SingleAsync();
        movie.QualityMet.Should().BeFalse();
        movie.CustomFormatScore.Should().Be(1730);
        movie.Reason.Should().NotBe(ArrSyncService.MovieFileMetadataUnavailable);
        issues.Verify(i => i.ResolveVerifiedAsync(It.Is<OperationalIssueReport>(r => r.Code == "arr.sync.movie-file-metadata"), It.IsAny<DateTime>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(200, true)]
    [InlineData(403, false)]
    public async Task MovieSync_ReconcilesOnlyOlderMovieLookup404sAfterVerifiedCatalog(
        int catalogStatus, bool emptyCatalog)
    {
        _movieCatalogStatus = catalogStatus;
        _emptyMovieCatalog = emptyCatalog;
        const string instance = "Radarr-Movies";
        var old = DateTime.UtcNow.AddMinutes(-1);
        _db.Movies.AddRange(
            new() { ArrInstance = instance, ArrId = 10, TmdbId = 123, OriginalProfileId = 2 },
            new() { ArrInstance = instance, ArrId = 11, TmdbId = 124 });
        AddIssue("11", 404, old);
        AddIssue("12", 404, old); // Already pruned from the local catalog.
        AddIssue("10", 404, old);
        AddIssue("13", 403, old);
        AddIssue("14", 404, DateTime.UtcNow.AddHours(1));
        AddIssue("15", 404, old, "profile.restore");
        AddIssue("16", 404, old, operation: "PUT /api/v3/movie/16");
        await _db.SaveChangesAsync();

        var sync = new ArrSyncService(NullLogger<ArrSyncService>.Instance, _config, _db, null, null, _issues.Object);
        if (catalogStatus == 200)
            await sync.SyncAsync(instance);
        else
            await FluentActions.Awaiting(() => sync.SyncAsync(instance)).Should().ThrowAsync<ArrApiException>();

        var resolved = _issues.Invocations.Where(i => i.Method.Name == nameof(IOperationalIssueReporter.ResolveVerifiedAsync))
            .Select(i => (OperationalIssueReport)i.Arguments[0]!).Where(report => report.SubjectType == "profile").ToList();
        if (catalogStatus == 200 && !emptyCatalog)
        {
            resolved.Select(r => r.SubjectId).Should().BeEquivalentTo(["11", "12"]);
            (await _db.Movies.AsNoTracking().SingleAsync()).OriginalProfileId.Should().Be(2);
        }
        else resolved.Should().BeEmpty();

        void AddIssue(string id, int status, DateTime observed, string code = "profile.prepare", string? operation = null)
        {
            var failure = FailureDiagnostics.Create("Arr", operation ?? $"Get /api/v3/movie/{id}", "http-rejected", status: status);
            _db.OperationalIssues.Add(new()
            {
                Code = code,
                ArrInstance = instance,
                SubjectType = "profile",
                SubjectId = id,
                LastObserved = observed,
                EvidenceJson = System.Text.Json.JsonSerializer.Serialize(new IssueEvidence(Failure: failure))
            });
        }
    }

    [Fact]
    public async Task MovieFileBatch_DeduplicatesRequestsAndDiscardsUnrequestedFiles()
    {
        _movieFileId = 6755;
        var arr = _config.ArrInstances["Radarr-Movies"];
        using var client = new RadarrClient(arr.URI, arr.APIKey);
        var files = await client.GetInstalledMovieFilesAsync([6755, 6756, 6755], CancellationToken.None);
        _fileBatches.Should().ContainSingle().Which.Should().Equal(6755, 6756);
        files.Keys.Should().Equal(6755);
    }

    [Fact]
    public async Task TorrentCheck_ReusesQueueAndRevalidatesAgainstTheCurrentFile()
    {
        _queue[0]!["customFormatScore"] = 900;
        _pathMappings = [];
        _movieFileId = 6755;
        _db.Movies.Add(new() { ArrInstance = "Radarr-Movies", ArrId = 10, HasFile = true, MovieFileId = 6755, CustomFormatScore = 1730 });
        await _db.SaveChangesAsync();
        var service = Service();
        using var scan = service.BeginCustomFormatScan("movies", CancellationToken.None);
        (await service.IsCustomFormatUnmetAsync(_torrent, "movies")).Should().BeTrue();
        (await service.IsCustomFormatUnmetAsync(new TorrentInfo { Hash = "other download", ClientInstanceId = _torrent.ClientInstanceId, AddedOn = 1, Category = "movies", ContentPath = "/downloads/Other", SavePath = "/downloads" }, "movies")).Should().BeFalse();
        _queueReads.Should().Be(1);

        _movieFileId = 6756;
        _installedScore = 800;
        (await service.ConfirmCustomFormatUnmetAsync(_torrent, "movies", CancellationToken.None)).Should().BeFalse();
        _installedScore = null;
        (await service.ConfirmCustomFormatUnmetAsync(_torrent, "movies", CancellationToken.None)).Should().BeFalse();
        _installedScore = 1730;
        (await service.ConfirmCustomFormatUnmetAsync(_torrent, "movies", CancellationToken.None)).Should().BeTrue();
        _queue[0]!["customFormatScore"] = 1730;
        (await service.ConfirmCustomFormatUnmetAsync(_torrent, "movies", CancellationToken.None)).Should().BeFalse();
    }

    [Theory]
    [InlineData("named")]
    [InlineData("unnamed-unique")]
    [InlineData("unnamed-ambiguous")]
    [InlineData("unnamed-unreachable")]
    [InlineData("unknown-named")]
    public async Task CustomFormatQueueAttributionIsScopedToTheClientAndReusesOneScan(string mode)
    {
        _movieFileId = 6755;
        _pathMappings = [];
        _downloadClients = [];
        _db.Movies.Add(new() { ArrInstance = "Radarr-Movies", ArrId = 10, HasFile = true, MovieFileId = 6755, CustomFormatScore = 1730 });
        await _db.SaveChangesAsync();
        _config.TorrentClients["second"] = new() { Host = "second" };
        var other = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            Category = "movies",
            AddedOn = 2,
            SavePath = "/other",
            ContentPath = mode == "unnamed-ambiguous" ? _torrent.ContentPath : "/other/Movie"
        };
        var second = new Mock<ITorrentClient>();
        second.Setup(c => c.GetTorrentAsync(other.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(other);
        if (mode != "unnamed-unreachable") _registry.Setup(r => r.GetClient("second")).Returns(second.Object);
        var originalRow = (JObject)_queue[0]!;
        originalRow["customFormatScore"] = 900;
        var sibling = (JObject)originalRow.DeepClone();
        sibling["id"] = 8; sibling["outputPath"] = other.ContentPath;
        sibling["customFormatScore"] = 2000;
        _queue.Add(sibling);
        if (mode is "named" or "unknown-named")
        {
            JObject Route(string label, string host, int id) => new()
            {
                ["id"] = id,
                ["name"] = label,
                ["implementation"] = "QBittorrent",
                ["fields"] = new JArray(new JObject { ["name"] = "host", ["value"] = host },
                    new JObject { ["name"] = "port", ["value"] = 8080 }, new JObject { ["name"] = "useSsl", ["value"] = false })
            };
            _downloadClients = [Route("First", "fixture", 10), Route("Second", "second", 11)];
            originalRow["downloadClient"] = mode == "named" ? "First" : "Unverified";
            sibling["downloadClient"] = "Second";
        }
        var service = Service();
        using var scan = service.BeginCustomFormatScan("movies", default);
        var firstRejected = mode is "named" or "unnamed-unique";
        (await service.IsCustomFormatUnmetAsync(_torrent, "movies")).Should().Be(firstRejected);
        (await service.IsCustomFormatUnmetAsync(other, "movies")).Should().BeFalse("another client's low score cannot reject this torrent");
        _queueReads.Should().Be(1);
        Assert.InRange(_routeReads, 0, 1);
        Assert.InRange(_mappingReads, 0, 1);
        if (mode == "named")
        {
            (await service.ConfirmCustomFormatUnmetAsync(other, "movies", default)).Should().BeFalse();
            sibling["customFormatScore"] = 800;
            (await service.ConfirmCustomFormatUnmetAsync(other, "movies", default)).Should().BeTrue();
            _queueReads.Should().Be(4);
        }
    }

    [Theory]
    [InlineData("missing-score")]
    [InlineData("string-score")]
    [InlineData("string-movie")]
    [InlineData("duplicate-profile")]
    [InlineData("changed-incarnation")]
    [InlineData("changed-registry")]
    [InlineData("changed-queue")]
    [InlineData("changed-route")]
    public async Task CustomFormatRejectionRequiresTypedEvidenceAndCurrentTarget(string mode)
    {
        _movieFileId = 6755;
        _pathMappings = [];
        _queue[0]!["customFormatScore"] = 900;
        switch (mode)
        {
            case "missing-score": ((JObject)_queue[0]!).Remove("customFormatScore"); break;
            case "string-score": _queue[0]!["customFormatScore"] = "900"; break;
            case "string-movie": _queue[0]!["movieId"] = "10"; break;
            case "duplicate-profile":
                _scoreProfiles = [new JObject { ["id"] = 2, ["name"] = "A" }, new JObject { ["id"] = 2, ["name"] = "B" }];
                break;
            case "changed-incarnation":
                var replacement = new TorrentInfo
                {
                    Hash = _torrent.Hash,
                    AddedOn = _torrent.AddedOn + 1,
                    ClientInstanceId = _torrent.ClientInstanceId,
                    SavePath = _torrent.SavePath,
                    ContentPath = _torrent.ContentPath,
                    Category = "movies"
                };
                _duringMovieFileRead = () => _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement);
                break;
            case "changed-registry":
                _duringMovieFileRead = () => _registry.Setup(r => r.GetClient("fixture")).Returns(Mock.Of<ITorrentClient>());
                break;
            case "changed-queue":
                _duringMovieFileRead = () => _queue[0]!["customFormatScore"] = 2000;
                break;
            case "changed-route":
                _queue[0]!["downloadClient"] = "First";
                _downloadClients = [new JObject { ["id"] = 10, ["name"] = "First", ["implementation"] = "QBittorrent",
                    ["fields"] = new JArray(new JObject { ["name"] = "host", ["value"] = "fixture" },
                        new JObject { ["name"] = "port", ["value"] = 8080 }, new JObject { ["name"] = "useSsl", ["value"] = false }) }];
                _duringMovieFileRead = () => _downloadClients![0]!["fields"]![0]!["value"] = "replacement";
                break;
        }
        (await Service().ConfirmCustomFormatUnmetAsync(_torrent, "movies", default)).Should().BeFalse();
    }

    [Theory]
    [InlineData(0, 700, 700, true, false)]
    [InlineData(0, 700, 750, true, true)]
    [InlineData(6755, 700, 725, true, false)]
    [InlineData(6755, 700, 725, false, true)]
    [InlineData(6755, 850, 800, true, false)]
    [InlineData(6755, 700, 650, false, false)]
    public async Task Import_RequiresCurrentScoreAndOptionalMinimum(int fileId, int installed, int incoming, bool enforce, bool allowed)
    {
        _movieFileId = fileId;
        _installedScore = installed;
        _config.ArrInstances["Radarr-Movies"].Search.ForceMinimumCustomFormat = enforce;
        _preview[0]!["customFormatScore"] = incoming;
        await Service().TriggerImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
    }

    [Theory]
    [InlineData("radarr", false)]
    [InlineData("sonarr", false)]
    [InlineData("radarr", true)]
    public async Task ImportUsesCaseSensitiveDownloadIdForBothPreviews(string type, bool hasQueueEvidence)
    {
        _torrent.Hash = new string('a', 40);
        var arrId = _torrent.Hash.ToUpperInvariant();
        _caseSensitivePreviewId = arrId;
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _torrent);
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);
        if (hasQueueEvidence) _queue[0]!["downloadId"] = arrId;
        else _queue = [];
        _preview[0]!["downloadId"] = arrId;
        _preview[0]!["customFormatScore"] = 750;

        _config.ArrInstances["Radarr-Movies"].Type = type;
        if (type == "sonarr")
        {
            _preview[0]!["series"] = new JObject { ["id"] = 10 };
            _preview[0]!["episodes"] = new JArray(new JObject { ["id"] = 11 });
        }

        var result = await Service().TriggerImportAsync(_torrent, "movies");

        result.Success.Should().BeTrue(result.Message);
        _previewIds.Should().Equal(hasQueueEvidence ? [arrId, arrId] : [_torrent.Hash, arrId, arrId]);
        _commands.Single()["files"]![0]!["downloadId"]!.Value<string>().Should().Be(arrId);
    }

    [Fact]
    public async Task RadarrRescueUsesTheExactDownloadIdFromTheMatchingQueueRecord()
    {
        var arrId = _torrent.Hash.ToUpperInvariant();
        _caseSensitivePreviewId = arrId;
        _queue[0]!["downloadId"] = arrId;
        _preview[0]!["downloadId"] = arrId;

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);

        _previewIds.Should().Equal(arrId);
        _commands.Single()["files"]![0]!["downloadId"]!.Value<string>().Should().Be(arrId);
    }

    [Fact]
    public async Task RadarrRescueDoesNotSubmitStaleDownloadIdSpelling()
    {
        _torrent.Hash = new string('a', 40);
        var arrId = _torrent.Hash.ToUpperInvariant();
        _caseSensitivePreviewId = arrId;
        _refreshNormalizesDownloadId = true;
        _queue[0]!["downloadId"] = arrId;
        _preview[0]!["downloadId"] = arrId;
        _config.ArrInstances["Radarr-Movies"].Search.ForceMinimumCustomFormat = false;
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _torrent);
        _client.Setup(client => client.GetTorrentFilesAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _files);

        var service = Service();
        var stale = await service.TryRescueImportAsync(_torrent, "movies");
        _commands.Should().BeEmpty();
        stale.Should().Be(ImportRescueOutcome.NotApplicable);

        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Single()["files"]![0]!["downloadId"]!.Value<string>().Should().Be(_torrent.Hash);
    }

    [Fact]
    public async Task Import_RechecksTheReplacementFileAndScoreBeforeSubmitting()
    {
        _movieFileId = 6755;
        _installedScore = 700;
        _preview[0]!["customFormatScore"] = 800;
        _replaceBeforeImportConfirmation = true;

        var result = await Service().TriggerImportAsync(_torrent, "movies");

        _commands.Should().BeEmpty();
        result.Message.Should().Contain("eligibility changed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedLegacyFilterKeepsRescuePendingInsteadOfDispatchOrNotApplicable(bool extension)
    {
        var policy = _config.ArrInstances["Radarr-Movies"].Torrent;
        if (extension) policy.FileExtensionAllowlist = ["[invalid"];
        else policy.FileNameExclusionRegex = ["[invalid"];
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Rescue_EnforcesMinimumForFirstImport()
    {
        _config.ArrInstances["Radarr-Movies"].Search.ForceMinimumCustomFormat = true;
        _preview[0]!["customFormatScore"] = 749;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.NotApplicable);
        _commands.Should().BeEmpty();
    }

    [Fact]
    public void ScoreComparison_DistinguishesZeroNegativeAndUnavailableScores()
    {
        ArrImportService.AssessCustomFormat(0, [0], true, 0).Should().Be(ArrImportService.FormatAssessment.Accepted);
        ArrImportService.AssessCustomFormat(-5, [-5], false, null).Should().Be(ArrImportService.FormatAssessment.Accepted);
        ArrImportService.AssessCustomFormat(-10, [-5], false, 100).Should().Be(ArrImportService.FormatAssessment.BelowCurrent);
        ArrImportService.AssessCustomFormat(20, [null], true, 30).Should().Be(ArrImportService.FormatAssessment.Unavailable);
        ArrImportService.AssessCustomFormat(20, [], true, null).Should().Be(ArrImportService.FormatAssessment.Unavailable);
    }

    [Fact]
    public async Task ConcurrentObserversShareOneDurableClaim()
    {
        using var secondDb = OpenDb();
        var outcomes = await Task.WhenAll(Service().TryRescueImportAsync(_torrent, "movies"),
            Service(secondDb).TryRescueImportAsync(_torrent, "movies"));
        outcomes.Should().OnlyContain(outcome => outcome == ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
        HasPendingReceipt(secondDb).Should().BeTrue();
    }

    [Fact]
    public async Task OneMatchCopiesOnceAndOnlyCorrelatedHistoryConfirmsAcrossRestart()
    {
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
        var command = _commands.Single();
        command["name"]!.Value<string>().Should().Be("ManualImport");
        command["importMode"]!.Value<string>().Should().Be("Copy");
        command["files"]![0]!["movieId"]!.Value<int>().Should().Be(10);
        command["files"]![0]!["quality"]!["revision"]!["version"]!.Value<int>().Should().Be(2);
        HasPendingReceipt(_db).Should().BeTrue();
        _queue = [];
        using var restartedDb = OpenDb();
        var restarted = Service(restartedDb);
        (await restarted.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _history = [new JObject { ["id"] = 99, ["movieId"] = 20, ["downloadId"] = _torrent.Hash,
            ["eventType"] = "downloadFolderImported", ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/Movie/video.mkv" } }];
        (await restarted.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _history[0]!["movieId"] = 10;
        (await restarted.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        HasPendingReceipt(restartedDb).Should().BeFalse();
        _commands.Should().ContainSingle();
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private RegisteredTorrentClient BindRescueEndpoint(int port, bool present = true)
    {
        var registered = new RegisteredTorrentClient(new RescueEndpointFixture(port,
            () => present ? [CopyRescueTorrent()] : [], () => _files));
        _registry.Setup(registry => registry.GetClient("fixture")).Returns(registered);
        _registry.Setup(registry => registry.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        _torrent.EndpointBinding = registered.EndpointBinding;
        return registered;
    }

    private TorrentInfo CopyRescueTorrent() => new()
    {
        Hash = _torrent.Hash,
        AddedOn = _torrent.AddedOn,
        ClientInstanceId = _torrent.ClientInstanceId,
        Category = _torrent.Category,
        ContentPath = _torrent.ContentPath,
        SavePath = _torrent.SavePath,
        CompletionOn = _torrent.CompletionOn,
        Progress = _torrent.Progress,
        AmountLeft = _torrent.AmountLeft,
        State = _torrent.State,
        Name = _torrent.Name,
        Tags = _torrent.Tags
    };

    private sealed class RescueEndpointFixture(int port, Func<List<TorrentInfo>> inventory,
        Func<List<TorrentFileRecord>> files)
        : QBittorrentClient("127.0.0.1", port, "fixture", "fixture", instanceId: "fixture")
    {
        public override Task<List<TorrentInfo>> GetTorrentsAsync(string? category = null, string? sort = null,
            CancellationToken cancellationToken = default) => Task.FromResult(inventory());
        public override Task<TorrentInfo?> GetTorrentAsync(string hash, CancellationToken ct = default)
            => Task.FromResult(inventory().SingleOrDefault(item => item.Hash.Equals(hash, StringComparison.OrdinalIgnoreCase)));
        public override Task<List<TorrentFile>> GetTorrentFilesAsync(string hash, CancellationToken ct = default) =>
            Task.FromResult(files().Select(file => new TorrentFile
            {
                Index = file.Index,
                Name = file.Name,
                Size = file.Size,
                Progress = file.Progress,
                Priority = file.Priority
            }).ToList());
    }

    private void PublishPositiveRescueHistory()
    {
        _queue = [];
        _history = [new JObject { ["id"] = 99, ["movieId"] = 10, ["downloadId"] = _torrent.Hash,
            ["eventType"] = "downloadFolderImported", ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/Movie/video.mkv" } }];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedEarlierRescueCannotAuthorizeReplacementEndpoint(bool legacy)
    {
        using var original = legacy ? null : BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        using var replacement = BindRescueEndpoint(10002);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().NotBe(ImportRescueOutcome.Confirmed);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task StaleImportedLibraryFlagCannotAuthorizeReplacementAndCurrentPlanCanSupersedeHold()
    {
        using var original = BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = "fixture",
            Category = "movies",
            ArrInstance = "Radarr-Movies",
            TorrentAddedOn = _torrent.AddedOn,
            Imported = true
        });
        await _db.SaveChangesAsync();

        using var replacement = BindRescueEndpoint(10002);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, replacement, _config, _torrent, default))
            .Should().BeFalse();

        // A current-scope modern receipt supersedes the obsolete legacy hold, but its final payload proof must still pass.
        var arr = _config.ArrInstances["Radarr-Movies"];
        MaintenancePersistence.Write(_db, ImportPlanReceipt.Key(_torrent), new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = "fixture",
            ClientEndpointBinding = _torrent.EndpointBinding,
            Instance = "Radarr-Movies",
            Server = ArrActivityTracking.ServerKey(arr),
            Type = "radarr",
            AddedOn = _torrent.AddedOn,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            State = "confirmed",
            NativePathKeys = true,
            Files =
            [
                new ImportPlanFile
                {
                    State = "confirmed",
                    SubmittedAt = _clock.Now.ToUnixTimeSeconds(),
                    MediaIds = [10],
                    Source = "Movie/video.mkv",
                    Path = "/downloads/Movie/video.mkv",
                    NativeOwnedPath = "/downloads/Movie/video.mkv",
                    OwnedPath = ArrImportService.ClientPathKey("/downloads/Movie/video.mkv")
                }
            ]
        });
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeFalse();
        (await ArrImportService.ConfirmedImportStillAllowsRemovalAsync(_db, replacement, _config, _torrent, default))
            .Should().BeFalse("the fixture modern receipt has no actual payload proof");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PriorIncarnationPlanDoesNotMaskCurrentConfirmedRescueStatus(bool replaceEndpoint)
    {
        using var original = BindRescueEndpoint(10001);
        var oldBinding = original.EndpointBinding;
        if (!replaceEndpoint) _torrent.AddedOn = 2;
        using var replacement = replaceEndpoint ? BindRescueEndpoint(10002) : null;
        var originalQueue = (JArray)_queue.DeepClone();
        var server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]);
        var old = new ImportPlanReceipt
        {
            Hash = _torrent.Hash,
            Client = _torrent.ClientInstanceId,
            ClientEndpointBinding = oldBinding,
            Instance = "Radarr-Movies",
            Server = server,
            Type = "radarr",
            AddedOn = 1,
            ContentPath = _torrent.ContentPath,
            SavePath = _torrent.SavePath,
            NativePathKeys = true,
            State = "confirmed",
            Files = [new() { State = "confirmed", SubmittedAt = 3, Source = "source", Path = "/downloads/Movie/video.mkv",
                NativeOwnedPath = "/downloads/Movie/video.mkv", OwnedPath = "/downloads/Movie/video.mkv", MediaIds = [10], ParentId = 10 }]
        };
        var oldKey = ImportReceiptScope.Key(_torrent, server, "radarr", "import-plan");
        MaintenancePersistence.Write(_db, oldKey, old);
        var prior = MaintenancePersistence.ReadRaw(_db, oldKey);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        _queue = originalQueue;
        var status = await Service().ReadImportStatusAsync(_torrent, "movies", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, oldKey).Should().Be(prior);
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("command")]
    [InlineData("transport")]
    [InlineData("native-unavailable")]
    public async Task HistoricalRescueStaysConfirmedWhileCurrentCleanupIsHeld(string scenario)
    {
        using var native = BindRescueEndpoint(10001);
        var originalQueue = (JArray)_queue.DeepClone();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        var saved = MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent));
        if (scenario == "queue") _queue = originalQueue;
        if (scenario == "command") _commandInventory[0]!["status"] = "started";
        if (scenario == "transport") { _stop.Cancel(); _listener.Stop(); }
        if (scenario == "native-unavailable") _registry.Setup(registry => registry.GetClient("fixture")).Returns((ITorrentClient?)null);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        var status = await Service().ReadImportStatusAsync(_torrent, "movies", DateTimeOffset.UnixEpoch, default);
        status.Imported.Should().BeTrue(); status.SourceHeld.Should().BeTrue();
        MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent)).Should().Be(saved);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task DirectModernImportCannotReplayHistoricalRescueAfterNativeRelocation()
    {
        using var native = BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        var before = MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent));
        _torrent.SavePath = "/relocated";
        _torrent.ContentPath = "/relocated/Movie";
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld);
        (await Service().TriggerImportAsync(_torrent, "movies")).Success.Should().BeFalse();
        MaintenancePersistence.ReadRaw(_db, RescueKey(_torrent)).Should().Be(before);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task OriginalPendingRescueCanSettleAfterNativeCategoryChangesWithoutReplay()
    {
        using var native = BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        AddArrSharingServer();
        _torrent.Category = "other";
        PublishPositiveRescueHistory();
        await Service().ReconcileImportRescuesAsync("movies");
        MaintenancePersistence.Read<ImportRescueReceipt>(_db, RescueKey(_torrent)).Stage.Should().Be("confirmed");
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task PendingRescueCannotBeSettledByReplacementEndpoint(bool legacy, bool missing)
    {
        using var original = legacy ? null : BindRescueEndpoint(10001);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _db.TorrentLibrary.Add(new()
        {
            Hash = _torrent.Hash,
            QbitInstance = "fixture",
            Category = "movies",
            ArrInstance = "Radarr-Movies",
            TorrentAddedOn = _torrent.AddedOn,
            ImportSubmittedAt = _clock.Now.ToUnixTimeSeconds()
        });
        await _db.SaveChangesAsync();
        PublishPositiveRescueHistory();
        using var replacement = BindRescueEndpoint(10002, present: !missing);
        _clock.Now = _clock.Now.AddMinutes(16);
        if (missing) await Service().ReconcileImportRescuesAsync("movies");
        else (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        (await _db.TorrentLibrary.AsNoTracking().SingleAsync()).Imported.Should().BeFalse();
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task ConfirmedRescueStillRequiresCurrentRegisteredEndpointForOldSnapshot()
    {
        using var original = BindRescueEndpoint(10001);
        var originalBinding = _torrent.EndpointBinding;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        using var replacement = BindRescueEndpoint(10002);
        _torrent.EndpointBinding = originalBinding;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().NotBe(ImportRescueOutcome.Confirmed);
    }

    [Fact]
    public async Task RescuePositiveHistoryRequiresObservedZeroRemainingOnFreshTorrent()
    {
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        TorrentInfo WithoutRemainingBytes() => new()
        {
            Hash = _torrent.Hash,
            ClientInstanceId = _torrent.ClientInstanceId,
            AddedOn = _torrent.AddedOn,
            Category = _torrent.Category,
            SavePath = _torrent.SavePath,
            ContentPath = _torrent.ContentPath,
            Progress = 1,
            State = _torrent.State
        };
        var current = WithoutRemainingBytes();
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [current]);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        current.AmountLeft = 0;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        current = WithoutRemainingBytes();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.ConfirmedSourceHeld,
            "verified Arr history remains confirmed while missing native evidence prevents cleanup");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingRescueQueueIdentityCannotEstablishClearance(bool malformedEnvelope)
    {
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        if (malformedEnvelope)
            _queueEnvelopeOverride = new JObject { ["page"] = 1, ["pageSize"] = 1000 };
        else _queue = [new JObject { ["id"] = 11, ["downloadId"] = JValue.CreateNull() }];
        _clock.Now = _clock.Now.AddMinutes(16);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task BackgroundReconciliationRequiresHistoryAndTerminalCommandWithoutReaddedDownload(
        bool imported, bool activeCommand, bool readded)
    {
        Func<List<TorrentInfo>> inventory = () => [CopyRescueTorrent()];
        using var registered = new RegisteredTorrentClient(new RescueEndpointFixture(10001, () => inventory(), () => _files));
        _registry.Setup(r => r.GetClient("fixture")).Returns(registered);
        _registry.Setup(r => r.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["fixture"] = registered });
        _torrent.EndpointBinding = registered.EndpointBinding;
        var service = Service();
        await service.TryRescueImportAsync(_torrent, "movies");
        var libraryRow = new Torrentarr.Infrastructure.Database.Models.TorrentLibrary
        {
            Hash = _torrent.Hash,
            QbitInstance = "fixture",
            Category = "movies",
            ArrInstance = "Radarr-Movies",
            ImportSubmittedAt = _clock.Now.ToUnixTimeSeconds()
        };
        TorrentLibraryIdentity.Bind(libraryRow, _torrent, _config);
        if (readded) libraryRow.TorrentAddedOn = 2;
        _db.TorrentLibrary.Add(libraryRow);
        await _db.SaveChangesAsync();
        _queue = [];
        if (imported) _history = [new JObject { ["id"] = 99, ["movieId"] = 10, ["downloadId"] = _torrent.Hash,
            ["eventType"] = "downloadFolderImported", ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/Movie/video.mkv" } }];
        if (activeCommand) _commandInventory[0]!["status"] = "started";
        _config.ArrInstances["Radarr-Movies"].Torrent.RescueBlockedImports = false;

        AddArrSharingServer();
        await service.ReconcileImportRescuesAsync("other");
        HasPendingReceipt(_db).Should().BeTrue();
        var components = ConfigurationDependencies.Calculate(Newtonsoft.Json.JsonConvert.SerializeObject(_config), 1);
        _config.Apply(_config, 1, components);
        using var operation = _config.BeginOperation("Radarr-Movies");
        inventory = () => { _config.Apply(_config, 2, components); return readded ? [new TorrentInfo { Hash = _torrent.Hash, AddedOn = 2 }] : []; };
        await service.ReconcileImportRescuesAsync("movies");
        _config.LatestRevision.Should().Be(2);

        _db.ChangeTracker.Clear();
        var confirmed = imported && !activeCommand && !readded;
        (await _db.TorrentLibrary.SingleAsync()).Imported.Should().Be(confirmed);
        HasPendingReceipt(_db).Should().Be(!confirmed);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task FailedSubmissionAndRestartDoNotRepeatAnUncertainAttempt()
    {
        _commandStatus = 500;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        using var restartedDb = OpenDb();
        _config.ArrInstances["Radarr-Movies"].Torrent.RescueBlockedImports = false;
        (await Service(restartedDb).TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _clock.Now = _clock.Now.AddMinutes(16);
        (await Service(restartedDb).TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _config.ArrInstances["Radarr-Movies"].Torrent.RescueBlockedImports = true;
        (await Service(restartedDb).TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task SubmissionTimeoutRetainsClaimAndCannotSubmitTwice()
    {
        _commandDelay = TimeSpan.FromSeconds(18);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        using var restartedDb = OpenDb();
        (await Service(restartedDb).TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task FixtureCanStopWithADisconnectedClientAndPendingDelayedResponse()
    {
        await using var fixture = new ArrImportRescueTests { _commandDelay = TimeSpan.FromMinutes(1) };
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        using var body = new StringContent("{\"name\":\"ManualImport\"}", Encoding.UTF8, "application/json");
        var response = client.PostAsync(fixture._config.ArrInstances["Radarr-Movies"].URI + "/api/v3/command", body, disconnect.Token);
        while (fixture._commands.IsEmpty)
            await Task.Delay(10, timeout.Token);
        disconnect.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
        fixture._commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not-json")]
    public async Task UnreadableReceiptCannotLoseItsClaimOrAuthorizeRemoval(string data)
    {
        var key = RescueKey(_torrent);
        _db.MaintenanceState.Add(new() { Key = key, Data = data });
        await _db.SaveChangesAsync();
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        ImportRescueReceipt.BlocksRemoval(_db, _torrent, TorrentRemovalIntent.OrdinaryRetirement).Should().BeTrue();
        _commands.Should().BeEmpty();
        (await _db.MaintenanceState.AsNoTracking().SingleAsync()).Data.Should().Be(data);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANewFailureIncidentRequiresAnObservedClearBeforeAnotherAttempt(bool mapped)
    {
        if (mapped)
        {
            _queue[0]!["outputPath"] = Path.Combine(_directory, "Movie").Replace('\\', '/');
            _preview[0]!["path"] = Path.Combine(_directory, "Movie", "video.mkv").Replace('\\', '/');
        }
        _commandStatus = 500;
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _clock.Now = _clock.Now.AddMinutes(16);
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _queue[0]!["id"] = 8;
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _commands.Should().ContainSingle();
        var row = _queue[0]!.DeepClone();
        _queue = [];
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.NotApplicable);
        _queue = [row];
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _queue[0]!["trackedDownloadStatus"] = "ok";
        _queue[0]!["trackedDownloadState"] = "importPending";
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.NotApplicable);
        _queue[0]!["trackedDownloadStatus"] = "warning";
        _queue[0]!["trackedDownloadState"] = "importBlocked";
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().HaveCount(2);
    }

    [Fact]
    public async Task MissingUnselectedSidecarDoesNotBlockAnEligibleMediaFile()
    {
        _files.Add(new() { Index = 1, Name = "Movie/subtitle.srt", Size = 20, Progress = 0, Priority = 0 });
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task MovingTheSameDownloadDoesNotResetAnUncertainIncident()
    {
        _commandStatus = 500;
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        var key = RescueKey(_torrent);
        var originalClaim = _db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data;
        Directory.CreateDirectory(Path.Combine(_directory, "Moved"));
        File.Copy(Path.Combine(_directory, "Movie", "video.mkv"), Path.Combine(_directory, "Moved", "video.mkv"));
        _torrent.ContentPath = "/downloads/Moved";
        _files[0].Name = "Moved/video.mkv";
        _queue[0]!["outputPath"] = _torrent.ContentPath;
        _preview = [Candidate("/downloads/Moved/video.mkv", 10, 4)];
        _clock.Now = _clock.Now.AddMinutes(16);
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Should().ContainSingle();
        _db.MaintenanceState.AsNoTracking().Single(row => row.Key == key).Data.Should().Be(originalClaim);
    }

    [Fact]
    public async Task HistoryCannotConfirmAReaddedTorrentThroughAnOldSnapshot()
    {
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _queue = [];
        _history = [new JObject { ["id"] = 99, ["movieId"] = 10, ["downloadId"] = _torrent.Hash,
            ["eventType"] = "downloadFolderImported", ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/Movie/video.mkv" } }];
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new() { Hash = _torrent.Hash, AddedOn = 2, Category = "movies", State = "uploading", Progress = 1,
                SavePath = _torrent.SavePath, ContentPath = _torrent.ContentPath }]);
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        _commands.Should().ContainSingle();
    }

    [Fact]
    public async Task ArrCanUseTheExplicitlyMappedLocalPathNamespace()
    {
        var output = Path.Combine(_directory, "Movie").Replace('\\', '/');
        var file = Path.Combine(_directory, "Movie", "video.mkv").Replace('\\', '/');
        _queue[0]!["outputPath"] = output;
        _preview[0]!["path"] = file;
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Single()["files"]![0]!["path"]!.Value<string>().Should().Be(file);
    }

    [Theory]
    [InlineData("[{}]")]
    [InlineData("""[{"id":100,"name":"ManualImport","status":"futureStatus"}]""")]
    [InlineData("""[{"id":100,"status":"completed"}]""")]
    public async Task MalformedCommandInventoryCannotConfirmRescueDespitePositiveHistory(string inventory)
    {
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        PublishPositiveRescueHistory();
        _commandInventory = JArray.Parse(inventory);
        _clock.Now = _clock.Now.AddMinutes(16);
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData(201)]
    [InlineData(500)]
    public async Task ActiveImportsKeepTheHoldBeyondTheConfirmationWindow(int responseStatus)
    {
        _commandStatus = responseStatus;
        var service = Service();
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _clock.Now = _clock.Now.AddMinutes(16);
        _commandInventory[0]!["status"] = "started";
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        HasPendingReceipt(_db).Should().BeTrue();
        _commandInventory[0]!["status"] = "completed";
        (await service.TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Unconfirmed);
        _commands.Should().ContainSingle();
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("wrong-movie")]
    [InlineData("wrong-download")]
    [InlineData("rejected")]
    [InlineData("missing-path")]
    [InlineData("incomplete-file")]
    [InlineData("changed-identity")]
    [InlineData("unsupported-warning")]
    public async Task InvalidOrAmbiguousEvidenceCannotSubmitRescue(string scenario)
    {
        switch (scenario)
        {
            case "multiple": _preview.Add(_preview[0]!.DeepClone()); break;
            case "wrong-movie": _preview[0]!["movie"]!["id"] = 20; break;
            case "wrong-download": _preview[0]!["downloadId"] = "other"; break;
            case "rejected": _preview[0]!["rejections"] = new JArray(new JObject { ["reason"] = "Sample" }); break;
            case "incomplete-file": _files[0].Progress = 0; break;
            case "missing-path": File.Delete(Path.Combine(_directory, "Movie", "video.mkv")); break;
            case "changed-identity":
                _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([new() { Hash = _torrent.Hash, AddedOn = 2, Category = "movies", Progress = 1, State = "uploading" }]);
                break;
            case "unsupported-warning": _queue[0]!["statusMessages"] = new JArray(new JObject { ["title"] = "Unrecognized failure" }); break;
        }
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.NotApplicable);
        _commands.Should().BeEmpty();
    }

    [Theory]
    [InlineData("candidate-string", false)]
    [InlineData("candidate-size", false)]
    [InlineData("candidate-quality", false)]
    [InlineData("candidate-file-id", false)]
    [InlineData("string-id", false)]
    [InlineData("string-zero", false)]
    [InlineData("float-zero", false)]
    [InlineData("contradictory-embedded", false)]
    [InlineData("legacy-no-file", true)]
    [InlineData("legacy-no-file-conflict", false)]
    [InlineData("modern-zero", true)]
    public async Task RescueRequiresNativePositiveNoMovieFileEvidence(string scenario, bool allowed)
    {
        var movie = MovieEvidence();
        _movieEvidenceOverride = movie;
        switch (scenario)
        {
            case "candidate-string": _preview[0]!["movie"]!["id"] = "10"; break;
            case "candidate-size": _preview[0]!["size"] = "4"; break;
            case "candidate-quality": _preview[0]!["quality"]!["quality"]!["id"] = "4"; break;
            case "candidate-file-id": _preview[0]!["movieFileId"] = "0"; break;
            case "string-id": movie["id"] = "10"; break;
            case "string-zero": movie["movieFileId"] = "0"; break;
            case "float-zero": movie["movieFileId"] = 0.0; break;
            case "contradictory-embedded": movie["movieFile"] = new JObject { ["id"] = 100, ["movieId"] = 10 }; break;
            case "legacy-no-file": movie.Remove("movieFileId"); break;
            case "legacy-no-file-conflict": movie.Remove("movieFileId"); _movieFileId = 100; break;
            case "modern-zero": movie["hasFile"] = JValue.CreateNull(); break;
        }
        await Service().TryRescueImportAsync(_torrent, "movies");
        _commands.Count.Should().Be(allowed ? 1 : 0);
    }

    [Fact]
    public async Task SharedExcludedExtraIsKeptWhileEligibleMediaIsSubmitted()
    {
        File.WriteAllText(Path.Combine(_directory, "Movie", "extra.exe"), "extra");
        File.WriteAllText(Path.Combine(_directory, "reviewed.txt"), @"\.exe$");
        _config.Settings.SharedFileFilters = [new() { Name = "reviewed", Source = "reviewed.txt" }];
        var policy = _config.ArrInstances["Radarr-Movies"].Torrent;
        policy.SharedFileFilters = ["reviewed"];
        policy.FileExtensionAllowlist = [];
        _files.Add(new() { Index = 1, Name = "Movie/extra.exe", Size = 5, Progress = 1, Priority = 1 });
        _preview.Add(Candidate("/downloads/Movie/extra.exe", 20, 5));
        using var filterStore = new SharedFilterStoreFixture();
        using var filters = new SharedFileFilterService(_config, _issues.Object, NullLogger<SharedFileFilterService>.Instance, filterStore.Scopes);
        await filters.RefreshAsync(default, _directory);
        (await Service(filters: filters).TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Pending);
        _commands.Single()["files"]!.Should().HaveCount(1);
        File.Exists(Path.Combine(_directory, "Movie", "extra.exe")).Should().BeTrue();
    }

    [Fact]
    public async Task SymlinkedLocalMappingCannotAuthorizeRescue()
    {
        if (OperatingSystem.IsWindows()) return; // Symlink creation requires extra privileges on Windows.
        var alias = Path.Combine(_directory, "alias");
        Directory.CreateSymbolicLink(alias, _directory);
        _config.TorrentClients["fixture"].Maintenance.PathMappings[0].LocalPath = alias;

        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.NotApplicable);
        _commands.Should().BeEmpty();
        HasPendingReceipt(_db).Should().BeFalse();
    }

    private void AddArrSharingServer() => _config.ArrInstances["Radarr-Other"] = new()
    {
        URI = _config.ArrInstances["Radarr-Movies"].URI,
        APIKey = _config.ArrInstances["Radarr-Movies"].APIKey,
        Type = "radarr",
        Category = "other"
    };

    private void EnableParking()
    {
        _protection.Setup(service => service.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "failed torrent parking", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var settings = _config.ArrInstances["Radarr-Movies"].Torrent;
        settings.RescueBlockedImports = false;
        settings.FailedTorrentAction = FailedTorrentRouting.Move;
        settings.FailedTorrentDestinations = [new() { Client = "fixture", Category = "parked" }];
        _torrent.AutoManaged = false;
        _client.SetupGet(client => client.Capabilities).Returns(TorrentClientCapabilities.QBittorrent);
        _client.Setup(client => client.GetCategoriesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new Dictionary<string, TorrentClientCategory> { ["parked"] = new() { Name = "parked" } });
        _client.Setup(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()))
            .Callback(() => _torrent.Category = "parked").ReturnsAsync(true);
    }

    [Theory]
    [InlineData("distinct", "done")]
    [InlineData("distinct", "queue")]
    [InlineData("overlap", "queue")]
    [InlineData("different-row", "queue")]
    [InlineData("same", "done")]
    [InlineData("same", "queue")]
    [InlineData("legacy", "done")]
    [InlineData("legacy", "queue")]
    [InlineData("contradictory", "queue")]
    public async Task ParkingReceiptUsesNativeEndpointInsteadOfReusedHashAndTimestamp(string scope, string stage)
    {
        EnableParking();
        var oldBinding = new string('A', 64);
        _torrent.EndpointBinding = scope == "same" ? oldBinding : new string('B', 64);
        var legacyKey = MaintenancePersistence.Key(_torrent.ClientInstanceId, _torrent.Hash,
            scope == "contradictory" ? "endpoint:" + _torrent.EndpointBinding + "|failed-parking" : "failed-parking");
        var old = JObject.FromObject(new
        {
            _torrent.AddedOn,
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]),
            ClientHost = new string('D', 64),
            OwnerCategory = "MOVIES",
            Source = "movies",
            Destination = "parked",
            _torrent.SavePath,
            _torrent.ContentPath,
            Stage = stage,
            QueueIds = new[] { 1 },
            Blocklist = true,
            Replace = false,
            Candidates = Array.Empty<SearchCandidate>()
        });
        if (scope != "legacy") old["NativeEndpointBinding"] = oldBinding;
        if (scope is "overlap" or "different-row")
        {
            var attempted = scope == "overlap" ? 7 : 99;
            old["QueueIds"] = new JArray(attempted);
            old["AttemptedQueueIds"] = new JArray(attempted);
        }
        MaintenancePersistence.Write(_db, legacyKey, old);
        var original = (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == legacyKey)).Data;
        var distinct = scope is "distinct" or "overlap" or "different-row";
        var moves = distinct && scope != "overlap";

        FailedTorrentReceipt.BlocksRemoval(_db, _torrent).Should().Be(!distinct);
        ArrImportService.CanDeferParkingIssue(_db, _torrent).Should().Be(distinct || scope == "same" && stage == "done");
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);

        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()),
            moves ? Times.Once() : Times.Never());
        _queueDeletes.Should().HaveCount(moves ? 1 : 0);
        if (moves)
        {
            (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == legacyKey)).Data.Should().Be(original);
            var current = await _db.MaintenanceState.AsNoTracking().SingleAsync(row =>
                row.Key == FailedTorrentReceipt.Key(_torrent));
            current.Data.Should().Contain(_torrent.EndpointBinding).And.Contain("\"Stage\":\"done\"");
        }
        else (await _db.MaintenanceState.AsNoTracking().CountAsync(row => row.Key.EndsWith("|failed-parking"))).Should().Be(1);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData(7, false)]
    [InlineData(99, true)]
    public async Task ParkingNeverReplaysTheExactUnboundStalledArrRow(int attempted, bool canMove)
    {
        EnableParking();
        _torrent.EndpointBinding = new string('B', 64);
        var key = MaintenancePersistence.Key(_torrent.ClientInstanceId, _torrent.Hash, "stalled-queue");
        MaintenancePersistence.Write(_db, key, new
        {
            Arr = "Radarr-Movies",
            Server = ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]),
            Category = "movies",
            _torrent.AddedOn,
            ClientEndpoint = new string('D', 64),
            Client = _torrent.ClientInstanceId,
            _torrent.Hash,
            TorrentCategory = _torrent.Category,
            Rows = new[] { attempted },
            InFlightRow = attempted,
            Stage = "attempted"
        });
        var original = (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data;

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);

        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()),
            canMove ? Times.Once() : Times.Never());
        _queueDeletes.Should().HaveCount(canMove ? 1 : 0);
        (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data.Should().Be(original);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedStoragePauseDefersParkingWithoutReportingAnIssue(bool tagged)
    {
        EnableParking();
        _torrent.State = "stoppedDL";
        if (tagged) _torrent.Tags = TorrentTags.FreeSpacePaused;
        else MaintenancePersistence.Write(_db, FreeSpacePauseGuard.Key(_torrent), new PauseAttribution { Owned = true, AddedOn = _torrent.AddedOn });
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _issues.Verify(reporter => reporter.ReportAsync(It.Is<OperationalIssueReport>(report => report.Code == "torrent.failed-category"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingPreservesCategoryWhileHnrIsUnmetOrClearanceChanges(bool changes)
    {
        EnableParking();
        if (changes)
            _protection.SetupSequence(service => service.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "failed torrent parking", It.IsAny<CancellationToken>()))
                .ReturnsAsync(true).ReturnsAsync(false);
        else
            _protection.Setup(service => service.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "failed torrent parking", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class ParkingClaimInterceptor(Action onClaim) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override int NonQueryExecuted(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result)
        {
            if (result == 1 && command.Parameters.Cast<System.Data.Common.DbParameter>()
                .Any(parameter => parameter.Value is string value && value.EndsWith("|state-command", StringComparison.Ordinal)))
                onClaim();
            return result;
        }
    }

    [Fact]
    public async Task ParkingNeverMovesReplacementWhileDurableClaimIsRecorded()
    {
        EnableParking();
        var replacement = JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
        replacement.AddedOn = _torrent.AddedOn + 1;
        var replaced = false;
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_directory, "rescue.db"), Pooling = false }.ToString())
            .AddInterceptors(new ParkingClaimInterceptor(() =>
            {
                if (replaced) return;
                replaced = true;
                _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync([replacement]);
                _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement);
            })).Options);
        await Service(db).ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        replaced.Should().BeTrue();
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _queueDeletes.Should().BeEmpty();
        TorrentStateCommands.PendingCommand(_db, _torrent).Should().BeNull();
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == FailedTorrentReceipt.Key(_torrent)).Should().BeFalse();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ParkingNeverMovesReplacementDuringProtectionProof(int replaceOnCheck)
    {
        EnableParking();
        var replacement = JObject.FromObject(_torrent).ToObject<TorrentInfo>()!;
        replacement.AddedOn = _torrent.AddedOn + 1;
        var checks = 0;
        _protection.Setup(service => service.HnrAllowsDeleteAsync(It.IsAny<TorrentInfo>(), "failed torrent parking", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (++checks == replaceOnCheck)
                {
                    _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                        .ReturnsAsync([replacement]);
                    _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(replacement);
                }
                return true;
            });
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        checks.Should().BeGreaterThanOrEqualTo(replaceOnCheck);
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _queueDeletes.Should().BeEmpty();
        TorrentStateCommands.PendingCommand(_db, _torrent).Should().BeNull();
        _db.MaintenanceState.AsNoTracking().Any(row => row.Key == FailedTorrentReceipt.Key(_torrent)).Should().BeFalse();

        // The abandoned claim was known unsent, so an unchanged positively re-observed original
        // may retry without replaying any preceding remote side effect.
        _client.Setup(client => client.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [_torrent]);
        _client.Setup(client => client.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => _torrent);
        EnableParking();
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()), Times.Once);
        _queueDeletes.Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParkingRetriesOnlyWhenTheCategoryCommandNeverDispatched(bool notDispatched)
    {
        EnableParking();
        _client.Setup(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()))
            .ThrowsAsync(notDispatched ? new MutationNotDispatchedException("Fixture configuration changed") : new IOException("Fixture response lost"));
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();

        using var restartedDb = OpenDb();
        _client.Invocations.Clear();
        EnableParking();
        await Service(restartedDb).ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()),
            notDispatched ? Times.Once() : Times.Never());
        _torrent.Category.Should().Be(notDispatched ? "parked" : "movies");
        _queueDeletes.Should().HaveCount(notDispatched ? 1 : 0);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingRetainsPayloadAndResumesOnlyTheQueueStepAfterRestart(bool blocklist)
    {
        EnableParking();
        _queue[0]!["downloadClient"] = "Client alias not mapped by Torrentarr";
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist, replace: true);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        // A missing name permits exact-path attribution; a contradictory name does not.
        _queue[0]!["downloadClient"] = null;
        _queueDeleteStatus = 403;
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist, replace: true);
        _torrent.Category.Should().Be("parked");
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
        FailedTorrentReceipt.BlocksRemoval(_db, _torrent).Should().BeTrue();
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        using var restartedDb = OpenDb();
        _queueDeleteStatus = 200;
        _config.ArrInstances["Radarr-Movies"].Torrent.FailedTorrentAction = FailedTorrentRouting.Existing;
        AddArrSharingServer();
        await Service(restartedDb).ReconcileFailedTorrentMovesAsync("other");
        _queueDeletes.Should().ContainSingle();
        (await restartedDb.SonarrSearchRetries.CountAsync()).Should().Be(0);
        await Service(restartedDb).ReconcileFailedTorrentMovesAsync("movies");
        await Service(restartedDb).ReconcileFailedTorrentMovesAsync("movies");
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _queueDeletes.Should().Equal(("false", blocklist ? "true" : "false", "true"),
            ("false", blocklist ? "true" : "false", "true"));
        if (blocklist)
        {
            var retry = await restartedDb.SonarrSearchRetries.SingleAsync();
            retry.BlocklistPending.Should().BeFalse();
            retry.Server.Should().Be(ArrActivityTracking.ServerKey(_config.ArrInstances["Radarr-Movies"]));
            retry.OwnerCategory.Should().Be("movies");
        }
        else
            (await restartedDb.SonarrSearchRetries.CountAsync()).Should().Be(0);
        FailedTorrentReceipt.BlocksRemoval(restartedDb, _torrent).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingDoesNotResumeQueueActionUnderDifferentNativeOwner(bool blocklist)
    {
        EnableParking();
        var arr = _config.ArrInstances["Radarr-Movies"];
        arr.Category = "Movies";
        _torrent.Category = "Movies";
        _queueDeleteStatus = 403;
        await Service().ParkFailedTorrentAsync(_torrent, "Movies", blocklist, replace: blocklist);
        _torrent.Category.Should().Be("parked");
        _queueDeletes.Should().ContainSingle();
        var key = FailedTorrentReceipt.Key(_torrent);
        var before = (await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data;
        FailedTorrentReceipt.Parse(before).Stage.Should().Be("queue");

        // Native categories are ordinal, despite the old receipt's uppercase owner lookup key.
        arr.Category = "movies";
        _queueDeleteStatus = 200;
        using var restartedDb = OpenDb();
        await Service(restartedDb).ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        _queue.Should().ContainSingle();
        (await restartedDb.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data.Should().Be(before);
        (await restartedDb.SonarrSearchRetries.CountAsync()).Should().Be(0);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);

        // A definitively refused attempt is still retryable when exact source ownership returns.
        arr.Category = "Movies";
        await Service(restartedDb).ReconcileFailedTorrentMovesAsync("Movies");
        _queueDeletes.Should().HaveCount(2);
        FailedTorrentReceipt.Parse((await restartedDb.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data).Stage.Should().Be("done");
        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()), Times.Once);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Fact]
    public async Task ParkingCanConfirmAcceptedQueueActionWithoutReplacingUnderChangedNativeOwner()
    {
        EnableParking();
        var arr = _config.ArrInstances["Radarr-Movies"];
        arr.Category = "Movies";
        _torrent.Category = "Movies";
        _onQueueRead = () =>
        {
            if (!_queueDeletes.IsEmpty && _queue.Count == 0) arr.Category = "movies";
        };

        await Service().ParkFailedTorrentAsync(_torrent, "Movies", blocklist: true, replace: true);

        arr.Category.Should().Be("movies");
        _queueDeletes.Should().ContainSingle();
        var receipt = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == FailedTorrentReceipt.Key(_torrent))).Data);
        receipt.Stage.Should().Be("done");
        receipt.ConfirmedQueueIds.Should().Equal(7);
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(0);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData("named-duplicate", true)]
    [InlineData("named-offline", true)]
    [InlineData("unnamed-duplicate", false)]
    [InlineData("unnamed-offline", false)]
    [InlineData("unverified-name", false)]
    public async Task ParkingUsesVerifiedClientRouteInsteadOfGlobalHashUniqueness(string scenario, bool allowed)
    {
        EnableParking();
        _config.TorrentClients["second"] = new() { Host = "second" };
        var otherTorrent = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            Category = "movies",
            AddedOn = 2,
            SavePath = _torrent.SavePath,
            ContentPath = _torrent.ContentPath
        };
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync(otherTorrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(otherTorrent);
        other.Setup(c => c.GetTorrentsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync([otherTorrent]);
        if (!scenario.EndsWith("offline", StringComparison.Ordinal))
            _registry.Setup(r => r.GetClient("second")).Returns(other.Object);

        if (scenario.StartsWith("named", StringComparison.Ordinal) || scenario == "unverified-name")
        {
            JObject Route(string label, string host, int id) => new()
            {
                ["id"] = id,
                ["name"] = label,
                ["implementation"] = "QBittorrent",
                ["fields"] = new JArray(new JObject { ["name"] = "host", ["value"] = host },
                    new JObject { ["name"] = "port", ["value"] = 8080 }, new JObject { ["name"] = "useSsl", ["value"] = false })
            };
            _downloadClients = [Route("First", "fixture", 10), Route("Second", "second", 11)];
            _queue[0]!["downloadClient"] = scenario == "unverified-name" ? "Unknown" : "First";
            var sibling = _queue[0]!.DeepClone();
            sibling["id"] = 8;
            sibling["downloadClient"] = "Second";
            _queue.Add(sibling);
            _retainOtherQueueRowsOnDelete = true;
        }

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);

        _torrent.Category.Should().Be(allowed ? "parked" : "movies");
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()),
            allowed ? Times.Once() : Times.Never());
        _queueDeletes.Should().HaveCount(allowed ? 1 : 0);
        other.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        if (allowed)
        {
            other.Verify(c => c.GetTorrentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
            _queue.Select(row => row.Value<int>("id")).Should().Equal(8);
        }
        otherTorrent.Category.Should().Be("movies");
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData("mapped", false)]
    [InlineData("case", false)]
    [InlineData("unicode", false)]
    [InlineData("trailing", false)]
    [InlineData("unavailable-map", false)]
    [InlineData("independent", true)]
    public async Task UnnamedDirectQueueRejectionRequiresUniqueCurrentAlias(string scenario, bool allowed)
    {
        EnableParking();
        _config.TorrentClients["second"] = new() { Host = "second" };
        _torrent.ContentPath = "/downloads/Café";
        _queue[0]!["outputPath"] = _torrent.ContentPath;
        var otherTorrent = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            AddedOn = 2,
            Category = "movies",
            SavePath = "/downloads",
            ContentPath = scenario switch
            {
                "case" => "/downloads/CAFÉ",
                "unicode" => "/downloads/Cafe\u0301",
                "trailing" => "/downloads/Café. ",
                _ => "/downloads/Other"
            }
        };
        var other = new Mock<ITorrentClient>();
        other.Setup(c => c.GetTorrentAsync(otherTorrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(otherTorrent);
        _registry.Setup(r => r.GetClient("second")).Returns(other.Object);
        _pathMappings = scenario switch
        {
            "mapped" => [new JObject { ["host"] = "second", ["remotePath"] = otherTorrent.ContentPath, ["localPath"] = _torrent.ContentPath }],
            "unavailable-map" => null,
            _ => []
        };
        TorrentInfo? current = null;
        try
        {
            current = await Service().ResolveErrorBlocklistTorrentAsync(_config.ArrInstances["Radarr-Movies"],
                7, _torrent.Hash, _ => true, default);
        }
        catch (ArrApiException) when (scenario == "unavailable-map") { }
        (current != null).Should().Be(allowed);
        _queueDeletes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("path")]
    [InlineData("incarnation")]
    [InlineData("endpoint")]
    [InlineData("absent")]
    [InlineData("owner-changes")]
    [InlineData("unchanged")]
    public async Task UnnamedQueueAttributionRechecksEveryObservedSibling(string scenario)
    {
        _movieFileId = 6755;
        _pathMappings = [];
        _downloadClients = [];
        _queue[0]!["customFormatScore"] = 900;
        _db.Movies.Add(new() { ArrInstance = "Radarr-Movies", ArrId = 10, HasFile = true, MovieFileId = 6755, CustomFormatScore = 1730 });
        await _db.SaveChangesAsync();
        _config.TorrentClients["second"] = new() { Host = "second" };
        var sibling = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            AddedOn = 2,
            SavePath = "/other",
            ContentPath = "/other/Movie",
            Category = "movies"
        };
        TorrentInfo? observedSibling = scenario == "absent" ? null : sibling;
        var secondary = new Mock<ITorrentClient>();
        var siblingReads = 0;
        var ownerNow = _torrent;
        secondary.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            if (++siblingReads == 4 && scenario == "owner-changes")
                ownerNow = new TorrentInfo
                {
                    Hash = _torrent.Hash,
                    AddedOn = _torrent.AddedOn + 1,
                    Category = _torrent.Category,
                    ContentPath = _torrent.ContentPath,
                    SavePath = _torrent.SavePath
                };
            return observedSibling;
        });
        _registry.Setup(r => r.GetClient("second")).Returns(secondary.Object);
        if (scenario == "owner-changes")
            _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() => ownerNow);
        _onMappingRead = () =>
        {
            if (scenario == "path") sibling.ContentPath = _torrent.ContentPath;
            if (scenario == "incarnation") sibling.AddedOn++;
            if (scenario == "endpoint") sibling.EndpointBinding = "changed";
        };
        if (scenario == "absent")
        {
            var ownerReads = 0;
            _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                if (++ownerReads == 2)
                {
                    sibling.ContentPath = _torrent.ContentPath;
                    observedSibling = sibling;
                }
                return _torrent;
            });
        }
        var actual = await Service().IsCustomFormatUnmetAsync(_torrent, "movies");
        actual.Should().Be(scenario == "unchanged");
        _queueDeletes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingDoesNotMoveTorrentWhenSiblingChangesDuringMappingRead(bool initiallyAbsent)
    {
        EnableParking();
        _config.TorrentClients["second"] = new() { Host = "second" };
        var sibling = new TorrentInfo
        {
            Hash = _torrent.Hash,
            ClientInstanceId = "second",
            AddedOn = 2,
            SavePath = "/other",
            ContentPath = "/other/Movie",
            Category = "movies"
        };
        var secondary = new Mock<ITorrentClient>();
        var siblingRead = false;
        TorrentInfo? siblingNow = initiallyAbsent ? null : sibling;
        secondary.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            siblingRead = true;
            return siblingNow;
        });
        _registry.Setup(r => r.GetClient("second")).Returns(secondary.Object);
        _pathMappings = [];
        _onMappingRead = () => sibling.ContentPath = _torrent.ContentPath;
        if (initiallyAbsent)
            _client.Setup(c => c.GetTorrentAsync(_torrent.Hash, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
            {
                if (siblingRead)
                {
                    sibling.ContentPath = _torrent.ContentPath;
                    siblingNow = sibling;
                }
                return _torrent;
            });

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);

        _torrent.Category.Should().Be("movies");
        _client.Verify(c => c.SetCategoryAsync(It.IsAny<List<string>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        _queueDeletes.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, "row")]
    [InlineData(false, "row")]
    [InlineData(true, "readd")]
    [InlineData(false, "category")]
    [InlineData(true, "route")]
    [InlineData(true, "owner")]
    [InlineData(false, "owner")]
    [InlineData(true, "unchanged")]
    [InlineData(false, "unchanged")]
    public async Task ParkingRechecksQueueAndNativeIdentityAfterDurableDeleteClaim(bool blocklist, string scenario)
    {
        EnableParking();
        var arr = _config.ArrInstances["Radarr-Movies"];
        if (scenario == "owner")
        {
            arr.Category = "Movies";
            _torrent.Category = "Movies";
        }
        var key = FailedTorrentReceipt.Key(_torrent);
        var interleaved = false;
        _onQueueRead = () =>
        {
            if (interleaved || _queue.Count == 0) return;
            using var observer = OpenDb();
            var raw = observer.MaintenanceState.AsNoTracking().Where(row => row.Key == key).Select(row => row.Data).SingleOrDefault();
            if (raw == null || FailedTorrentReceipt.Parse(raw).AttemptedQueueIds?.Contains(7) != true) return;
            interleaved = true;
            if (scenario == "row") _queue[0]!["movieId"] = 99;
            if (scenario == "readd") _torrent.AddedOn++;
            if (scenario == "category") _torrent.Category = "another";
            if (scenario == "route") _queue[0]!["downloadClient"] = "Unverified changed route";
            if (scenario == "owner") arr.Category = "movies";
        };

        await Service().ParkFailedTorrentAsync(_torrent, arr.Category, blocklist, replace: false);

        var allowed = scenario == "unchanged";
        _queueDeletes.Should().HaveCount(allowed ? 1 : 0);
        interleaved.Should().BeTrue();
        var receipt = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        receipt.Stage.Should().Be(allowed ? "done" : "queue");
        (receipt.AttemptedQueueIds ?? []).Should().HaveCount(allowed ? 1 : 0);
        (receipt.ConfirmedQueueIds ?? []).Should().HaveCount(allowed ? 1 : 0);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParkingQueueOnlyUnknownDeleteNeverReplaysAndCanConfirmAbsentRow(bool ownerChanged)
    {
        EnableParking();
        var arr = _config.ArrInstances["Radarr-Movies"];
        if (ownerChanged)
        {
            arr.Category = "Movies";
            _torrent.Category = "Movies";
        }
        _queueDeleteStatus = 500;
        var key = FailedTorrentReceipt.Key(_torrent);
        await Service().ParkFailedTorrentAsync(_torrent, arr.Category, blocklist: false, replace: false);
        arr.Category = "movies";
        _queueDeleteStatus = 200;
        await Service().ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        var pending = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        pending.Stage.Should().Be("queue");
        pending.AttemptedQueueIds.Should().Equal(7);
        (pending.ConfirmedQueueIds ?? []).Should().BeEmpty();

        _queue = [];
        await Service().ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        var confirmed = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        confirmed.Stage.Should().Be("done");
        confirmed.ConfirmedQueueIds.Should().Equal(7);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Fact]
    public async Task ParkingLegacyQueueOnlyReceiptWithoutDispatchEvidenceDoesNotReplay()
    {
        EnableParking();
        _queueDeleteStatus = 403;
        var key = FailedTorrentReceipt.Key(_torrent);
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: false, replace: false);
        var saved = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        MaintenancePersistence.Write(_db, key, saved with { AttemptedQueueIds = null });
        _queueDeleteStatus = 200;

        await Service().ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        _queue = [];
        await Service().ReconcileFailedTorrentMovesAsync("movies");

        _queueDeletes.Should().ContainSingle();
        var confirmed = FailedTorrentReceipt.Parse((await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key)).Data);
        confirmed.Stage.Should().Be("done");
        confirmed.ConfirmedQueueIds.Should().Equal(7);
        File.ReadAllText(Path.Combine(_directory, "Movie", "video.mkv")).Should().Be("data");
    }

    [Theory]
    [InlineData(false, 1, 1)]
    [InlineData(true, 0, 0)]
    public async Task ParkingSonarrBlocklistsOneDownloadWithMultipleEpisodeRows(bool otherPath, int deletes, int retries)
    {
        EnableParking();
        _config.ArrInstances["Radarr-Movies"].Type = "sonarr";
        _queue[0]!["seriesId"] = 10;
        _queue[0]!["episodeId"] = 42;
        var sibling = _queue[0]!.DeepClone();
        sibling["id"] = 8;
        sibling["episodeId"] = 43;
        if (otherPath) sibling["outputPath"] = "/another-client/Movie";
        _queue.Add(sibling);

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);

        _torrent.Category.Should().Be(otherPath ? "movies" : "parked");
        _queueDeletes.Should().HaveCount(deletes);
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(retries);
        _client.Verify(client => client.DeleteTorrentsAsync(It.IsAny<List<string>>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    public async Task ParkingHoldsWhenAutomaticManagementIsUnknownOrEnabled(bool? automatic)
    {
        EnableParking();
        _torrent.AutoManaged = automatic;
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
    }

    [Fact]
    public async Task ParkingHoldsAnArrRowForAnotherPayload()
    {
        EnableParking();
        _queue[0]!["outputPath"] = "/another-client/Movie";

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);

        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task LegacyParkingReverifiesAnUnmovedTorrentBeforeChangingCategory(bool alreadyMoved, bool stillMatches, bool completes)
    {
        EnableParking();
        _client.Setup(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);

        var key = FailedTorrentReceipt.Key(_torrent);
        var saved = await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == key);
        var legacy = FailedTorrentReceipt.Parse(saved.Data) with { QueueEvidence = null, ActionId = null };
        MaintenancePersistence.Write(_db, key, legacy);
        if (!stillMatches)
            _queue[0]!["outputPath"] = "/another-client/Movie";
        _client.Invocations.Clear();
        EnableParking();
        if (alreadyMoved)
        {
            _torrent.Category = "parked";
            await Service().ReconcileFailedTorrentMovesAsync("movies");
        }
        else
            await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);

        _client.Verify(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()),
            completes ? Times.Once() : Times.Never());
        _torrent.Category.Should().Be(alreadyMoved || completes ? "parked" : "movies");
        _queueDeletes.Should().HaveCount(completes ? 1 : 0);
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(completes ? 1 : 0);
    }

    [Fact]
    public async Task BoundLegacyParkingKeyMigratesWithCompletedQueueAndReplacementReceipt()
    {
        EnableParking();
        _torrent.EndpointBinding = new string('B', 64);
        _client.Setup(client => client.SetCategoryAsync(It.IsAny<List<string>>(), "parked", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        var canonical = FailedTorrentReceipt.Key(_torrent);
        var legacy = QueueReceiptEndpointScope.LegacyKey(_torrent, "failed-parking");
        (await _db.Database.ExecuteSqlInterpolatedAsync($"UPDATE torrentarr_maintenance_state SET Key={legacy} WHERE Key={canonical}")).Should().Be(1);
        EnableParking();
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);
        _queueDeletes.Should().ContainSingle();
        var raw = await _db.MaintenanceState.AsNoTracking().SingleAsync(row => row.Key == canonical);
        FailedTorrentReceipt.Parse(raw.Data, raw.Key).Stage.Should().Be("done");
        (await _db.MaintenanceState.AnyAsync(row => row.Key == legacy)).Should().BeFalse();
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(1);
        await Service().ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        (await _db.SonarrSearchRetries.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ParkingNeverRepeatsAnAmbiguousBlocklist()
    {
        EnableParking();
        _queueDeleteStatus = 500;
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);
        _queueDeleteStatus = 200;
        await Service().ReconcileFailedTorrentMovesAsync("movies");
        _queueDeletes.Should().ContainSingle();
        _torrent.Category.Should().Be("parked");
        FailedTorrentReceipt.BlocksRemoval(_db, _torrent).Should().BeTrue();
    }

    [Fact]
    public async Task ParkingCannotSupersedeConfirmedImportRescue()
    {
        await Service().TryRescueImportAsync(_torrent, "movies");
        var originalQueue = _queue;
        _queue = [];
        _history = [new JObject { ["id"] = 99, ["movieId"] = 10, ["downloadId"] = _torrent.Hash,
            ["eventType"] = "downloadFolderImported", ["date"] = _clock.Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/Movie/video.mkv" } }];
        (await Service().TryRescueImportAsync(_torrent, "movies")).Should().Be(ImportRescueOutcome.Confirmed);
        _queue = originalQueue;
        EnableParking();

        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: true);

        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        FailedTorrentReceipt.BlocksRemoval(_db, _torrent).Should().BeFalse();
    }

    [Fact]
    public async Task ParkingHoldsWhenTheDestinationIsMissing()
    {
        EnableParking();
        _client.Setup(client => client.GetCategoriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, TorrentClientCategory>());
        await Service().ParkFailedTorrentAsync(_torrent, "movies", blocklist: true, replace: false);
        _torrent.Category.Should().Be("movies");
        _queueDeletes.Should().BeEmpty();
        _issues.Verify(reporter => reporter.ReportAsync(It.Is<OperationalIssueReport>(report =>
            report.Code == "torrent.failed-category"), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().WaitAsync(_stop.Token); }
            catch (Exception) when (_stop.IsCancellationRequested) { break; }
            try
            {
                JToken response;
                switch (context.Request.Url!.AbsolutePath)
                {
                    case "/api/v3/downloadclient" when _downloadClients != null:
                        Interlocked.Increment(ref _routeReads); response = _downloadClients.DeepClone(); break;
                    case "/api/v3/remotepathmapping" when _pathMappings != null:
                        Interlocked.Increment(ref _mappingReads); _onMappingRead?.Invoke(); response = _pathMappings.DeepClone(); break;
                    case "/api/v3/queue":
                        _onQueueRead?.Invoke();
                        if (Interlocked.Increment(ref _queueReads) == 2 && _refreshNormalizesDownloadId)
                        {
                            _caseSensitivePreviewId = _torrent.Hash;
                            _queue[0]!["downloadId"] = _torrent.Hash;
                            _preview[0]!["downloadId"] = _torrent.Hash;
                        }
                        response = _queueEnvelopeOverride ?? new JObject { ["page"] = 1, ["pageSize"] = 100, ["totalRecords"] = _queue.Count, ["records"] = _queue.DeepClone() }; break;
                    case "/api/v3/queue/7" when context.Request.HttpMethod == "DELETE":
                        _queueDeletes.Enqueue((context.Request.QueryString["removeFromClient"],
                            context.Request.QueryString["blocklist"], context.Request.QueryString["skipRedownload"]));
                        context.Response.StatusCode = _queueDeleteStatus;
                        if (_queueDeleteStatus == 200)
                        {
                            if (_retainOtherQueueRowsOnDelete) _queue = new JArray(_queue.Where(row => row.Value<int>("id") != 7).Select(row => row.DeepClone()));
                            else _queue = [];
                        }
                        response = new JObject();
                        break;
                    case "/api/v3/movie":
                        context.Response.StatusCode = _movieCatalogStatus;
                        response = _emptyMovieCatalog ? new JArray() : new JArray(MovieEvidence());
                        break;
                    case "/api":
                        response = new JObject { ["current"] = "v3" };
                        break;
                    case "/api/v3/system/status":
                        response = new JObject { ["version"] = _serverVersion };
                        break;
                    case "/api/v3/series/10":
                        response = new JObject { ["id"] = 10, ["qualityProfileId"] = 2 };
                        break;
                    case "/api/v3/episode/11":
                        response = new JObject { ["id"] = 11, ["seriesId"] = 10, ["episodeFileId"] = 0, ["hasFile"] = false };
                        break;
                    case "/api/v3/movie/10":
                        response = _movieEvidenceOverride?.DeepClone() ?? MovieEvidence();
                        break;
                    case "/api/v3/qualityprofile":
                        response = _scoreProfiles ?? new JArray(new JObject { ["id"] = 2, ["name"] = "HD", ["minFormatScore"] = 750 });
                        break;
                    case "/api/v3/moviefile":
                        var ids = context.Request.QueryString.GetValues("movieFileIds")?.Select(int.Parse).ToArray() ?? [];
                        if (context.Request.QueryString["movieId"] == "10")
                        {
                            response = _movieFileId > 0 ? new JArray(MovieFileEvidence()) : new JArray();
                            break;
                        }
                        _fileBatches.Enqueue(ids);
                        if (_batchUnsupported) context.Response.StatusCode = 400;
                        response = new JArray(MovieFileEvidence(), new JObject { ["id"] = 9999, ["movieId"] = 10, ["customFormatScore"] = 9999 });
                        break;
                    case "/api/v3/moviefile/6755":
                    case "/api/v3/moviefile/6756":
                        _duringMovieFileRead?.Invoke();
                        response = MovieFileEvidence();
                        break;
                    case "/api/v3/manualimport":
                        if (Interlocked.Increment(ref _previewReads) == 2 && _replaceBeforeImportConfirmation)
                        {
                            _movieFileId = 6756;
                            _installedScore = 1000;
                        }
                        var downloadId = context.Request.QueryString["downloadId"];
                        _previewIds.Enqueue(downloadId);
                        response = _caseSensitivePreviewId != null && _caseSensitivePreviewId != downloadId
                            ? new JArray() : _preview.DeepClone();
                        break;
                    case "/api/v3/history/since": response = _history.DeepClone(); break;
                    case "/api/v3/command" when context.Request.HttpMethod == "GET": response = _commandInventory.DeepClone(); break;
                    case "/api/v3/command":
                        using (var reader = new StreamReader(context.Request.InputStream)) _commands.Enqueue(JObject.Parse(await reader.ReadToEndAsync()));
                        if (_commandDelay > TimeSpan.Zero) await Task.Delay(_commandDelay, _stop.Token);
                        context.Response.StatusCode = _commandStatus;
                        response = new JObject { ["id"] = 100, ["status"] = "queued" };
                        break;
                    default: context.Response.StatusCode = 404; response = new JObject(); break;
                }
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(response.ToString()));
            }
            catch (IOException) { }
            catch (HttpListenerException) { }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { break; }
            finally
            {
                try { context.Response.Close(); }
                // HTTP.sys can detect a disconnected peer only when closing the response.
                catch (HttpListenerException ex) when (ex.NativeErrorCode is 64 or 1229
                    || (_stop.IsCancellationRequested && ex.NativeErrorCode == 995))
                { }
                catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
            }
        }
    }
    private JObject MovieEvidence() => new()
    {
        ["id"] = 10,
        ["tmdbId"] = 123,
        ["title"] = "Fixture Movie",
        ["monitored"] = true,
        ["qualityProfileId"] = 2,
        ["movieFileId"] = _movieFileId,
        ["hasFile"] = _movieFileId > 0,
        ["movieFile"] = _movieFileId > 0 ? new JObject
        {
            ["id"] = _movieFileId,
            ["movieId"] = _embeddedMovieId,
            ["qualityCutoffNotMet"] = _embeddedCutoff
        } : null
    };

    private JObject MovieFileEvidence() => new()
    {
        ["id"] = _movieFileId,
        ["movieId"] = _fileMovieId,
        ["qualityCutoffNotMet"] = _installedCutoff,
        ["mediaInfo"] = _fileMediaInfo?.DeepClone(),
        ["customFormatScore"] = _installedScore,
        ["customFormats"] = _installedScore.HasValue
            ? new JArray(new JObject { ["id"] = 8, ["name"] = "HDR" }) : null
    };

    // xUnit v2 invokes IAsyncLifetime, while nested fixtures use await using.
    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;
    Task IAsyncLifetime.DisposeAsync() => DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Close();
        await _server;
        _stop.Dispose(); _db.Dispose();
        Directory.Delete(_directory, true);
    }
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
