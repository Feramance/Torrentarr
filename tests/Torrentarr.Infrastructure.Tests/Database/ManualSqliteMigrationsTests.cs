using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Database;

public class ManualSqliteMigrationsTests
{
    [Theory]
    [InlineData("parking", "verified", true)]
    [InlineData("stalled", "verified", true)]
    [InlineData("secondary", "verified", true)]
    [InlineData("parking", "active", false)]
    [InlineData("secondary", "active", false)]
    [InlineData("parking", "unbound", false)]
    [InlineData("stalled", "unbound", false)]
    [InlineData("parking", "uncertain", false)]
    [InlineData("stalled", "uncertain", false)]
    [InlineData("parking", "collision", false)]
    [InlineData("secondary", "collision", false)]
    [InlineData("stalled", "wrong-client", false)]
    [InlineData("stalled", "malformed-binding", false)]
    [InlineData("stalled", "lowercase-binding", false)]
    public void Apply_MigratesOnlyCompletedVerifiedQueueReceiptKeys(string kind, string evidence, bool migrates)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        var binding = new string('A', 64);
        var action = kind switch { "parking" => "failed-parking", "secondary" => "stalled-queue:" + new string('B', 64), _ => "stalled-queue" };
        var legacy = "OWNER|ABC|" + action;
        var canonical = $"OWNER|ABC|endpoint:{binding}|{action}";
        var receipt = Newtonsoft.Json.Linq.JObject.FromObject(new
        {
            Stage = evidence == "active" ? "queue" : "done",
            NativeEndpointBinding = evidence == "unbound" ? null : evidence == "malformed-binding" ? new string('Z', 64)
                : evidence == "lowercase-binding" ? binding.ToLowerInvariant() : binding,
            AddedOn = 42,
            Server = new string('C', 64),
            ClientHost = new string('D', 64),
            OwnerCategory = "MEDIA",
            Source = "media",
            Destination = "parked",
            SavePath = "/downloads",
            ContentPath = "/downloads/item",
            QueueIds = new[] { 1 },
            Blocklist = true,
            Replace = false,
            Candidates = Array.Empty<object>(),
            AttemptedQueueIds = new[] { 1 },
            ConfirmedQueueIds = evidence == "uncertain" ? Array.Empty<int>() : new[] { 1 },
            Arr = "Primary",
            Client = evidence == "wrong-client" ? "other" : "owner",
            Hash = "abc",
            Rows = new[] { 1 },
            ConfirmedRows = new[] { 1 },
            InFlightRow = evidence == "uncertain" ? 1 : (int?)null,
            QueueEvidence = new Dictionary<int, string> { [1] = "verified" }
        });
        var raw = receipt.ToString(Newtonsoft.Json.Formatting.None);
        db.MaintenanceState.Add(new() { Key = legacy, Data = raw });
        if (evidence == "collision") db.MaintenanceState.Add(new() { Key = canonical, Data = "{}" });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.MaintenanceState.AsNoTracking().ToDictionary(row => row.Key, row => row.Data);
        rows.Should().HaveCount(evidence == "collision" ? 2 : 1);
        rows[migrates ? canonical : legacy].Should().Be(raw);
        if (evidence == "collision") rows[canonical].Should().Be("{}");
        if (migrates) rows.Should().NotContainKey(legacy);
    }

    [Fact]
    public void Apply_ClearsLegacyMovieZeroWithoutClearingConfirmedZero()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Movies.AddRange(
            new() { Title = "Legacy", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = 0 },
            new() { Title = "Confirmed", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = 0, CustomFormatNames = [] },
            new() { Title = "Negative", ArrInstance = "Radarr", HasFile = true, CustomFormatScore = -10 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);

        var movies = db.Movies.ToDictionary(movie => movie.Title);
        movies["Legacy"].CustomFormatScore.Should().BeNull();
        movies["Legacy"].HasFile.Should().BeTrue();
        movies["Confirmed"].CustomFormatScore.Should().Be(0);
        movies["Negative"].CustomFormatScore.Should().Be(-10);
        movies["Legacy"].CustomFormatScore = 0;
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        db.Movies.Single(movie => movie.Title == "Legacy").CustomFormatScore.Should().Be(0);
    }

    [Fact]
    public void Apply_AddsNullableCustomFormatNamesToExistingCatalog()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Movies.Add(new() { ArrInstance = "Radarr", Title = "Movie", HasFile = true, MovieFileId = 4, CustomFormatScore = -4 });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        db.Database.ExecuteSqlRaw("""
            ALTER TABLE moviesfilesmodel DROP COLUMN customformatnames;
            ALTER TABLE episodefilesmodel DROP COLUMN customformatnames;
            ALTER TABLE albumfilesmodel DROP COLUMN customformatnames;
            ALTER TABLE bookfilesmodel DROP COLUMN customformatnames;
            """);

        ManualSqliteMigrations.Apply(db);
        var movie = db.Movies.Single();
        movie.CustomFormatScore.Should().Be(-4);
        movie.CustomFormatNames.Should().BeNull();
        movie.CustomFormatNames = [];
        db.SaveChanges();
        db.ChangeTracker.Clear();
        db.Movies.Single().CustomFormatNames.Should().BeEmpty();

        db.Episodes.Add(new() { ArrInstance = "Sonarr", CustomFormatNames = ["HDR"] });
        db.Albums.Add(new() { ArrInstance = "Lidarr", CustomFormatNames = ["Lossless"] });
        db.Books.Add(new() { ArrInstance = "Readarr", CustomFormatNames = ["EPUB"] });
        db.SaveChanges();
        db.ChangeTracker.Clear();
        ManualSqliteMigrations.Apply(db);
        db.Episodes.Single().CustomFormatNames.Should().Equal("HDR");
        db.Albums.Single().CustomFormatNames.Should().Equal("Lossless");
        db.Books.Single().CustomFormatNames.Should().Equal("EPUB");
    }

    [Fact]
    public void Apply_PreservesExistingRetryCandidatesWithoutAssumingScope()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            DROP TABLE torrentarr_sonarr_search_retries;
            CREATE TABLE torrentarr_sonarr_search_retries (
                ArrInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, CandidatesJson TEXT NOT NULL DEFAULT '[]',
                PRIMARY KEY (ArrInstance, DownloadId)
            );
            """);
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test', 'ABC', '[{\"ArrId\":42}]')";
        command.ExecuteNonQuery();
        ManualSqliteMigrations.Apply(db);
        var retry = db.SonarrSearchRetries.Single();
        retry.BlocklistPending.Should().BeFalse();
        retry.Server.Should().BeNull();
        retry.OwnerCategory.Should().BeNull();
        retry.CandidatesJson.Should().Contain("42");
        retry.ConsecutiveFailures.Should().Be(0);
        retry.ConsecutiveFailures = 2;
        retry.BlocklistPending = true; db.SaveChanges();
        db.ChangeTracker.Clear();
        db.SonarrSearchRetries.Single().BlocklistPending.Should().BeTrue();
        db.SonarrSearchRetries.Single().ConsecutiveFailures.Should().Be(2);
    }

    [Fact]
    public void Apply_PreservesCurrentRetryRowsAndAllowsIndependentActionsForTheSameDownload()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            DROP TABLE torrentarr_sonarr_search_retries;
            CREATE TABLE torrentarr_sonarr_search_retries (
                ArrInstance TEXT NOT NULL, DownloadId TEXT NOT NULL, CandidatesJson TEXT NOT NULL,
                BlocklistPending INTEGER NOT NULL, ConsecutiveFailures INTEGER NOT NULL, PRIMARY KEY (ArrInstance, DownloadId)
            );
            """);
        var legacyCandidates = """[{"ArrId":42}]""";
        var searchCandidates = """[{"ArrId":43}]""";
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test','ABC',{legacyCandidates},1,3);
            INSERT INTO torrentarr_sonarr_search_retries VALUES ('Sonarr-test','DEF',{searchCandidates},0,2);
            """);

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var legacy = db.SonarrSearchRetries.AsNoTracking().Single(retry => retry.DownloadId == "ABC");
        legacy.ActionId.Should().BeEmpty();
        legacy.BlocklistPending.Should().BeTrue();
        legacy.ConsecutiveFailures.Should().Be(3);
        legacy.CandidatesJson.Should().Contain("42");
        var searchOnly = db.SonarrSearchRetries.AsNoTracking().Single(retry => retry.DownloadId == "DEF");
        searchOnly.BlocklistPending.Should().BeFalse();
        searchOnly.ConsecutiveFailures.Should().Be(2);

        db.SonarrSearchRetries.Add(new() { ArrInstance = legacy.ArrInstance, DownloadId = legacy.DownloadId, ActionId = "verified" });
        db.SaveChanges();
        db.SonarrSearchRetries.AsNoTracking().Count(retry => retry.DownloadId == "ABC").Should().Be(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Apply_RecoversOnlyUniqueVerifiedRetryScopesFromCompletedReceipts(bool scoped)
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw("""
            ALTER TABLE torrentarr_sonarr_search_retries DROP COLUMN Server;
            ALTER TABLE torrentarr_sonarr_search_retries DROP COLUMN OwnerCategory;
            INSERT INTO torrentarr_sonarr_search_retries
                (ArrInstance, DownloadId, ActionId, CandidatesJson, BlocklistPending, ConsecutiveFailures) VALUES
                ('Arr', 'ABC', 'parked', '[]', 0, 0), ('Arr', 'ABC', 'stalled', '[]', 0, 0),
                ('Arr', 'XYZ', 'missing', '[]', 0, 0), ('Arr', 'ABC', 'ambiguous', '[]', 0, 0);
            """);
        var server = new string('A', 64);
        var parking = $$$"""{"Stage":"done","Server":"{{{server}}}","OwnerCategory":"MEDIA","Source":"Media/4K","Replace":true,"ActionId":"parked","QueueEvidence":{"1":"Movie:1"}}""";
        var stalled = $$$"""{"Stage":"done","Server":"{{{server}}}","Arr":"Arr","Hash":"ABC","Category":"Media","Replace":true,"ActionId":"stalled","QueueEvidence":{"2":"Movie:2"}}""";
        var prefix = "";
        if (scoped)
        {
            var binding = new string('B', 64);
            prefix = "endpoint:" + binding + "|";
            parking = parking.Insert(1, "\"NativeEndpointBinding\":\"" + binding + "\",");
            stalled = stalled.Insert(1, "\"NativeEndpointBinding\":\"" + binding + "\",");
            var inconsistent = stalled.Replace("\"stalled\"", "\"missing\"", StringComparison.Ordinal)
                .Replace("\"ABC\"", "\"XYZ\"", StringComparison.Ordinal);
            var wrongKey = "ONE|XYZ|endpoint:" + new string('C', 64) + "|stalled-queue";
            db.Database.ExecuteSqlInterpolated($"INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({wrongKey}, {inconsistent})");
        }
        var ambiguous = stalled.Replace("\"stalled\"", "\"ambiguous\"", StringComparison.Ordinal);
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES
                ({"ONE|ABC|" + prefix + "failed-parking"}, {parking}), ({"ONE|ABC|" + prefix + "stalled-queue"}, {stalled}),
                ({"TWO|ABC|" + prefix + "stalled-queue"}, {ambiguous}), ({"THREE|ABC|" + prefix + "stalled-queue"}, {ambiguous});
            """);

        ManualSqliteMigrations.Apply(db);
        ManualSqliteMigrations.Apply(db);
        var rows = db.SonarrSearchRetries.ToDictionary(row => row.ActionId);
        foreach (var verified in new[] { "parked", "stalled" })
        {
            rows[verified].Server.Should().Be(server);
            rows[verified].OwnerCategory.Should().Be("Media");
        }
        foreach (var unverified in new[] { "missing", "ambiguous" })
        {
            rows[unverified].Server.Should().BeNull();
            rows[unverified].OwnerCategory.Should().BeNull();
        }
    }

    [Fact]
    public void Apply_CreatesReadarrTablesOnPreExistingSqliteFile()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE moviesfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE episodefilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE seriesfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE albumfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE artistfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE trackfilesmodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE moviequeuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE episodequeuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE albumqueuemodel (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE filesqueued (entryid INTEGER PRIMARY KEY, arrinstance TEXT);
                CREATE TABLE torrentlibrary (entryid INTEGER PRIMARY KEY);
                """;
            cmd.ExecuteNonQuery();
        }

        var options = new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite(connection)
            .Options;
        using var ctx = new TorrentarrDbContext(options);
        ctx.Database.EnsureCreated();
        ManualSqliteMigrations.Apply(ctx);

        var tables = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                tables.Add(reader.GetString(0));
        }

        tables.Should().Contain("bookfilesmodel");
        tables.Should().Contain("authorfilesmodel");
        tables.Should().Contain("bookqueuemodel");
        tables.Should().Contain("torrentarr_sonarr_search_retries");
        ctx.SonarrSearchRetries.Add(new() { ArrInstance = "Sonarr-test", DownloadId = "ABC" });
        ctx.SaveChanges();
        ManualSqliteMigrations.Apply(ctx);
        ctx.SonarrSearchRetries.Single().DownloadId.Should().Be("ABC");
        ctx.SonarrSearchRetries.Single().BlocklistPending.Should().BeFalse();
        ctx.SonarrSearchRetries.Single().BlocklistPending = true;
        ctx.SaveChanges();
        ctx.ChangeTracker.Clear();
        ctx.SonarrSearchRetries.Single().BlocklistPending.Should().BeTrue();
    }
}
