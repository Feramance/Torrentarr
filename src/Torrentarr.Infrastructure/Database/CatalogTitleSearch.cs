using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Torrentarr.Infrastructure.Database;

/// <summary>Literal, case-insensitive catalog matching, including non-ASCII titles.</summary>
public static class CatalogTitleSearch
{
    private static readonly ConditionalWeakTable<SqliteConnection, object> Registered = new();
    internal const string FunctionName = "torrentarr_catalog_contains";

    public static bool Matches(string? title, string search) => title?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    public static string? Prepare(TorrentarrDbContext db, string? search)
    {
        if (string.IsNullOrWhiteSpace(search)) return null;
        if (db.Database.IsSqlite() && db.Database.GetDbConnection() is SqliteConnection connection)
        {
            // SQLite LOWER and NOCASE only fold ASCII; register on each connection object once.
            lock (Registered)
            {
                if (!Registered.TryGetValue(connection, out _))
                {
                    connection.CreateFunction<string?, string, bool>(FunctionName, Matches, isDeterministic: true);
                    Registered.Add(connection, new object());
                }
            }
        }
        return search.Trim();
    }
}
