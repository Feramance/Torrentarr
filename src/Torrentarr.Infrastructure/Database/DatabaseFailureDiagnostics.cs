using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Database;

/// <summary>Recognizes raw SQLite contention without replacing more specific diagnostic evidence.</summary>
public static class DatabaseFailureDiagnostics
{
    public static FailureDiagnosis FromException(Exception error, string dependency, string operation)
    {
        var diagnosis = FailureDiagnostics.FromException(error, dependency, operation);
        if (diagnosis.Cause != "unknown" || SqliteWriteRetry.FindSqlite(error) is not { SqliteErrorCode: 5 or 6 } sqlite) return diagnosis;
        return FailureDiagnostics.Create("SQLite", operation, "database-busy", transport: $"{sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}") with
        {
            Summary = "SQLite was busy; operation could not complete",
            Remediation = "Check overlapping database operations if contention persists. Retry only after current evidence permits the affected operation."
        };
    }
}
