using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class IssueAlertDispatcherTests
{
    [Theory]
    [InlineData("automation.client-network")]
    [InlineData("automation.tracker-peer-limit")]
    [InlineData("automation.tracker-registration")]
    [InlineData("automation.tracker-accounting")]
    public async Task RootCauseAlertsOpenOnce_AndConsolidationDoesNotAnnounceHnrRecovery(string rootCode)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);
        using var reporter = new OperationalIssueReporter(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OperationalIssueReporter>.Instance, new());
        var old = new OperationalIssueReport("automation.protection", "automation", "Deadline risk", "", "Keep protected",
            ClientInstance: "client", SubjectType: "torrent", SubjectId: "hash");
        await reporter.ReportAsync(old);
        await reporter.ConsolidateAsync(old);
        Assert.False(await db.IssueAlertEvents.AnyAsync(e => e.Code == old.Code && e.State == "resolved"));
        var root = new OperationalIssueReport(rootCode, "automation", "Root cause", "Affected torrents are grouped here", "Keep protected",
            ClientInstance: "client", SubjectType: "client", SubjectId: "client");
        await reporter.ReportAsync(root);
        await reporter.ReportAsync(root);
        Assert.Equal(1, await db.IssueAlertEvents.CountAsync(e => e.Code == rootCode && e.State == "opened"));
        await reporter.ResolveAsync(root);
        Assert.Equal(1, await db.IssueAlertEvents.CountAsync(e => e.Code == rootCode && e.State == "resolved"));
        Assert.Equal("tracker", IssueAlertDispatcher.TypeFor(rootCode));
    }

    [Theory]
    [InlineData("import.preflight")]
    [InlineData("import.confirmation")]
    public async Task ImportAlertsRecordOpenResolveAndReopen(string code)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);

        var now = DateTime.UtcNow;
        var issue = new OperationalIssue { Code = code, ArrInstance = "Radarr", FirstObserved = now, LastObserved = now };
        db.Add(issue);
        await db.SaveChangesAsync();
        issue.ResolvedAt = now.AddSeconds(1);
        await db.SaveChangesAsync();
        issue.FirstObserved = issue.LastObserved = now.AddSeconds(2);
        issue.ResolvedAt = null;
        await db.SaveChangesAsync();

        Assert.Equal("import", IssueAlertDispatcher.TypeFor(code));
        Assert.Equal(["opened", "resolved", "opened"],
            await db.IssueAlertEvents.OrderBy(e => e.Id).Select(e => e.State).ToListAsync());
    }

    [Fact]
    public async Task ConcurrentReportersProduceOneOpening()
    {
        var connectionString = $"Data Source=issue-alert-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var anchor = new SqliteConnection(connectionString);
        await anchor.OpenAsync();
        await using var services = new ServiceCollection().AddDbContext<TorrentarrDbContext>(o => o.UseSqlite(connectionString)).BuildServiceProvider();
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var issue = new OperationalIssueReport("import.scan", "automation", "Blocked", "", "", ArrInstance: "Radarr", SubjectId: "file");
        using var first = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, new TorrentarrConfig());
        using var second = new OperationalIssueReporter(scopes, NullLogger<OperationalIssueReporter>.Instance, new TorrentarrConfig());
        await Task.WhenAll(Task.Run(() => first.ReportAsync(issue)), Task.Run(() => second.ReportAsync(issue)));
        await first.FlushAsync(default);
        await second.FlushAsync(default);

        Assert.Equal("opened", (await db.IssueAlertEvents.SingleAsync()).State);
        Assert.Empty(first.Pending);
        Assert.Empty(second.Pending);
    }

    [Fact]
    public async Task AlertsUsePersistedTransitionsAndRetryTheSameEventAfterRestart()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);

        var config = new TorrentarrConfig();
        config.Settings.IssueAlertsSecretUrl = "https://example.test/alert?token=secret";
        config.Settings.IssueAlertTypes = ["worker"];
        var now = DateTime.UtcNow;
        OperationalIssue Issue(string code, string id) => new()
        {
            Code = code,
            SubjectId = id,
            Title = "private https://tracker.example/passkey",
            ArrInstance = "Radarr",
            Severity = "warning",
            FirstObserved = now,
            LastObserved = now
        };

        var historical = Issue("worker.lifecycle", "historical");
        db.Add(historical);
        await db.SaveChangesAsync();
        var sent = new List<IssueAlertDispatcher.Payload>();
        var accepted = false;
        Task<bool> Send(Uri _, IssueAlertDispatcher.Payload payload, CancellationToken ct)
        {
            sent.Add(payload);
            return Task.FromResult(accepted);
        }
        IssueAlertDispatcher NewDispatcher() => new(null!, config, NullLogger<IssueAlertDispatcher>.Instance);
        var dispatcher = NewDispatcher();
        await dispatcher.DispatchAsync(db, config.Settings, now, Send, default);
        Assert.Empty(sent);

        config.Settings.IssueAlertsEnabled = true;
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(1), Send, default);
        var issue = Issue("worker.lifecycle", "new");
        issue.FirstObserved = issue.LastObserved = now.AddSeconds(1);
        db.AddRange(issue, Issue("import.scan", "not-selected"), Issue("worker.lifecycle", "historical-late-write"));
        await db.SaveChangesAsync();
        issue.Occurrences += 3;
        await db.SaveChangesAsync();
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(2), Send, default);
        Assert.Empty(sent);
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(31), Send, default);
        var failed = Assert.Single(sent);
        Assert.Equal("opened", failed.State);
        Assert.Equal(issue.Id, failed.IssueId);
        Assert.Equal("Radarr", failed.Instance);
        Assert.DoesNotContain("private", System.Text.Json.JsonSerializer.Serialize(failed));

        accepted = true;
        using var restarted = NewDispatcher();
        await restarted.DispatchAsync(db, config.Settings, now.AddSeconds(32), Send, default);
        Assert.Single(sent);
        await restarted.DispatchAsync(db, config.Settings, now.AddSeconds(46), Send, default);
        Assert.Equal(failed.EventId, sent[1].EventId);

        historical.ResolvedAt = issue.ResolvedAt = now.AddSeconds(47);
        await db.SaveChangesAsync();
        await restarted.DispatchAsync(db, config.Settings, now.AddSeconds(48), Send, default);
        Assert.Equal(3, sent.Count);
        Assert.Equal("resolved", sent[2].State);
        Assert.Equal(issue.Id, sent[2].IssueId);

        var transient = Issue("worker.lifecycle", "transient");
        transient.FirstObserved = now.AddSeconds(48);
        transient.ResolvedAt = now.AddSeconds(50);
        db.Add(transient);
        await db.SaveChangesAsync();
        await restarted.DispatchAsync(db, config.Settings, now.AddSeconds(90), Send, default);
        Assert.Equal(3, sent.Count);
    }

    [Theory]
    [InlineData("write-disable")]
    [InlineData("write-rotate")]
    [InlineData("read-rotate")]
    [InlineData("same-policy-reload")]
    [InlineData("mutable-policy")]
    [InlineData("replace-settings")]
    [InlineData("unchanged")]
    public async Task WebhookDoesNotSendAnOldDestinationAfterCursorAdmissionWait(string change)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var observer = new WebhookAdmissionObserver();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection).AddInterceptors(observer).Options);
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);

        TorrentarrConfig Settings(string destination, bool enabled = true) => new()
        {
            Settings = new SettingsConfig
            {
                IssueAlertsEnabled = enabled,
                IssueAlertsSecretUrl = destination,
                IssueAlertTypes = ["worker"]
            }
        };
        const string oldDestination = "https://old.example.test/alert";
        const string newDestination = "https://new.example.test/alert";
        var config = Settings(oldDestination);
        using var dispatcher = new IssueAlertDispatcher(null!, config, NullLogger<IssueAlertDispatcher>.Instance);
        var now = DateTime.UtcNow;
        var sent = new List<(Uri Destination, IssueAlertDispatcher.Payload Payload)>();
        Task<bool> Send(Uri destination, IssueAlertDispatcher.Payload payload, CancellationToken _)
        {
            sent.Add((destination, payload));
            return Task.FromResult(true);
        }
        await dispatcher.DispatchAsync(db, config.Settings, now, Send, default);

        var issue = new OperationalIssue
        {
            Code = "worker.lifecycle",
            SubjectId = "fixture",
            ArrInstance = "fixture",
            FirstObserved = now.AddSeconds(1),
            LastObserved = now.AddSeconds(1)
        };
        db.Add(issue);
        await db.SaveChangesAsync();
        var switched = false;
        observer.Observe = command =>
        {
            var isAttempt = command.Parameters.Cast<System.Data.Common.DbParameter>()
                .Any(parameter => parameter.Value is string value && value.Contains("\"Attempts\":1", StringComparison.Ordinal));
            var isWorkerRead = command.CommandText.Contains("OpeningId", StringComparison.Ordinal)
                && command.CommandText.Contains("EXISTS", StringComparison.OrdinalIgnoreCase);
            if (switched || !(change == "read-rotate" ? isWorkerRead : isAttempt)) return;
            switched = true;
            if (change == "write-disable") config.Apply(Settings(oldDestination, enabled: false), 1);
            else if (change is "write-rotate" or "read-rotate") config.Apply(Settings(newDestination), 1);
            else if (change == "same-policy-reload") config.Apply(Settings(oldDestination), 1);
            else if (change == "mutable-policy") config.Settings.IssueAlertsSecretUrl = newDestination;
            else if (change == "replace-settings") config.Settings = Settings(newDestination).Settings;
        };

        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(40), Send, default);
        Assert.True(switched);
        if (change == "unchanged")
        {
            Assert.Equal(oldDestination, Assert.Single(sent).Destination.AbsoluteUri);
            return;
        }
        Assert.Empty(sent);
        var cursor = MaintenancePersistence.Read<IssueAlertDispatcher.Cursor>(db, IssueAlertDispatcher.CursorKey);
        Assert.Equal(0, cursor.Attempts);
        Assert.Equal(0L, cursor.AttemptEventId);
        Assert.Equal(default, cursor.RetryAt);

        // A reload with the same policy can retry the positively unsent event immediately.
        // A different/disabled policy starts from its own activation cutoff, never leaks the old backlog.
        observer.Observe = null;
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(41), Send, default);
        if (change == "same-policy-reload")
        {
            Assert.Equal(oldDestination, Assert.Single(sent).Destination.AbsoluteUri);
            return;
        }
        Assert.Empty(sent);
        if (change == "write-disable")
        {
            config.Apply(Settings(newDestination), 2);
            await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(42), Send, default);
            Assert.Empty(sent);
        }
        var freshIssue = new OperationalIssue
        {
            Code = "worker.lifecycle",
            SubjectId = "fresh",
            FirstObserved = now.AddSeconds(43),
            LastObserved = now.AddSeconds(43)
        };
        db.Add(freshIssue);
        await db.SaveChangesAsync();
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(74), Send, default);
        var fresh = Assert.Single(sent);
        Assert.Equal(newDestination, fresh.Destination.AbsoluteUri);
        Assert.Equal(freshIssue.Id, fresh.Payload.IssueId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadAfterWebhookAdmissionPreservesSettledOrAmbiguousAttempt(bool accepted)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        ManualSqliteMigrations.ApplyIssueAlertTriggers(db);

        TorrentarrConfig Settings() => new()
        {
            Settings = new SettingsConfig
            {
                IssueAlertsEnabled = true,
                IssueAlertsSecretUrl = "https://fixture.example.test/alert",
                IssueAlertTypes = ["import"]
            }
        };
        var config = Settings();
        using var dispatcher = new IssueAlertDispatcher(null!, config, NullLogger<IssueAlertDispatcher>.Instance);
        var now = DateTime.UtcNow;
        var sent = new List<IssueAlertDispatcher.Payload>();
        Task<bool> Send(Uri _, IssueAlertDispatcher.Payload payload, CancellationToken token)
        {
            sent.Add(payload);
            if (sent.Count != 1) return Task.FromResult(true);
            config.Apply(Settings(), 1);
            Assert.False(token.IsCancellationRequested);
            return Task.FromResult(accepted);
        }

        await dispatcher.DispatchAsync(db, config.Settings, now, Send, default);
        db.Add(new OperationalIssue
        {
            Code = "import.preflight",
            SubjectId = "fixture",
            FirstObserved = now.AddSeconds(1),
            LastObserved = now.AddSeconds(1)
        });
        await db.SaveChangesAsync();
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(2), Send, default);
        var first = Assert.Single(sent);
        var cursor = MaintenancePersistence.Read<IssueAlertDispatcher.Cursor>(db, IssueAlertDispatcher.CursorKey);
        Assert.Equal(accepted ? 0 : 1, cursor.Attempts);

        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(3), Send, default);
        Assert.Single(sent);
        await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(17), Send, default);
        Assert.Equal(accepted ? 1 : 2, sent.Count);
        if (!accepted) Assert.Equal(first.EventId, sent[1].EventId);
    }

    [Fact]
    public async Task PublishedRevisionChangeDuringWebhookClaimRefusesOldDestination()
    {
        var directory = Directory.CreateTempSubdirectory("issue-webhook-publication-");
        try
        {
            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var observer = new WebhookAdmissionObserver();
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite(connection).AddInterceptors(observer).Options);
            await db.Database.EnsureCreatedAsync();
            ManualSqliteMigrations.ApplyIssueAlertTriggers(db);

            var config = new TorrentarrConfig();
            config.Settings.IssueAlertsEnabled = true;
            config.Settings.IssueAlertsSecretUrl = "https://fixture.example.test/alert";
            config.Settings.IssueAlertTypes = ["import"];
            config.BindPublicationPath(Path.Combine(directory.FullName, "config.toml"));
            var publication = Path.Combine(directory.FullName, "active-config.json");
            File.WriteAllText(publication, """{"Revision":0}""");
            using var dispatcher = new IssueAlertDispatcher(null!, config, NullLogger<IssueAlertDispatcher>.Instance);
            var now = DateTime.UtcNow;
            var sent = 0;
            Task<bool> Send(Uri _, IssueAlertDispatcher.Payload payload, CancellationToken token)
            {
                sent++;
                return Task.FromResult(true);
            }
            await dispatcher.DispatchAsync(db, config.Settings, now, Send, default);
            db.Add(new OperationalIssue
            {
                Code = "import.preflight",
                SubjectId = "fixture",
                FirstObserved = now.AddSeconds(1),
                LastObserved = now.AddSeconds(1)
            });
            await db.SaveChangesAsync();

            var published = false;
            observer.Observe = command =>
            {
                if (published || !command.Parameters.Cast<System.Data.Common.DbParameter>()
                    .Any(parameter => parameter.Value is string value && value.Contains("\"Attempts\":1", StringComparison.Ordinal))) return;
                published = true;
                File.WriteAllText(publication, """{"Revision":1}""");
            };
            await dispatcher.DispatchAsync(db, config.Settings, now.AddSeconds(2), Send, default);
            Assert.True(published);
            Assert.Equal(0, sent);
            var cursor = MaintenancePersistence.Read<IssueAlertDispatcher.Cursor>(db, IssueAlertDispatcher.CursorKey);
            Assert.Equal(0, cursor.Attempts);
            Assert.Equal(0L, cursor.AttemptEventId);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class WebhookAdmissionObserver : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public Action<System.Data.Common.DbCommand>? Observe { get; set; }
        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> NonQueryExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            Observe?.Invoke(command);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Observe?.Invoke(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Observe?.Invoke(command);
            return ValueTask.FromResult(result);
        }
    }

    [Theory]
    [InlineData("307 Temporary Redirect")]
    [InlineData("503 Service Unavailable")]
    public async Task WebhookTreatsRedirectsAndErrorsAsDeliveryFailures(string status)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = peer.GetStream();
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
            var response = $"HTTP/1.1 {status}\r\nLocation: http://127.0.0.1:{port}/redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), timeout.Token);
        });
        var payload = new IssueAlertDispatcher.Payload("test", "test", "info", "", "test", "Fixture", null);
        Assert.False(await IssueAlertDispatcher.SendAsync(new Uri($"http://127.0.0.1:{port}/alert"), payload, timeout.Token));
        await server;
        Assert.False(listener.Pending());
    }

    [Fact]
    public async Task WebhookTimesOutWhenReceiverDoesNotRespond()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var payload = new IssueAlertDispatcher.Payload("test", "test", "info", "", "test", "Fixture", null);
        var send = IssueAlertDispatcher.SendAsync(new Uri($"http://127.0.0.1:{port}/timeout"), payload, timeout.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        Assert.False(await send);
    }
}
