using System.Text.Json;
using Microsoft.Data.Sqlite;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Private disk-backed native and persisted movie inventory, scoped to one catalogue sync.</summary>
internal sealed class RadarrCatalogStage : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Pooling=False");
    internal int Count { get; private set; }
    internal int ExistingCount { get; private set; }

    internal RadarrCatalogStage()
    {
        try
        {
            _connection.Open();
            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store=FILE";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA temp_store";
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new IOException("SQLite could not enable disk-backed catalogue staging.");
            command.CommandText = """
                CREATE TEMP TABLE Movies (Sequence INTEGER PRIMARY KEY, NativeId INTEGER NOT NULL UNIQUE,
                    TmdbId INTEGER NOT NULL UNIQUE, InstalledFileId INTEGER NOT NULL, Data TEXT NOT NULL);
                CREATE INDEX temp.MovieInstalledFile ON Movies(InstalledFileId);
                CREATE TEMP TABLE Files (Id INTEGER PRIMARY KEY, Data TEXT NOT NULL);
                CREATE TEMP TABLE Existing (Sequence INTEGER PRIMARY KEY, EntryId INTEGER NOT NULL UNIQUE,
                    TmdbId INTEGER NOT NULL UNIQUE, Data TEXT NOT NULL);
                PRAGMA temp.cache_size=-2048;
                """;
            command.ExecuteNonQuery();
        }
        catch { _connection.Dispose(); throw; }
    }

    internal async Task LoadMoviesAsync(RadarrClient client, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO Movies(NativeId,TmdbId,InstalledFileId,Data) VALUES($id,$tmdb,$file,$data)";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var tmdb = command.Parameters.Add("$tmdb", SqliteType.Integer);
        var file = command.Parameters.Add("$file", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare();
        var count = 0;
        void Add(RadarrMovie movie)
        {
            ct.ThrowIfCancellationRequested();
            id.Value = movie.Id; tmdb.Value = movie.TmdbId;
            file.Value = ArrSyncService.InstalledMovieFileId(movie);
            data.Value = JsonSerializer.Serialize(movie);
            command.ExecuteNonQuery();
            count = checked(count + 1);
        }
        void Reset()
        {
            using var clear = _connection.CreateCommand(); clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM Movies"; clear.ExecuteNonQuery(); count = 0;
        }
        await client.VisitMovieCatalogAsync(Add, Reset, ct);
        ct.ThrowIfCancellationRequested(); transaction.Commit(); Count = count;
    }

    internal async Task LoadInstalledFilesAsync(RadarrClient client, CancellationToken ct)
    {
        var fileIds = new List<int>();
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = "SELECT InstalledFileId FROM Movies WHERE InstalledFileId > 0 GROUP BY InstalledFileId ORDER BY min(Sequence)";
            using var rows = read.ExecuteReader();
            while (rows.Read()) { ct.ThrowIfCancellationRequested(); fileIds.Add(rows.GetInt32(0)); }
        }
        // A failed batch must not publish partial installed-file evidence. The caller retains
        // the embedded-file fallback exactly as before.
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Files(Id,Data) VALUES($id,$data)";
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare();
        await client.VisitInstalledMovieFilesAsync(fileIds, file =>
        {
            ct.ThrowIfCancellationRequested(); id.Value = file.Id; data.Value = JsonSerializer.Serialize(file);
            command.ExecuteNonQuery();
        }, ct);
        ct.ThrowIfCancellationRequested(); transaction.Commit();
    }

    internal async Task SnapshotExistingAsync(IAsyncEnumerable<MoviesFilesModel> existing,
        IReadOnlyDictionary<int, MoviesFilesModel> tracked, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO Existing(EntryId,TmdbId,Data) VALUES($key,$tmdb,$data)";
        var key = command.Parameters.Add("$key", SqliteType.Integer);
        var tmdb = command.Parameters.Add("$tmdb", SqliteType.Integer);
        var data = command.Parameters.Add("$data", SqliteType.Text);
        command.Prepare(); var count = 0;
        await foreach (var snapshot in existing.WithCancellation(ct))
        {
            // Preserve EF identity resolution for rows already tracked by the caller.
            var movie = tracked.GetValueOrDefault(snapshot.EntryId) ?? snapshot;
            key.Value = movie.EntryId; tmdb.Value = movie.TmdbId; data.Value = JsonSerializer.Serialize(movie);
            command.ExecuteNonQuery(); count = checked(count + 1);
        }
        ct.ThrowIfCancellationRequested(); transaction.Commit(); ExistingCount = count;
    }

    internal IEnumerable<(RadarrMovie Movie, MovieFile? Installed, MoviesFilesModel? Existing)> Incoming(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT Movies.Data, Files.Data, Existing.Data FROM Movies
            LEFT JOIN Files ON Files.Id=Movies.InstalledFileId
            LEFT JOIN Existing ON Existing.TmdbId=Movies.TmdbId ORDER BY Movies.Sequence
            """;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return (Read<RadarrMovie>(rows, 0), rows.IsDBNull(1) ? null : Read<MovieFile>(rows, 1),
                rows.IsDBNull(2) ? null : Read<MoviesFilesModel>(rows, 2));
        }
    }

    internal IEnumerable<int> ExistingEntryIds(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT EntryId FROM Existing ORDER BY Sequence";
        using var rows = command.ExecuteReader();
        while (rows.Read()) { ct.ThrowIfCancellationRequested(); yield return rows.GetInt32(0); }
    }

    internal int RemovalCount()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM Existing WHERE NOT EXISTS (SELECT 1 FROM Movies WHERE Movies.TmdbId=Existing.TmdbId)";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal IEnumerable<MoviesFilesModel> Removed(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT Data FROM Existing WHERE NOT EXISTS (SELECT 1 FROM Movies WHERE Movies.TmdbId=Existing.TmdbId) ORDER BY Sequence";
        using var rows = command.ExecuteReader();
        while (rows.Read()) { ct.ThrowIfCancellationRequested(); yield return Read<MoviesFilesModel>(rows, 0); }
    }

    internal bool ContainsNativeId(int id)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM Movies WHERE NativeId=$id)";
        command.Parameters.AddWithValue("$id", id);
        return Convert.ToInt32(command.ExecuteScalar()) != 0;
    }

    private static T Read<T>(SqliteDataReader row, int ordinal) where T : class =>
        JsonSerializer.Deserialize<T>(row.GetString(ordinal)) ?? throw new IOException("Invalid staged catalogue record.");

    public void Dispose() => _connection.Dispose();
}
