using Microsoft.Data.Sqlite;
using System.Text.Json;
using Torrentarr.Infrastructure.Database.Models;
using Torrentarr.Infrastructure.ApiClients.Arr;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Operation-local, disk-backed validated Lidarr track inventory. It never writes the production database.</summary>
internal sealed class LidarrTrackStage : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:;Pooling=False");
    internal int Count { get; private set; }
    internal int ExistingCount { get; private set; }

    internal readonly record struct Row(int Id, int ArtistId, int AlbumId, string? TrackNumber, string? Title,
        int? Duration, bool HasFile, int? TrackFileId, bool HasVerifiedFileState);

    internal LidarrTrackStage()
    {
        try
        {
            _connection.Open();
            // SQLite owns and automatically deletes the private temporary database; the main
            // in-memory database remains empty. Limit the temp page cache to a small working set.
            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store=FILE";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA temp_store";
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new IOException("SQLite could not enable disk-backed catalogue staging.");
            command.CommandText = """
                CREATE TEMP TABLE Tracks (
                    Sequence INTEGER PRIMARY KEY, NativeId INTEGER NOT NULL UNIQUE,
                    ArtistId INTEGER NOT NULL, AlbumId INTEGER NOT NULL, TrackNumber TEXT, Title TEXT,
                    Duration INTEGER, HasFile INTEGER NOT NULL, FileId INTEGER, Verified INTEGER NOT NULL);
                CREATE INDEX temp.TracksAlbum ON Tracks(AlbumId);
                CREATE TEMP TABLE Existing (
                    Sequence INTEGER PRIMARY KEY, EntryId INTEGER NOT NULL UNIQUE, NativeId INTEGER NOT NULL,
                    AlbumId INTEGER NOT NULL, ArrInstance TEXT NOT NULL, TrackNumber TEXT, Title TEXT,
                    Duration INTEGER, HasFile INTEGER NOT NULL, FileId INTEGER, Monitored INTEGER NOT NULL);
                CREATE INDEX temp.ExistingAlbum ON Existing(AlbumId);
                PRAGMA temp.cache_size=-2048;
                """;
            command.ExecuteNonQuery();
        }
        catch { _connection.Dispose(); throw; }
    }

    internal void Append(IReadOnlyCollection<Track> tracks, CancellationToken ct)
    {
        if (tracks.Count == 0) return;
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Tracks(NativeId,ArtistId,AlbumId,TrackNumber,Title,Duration,HasFile,FileId,Verified)
            VALUES($id,$artist,$album,$number,$title,$duration,$hasFile,$file,$verified)
            """;
        var id = command.Parameters.Add("$id", SqliteType.Integer);
        var artist = command.Parameters.Add("$artist", SqliteType.Integer);
        var album = command.Parameters.Add("$album", SqliteType.Integer);
        var number = command.Parameters.Add("$number", SqliteType.Text);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var duration = command.Parameters.Add("$duration", SqliteType.Integer);
        var hasFile = command.Parameters.Add("$hasFile", SqliteType.Integer);
        var file = command.Parameters.Add("$file", SqliteType.Integer);
        var verified = command.Parameters.Add("$verified", SqliteType.Integer);
        command.Prepare();
        try
        {
            foreach (var track in tracks)
            {
                ct.ThrowIfCancellationRequested();
                if (track.Id <= 0) throw new IOException("Invalid track identity; stored catalog preserved.");
                id.Value = track.Id; artist.Value = track.ArtistId; album.Value = track.AlbumId;
                number.Value = (object?)track.TrackNumber ?? DBNull.Value;
                title.Value = (object?)track.Title ?? DBNull.Value;
                duration.Value = (object?)track.Duration ?? DBNull.Value;
                hasFile.Value = track.HasFile; file.Value = (object?)track.TrackFileId ?? DBNull.Value;
                verified.Value = track.HasVerifiedFileState;
                command.ExecuteNonQuery();
            }
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
            Count = checked(Count + tracks.Count);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new IOException("Invalid or duplicate track identity; stored catalog preserved.", ex);
        }
    }

    internal async Task SnapshotExistingAsync(IAsyncEnumerable<TrackFilesModel> existing,
        IReadOnlyDictionary<int, TrackFilesModel> tracked, CancellationToken ct)
    {
        using var transaction = _connection.BeginTransaction();
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO Existing(EntryId,NativeId,AlbumId,ArrInstance,TrackNumber,Title,Duration,HasFile,FileId,Monitored)
            VALUES($entry,$native,$album,$instance,$number,$title,$duration,$hasFile,$file,$monitored)
            """;
        var entry = command.Parameters.Add("$entry", SqliteType.Integer);
        var native = command.Parameters.Add("$native", SqliteType.Integer);
        var album = command.Parameters.Add("$album", SqliteType.Integer);
        var instance = command.Parameters.Add("$instance", SqliteType.Text);
        var number = command.Parameters.Add("$number", SqliteType.Text);
        var title = command.Parameters.Add("$title", SqliteType.Text);
        var duration = command.Parameters.Add("$duration", SqliteType.Integer);
        var hasFile = command.Parameters.Add("$hasFile", SqliteType.Integer);
        var file = command.Parameters.Add("$file", SqliteType.Integer);
        var monitored = command.Parameters.Add("$monitored", SqliteType.Integer);
        command.Prepare();
        var count = 0;
        await foreach (var row in existing.WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            // Exactly the same current object identity as a tracking query when already tracked.
            var track = tracked.GetValueOrDefault(row.EntryId) ?? row;
            entry.Value = track.EntryId; native.Value = track.ArrId; album.Value = track.AlbumId;
            instance.Value = track.ArrInstance;
            number.Value = (object?)track.TrackNumber ?? DBNull.Value;
            title.Value = (object?)track.Title ?? DBNull.Value;
            duration.Value = (object?)track.Duration ?? DBNull.Value;
            hasFile.Value = track.HasFile; file.Value = (object?)track.TrackFileId ?? DBNull.Value;
            monitored.Value = track.Monitored;
            command.ExecuteNonQuery();
            count++;
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        ExistingCount = count;
    }

    internal int ExistingForAlbums(IReadOnlyCollection<int> albums)
    {
        if (albums.Count == 0) return 0;
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM Existing WHERE AlbumId IN (SELECT value FROM json_each($albums))";
        command.Parameters.AddWithValue("$albums", JsonSerializer.Serialize(albums));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    internal void PrepareJoins()
    {
        // Match the old positive-ID dictionary's validation boundary: a suspect empty or
        // unmappable native inventory is withheld before examining duplicate legacy stored IDs.
        using var command = _connection.CreateCommand();
        command.CommandText = "CREATE UNIQUE INDEX temp.ExistingNative ON Existing(NativeId) WHERE NativeId > 0";
        command.ExecuteNonQuery();
    }

    internal IEnumerable<(TrackFilesModel Existing, Row? Incoming)> ReadExisting(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT e.EntryId,e.NativeId,e.AlbumId,e.ArrInstance,e.TrackNumber,e.Title,e.Duration,e.HasFile,e.FileId,e.Monitored,
                t.NativeId,t.ArtistId,t.AlbumId,t.TrackNumber,t.Title,t.Duration,t.HasFile,t.FileId,t.Verified
            FROM Existing e LEFT JOIN Tracks t ON e.NativeId > 0 AND e.NativeId=t.NativeId ORDER BY e.Sequence
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var existing = new TrackFilesModel
            {
                EntryId = reader.GetInt32(0),
                ArrId = reader.GetInt32(1),
                AlbumId = reader.GetInt32(2),
                ArrInstance = reader.GetString(3),
                TrackNumber = reader.IsDBNull(4) ? null : reader.GetString(4),
                Title = reader.IsDBNull(5) ? null : reader.GetString(5),
                Duration = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                HasFile = reader.GetBoolean(7),
                TrackFileId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
                Monitored = reader.GetBoolean(9)
            };
            yield return (existing, reader.IsDBNull(10) ? null : ReadRow(reader, 10));
        }
    }

    internal IEnumerable<(Row Incoming, int? ExistingEntryId)> ReadIncoming(CancellationToken ct)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            SELECT t.NativeId,t.ArtistId,t.AlbumId,t.TrackNumber,t.Title,t.Duration,t.HasFile,t.FileId,t.Verified,e.EntryId
            FROM Tracks t LEFT JOIN Existing e ON e.NativeId=t.NativeId AND e.NativeId>0 ORDER BY t.Sequence
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return (ReadRow(reader, 0), reader.IsDBNull(9) ? null : reader.GetInt32(9));
        }
    }

    internal IEnumerable<Row> Read(CancellationToken ct, int? albumId = null)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT NativeId,ArtistId,AlbumId,TrackNumber,Title,Duration,HasFile,FileId,Verified FROM Tracks";
        if (albumId.HasValue)
        {
            command.CommandText += " WHERE AlbumId=$album";
            command.Parameters.AddWithValue("$album", albumId.Value);
        }
        command.CommandText += " ORDER BY Sequence";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            yield return ReadRow(reader, 0);
        }
    }

    private static Row ReadRow(SqliteDataReader reader, int offset) => new(
        reader.GetInt32(offset), reader.GetInt32(offset + 1), reader.GetInt32(offset + 2),
        reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3), reader.IsDBNull(offset + 4) ? null : reader.GetString(offset + 4),
        reader.IsDBNull(offset + 5) ? null : reader.GetInt32(offset + 5), reader.GetBoolean(offset + 6),
        reader.IsDBNull(offset + 7) ? null : reader.GetInt32(offset + 7), reader.GetBoolean(offset + 8));

    public void Dispose() => _connection.Dispose();
}
