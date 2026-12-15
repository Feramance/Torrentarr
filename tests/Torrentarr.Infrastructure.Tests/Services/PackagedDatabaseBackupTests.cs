using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class PackagedDatabaseBackupTests
{
    [SkippableFact]
    public async Task PackagedHostBacksUpAndReopensTheLiveCatalog()
    {
        var binary = Environment.GetEnvironmentVariable("TORRENTARR_PACKAGED_HOST");
        Skip.If(string.IsNullOrEmpty(binary), "Set TORRENTARR_PACKAGED_HOST to the published Host executable.");
        Assert.True(File.Exists(binary), "Published Host executable was not found.");

        var root = Directory.CreateTempSubdirectory("torrentarr-packaged-backup-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        const string sentinel = "Packaged backup sentinel";
        var source = root.CreateSubdirectory("source").FullName;
        var restored = root.CreateSubdirectory("restored").FullName;
        var sourceDb = Path.Combine(source, "torrentarr.db");
        var restoredDb = Path.Combine(restored, "torrentarr.db");
        var backup = Path.Combine(root.FullName, "backup.db");
        var extraction = Path.Combine(root.FullName, "extract");
        Exception? testFailure = null;
        try
        {
            await using (var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite(new SqliteConnectionStringBuilder { DataSource = sourceDb, Pooling = false }.ToString()).Options))
            {
                await db.Database.EnsureCreatedAsync(ct);
                db.Movies.Add(new() { ArrInstance = "Radarr-Backup", ArrId = 42, TmdbId = 42, Title = sentinel });
                await db.SaveChangesAsync(ct);
            }

            var sourcePort = Configure(source);
            using (var host = Start(source))
            {
                try
                {
                    await AssertCatalogAsync(host, sourcePort);
                    using var command = Start(source, "--backup-database", backup);
                    var output = command.StandardError.ReadToEndAsync(ct);
                    var stdout = command.StandardOutput.ReadToEndAsync(ct);
                    try
                    {
                        await command.WaitForExitAsync(ct);
                        Assert.True(command.ExitCode == 0, await output + await stdout);
                    }
                    finally { await StopAsync(command); }
                    Assert.False(host.HasExited);
                    await AssertCatalogAsync(host, sourcePort);
                }
                finally { await StopAsync(host); }
            }

            await AssertDatabaseAsync(backup);
            File.Copy(backup, restoredDb);
            var restoredPort = Configure(restored);
            using (var host = Start(restored))
            {
                try
                {
                    await AssertCatalogAsync(host, restoredPort);
                    // Validate normal restore while the Host still owns its WAL, not crash recovery after Kill.
                    await AssertDatabaseAsync(restoredDb);
                }
                finally { await StopAsync(host); }
            }
        }
        catch (Exception ex)
        {
            testFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    await DeleteExtractedBundleAsync(extraction);
                root.Delete(recursive: true);
            }
            catch (Exception cleanupFailure) when (testFailure is not null)
            {
                throw new AggregateException("The backup test and its fixture cleanup both failed.", testFailure, cleanupFailure);
            }
        }

        Process Start(string directory, params string[] arguments)
        {
            var start = new ProcessStartInfo(binary!)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                RedirectStandardOutput = arguments.Length > 0,
                RedirectStandardError = arguments.Length > 0
            };
            foreach (var key in start.Environment.Keys.Where(key =>
                         key.StartsWith("TORRENTARR_", StringComparison.OrdinalIgnoreCase) ||
                         key.StartsWith("QBITRR_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);

            start.Environment["TORRENTARR_CONFIG"] = Path.Combine(directory, "config.toml");
            start.Environment["TORRENTARR_OVERRIDES_DATA_PATH"] = directory;
            start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction;
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            return Process.Start(start) ?? throw new InvalidOperationException("Failed to start packaged Host.");
        }

        static int Configure(string directory)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            File.WriteAllText(Path.Combine(directory, "config.toml"), $$"""
                [Settings]
                ConfigVersion = "7.1.0"
                AutoUpdateEnabled = false
                FFprobeAutoUpdate = false
                PingURLS = ["http://127.0.0.1:{{port}}/health"]
                [WebUI]
                Host = "127.0.0.1"
                Port = {{port}}
                AuthDisabled = true
                LiveArr = false
                [qBit]
                Disabled = true
                [Radarr-Backup]
                Managed = false
                URI = "http://127.0.0.1:{{port}}"
                Category = "backup"
                """);
            return port;
        }

        async Task AssertCatalogAsync(Process host, int port)
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            for (var attempt = 0; attempt < 120; attempt++)
            {
                Assert.False(host.HasExited, "Packaged Host exited before serving its catalog.");
                try
                {
                    using var response = await http.GetAsync($"http://127.0.0.1:{port}/web/radarr/backup/movies", ct);
                    if (response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                        Assert.Equal(sentinel, body.GetProperty("movies").EnumerateArray().Single().GetProperty("title").GetString());
                        return;
                    }
                }
                catch (HttpRequestException) { }
                await Task.Delay(250, ct);
            }
            Assert.Fail("Packaged Host did not serve its restored catalog.");
        }

        async Task AssertDatabaseAsync(string path)
        {
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await db.OpenAsync(ct);
            await using var command = db.CreateCommand();
            command.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await command.ExecuteScalarAsync(ct));
            command.CommandText = "SELECT title FROM moviesfilesmodel WHERE arrid = 42;";
            Assert.Equal(sentinel, await command.ExecuteScalarAsync(ct));
        }

        static async Task DeleteExtractedBundleAsync(string path)
        {
            // Windows can briefly retain a lock on a DLL after the child has exited.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                    return;
                }
                catch (Exception ex) when (attempt < 20 && ex.HResult is
                    unchecked((int)0x80070005) or // Access denied
                    unchecked((int)0x80070020) or // Sharing violation
                    unchecked((int)0x80070021))   // Lock violation
                {
                    await Task.Delay(250);
                }
            }
        }

        static async Task StopAsync(Process process)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
