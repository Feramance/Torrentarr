using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Torrentarr.Infrastructure.Database;

/// <summary>SQL client ID matching with the same ordinal semantics as the configuration registry.</summary>
internal static class ClientIdentityQuery
{
    private static readonly ConditionalWeakTable<SqliteConnection, object> Registered = new();
    internal const string FunctionName = "torrentarr_client_id_equals";

    public static bool Matches(string? stored, string? requested) => string.Equals(stored, requested, StringComparison.OrdinalIgnoreCase);

    internal static void Prepare(TorrentarrDbContext db)
    {
        if (db.Database.IsSqlite() && db.Database.GetDbConnection() is SqliteConnection connection) Prepare(connection);
    }

    internal static void Prepare(SqliteConnection connection)
    {
        // SQLite UPPER and NOCASE are ASCII-only; register on each connection object once.
        lock (Registered)
        {
            if (!Registered.TryGetValue(connection, out _))
            {
                connection.CreateFunction<string?, string?, bool>(FunctionName, Matches, isDeterministic: true);
                Registered.Add(connection, new object());
            }
        }
    }
}
