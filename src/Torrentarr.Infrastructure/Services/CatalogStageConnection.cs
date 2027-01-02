using Microsoft.Data.Sqlite;

namespace Torrentarr.Infrastructure.Services;

/// <summary>SQLite owns the private temporary database and deletes it when the operation ends.</summary>
internal static class CatalogStageConnection
{
    internal static SqliteConnection Open(string schema)
    {
        var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA temp_store=FILE";
            command.ExecuteNonQuery();
            command.CommandText = "PRAGMA temp_store";
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new IOException("SQLite could not enable disk-backed catalogue staging.");
            command.CommandText = schema + "\nPRAGMA temp.cache_size=-2048;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }
}
