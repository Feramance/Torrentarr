using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Infrastructure.Database;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public sealed class PackagedDatabaseBackupTests
{
    [SkippableFact]
    public async Task PackagedHostBackupPreservesSourceAndPreviousSnapshotAfterMidCopyKill()
    {
        Skip.If(Environment.GetEnvironmentVariable("TORRENTARR_RUN_BACKUP_INTERRUPT_DIAGNOSTIC") != "1",
            "Set TORRENTARR_RUN_BACKUP_INTERRUPT_DIAGNOSTIC=1 to opt in to the timing-dependent packaged diagnostic.");
        var binary = Environment.GetEnvironmentVariable("TORRENTARR_PACKAGED_HOST");
        Skip.If(string.IsNullOrEmpty(binary), "Set TORRENTARR_PACKAGED_HOST to the published Host executable.");
        Assert.True(File.Exists(binary), "Published Host executable was not found.");

        var root = Directory.CreateTempSubdirectory("torrentarr-packaged-backup-kill-");
        var source = Path.Combine(root.FullName, "torrentarr.db");
        var backup = Path.Combine(root.FullName, "backup.db");
        var extraction = Path.Combine(root.FullName, "extract");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = timeout.Token;
        try
        {
            await ExecuteAsync(source, SqliteOpenMode.ReadWriteCreate,
                "CREATE TABLE payload(bytes BLOB NOT NULL); INSERT INTO payload VALUES (X'01');");
            await BackupAsync();
            await AssertPayloadAsync(backup, 1, 1);
            var oldBackup = await DigestAsync(backup);

            // SQLite must write enough pages for a partial stage to be observable before publication.
            await ExecuteAsync(source, SqliteOpenMode.ReadWrite, """
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<256)
                INSERT INTO payload SELECT zeroblob(1048576) FROM n;
                """);
            var sourceSize = new FileInfo(source).Length;
            var sourceDigest = await DigestAsync(source);
            string? stage = null;
            var killed = false;
            long largestObservedStage = -1;
            var sharingRetries = 0;
            int exitCode;
            using (var child = Start(binary!, root.FullName, extraction, "--backup-database", backup))
            {
                try
                {
                    var output = child.StandardOutput.ReadToEndAsync(ct);
                    var error = child.StandardError.ReadToEndAsync(ct);
                    while (!child.HasExited && stage == null)
                    {
                        foreach (var file in root.EnumerateFiles("backup.db.*.tmp"))
                        {
                            try
                            {
                                var size = ReadStageLength(file);
                                largestObservedStage = Math.Max(largestObservedStage, size);
                                if (size > 0 && size < sourceSize) stage = file.FullName;
                            }
                            catch (FileNotFoundException) { } // The child may have just published the stage.
                            catch (IOException ex) when (OperatingSystem.IsWindows() &&
                                ex.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
                            {
                                sharingRetries++; // Stage creation initially holds an exclusive handle.
                            }
                        }
                        if (stage == null) await Task.Delay(1, ct);
                    }
                    if (stage != null && !child.HasExited)
                    {
                        try { child.Kill(); killed = true; }
                        catch (Exception ex) when (child.HasExited &&
                            ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        { }
                    }
                    await child.WaitForExitAsync(ct);
                    exitCode = child.ExitCode;
                    var logs = await output + await error;
                    if (!killed) Assert.True(exitCode == 0, logs);
                    killed &= exitCode != 0;
                }
                finally { await StopAsync(child); }
            }

            Assert.Equal(sourceDigest, await DigestAsync(source));
            await AssertPayloadAsync(source, 257, 268435457);
            var backupDigest = await DigestAsync(backup);
            var partialBytes = stage != null && File.Exists(stage) ? ReadStageLength(new FileInfo(stage)) : 0;
            if (!killed || partialBytes <= 0 || partialBytes >= sourceSize)
            {
                if (killed && oldBackup.SequenceEqual(backupDigest)) await AssertPayloadAsync(backup, 1, 1);
                else await AssertPayloadAsync(backup, 257, 268435457);
                Skip.If(true, "The timing window was missed; source and snapshot passed integrity checks, but a mid-copy kill was not proven. " +
                    $"Largest stage observed: {largestObservedStage} bytes (-1 means no sample); retained: {partialBytes}; " +
                    $"source: {sourceSize}; sharing retries: {sharingRetries}; killed: {killed}; exit code: {exitCode}.");
            }

            Assert.Equal(oldBackup, backupDigest);
            await AssertPayloadAsync(backup, 1, 1);
            await BackupAsync(); // The interrupted stage remains present, as it would after a process kill.
            await AssertPayloadAsync(backup, 257, 268435457);
            Assert.Equal(sourceDigest, await DigestAsync(source));
            Assert.Equal(stage, Assert.Single(root.GetFiles("backup.db.*.tmp")).FullName);
        }
        finally
        {
            if (OperatingSystem.IsWindows()) await DeleteAfterProcessExitAsync(root.FullName);
            else root.Delete(recursive: true);
        }

        static long ReadStageLength(FileInfo file)
        {
            if (!OperatingSystem.IsWindows()) return file.Length;
            // Directory-entry attributes can lag writes made through SQLite's open handle on NTFS.
            using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return RandomAccess.GetLength(handle);
        }

        async Task BackupAsync()
        {
            using var child = Start(binary!, root.FullName, extraction, "--backup-database", backup);
            try
            {
                var output = child.StandardOutput.ReadToEndAsync(ct);
                var error = child.StandardError.ReadToEndAsync(ct);
                await child.WaitForExitAsync(ct);
                Assert.True(child.ExitCode == 0, await output + await error);
            }
            finally { await StopAsync(child); }
        }

        async Task AssertPayloadAsync(string path, long rows, long bytes)
        {
            Assert.Equal("ok", await ExecuteAsync(path, SqliteOpenMode.ReadOnly, "PRAGMA integrity_check"));
            Assert.Equal(rows, await ExecuteAsync(path, SqliteOpenMode.ReadOnly, "SELECT COUNT(*) FROM payload"));
            Assert.Equal(bytes, await ExecuteAsync(path, SqliteOpenMode.ReadOnly, "SELECT SUM(length(bytes)) FROM payload"));
        }

        async Task<object?> ExecuteAsync(string path, SqliteOpenMode mode, string sql)
        {
            await using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = mode, Pooling = false }.ToString());
            await db.OpenAsync(ct);
            await using var command = db.CreateCommand();
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(ct);
        }

        async Task<byte[]> DigestAsync(string path)
        {
            await using var file = File.OpenRead(path);
            return await SHA256.HashDataAsync(file, ct);
        }
    }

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
            using (var host = Start(binary!, source, extraction))
            {
                try
                {
                    await AssertCatalogAsync(host, sourcePort);
                    using var command = Start(binary!, source, extraction, "--backup-database", backup);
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
            using (var host = Start(binary!, restored, extraction))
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
                    await DeleteAfterProcessExitAsync(extraction);
                root.Delete(recursive: true);
            }
            catch (Exception cleanupFailure) when (testFailure is not null)
            {
                throw new AggregateException("The backup test and its fixture cleanup both failed.", testFailure, cleanupFailure);
            }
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
    }

    private static Process Start(string binary, string directory, string extraction, params string[] arguments)
    {
        var start = new ProcessStartInfo(binary)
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

    private static async Task DeleteAfterProcessExitAsync(string path)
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

    private static async Task StopAsync(Process process)
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
