using System.Net;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Moq;
using Newtonsoft.Json.Linq;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class ArrActivityTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly ServiceProvider _services;
    private readonly ImportPlanReads _planReads = new();
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-04T12:00:00Z");
    private readonly ArrInstanceConfig _settings = new() { Type = "sonarr", URI = "http://fixture", Managed = true };
    private readonly TorrentarrConfig _config = new();
    public ArrActivityTests()
    {
        _connection.Open();
        var services = new ServiceCollection();
        services.AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(_connection).AddInterceptors(_planReads));
        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>().Database.EnsureCreated();
        _config.ArrInstances["Sonarr-one"] = _settings;
    }
    private TorrentarrDbContext Db() => new(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(_connection).Options);
    private ArrActivityOperation Operation(int id, string kind = "search", string hash = "") => new()
    {
        Instance = "Sonarr-one",
        CommandId = id,
        Type = "sonarr",
        Kind = kind,
        DownloadId = hash,
        Server = ArrActivityTracking.ServerKey(_settings),
        SubmittedAt = Now.AddMinutes(-5).ToUnixTimeSeconds()
    };
    public void Dispose() { _services.Dispose(); _connection.Dispose(); }

    private sealed class ImportPlanReads : DbCommandInterceptor
    {
        public int Count { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("substr(Key, -12) = '|import-plan'", StringComparison.Ordinal)) Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Theory]
    [InlineData("search", false, 0)]
    [InlineData("search", true, 0)]
    [InlineData("import", false, 1)]
    [InlineData("import", true, 1)]
    public async Task CollectorReadsImportPlansOnlyForImportWork(string kind, bool historyOnly, int planReads)
    {
        await using var db = Db();
        var operation = Operation(1, kind, "HASH");
        if (historyOnly)
            db.WorkerHistory.Add(new WorkerHistoryEvent
            {
                Instance = operation.Instance,
                Server = operation.Server,
                ArrType = operation.Type,
                Timestamp = Now,
                SubmittedAt = operation.SubmittedAt,
                CommandId = operation.CommandId,
                Type = kind,
                Outcome = "submitted"
            });
        else db.Add(operation);
        await db.SaveChangesAsync();
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services,
            _config, NullLogger<ArrActivityCollector>.Instance);
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct) => Task.FromResult(resource == "command"
            ? new JArray(new JObject
            {
                ["id"] = 1,
                ["name"] = kind == "search" ? "EpisodeSearch" : "ManualImport",
                ["status"] = "completed",
                ["result"] = "successful",
                ["queued"] = DateTimeOffset.FromUnixTimeSeconds(operation.SubmittedAt).ToString("O")
            }) : new JArray());
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), Read);
        _planReads.Count.Should().Be(planReads);
        if (kind == "search")
        {
            var outcome = historyOnly ? (await db.WorkerHistory.AsNoTracking().SingleAsync()).Outcome
                : (await db.ArrActivityOperations.AsNoTracking().SingleAsync()).Outcome;
            outcome.Should().Be("completed");
        }
    }

    [Theory]
    [InlineData("2026-11-04T12:00:00Z")]
    [InlineData("not-a-timestamp")]
    public async Task ReusedCommandIdWithContradictoryQueuedEvidenceDoesNotConfirmOldSearch(string queued)
    {
        await using var db = Db();
        var operation = Operation(1);
        db.Add(operation);
        await db.SaveChangesAsync();
        var command = new JObject
        {
            ["id"] = 1,
            ["name"] = "EpisodeSearch",
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = queued
        };
        await ArrActivityCollector.ReconcileAsync(db, [operation], new JArray(command), [], Now);
        operation.Outcome.Should().Be("pending");
        operation.ConfirmedAt.Should().BeNull();
        command["queued"] = DateTimeOffset.FromUnixTimeSeconds(operation.SubmittedAt).ToString("O");
        await ArrActivityCollector.ReconcileAsync(db, [operation], new JArray(command), [], Now);
        operation.Outcome.Should().Be("completed");
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task ReusedCommandIdPreservesBothSubmissionsAndOnlyConfirmsUniqueNativeEvidence(bool sameSecond, bool alias, bool canonicalAlias)
    {
        await using var db = Db();
        var firstAt = Now.AddMinutes(-5).ToUnixTimeSeconds();
        var secondAt = sameSecond ? firstAt : Now.ToUnixTimeSeconds();
        var aliasConfig = canonicalAlias ? new ArrInstanceConfig { Type = "sonarr", URI = "http://FIXTURE:80", Category = "other" } : _settings;
        if (alias) _config.ArrInstances["Sonarr-two"] = aliasConfig;
        var peers = ArrCommandIncarnation.PeerSettings(_config, _settings);
        var request = new RestRequest("/api/v3/command", Method.Post).AddJsonBody(new { name = "EpisodeSearch" });
        async Task Record(string id, long at, string instance, ArrInstanceConfig settings)
        {
            using var activity = ArrActivityTracking.Begin(db, NullLogger.Instance, instance, settings, "search", peerServers: ArrCommandIncarnation.PeerServerKeys(settings, peers));
            using var scope = ArrActivityTracking.ForSubmission(id, at, "EpisodeSearch");
            var response = new RestResponse
            {
                StatusCode = HttpStatusCode.Accepted,
                IsSuccessStatusCode = true,
                ResponseStatus = ResponseStatus.Completed,
                Content = new JObject { ["id"] = 7, ["queued"] = DateTimeOffset.FromUnixTimeSeconds(at).ToString("O") }.ToString()
            };
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default); // exact repeat is idempotent
        }
        await Record("first", firstAt, "Sonarr-one", _settings);
        await Record("second", secondAt, alias ? "Sonarr-two" : "Sonarr-one", alias ? aliasConfig : _settings);
        var rows = await db.ArrActivityOperations.OrderBy(operation => operation.SubmissionId).ToListAsync();
        rows.Select(row => row.SubmissionId).Should().Equal("first", "second");
        rows.Should().OnlyContain(row => row.ReusedCommandId && !row.IdentityConflict);
        var command = new JObject { ["id"] = 7, ["name"] = "EpisodeSearch", ["status"] = "completed", ["result"] = "successful" };
        await ArrActivityCollector.ReconcileAsync(db, rows, new JArray(command), [], Now, settings: _settings, peers: peers);
        rows.Should().OnlyContain(row => row.Outcome == "pending");
        command["queued"] = DateTimeOffset.FromUnixTimeSeconds(secondAt).ToString("O");
        await ArrActivityCollector.ReconcileAsync(db, rows, new JArray(command), [], Now, settings: _settings, peers: peers);
        rows[0].Outcome.Should().Be("pending");
        rows[1].Outcome.Should().Be(sameSecond ? "pending" : "completed");
    }

    [Theory]
    [InlineData("""{"id":42,"queued":"2026-12-30T01:00:00Z","Queued":"2026-12-31T01:00:00Z"}""")]
    [InlineData("""{"id":42,"Queued":"2026-12-30T01:00:00Z"}""")]
    public void AmbiguousQueuedReceiptPreservesAcceptanceWithoutInventingNativeProof(string content)
    {
        ArrCommandReceipt.ReadId(content).Should().Be(42);
        ArrCommandReceipt.ReadQueuedAt(content).Should().BeNull();
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("history")]
    [InlineData("import-plan")]
    [InlineData("accepted-claim")]
    public async Task MissingOptionalActivityRowStillFencesKnownNewerSubmission(string source)
    {
        await using var db = Db();
        var old = Operation(7);
        old.SubmissionId = "old";
        old.CommandName = source == "accepted-claim" ? "BookSearch" : "EpisodeSearch";
        if (source == "accepted-claim") { _settings.Type = "readarr"; old.Type = "readarr"; }
        var newer = old.SubmittedAt + 10;
        db.Add(old);
        if (source == "decision") db.SearchDecisions.Add(new()
        {
            Instance = old.Instance,
            Key = "submitted:new",
            ObservedAt = newer,
            Data = System.Text.Json.JsonSerializer.Serialize(new SearchDecisionHistory.Decision(
                new(2, "Episode", 1, null, null, null, "Missing", "EpisodeSearch"), "submitted", 7, newer, old.Server,
                "cycle", [2], _settings.Type, true, "new"))
        });
        else if (source == "history") db.WorkerHistory.Add(new()
        {
            Instance = old.Instance,
            Server = old.Server,
            ArrType = old.Type,
            Type = "search",
            Outcome = "submitted",
            CommandId = 7,
            SubmissionId = "new",
            SubmittedAt = newer,
            Timestamp = Now,
            CommandName = "EpisodeSearch"
        });
        else if (source == "import-plan") MaintenancePersistence.Write(db, "CLIENT|HASH|import-plan", new ImportPlanReceipt
        {
            Instance = old.Instance,
            Server = old.Server,
            Type = old.Type,
            Hash = "HASH",
            Client = "CLIENT",
            AddedOn = newer - 60,
            Files = [new() { CommandId = 7, SubmissionId = Guid.NewGuid().ToString("N"), SubmittedAt = newer }]
        });
        else
        {
            var key = OtherArrSearchReceipt.Prefix + OtherArrSearchReceipt.EndpointHash(_settings) + "|BookSearch|8";
            MaintenancePersistence.Write(db, key, new OtherArrSearchReceipt.Hold(Guid.NewGuid(), old.Instance, "BookSearch", 8,
                7, newer, SubmissionVersion: 1));
        }
        await db.SaveChangesAsync();
        var command = new JObject
        {
            ["id"] = 7,
            ["name"] = source == "import-plan" ? "ManualImport" : old.CommandName,
            ["status"] = "completed",
            ["result"] = "successful",
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(newer).ToString("O")
        };
        await ArrActivityCollector.ReconcileAsync(db, [old], new JArray(command), [], Now, settings: _settings);
        old.Outcome.Should().Be("pending");
        old.ReusedCommandId.Should().BeTrue();
        (await db.ArrActivityOperations.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task MalformedCommandReceiptsCannotLeakResponseValuesThroughExceptions()
    {
        await using var db = Db();
        var logger = new Mock<ILogger>();
        logger.Setup(log => log.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var request = new RestRequest("/api/v3/command", Method.Post);
        var response = new RestResponse
        {
            StatusCode = HttpStatusCode.Accepted,
            IsSuccessStatusCode = true,
            ResponseStatus = ResponseStatus.Completed,
            Content = "{\"id\":\"private-response-secret\"}"
        };
        using (ArrActivityTracking.Begin(db, logger.Object, "Sonarr-one", _settings, "import", "hash"))
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
        var call = logger.Invocations.Single(invocation => invocation.Method.Name == "Log");
        call.Arguments[3].Should().BeNull();
        call.Arguments[2]?.ToString().Should().NotContain("private-response-secret");
        response.IsSuccessful.Should().BeTrue();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"id\":\"42\"}")]
    [InlineData("{\"id\":42,\"id\":43}")]
    [InlineData("{\"id\":42,\"Id\":43}")]
    public async Task MalformedCommandReceiptCannotRecordActivityOrInvokeReceiptCallback(string payload)
    {
        await using var db = Db();
        var request = new RestRequest("/api/v3/command", Method.Post);
        var response = new RestResponse { StatusCode = HttpStatusCode.Accepted, IsSuccessStatusCode = true, ResponseStatus = ResponseStatus.Completed, Content = payload };
        var callbacks = 0;
        using (ArrActivityTracking.Begin(db, NullLogger.Instance, "Sonarr-one", _settings, "import", "hash", receipt: (_, _, _) => callbacks++))
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
        callbacks.Should().Be(0);
        (await db.ArrActivityOperations.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Tracking_AttributesNestedScopesAndPersistsWithoutChangingMainResponse()
    {
        await using var db = Db();
        var request = new RestRequest("/api/v5/command", Method.Post);
        var response = new RestResponse { StatusCode = HttpStatusCode.Accepted, IsSuccessStatusCode = true, ResponseStatus = ResponseStatus.Completed, Content = "{\"id\":42}" };
        using (ArrActivityTracking.ForClient("client-one"))
        using (ArrActivityTracking.Begin(db, NullLogger.Instance, "Sonarr-one", _settings, "import", "hash"))
        {
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
        }
        response.Content = "{\"id\":43}";
        await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
        var operation = await db.ArrActivityOperations.SingleAsync();
        operation.CommandId.Should().Be(42); operation.ClientInstance.Should().Be("client-one");
        operation.DownloadId.Should().Be("HASH"); operation.Kind.Should().Be("import");
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_arr_operations");
        using (ArrActivityTracking.Begin(db, NullLogger.Instance, "Sonarr-one", _settings, "search"))
            await ArrActivityTracking.RecordAcceptedAsync(request, response, default);
        response.IsSuccessful.Should().BeTrue();
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("canonical")]
    [InlineData("different")]
    [InlineData("retired")]
    public async Task EndpointAliasWitnessFencesPendingNativeCommandButDifferentServerDoesNot(string mode)
    {
        await using var db = Db();
        var first = Operation(1); first.SubmissionId = "first"; first.CommandName = "EpisodeSearch";
        var second = Operation(1); second.Instance = "Sonarr-two"; second.SubmissionId = "second"; second.CommandName = "EpisodeSearch";
        var alias = new ArrInstanceConfig { Type = "sonarr", URI = mode is "canonical" or "retired" ? "http://FIXTURE:80" : mode == "exact" ? _settings.URI : "http://different", Category = "other" };
        second.Server = ArrActivityTracking.ServerKey(alias);
        if (mode != "retired") _config.ArrInstances["Sonarr-two"] = alias;
        if (mode == "different") await ArrCommandIncarnation.ResolvePeerServerKeysAsync(db, alias, null, default);
        var sameServer = mode != "different";
        var peers = ArrCommandIncarnation.PeerSettings(_config, _settings);
        db.AddRange(first, second); await db.SaveChangesAsync();
        var commands = new JArray(new JObject { ["id"] = 1, ["name"] = "EpisodeSearch", ["status"] = "completed", ["result"] = "successful" });
        await ArrActivityCollector.ReconcileAsync(db, [first], commands, [], Now, settings: _settings, peers: peers);
        first.Outcome.Should().Be(sameServer ? "pending" : "completed");
        first.ReusedCommandId.Should().Be(sameServer);
    }

    [Fact]
    public void ContradictoryCompetingWitnessCannotBeEliminatedByOneAlternateTimestamp()
    {
        var first = Operation(1); first.SubmissionId = "old-dispatch"; first.CommandName = "EpisodeSearch";
        first.NativeQueuedAt = first.SubmittedAt;
        var alternative = Operation(1); alternative.SubmissionId = first.SubmissionId; alternative.CommandName = first.CommandName;
        alternative.NativeQueuedAt = first.SubmittedAt + 90;
        var current = Operation(1); current.SubmissionId = "new-dispatch"; current.CommandName = first.CommandName;
        current.NativeQueuedAt = alternative.NativeQueuedAt; current.SubmittedAt = current.NativeQueuedAt!.Value;
        var known = ArrCommandIncarnation.NormalizeKnown([first, alternative, current]).ToArray();
        var command = new JObject
        {
            ["id"] = 1,
            ["name"] = current.CommandName,
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(current.NativeQueuedAt.Value).ToString("O")
        };
        ArrCommandIncarnation.CanObserve(current, command, known).Should().BeFalse();
        ArrCommandIncarnation.CanUseTerminalProof(current, known).Should().BeFalse();
    }

    [Fact]
    public async Task ExactAcceptedReceiptWithContradictoryTimeCannotBeNormalizedToSingleton()
    {
        _settings.Type = "radarr";
        await using var db = Db();
        var operation = Operation(1);
        operation.Type = "radarr";
        operation.CommandName = "MoviesSearch";
        operation.SubmissionId = $"Torrentarr/{Guid.NewGuid():N}";
        db.ArrActivityOperations.Add(operation);
        var endpoint = OtherArrSearchReceipt.EndpointHash(_settings);
        db.MaintenanceState.Add(new MaintenanceState
        {
            Key = $"SONARR-ONE|V2-{endpoint}:1|radarr-search",
            Data = Newtonsoft.Json.JsonConvert.SerializeObject(new { Marker = operation.SubmissionId, AcceptedId = 1, SubmittedAt = operation.SubmittedAt - 60 })
        });
        await db.SaveChangesAsync();
        var commands = new JArray(new JObject { ["id"] = 1, ["name"] = "MoviesSearch", ["status"] = "completed", ["result"] = "successful" });
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, [], Now, settings: _settings);
        operation.Outcome.Should().Be("pending");
    }

    [Theory]
    [InlineData("radarr", "MoviesSearch")]
    [InlineData("lidarr", "AlbumSearch")]
    [InlineData("readarr", "BookSearch")]
    public async Task RetiredInstanceAcceptedReceiptAloneFencesReusedNativeCommand(string type, string command)
    {
        _settings.Type = type;
        await using var db = Db();
        var operation = Operation(1);
        operation.Type = type;
        operation.CommandName = command;
        operation.SubmissionId = "new-dispatch";
        var oldId = Guid.NewGuid();
        var endpoint = OtherArrSearchReceipt.EndpointHash(_settings);
        var key = type == "radarr" ? $"RETIRED|V2-{endpoint}:1|radarr-search"
            : $"OTHER-ARR-SEARCH|{endpoint}|{command}|1";
        var data = type == "radarr" ? Newtonsoft.Json.JsonConvert.SerializeObject(new { Marker = $"Torrentarr/{oldId:N}", AcceptedId = 1, SubmittedAt = operation.SubmittedAt - 60 })
            : System.Text.Json.JsonSerializer.Serialize(new OtherArrSearchReceipt.Hold(oldId, "Retired", command, 1, 1, operation.SubmittedAt - 60));
        db.MaintenanceState.Add(new MaintenanceState { Key = key, Data = data });
        db.ArrActivityOperations.Add(operation);
        await db.SaveChangesAsync();
        var commands = new JArray(new JObject { ["id"] = 1, ["name"] = command, ["status"] = "completed", ["result"] = "successful" });
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, [], Now, settings: _settings);
        operation.Outcome.Should().Be("pending");
        operation.ReusedCommandId.Should().BeTrue();
    }

    [Theory]
    [InlineData("started", null, false)]
    [InlineData("completed", "successful", true)]
    [InlineData("completed", "unsuccessful", false)]
    [InlineData("failed", null, false)]
    [InlineData("cancelled", null, false)]
    [InlineData("completed", "unknown", false)]
    [InlineData("completed", null, false)]
    [InlineData("completed", "1", true)]
    public async Task Search_RequiresSuccessfulCommandCompletion(string status, string? result, bool completed)
    {
        await using var db = Db(); var operation = Operation(1); db.Add(operation); await db.SaveChangesAsync();
        var commands = new JArray(new JObject { ["id"] = 1, ["name"] = "EpisodeSearch", ["status"] = status, ["result"] = result });
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, [], Now);
        await db.SaveChangesAsync();
        operation.ConfirmedAt.HasValue.Should().Be(completed);
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, [], Now.AddMinutes(1));
        if (completed) operation.ConfirmedAt.Should().Be(Now.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Imports_RequireNewCorrelatedPositiveEvidenceAndDeduplicateBatchRetries()
    {
        await using var db = Db(); var first = Operation(1, "import", "HASH"); var retry = Operation(2, "import", "HASH");
        db.AddRange(first, retry); await db.SaveChangesAsync();
        var commands = JArray.Parse("[{\"id\":1,\"name\":\"ManualImport\",\"status\":\"completed\"},{\"id\":2,\"name\":\"ManualImport\",\"status\":\"completed\"}]");
        await ArrActivityCollector.ReconcileAsync(db, [first, retry], commands, [], Now);
        first.ConfirmedAt.Should().BeNull();
        var history = new JArray(
            new JObject { ["id"] = 5, ["downloadId"] = "OTHER", ["eventType"] = "downloadFolderImported", ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }, ["date"] = Now.ToString("O") },
            new JObject { ["id"] = 6, ["downloadId"] = "HASH", ["eventType"] = "grabbed", ["date"] = Now.ToString("O") },
            new JObject { ["id"] = 7, ["downloadId"] = "HASH", ["eventType"] = "downloadFolderImported", ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }, ["date"] = Now.AddDays(-1).ToString("O") });
        await ArrActivityCollector.ReconcileAsync(db, [first, retry], commands, history, Now);
        first.ConfirmedAt.Should().BeNull();
        history.Add(new JObject { ["id"] = 8, ["downloadId"] = "hash", ["eventType"] = "downloadFolderImported", ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }, ["date"] = Now.ToString("O") });
        history.Add(new JObject { ["id"] = 9, ["downloadId"] = "HASH", ["eventType"] = "downloadFolderImported", ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }, ["date"] = Now.ToString("O") });
        await ArrActivityCollector.ReconcileAsync(db, [first, retry], commands, history, Now);
        await db.SaveChangesAsync(); first.ConfirmedAt.Should().Be(Now.ToUnixTimeSeconds());
        retry.Outcome.Should().Be("duplicate"); retry.ConfirmedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("http://fixture", true, false)]
    [InlineData("http://FIXTURE:80", true, false)]
    [InlineData("http://FIXTURE:80", true, true)]
    [InlineData("http://other-fixture", false, false)]
    public async Task HistoryClaimBelongsToNativeEndpointNotLogicalAlias(string secondUri, bool sharedEndpoint, bool removeFirstAlias)
    {
        await using var db = Db();
        var secondSettings = new ArrInstanceConfig { Type = "sonarr", URI = secondUri, Category = "other" };
        _config.ArrInstances["Sonarr-two"] = secondSettings;
        var first = Operation(1, "import", "HASH");
        var second = Operation(2, "import", "HASH");
        second.Instance = "Sonarr-two";
        second.Server = ArrActivityTracking.ServerKey(secondSettings);
        second.ClientInstance = "second-client";
        db.AddRange(first, second); await db.SaveChangesAsync();
        var history = new JArray(new JObject
        {
            ["id"] = 8,
            ["downloadId"] = "HASH",
            ["eventType"] = "downloadFolderImported",
            ["seriesId"] = 10,
            ["episodeId"] = 12,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/episode.mkv" },
            ["date"] = Now.ToString("O")
        });
        await ArrActivityCollector.ReconcileAsync(db, [first], [], history, Now, settings: _settings,
            peers: ArrCommandIncarnation.PeerSettings(_config, _settings));
        await db.SaveChangesAsync(); first.Outcome.Should().Be("completed");
        if (removeFirstAlias) _config.ArrInstances.Remove("Sonarr-one");
        db.ChangeTracker.Clear();
        second = await db.ArrActivityOperations.SingleAsync(operation => operation.Instance == "Sonarr-two");
        await ArrActivityCollector.ReconcileAsync(db, [second], [], history, Now, settings: secondSettings,
            peers: ArrCommandIncarnation.PeerSettings(_config, secondSettings));
        await db.SaveChangesAsync();
        second.Outcome.Should().Be(sharedEndpoint ? "pending" : "completed");
        if (sharedEndpoint)
        {
            var fresh = (JObject)history[0]!.DeepClone(); fresh["id"] = 9; history.Add(fresh);
            await ArrActivityCollector.ReconcileAsync(db, [second], [], history, Now, settings: secondSettings,
                peers: ArrCommandIncarnation.PeerSettings(_config, secondSettings));
            await db.SaveChangesAsync(); second.Outcome.Should().Be("completed"); second.EvidenceId.Should().Be("history:9");
        }
        else second.EvidenceId.Should().Be("history:8");
    }

    [Fact]
    public async Task UnknownHistoricalAliasCannotAssignSameHashHistoryAgain()
    {
        await using var db = Db();
        var old = Operation(1, "import", "HASH"); old.Instance = "retired"; old.Server = new string('A', 64);
        old.Outcome = "completed"; old.ConfirmedAt = Now.AddMinutes(-1).ToUnixTimeSeconds(); old.EvidenceId = "history:8";
        var current = Operation(2, "import", "HASH"); db.AddRange(old, current); await db.SaveChangesAsync();
        var row = new JObject
        {
            ["id"] = 8,
            ["downloadId"] = "HASH",
            ["eventType"] = "downloadFolderImported",
            ["seriesId"] = 10,
            ["episodeId"] = 12,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/episode.mkv" },
            ["date"] = Now.ToString("O")
        };
        await ArrActivityCollector.ReconcileAsync(db, [current], [], new JArray(row), Now, settings: _settings);
        current.Outcome.Should().Be("pending");
        row["id"] = 9;
        await ArrActivityCollector.ReconcileAsync(db, [current], [], new JArray(row), Now, settings: _settings);
        current.Outcome.Should().Be("completed"); current.EvidenceId.Should().Be("history:9");
    }

    [Fact]
    public async Task FutureHistoryCannotConfirmCurrentImportBeforeObservedTime()
    {
        await using var db = Db();
        var operation = Operation(1, "import", "HASH"); db.Add(operation); await db.SaveChangesAsync();
        var row = new JObject
        {
            ["id"] = 8,
            ["downloadId"] = "HASH",
            ["eventType"] = "downloadFolderImported",
            ["seriesId"] = 10,
            ["episodeId"] = 12,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/episode.mkv" },
            ["date"] = Now.AddHours(1).ToString("O")
        };
        await ArrActivityCollector.ReconcileAsync(db, [operation], [], new JArray(row), Now);
        operation.Outcome.Should().Be("pending"); operation.EvidenceId.Should().BeNull();
        row["date"] = Now.ToString("O");
        await ArrActivityCollector.ReconcileAsync(db, [operation], [], new JArray(row), Now);
        operation.Outcome.Should().Be("completed");
    }

    [Theory]
    [InlineData("radarr", "downloadFolderImported", true)]
    [InlineData("sonarr", "downloadFolderImported", true)]
    [InlineData("lidarr", "downloadImported", false)]
    [InlineData("readarr", "downloadImported", false)]
    [InlineData("readarr", "8", false)]
    [InlineData("readarr", "bookFileImported", true)]
    [InlineData("readarr", "3", true)]
    [InlineData("lidarr", "trackFileImported", true)]
    [InlineData("readarr", "bookImportIncomplete", false)]
    public void Imports_UseTypeSpecificBatchEvidence(string type, string eventType, bool expected)
    {
        var operation = Operation(1, "import", "HASH"); operation.Type = type;
        var evidence = new JObject
        {
            ["id"] = 2,
            ["downloadId"] = "HASH",
            ["eventType"] = eventType,
            ["movieId"] = 12,
            ["seriesId"] = 10,
            ["episodeId"] = 12,
            ["artistId"] = 10,
            ["albumId"] = 12,
            ["trackId"] = 12,
            ["date"] = Now.ToString("O"),
            ["bookId"] = 12,
            ["authorId"] = 10,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/book.epub" }
        };
        ArrActivityCollector.PositiveImport(evidence, operation, Now).Should().Be(expected);
    }

    [Theory]
    [InlineData("id", "0")]
    [InlineData("id", "null")]
    [InlineData("id", "\"2\"")]
    [InlineData("movieId", "\"12\"")]
    [InlineData("date", "\"12/25/2026\"")]
    [InlineData("data", "{}")]
    [InlineData("data", "{\"droppedPath\":\"/downloads/movie.mkv\",\"DroppedPath\":\"/downloads/other.mkv\"}")]
    [InlineData("eventType", "3.0")]
    [InlineData("downloadId", "123")]
    public void ImportHistoryRejectsNonNativeEvidence(string field, string json)
    {
        var operation = Operation(1, "import", "HASH"); operation.Type = "radarr";
        var evidence = new JObject
        {
            ["id"] = 2,
            ["downloadId"] = "HASH",
            ["movieId"] = 12,
            ["eventType"] = "downloadFolderImported",
            ["date"] = Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }
        };
        evidence[field] = JToken.Parse(json);
        ArrActivityCollector.PositiveImport(evidence, operation, Now).Should().BeFalse();
    }

    [Fact]
    public void ImportHistoryRejectsAmbiguousCaseAliases()
    {
        var operation = Operation(1, "import", "HASH"); operation.Type = "radarr";
        var evidence = new JObject
        {
            ["id"] = 2,
            ["downloadId"] = "HASH",
            ["movieId"] = 12,
            ["MovieId"] = 99,
            ["eventType"] = "downloadFolderImported",
            ["date"] = Now.ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }
        };
        ArrActivityCollector.PositiveImport(evidence, operation, Now).Should().BeFalse();
    }

    [Fact]
    public async Task ReadarrActivityRequiresConfirmedPlanAndEachCommandFileHistory()
    {
        await using var db = Db();
        var operation = Operation(1, "import", "HASH");
        operation.Type = "readarr"; operation.ClientInstance = "client";
        db.Add(operation); await db.SaveChangesAsync();
        var commands = JArray.Parse("[{\"id\":1,\"name\":\"ManualImport\",\"status\":\"completed\"}]");
        var files = new List<ImportPlanFile>
        {
            new() { CommandId = 1, SubmittedAt = operation.SubmittedAt, Path = "/downloads/first.m4b", MediaIds = [12], State = "confirmed" },
            new() { CommandId = 1, SubmittedAt = operation.SubmittedAt, Path = "/downloads/second.m4b", MediaIds = [12], State = "pending" }
        };
        var plan = new ImportPlanReceipt
        {
            Type = "readarr",
            Server = operation.Server,
            Instance = operation.Instance,
            Client = "client",
            Hash = "hash",
            AddedOn = operation.SubmittedAt - 100,
            State = "pending",
            Files = files
        };
        JObject Event(int id, string path) => new()
        {
            ["id"] = id,
            ["downloadId"] = "HASH",
            ["eventType"] = "bookFileImported",
            ["date"] = Now.ToString("O"),
            ["bookId"] = 12,
            ["authorId"] = 10,
            ["data"] = new JObject { ["droppedPath"] = path }
        };
        var history = new JArray(Event(2, files[0].Path));
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, history, Now, importPlans: [plan]);
        operation.Outcome.Should().Be("pending");
        files[1].State = "confirmed"; plan.State = "confirmed";
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, history, Now, importPlans: [plan]);
        operation.Outcome.Should().Be("pending", "one book file does not prove a two-file command");
        history.Add(Event(3, files[1].Path));
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, history, Now);
        operation.Outcome.Should().Be("pending", "the receipt must also prove the submission");
        await ArrActivityCollector.ReconcileAsync(db, [operation], commands, history, Now, importPlans: [plan]);
        operation.Outcome.Should().Be("completed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadarrClaimsAllFilesAcrossPeerAliasesAndRetainsLegacyUncertainty(bool legacy)
    {
        _settings.Type = "readarr";
        var secondSettings = new ArrInstanceConfig { Type = "readarr", URI = "http://FIXTURE:80" };
        _config.ArrInstances["Sonarr-two"] = secondSettings;
        await using var db = Db();
        var first = Operation(1, "import", "HASH"); first.Type = "readarr"; first.ClientInstance = "first";
        var second = Operation(2, "import", "HASH"); second.Type = "readarr"; second.ClientInstance = "second";
        second.Instance = "Sonarr-two"; second.Server = ArrActivityTracking.ServerKey(secondSettings);
        if (legacy) second.SubmittedAt = Now.AddSeconds(1).ToUnixTimeSeconds();
        db.AddRange(first, second); await db.SaveChangesAsync();
        ImportPlanReceipt Plan(ArrActivityOperation operation) => new()
        {
            Type = operation.Type,
            Server = operation.Server,
            Instance = operation.Instance,
            Client = operation.ClientInstance,
            Hash = operation.DownloadId,
            AddedOn = operation.SubmittedAt - 100,
            State = "confirmed",
            Files = new[] { "/downloads/first.m4b", "/downloads/second.m4b" }.Select(path => new ImportPlanFile
            {
                CommandId = operation.CommandId,
                SubmittedAt = operation.SubmittedAt,
                Path = path,
                MediaIds = [12],
                State = "confirmed"
            }).ToList()
        };
        JObject Event(int id, string path, DateTimeOffset at) => new()
        {
            ["id"] = id,
            ["downloadId"] = "HASH",
            ["eventType"] = "bookFileImported",
            ["date"] = at.ToString("O"),
            ["bookId"] = 12,
            ["authorId"] = 10,
            ["data"] = new JObject { ["droppedPath"] = path }
        };
        var history = new JArray(Event(2, "/downloads/first.m4b", Now.AddSeconds(2)), Event(3, "/downloads/second.m4b", Now.AddSeconds(2)));
        await ArrActivityCollector.ReconcileAsync(db, [first], [], history, Now, importPlans: [Plan(first)], settings: _settings,
            peers: ArrCommandIncarnation.PeerSettings(_config, _settings), historyObservedAt: Now.AddSeconds(5));
        first.Outcome.Should().Be("completed");
        first.ConfirmedAt.Should().Be(Now.AddSeconds(5).ToUnixTimeSeconds());
        JArray.Parse(first.EvidenceIds!).Values<string>().Should().Equal("history:2", "history:3");
        if (legacy)
        {
            first.EvidenceIds = null;
            first.ConfirmedAt = Now.ToUnixTimeSeconds(); // old collector's cycle start, before actual file events and second dispatch
        }
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        second = await db.ArrActivityOperations.SingleAsync(operation => operation.Instance == "Sonarr-two");
        async Task ReconcileSecond() => await ArrActivityCollector.ReconcileAsync(db, [second], [], history, Now.AddSeconds(10),
            importPlans: [Plan(second)], settings: secondSettings, peers: ArrCommandIncarnation.PeerSettings(_config, secondSettings));
        await ReconcileSecond(); second.Outcome.Should().Be("pending");
        history.Add(Event(4, "/downloads/first.m4b", Now.AddSeconds(6)));
        await ReconcileSecond(); second.Outcome.Should().Be("pending", "the other file still lacks unused proof");
        history.Add(Event(5, "/downloads/second.m4b", Now.AddSeconds(7)));
        await ReconcileSecond(); second.Outcome.Should().Be(legacy ? "pending" : "completed");
        if (legacy) second.EvidenceIds.Should().BeNull("old receipts did not record every event and their clock is not trustworthy");
        else JArray.Parse(second.EvidenceIds!).Values<string>().Should().Equal("history:4", "history:5");
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("[\"history:2\",\"history:0003\"]")]
    [InlineData("[\"history:3\"]")]
    [InlineData("[\"history:2\",\"history:2\"]")]
    [InlineData("{")]
    public async Task ReadarrMalformedAggregateClaimWithholdsEndpoint(string malformed)
    {
        _settings.Type = "readarr";
        await using var db = Db();
        var prior = Operation(1, "import", "different-hash"); prior.Type = "readarr";
        prior.EvidenceId = "history:2"; prior.EvidenceIds = malformed; prior.Outcome = "completed"; prior.ConfirmedAt = Now.ToUnixTimeSeconds();
        var operation = Operation(2, "import", "HASH"); operation.Type = "readarr"; operation.ClientInstance = "client";
        db.AddRange(prior, operation); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        operation = await db.ArrActivityOperations.SingleAsync(row => row.CommandId == 2);
        var plan = new ImportPlanReceipt
        {
            Type = "readarr",
            Server = operation.Server,
            Instance = operation.Instance,
            Client = "client",
            Hash = "HASH",
            AddedOn = operation.SubmittedAt - 100,
            State = "confirmed",
            Files = [new() { CommandId = 2, SubmittedAt = operation.SubmittedAt, Path = "/downloads/book.m4b", MediaIds = [12], State = "confirmed" }]
        };
        var history = new JArray(new JObject
        {
            ["id"] = 3,
            ["downloadId"] = "HASH",
            ["eventType"] = "bookFileImported",
            ["date"] = Now.ToString("O"),
            ["bookId"] = 12,
            ["authorId"] = 10,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/book.m4b" }
        });
        await ArrActivityCollector.ReconcileAsync(db, [operation], [], history, Now, importPlans: [plan], settings: _settings);
        operation.Outcome.Should().Be("pending");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadarrCollectorUsesDurableFileDispatchAndFenceBeforeLateCommandResponse(bool scopedActivity)
    {
        _settings.Type = "readarr";
        await using var db = Db();
        var operation = Operation(1, "import", "HASH"); operation.Type = "readarr"; operation.ClientInstance = "client";
        var dispatch = operation.SubmittedAt - 30;
        var fence = operation.SubmittedAt - 10;
        var binding = new string('A', 64);
        if (scopedActivity) { operation.TorrentAddedOn = dispatch - 100; operation.ClientEndpointBinding = binding; }
        var files = new List<ImportPlanFile>
        {
            new() { CommandId = 1, SubmittedAt = dispatch, Path = "/downloads/first.m4b", Source = "first", MediaIds = [12], State = "confirmed" },
            new() { CommandId = 1, SubmittedAt = dispatch, HistoryNotBefore = fence, Path = "/downloads/second.m4b", Source = "second", MediaIds = [12], State = "confirmed" }
        };
        var plan = new ImportPlanReceipt
        {
            Type = "readarr",
            Server = operation.Server,
            Instance = operation.Instance,
            Client = operation.ClientInstance,
            ClientEndpointBinding = binding,
            Hash = "hash",
            AddedOn = dispatch - 100,
            State = "confirmed",
            ContentPath = "/downloads",
            SavePath = "/downloads",
            Files = files
        };
        MaintenancePersistence.Write(db, MaintenancePersistence.Key("client", "HASH", "import-plan"), plan);
        db.Add(operation); await db.SaveChangesAsync();
        JObject Event(int id, string path, long time) => new()
        {
            ["id"] = id,
            ["downloadId"] = "HASH",
            ["eventType"] = "bookFileImported",
            ["bookId"] = 12,
            ["authorId"] = 10,
            ["date"] = DateTimeOffset.FromUnixTimeSeconds(time).ToString("O"),
            ["data"] = new JObject { ["droppedPath"] = path }
        };
        var history = new JArray(Event(2, files[0].Path, dispatch - 1), Event(3, files[1].Path, fence - 1),
            Event(4, "/downloads/unrelated.m4b", operation.SubmittedAt + 1));
        var queryTimes = new List<long>();
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct)
        {
            if (resource == "command") return Task.FromResult(JArray.Parse("[{\"id\":1,\"name\":\"ManualImport\",\"status\":\"completed\"}]"));
            resource.Should().EndWith("&eventType=3");
            queryTimes.Add(DateTimeOffset.Parse(Uri.UnescapeDataString(resource.Split("date=")[1].Split('&')[0]),
                System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeSeconds());
            // Return stale rows too: the local verifier must enforce each file's own floor.
            return Task.FromResult((JArray)history.DeepClone());
        }
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        var statuses = new Dictionary<string, ProcessStatus>();
        await collector.CollectAsync(Now, statuses, Read);
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync()).Outcome.Should().Be("pending");
        history.Add(Event(10, files[0].Path, dispatch + 1));
        await collector.CollectAsync(Now.AddMinutes(1), statuses, Read);
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync()).Outcome.Should().Be("pending", "second history is older than its file fence");
        history.Add(Event(11, files[1].Path, fence + 1));
        await collector.CollectAsync(Now.AddMinutes(2), statuses, Read);
        var confirmed = await db.ArrActivityOperations.AsNoTracking().SingleAsync();
        confirmed.Outcome.Should().Be(scopedActivity ? "completed" : "pending");
        confirmed.EvidenceId.Should().Be(scopedActivity ? "history:10" : null, "a delayed legacy response must bind the same torrent incarnation before borrowing file history");
        queryTimes.Should().Equal(dispatch, dispatch, dispatch);
    }

    [Theory]
    [InlineData("sonarr", "downloadFolderImported", 3)]
    [InlineData("radarr", "downloadFolderImported", 3)]
    [InlineData("lidarr", "downloadImported", 8)]
    public async Task OtherArrCollectorsKeepTheirActivityResponseTimeBound(string type, string eventType, int numeric)
    {
        _settings.Type = type;
        await using var db = Db();
        var operation = Operation(1, "import", "HASH"); operation.Type = type;
        db.Add(operation); await db.SaveChangesAsync();
        string? query = null;
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct)
        {
            if (resource == "command") return Task.FromResult(JArray.Parse("[{\"id\":1,\"name\":\"ManualImport\",\"status\":\"completed\"}]"));
            query = resource;
            return Task.FromResult(new JArray(new JObject { ["id"] = 5, ["downloadId"] = "HASH", ["eventType"] = eventType, ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["artistId"] = 10, ["albumId"] = 12, ["trackId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/file" }, ["date"] = Now.ToString("O") }));
        }
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), Read);
        query.Should().Be($"history/since?date={Uri.EscapeDataString(DateTimeOffset.FromUnixTimeSeconds(operation.SubmittedAt).ToString("O"))}&eventType={numeric}");
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync()).Outcome.Should().Be("completed");
    }

    [Fact]
    public async Task ContradictoryEndpointAssociationDoesNotSuppressHealthyCollector()
    {
        var other = new ArrInstanceConfig { Type = "sonarr", URI = "http://different", Managed = true };
        _config.ArrInstances["Sonarr-two"] = other;
        await using var db = Db();
        var first = Operation(1);
        var second = Operation(2);
        second.Instance = "Sonarr-two";
        second.Server = ArrActivityTracking.ServerKey(other);
        db.AddRange(first, second);
        db.MaintenanceState.Add(new MaintenanceState { Key = "arr-server-alias:v1:sonarr:" + first.Server, Data = "contradictory" });
        await db.SaveChangesAsync();
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        var contacted = new List<string>();
        Task<JArray> Read(ArrInstanceConfig settings, string resource, CancellationToken ct)
        {
            contacted.Add(settings.URI);
            return Task.FromResult(resource == "command" ? new JArray(new JObject
            {
                ["id"] = 2,
                ["name"] = "EpisodeSearch",
                ["status"] = "completed",
                ["result"] = "successful",
                ["queued"] = DateTimeOffset.FromUnixTimeSeconds(second.SubmittedAt).ToString("O")
            }) : new JArray());
        }
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), Read);
        contacted.Should().NotBeEmpty().And.OnlyContain(uri => uri == other.URI);
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync(row => row.CommandId == 1)).Outcome.Should().Be("pending");
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync(row => row.CommandId == 2)).Outcome.Should().Be("completed");
    }

    [Fact]
    public async Task CollectorCannotCountMalformedCommandInventoryAsObservedCompletion()
    {
        await using (var db = Db()) { db.Add(Operation(1, "import", "HASH")); await db.SaveChangesAsync(); }
        var statuses = new Dictionary<string, ProcessStatus> { ["Sonarr-one"] = new() { IsAlive = true, LastHeartbeat = Now.UtcDateTime, QueueCount = 7 } };
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct) => Task.FromResult(resource == "command"
            ? new JArray(new JObject())
            : new JArray(new JObject { ["id"] = 5, ["downloadId"] = "HASH", ["eventType"] = "downloadFolderImported", ["movieId"] = 12, ["seriesId"] = 10, ["episodeId"] = 12, ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" }, ["date"] = Now.ToString("O") }));
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, statuses, Read);
        await using var check = Db();
        (await check.ArrActivityOperations.SingleAsync()).Outcome.Should().Be("pending");
        (await check.ArrActivitySamples.SingleAsync()).CompletionObserved.Should().BeFalse();
    }

    [Fact]
    public async Task Collector_RestartsWithPendingWorkAndSamplesFreshHeartbeatsOncePerMinute()
    {
        await using (var db = Db()) { db.Add(Operation(1)); await db.SaveChangesAsync(); }
        var statuses = new Dictionary<string, ProcessStatus> { ["Sonarr-one"] = new() { IsAlive = true, LastHeartbeat = Now.UtcDateTime, QueueCount = 7 } };
        var calls = 0;
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct) { calls++; return Task.FromResult(JArray.Parse("[{\"id\":1,\"name\":\"EpisodeSearch\",\"status\":\"completed\",\"result\":\"successful\"}]")); }
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, statuses, Read);
        await collector.CollectAsync(Now.AddSeconds(10), statuses, Read);
        calls.Should().Be(1);
        await collector.CollectAsync(Now.AddMinutes(1), statuses, Read);
        await using var check = Db();
        (await check.ArrActivityOperations.SingleAsync()).Outcome.Should().Be("completed");
        var rows = await check.ArrActivitySamples.OrderBy(s => s.Minute).ToListAsync();
        rows[0].QueueDepth.Should().Be(7); rows[0].CompletionObserved.Should().BeTrue();
        rows[1].QueueDepth.Should().BeNull(); rows[1].CompletionObserved.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepointedWorkerSamplesAndCompletedEventsAreNotMixedWithReplacement(bool changeTypeAtSameUri)
    {
        await using var db = Db();
        var original = Operation(1);
        original.Outcome = "completed";
        original.ConfirmedAt = Now.AddSeconds(1).ToUnixTimeSeconds();
        db.Add(original);
        await db.SaveChangesAsync();
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config,
            NullLogger<ArrActivityCollector>.Instance);
        var statuses = new Dictionary<string, ProcessStatus> { ["Sonarr-one"] = new() { IsAlive = true, LastHeartbeat = Now.UtcDateTime, QueueCount = 7 } };
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct) => Task.FromResult(new JArray());
        await collector.CollectAsync(Now, statuses, Read);
        var replacement = new TorrentarrConfig();
        replacement.ArrInstances["Sonarr-one"] = new()
        {
            Type = changeTypeAtSameUri ? "radarr" : "sonarr",
            URI = changeTypeAtSameUri ? _settings.URI : "http://replacement",
            Managed = true
        };
        _config.Apply(replacement, 1);
        var current = Operation(changeTypeAtSameUri ? 1 : 2);
        current.Server = ArrActivityTracking.ServerKey(replacement.ArrInstances["Sonarr-one"]);
        current.Type = replacement.ArrInstances["Sonarr-one"].Type;
        current.Outcome = "completed";
        current.ConfirmedAt = Now.AddSeconds(5).ToUnixTimeSeconds();
        db.Add(current);
        await db.SaveChangesAsync();
        statuses["Sonarr-one"] = new() { IsAlive = true, ConfigRevision = 1, LastHeartbeat = Now.AddSeconds(10).UtcDateTime, QueueCount = 2 };
        await collector.CollectAsync(Now.AddSeconds(10), statuses, Read);
        var history = await ArrActivityApi.QueryAsync(db, _config, "1h", "Sonarr-one", Now.AddMinutes(1));
        var series = history.Series.Single();
        series.Type.Should().Be(replacement.ArrInstances["Sonarr-one"].Type);
        var point = series.Points.Last();
        point.QueueDepth.Should().Be(2);
        point.QueueSamples.Should().Be(1);
        point.SearchesCompleted.Should().Be(1);
        (await db.ArrActivitySamples.AsNoTracking().CountAsync()).Should().Be(2);
        var retired = await ArrActivityApi.QueryAsync(db, new TorrentarrConfig(), "1h", null, Now.AddMinutes(1));
        retired.Series.Single().Points.Last().Should().Be(point);
    }

    [Fact]
    public async Task Query_RoundsQueueAveragesSumsConfirmedEventsAndPreservesUnknownAndZero()
    {
        await using var db = Db(); var minute = Now.ToUnixTimeSeconds() / 60;
        db.AddRange(new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = minute - 5, QueueDepth = 4, CompletionObserved = true },
            new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = minute - 4, QueueDepth = 8, CompletionObserved = true },
            new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = minute - 3, QueueDepth = 8, CompletionObserved = true });
        var operation = Operation(1); operation.Outcome = "completed"; operation.ConfirmedAt = Now.AddMinutes(-2).ToUnixTimeSeconds(); db.Add(operation);
        await db.SaveChangesAsync();
        var history = await ArrActivityApi.QueryAsync(db, _config, "24h", null, Now);
        var point = history.Series.Single().Points.Last();
        point.QueueDepth.Should().Be(7); point.QueueSamples.Should().Be(3); point.ExpectedSamples.Should().Be(60);
        point.SearchesCompleted.Should().Be(1); point.ImportsConfirmed.Should().Be(0);
        history.Series.Single().Points.First().SearchesCompleted.Should().BeNull();
        foreach (var range in new[] { "1h", "24h", "7d" })
            (await ArrActivityApi.QueryAsync(db, _config, range, null, Now)).Series.Single().Points.Count.Should().Be(range switch { "1h" => 60, "24h" => 24, _ => 168 });
    }

    [Fact]
    public async Task Query_KeepsBothRepeatedLocalHoursSeparateAndExcludesTheOpenUtcHour()
    {
        await using var db = Db();
        // Europe/Malta's fall-back hour repeats 02:30. The first is also in the UTC midnight bucket.
        var first = new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2));
        var second = new DateTimeOffset(first.DateTime, TimeSpan.FromHours(1));
        var now = new DateTimeOffset(2026, 10, 25, 3, 5, 0, TimeSpan.FromHours(1));

        for (var i = 0; i < 3; i++)
        {
            var time = i switch { 0 => first, 1 => second, _ => now };
            db.Add(new ArrActivitySample
            {
                Instance = "Sonarr-one",
                Server = ArrActivityTracking.ServerKey(_settings),
                Type = "sonarr",
                Minute = time.ToUnixTimeSeconds() / 60,
                QueueDepth = 7 + i,
                CompletionObserved = true
            });
            var operation = Operation(i + 1);
            operation.SubmittedAt = time.AddMinutes(-1).ToUnixTimeSeconds();
            operation.ConfirmedAt = time.ToUnixTimeSeconds();
            operation.Outcome = "completed";
            db.Add(operation);
        }
        await db.SaveChangesAsync();

        var points = (await ArrActivityApi.QueryAsync(db, _config, "24h", "Sonarr-one", now)).Series.Single().Points;
        var utcPoints = (await ArrActivityApi.QueryAsync(db, _config, "24h", "Sonarr-one", now.ToUniversalTime())).Series.Single().Points;

        points.Should().HaveCount(24).And.Equal(utcPoints);
        points.Take(22).Should().OnlyContain(point => point.QueueDepth == null && point.SearchesCompleted == null);
        points[^2].Timestamp.Should().BeExactly(new DateTimeOffset(2026, 10, 25, 0, 0, 0, TimeSpan.Zero));
        points[^1].Timestamp.Should().BeExactly(new DateTimeOffset(2026, 10, 25, 1, 0, 0, TimeSpan.Zero));
        points.Skip(22).Select(point => point.QueueDepth).Should().Equal(7, 8);
        points.Skip(22).Should().OnlyContain(p => p.SearchesCompleted == 1 && p.QueueSamples == 1 && p.ExpectedSamples == 60);
        (await db.ArrActivitySamples.CountAsync()).Should().Be(3);
        (await db.ArrActivityOperations.CountAsync()).Should().Be(3);
    }

    [Fact]
    public void CycleLocalGrabIndexMatchesOriginalForAllMediaTypesAndTimeBoundaries()
    {
        var submitted = Now.AddMinutes(-20).ToUnixTimeSeconds();
        SearchDecisionHistory.Decision Decision(string type, int[] ids, long? since = null) => new(
            new(ids[0], type, null, null, null, null, "Missing", type), "submitted", 1, since ?? submitted,
            "server", "cycle", ids);
        var decisions = new[] { Decision("Movie", [1, 2, 1]), Decision("Episode", [3]), Decision("Album", [4]),
            Decision("Artist", [5]), Decision("Book", [6]), Decision("Author", [7]), Decision("Unknown", [1]),
            Decision("Movie", [1], Now.AddMinutes(-2).ToUnixTimeSeconds()) };
        JObject Grab(string field, int id, DateTimeOffset date) => new()
        {
            ["eventType"] = 1,
            [field] = id,
            ["downloadId"] = "fixture-grab",
            ["date"] = date.ToString("O")
        };
        var history = new JArray(
            Grab("movieId", 1, Now.AddMinutes(-21)), Grab("movieId", 2, Now.AddMinutes(-19)),
            Grab("movieId", 2, Now.AddMinutes(-19)), Grab("movieId", 1, Now.AddMinutes(-1)),
            Grab("episodeId", 3, Now.AddMinutes(1)), Grab("episodeId", 3, Now.AddMinutes(-5)),
            Grab("albumId", 4, Now.AddMinutes(-10)), Grab("artistId", 5, Now), Grab("bookId", 6, Now.AddMinutes(-20)),
            new JObject { ["eventType"] = 1, ["authorId"] = 7, ["date"] = Now.ToString("O") },
            new JObject { ["eventType"] = 2, ["authorId"] = 7, ["downloadId"] = "fixture", ["date"] = Now.ToString("O") },
            new JObject { ["eventType"] = "grabbed", ["authorId"] = 7, ["downloadId"] = "fixture", ["date"] = "not-a-date" },
            // No current decision covers this ID, so malformed unrelated detail must not be evaluated.
            new JObject { ["eventType"] = 1, ["movieId"] = 9999, ["downloadId"] = new JObject() });
        var index = ArrActivityCollector.SearchGrabIndex.TryCreate(decisions, history);
        index.Should().NotBeNull();
        foreach (var decision in decisions)
            index!.Find(decision, Now).Should().Be(ArrActivityCollector.FindSearchGrab(decision, history, Now));
        index!.Find(decisions[0], Now).Should().Be(Now.AddMinutes(-19).ToUnixTimeSeconds());
        index.Find(decisions[5], Now).Should().BeNull();
        // A malformed typed identity must fall back to the original evidence path.
        history.Add(new JObject { ["eventType"] = 1, ["movieId"] = new JObject(), ["downloadId"] = "fixture" });
        ArrActivityCollector.SearchGrabIndex.TryCreate(decisions, history).Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectorObservesNoGrabAfterCompletionAndSkipsOldUnknownSearches(bool retiredAlias)
    {
        _settings.Search.UnsuccessfulSearchRestMinutes = 60;
        await using var db = Db();
        var submitted = Now.AddHours(-2).ToUnixTimeSeconds();
        var completed = Now.AddMinutes(-40).ToUnixTimeSeconds();
        var operation = Operation(71);
        operation.SubmittedAt = submitted;
        operation.Outcome = "completed";
        operation.ConfirmedAt = completed;
        db.ArrActivityOperations.Add(operation);
        if (retiredAlias)
        {
            var retired = Operation(71);
            retired.Instance = "Retired";
            retired.Server = ArrActivityTracking.ServerKey(new ArrInstanceConfig { Type = "sonarr", URI = "http://FIXTURE:80" });
            retired.SubmissionId = "old-dispatch";
            db.ArrActivityOperations.Add(retired);
        }
        SearchDecision Row(int id, int command) => new()
        {
            Instance = "Sonarr-one",
            Key = "submitted:" + command,
            ObservedAt = submitted,
            Data = System.Text.Json.JsonSerializer.Serialize(new SearchDecisionHistory.Decision(
                new(id, "Episode", 10, 1, null, null, "Missing", "EpisodeSearch"), "submitted", command,
                submitted, ArrActivityTracking.ServerKey(_settings), "cycle", [id]))
        };
        db.SearchDecisions.AddRange(Row(1, 71), Row(2, 72));
        await db.SaveChangesAsync();
        var reads = 0;
        Task<JArray> Read(ArrInstanceConfig _, string resource, CancellationToken ct)
        {
            Assert.StartsWith("history/since?", resource);
            reads++;
            return Task.FromResult(new JArray());
        }
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services,
            _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), Read);
        await collector.CollectAsync(Now.AddMinutes(1), new Dictionary<string, ProcessStatus>(), Read);
        reads.Should().Be(1);
        db.ChangeTracker.Clear();
        (await db.SearchDecisions.SingleAsync(row => row.Key == "submitted:71")).NoGrabAt.Should().Be(retiredAlias ? null : completed + 1800);
        (await db.SearchDecisions.SingleAsync(row => row.Key == "submitted:72")).NoGrabAt.Should().BeNull();
        var rest = await SearchItemRest.ObserveAsync(db, "Sonarr-one", _settings, default);
        if (retiredAlias) rest.Hold(1, "EpisodeSearch", 60, Now.ToUnixTimeSeconds()).Should().BeNull();
        else rest.Hold(1, "EpisodeSearch", 60, Now.ToUnixTimeSeconds()).Should().NotBeNull();
        rest.Hold(2, "EpisodeSearch", 60, Now.ToUnixTimeSeconds()).Should().BeNull();
    }

    [Fact]
    public async Task Collector_PrunesExpiredHistoryAndMigrationIsRepeatable()
    {
        await using var db = Db();
        ManualSqliteMigrations.Apply(db);
        var oldest = Now.AddDays(-7).ToUnixTimeSeconds();
        db.AddRange(
            new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = oldest / 60 - 1 },
            new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = oldest / 60, QueueDepth = 5 });
        var expired = Operation(10);
        expired.SubmittedAt = oldest;
        var retained = Operation(11);
        retained.Outcome = "completed";
        retained.ConfirmedAt = oldest;
        var oldCompletion = Operation(12);
        oldCompletion.Outcome = "completed";
        oldCompletion.ConfirmedAt = oldest - 1;
        db.AddRange(expired, retained, oldCompletion);
        await db.SaveChangesAsync();
        ManualSqliteMigrations.Apply(db);
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        var now = Now.AddMinutes(23);
        await collector.CollectAsync(now, new Dictionary<string, ProcessStatus>(), (_, _, _) => throw new IOException("must not poll expired operations"));
        db.ChangeTracker.Clear();
        (await db.ArrActivitySamples.AnyAsync(s => s.Minute < oldest / 60)).Should().BeFalse();
        (await db.ArrActivityOperations.SingleAsync()).CommandId.Should().Be(11);
        var history = await ArrActivityApi.QueryAsync(db, _config, "7d", "Sonarr-one", now);
        var first = history.Series.Single().Points[0];
        first.QueueDepth.Should().Be(5);
        first.SearchesCompleted.Should().Be(1);
    }

    [Fact]
    public async Task CollectorDoesNotPublishOldNameAfterConfigurationChangesDuringRead()
    {
        await using var db = Db();
        db.Add(Operation(42));
        await db.SaveChangesAsync();
        var renamed = new TorrentarrConfig();
        renamed.ArrInstances["Sonarr-after"] = _settings;
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), (_, _, _) =>
        {
            _config.Apply(renamed, 1);
            return Task.FromResult(JArray.Parse("""[{"id":42,"name":"EpisodeSearch","status":"completed","result":"successful"}]"""));
        });
        db.ChangeTracker.Clear();
        (await db.ArrActivitySamples.AnyAsync()).Should().BeFalse();
        (await db.ArrActivityOperations.SingleAsync()).Outcome.Should().Be("pending");
    }

    [Fact]
    public async Task ExpiredPendingHistoryHasRetentionFromUnknownOutcome()
    {
        await using var db = Db();
        _config.ArrInstances.Clear();
        _config.Settings.HistoryRetentionDays = 1;
        db.WorkerHistory.Add(new WorkerHistoryEvent { Timestamp = Now.AddDays(-8), Outcome = "submitted", Instance = "old" });
        await db.SaveChangesAsync();
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, new Dictionary<string, ProcessStatus>(), (_, _, _) => throw new InvalidOperationException("no workers configured"));
        db.ChangeTracker.Clear();
        var entry = await db.WorkerHistory.SingleAsync();
        entry.Outcome.Should().Be("unknown");
        entry.CompletedAt.Should().Be(Now);
    }

    [Fact]
    public async Task Collector_FailedEvidenceLeavesGapAndDoesNotBlockOtherWorkers()
    {
        await using var db = Db(); db.Add(Operation(1)); await db.SaveChangesAsync();
        _config.ArrInstances["Sonarr-two"] = new() { Type = "sonarr", URI = "http://fixture-two" };
        var statuses = new Dictionary<string, ProcessStatus>
        {
            ["Sonarr-one"] = new() { IsAlive = true, LastHeartbeat = Now.UtcDateTime, QueueCount = 7 },
            ["Sonarr-two"] = new() { IsAlive = true, LastHeartbeat = Now.UtcDateTime, QueueCount = 3 }
        };
        var collector = new ArrActivityCollector(_services.GetRequiredService<IServiceScopeFactory>(), _services, _config, NullLogger<ArrActivityCollector>.Instance);
        await collector.CollectAsync(Now, statuses, (_, _, _) => throw new IOException("unavailable"));
        var rows = await db.ArrActivitySamples.OrderBy(s => s.Instance).ToListAsync();
        rows[0].QueueDepth.Should().Be(7); rows[0].CompletionObserved.Should().BeFalse();
        rows[1].QueueDepth.Should().Be(3); rows[1].CompletionObserved.Should().BeTrue();
        (await db.ArrActivityOperations.SingleAsync()).Outcome.Should().Be("pending");
    }

    [Fact]
    public async Task Migration_PreservesHistoryAndAllowsReusedCommandAndEvidenceIdsOnReplacementServer()
    {
        await using var db = Db();
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE torrentarr_arr_operations;
            CREATE TABLE torrentarr_arr_operations (
                Instance TEXT NOT NULL, CommandId INTEGER NOT NULL, Type TEXT NOT NULL, Kind TEXT NOT NULL,
                Server TEXT NOT NULL, ClientInstance TEXT NOT NULL, DownloadId TEXT NOT NULL,
                SubmittedAt INTEGER NOT NULL, ConfirmedAt INTEGER, Outcome TEXT NOT NULL, EvidenceId TEXT,
                PRIMARY KEY (Instance, CommandId)
            );
            CREATE UNIQUE INDEX IX_torrentarr_arr_operations_Instance_EvidenceId
                ON torrentarr_arr_operations (Instance, EvidenceId);
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO torrentarr_arr_operations VALUES (
                'Sonarr-one', 1, 'sonarr', 'import', 'old-server', '', 'HASH',
                {Now.AddMinutes(-5).ToUnixTimeSeconds()}, {Now.ToUnixTimeSeconds()}, 'completed', 'history:8'
            )
            """);
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var replacement = Operation(1, "import", "HASH");
        db.Add(replacement);
        await db.SaveChangesAsync();

        var history = new JArray(new JObject
        {
            ["id"] = 8,
            ["downloadId"] = "HASH",
            ["eventType"] = "downloadFolderImported",
            ["movieId"] = 12,
            ["seriesId"] = 10,
            ["episodeId"] = 12,
            ["data"] = new JObject { ["droppedPath"] = "/downloads/movie.mkv" },
            ["date"] = Now.ToString("O")
        });
        await ArrActivityCollector.ReconcileAsync(db, [replacement], [], history, Now);
        await db.SaveChangesAsync();

        var rows = await db.ArrActivityOperations.ToListAsync();
        rows.Should().HaveCount(2).And.OnlyContain(row => row.Outcome == "completed" && row.EvidenceId == "history:8");
    }

    [Fact]
    public async Task MigrationPreservesLegacySamplesAndCommandIdsWithoutAttributingUnknownEndpoints()
    {
        await using var db = Db();
        var original = Operation(1);
        original.Outcome = "completed";
        original.ConfirmedAt = Now.AddMinutes(-1).ToUnixTimeSeconds();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_arr_samples");
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_arr_operations");
        db.Database.ExecuteSqlRaw("""
            CREATE TABLE torrentarr_arr_samples (
                Instance TEXT NOT NULL, Minute INTEGER NOT NULL, Type TEXT NOT NULL, QueueDepth INTEGER, CompletionObserved INTEGER NOT NULL,
                PRIMARY KEY (Instance, Minute)
            );
            CREATE TABLE torrentarr_arr_operations (
                Instance TEXT NOT NULL, CommandId INTEGER NOT NULL, Type TEXT NOT NULL, Kind TEXT NOT NULL, Server TEXT NOT NULL,
                ClientInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, SubmittedAt INTEGER NOT NULL, ConfirmedAt INTEGER,
                Outcome TEXT NOT NULL, EvidenceId TEXT, PRIMARY KEY (Instance, Server, CommandId)
            );
            """);
        var minute = Now.AddMinutes(-1).ToUnixTimeSeconds() / 60;
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_arr_samples (rowid, Instance, Minute, Type, QueueDepth, CompletionObserved) VALUES (123, 'Sonarr-one', {minute}, 'sonarr', 99, 1)");
        db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_arr_operations (rowid, Instance, CommandId, Type, Kind, Server, ClientInstance, DownloadId, SubmittedAt, ConfirmedAt, Outcome) VALUES (321, {original.Instance}, {original.CommandId}, {original.Type}, {original.Kind}, {original.Server}, '', '', {original.SubmittedAt}, {original.ConfirmedAt}, 'completed')");
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        db.Database.SqlQueryRaw<long>("SELECT rowid AS Value FROM torrentarr_arr_samples").Single().Should().Be(123);
        db.Database.SqlQueryRaw<long>("SELECT rowid AS Value FROM torrentarr_arr_operations").Single().Should().Be(321);
        (await db.ArrActivityOperations.AsNoTracking().SingleAsync()).SubmissionId.Should().Be("legacy:321");
        (await db.ArrActivitySamples.AsNoTracking().SingleAsync()).Server.Should().BeEmpty();
        var replacement = Operation(1);
        replacement.Type = "radarr";
        db.Add(replacement);
        db.Add(new ArrActivitySample { Instance = "Sonarr-one", Server = original.Server, Type = "sonarr", Minute = minute, QueueDepth = 5, CompletionObserved = true });
        await db.SaveChangesAsync();
        (await db.ArrActivityOperations.CountAsync()).Should().Be(2);
        var report = await ArrActivityApi.QueryAsync(db, _config, "1h", "Sonarr-one", Now);
        report.Series.Single().Points.Last().QueueDepth.Should().Be(5);
        report.Series.Single().Points.Last().QueueSamples.Should().Be(1);
        report.Series.Single().Points.Last().SearchesCompleted.Should().Be(1);
    }

    [Fact]
    public async Task Migration_AddsActivityTablesToExistingDatabaseWithoutLosingData()
    {
        await using var db = Db();
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_arr_samples");
        db.Database.ExecuteSqlRaw("DROP TABLE torrentarr_arr_operations");
        ManualSqliteMigrations.Apply(db); ManualSqliteMigrations.Apply(db);
        db.Add(Operation(1)); db.Add(new ArrActivitySample { Instance = "Sonarr-one", Server = ArrActivityTracking.ServerKey(_settings), Type = "sonarr", Minute = 123 });
        await db.SaveChangesAsync(); ManualSqliteMigrations.Apply(db);
        (await db.ArrActivityOperations.SingleAsync()).CommandId.Should().Be(1);
        (await db.ArrActivitySamples.SingleAsync()).Minute.Should().Be(123);
    }
}
