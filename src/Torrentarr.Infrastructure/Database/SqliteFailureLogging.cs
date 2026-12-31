using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Torrentarr.Infrastructure.Database;

/// <summary>Classify EF failure events by the typed exception and actual recovery boundary.</summary>
public static class SqliteFailureLogging
{
    private static readonly AsyncLocal<string?> RecoveryOperation = new();

    private sealed class RecoveryScope(string? previous) : IDisposable
    {
        public void Dispose() => RecoveryOperation.Value = previous;
    }

    internal static IDisposable EnterRecovery(string operation)
    {
        var previous = RecoveryOperation.Value;
        RecoveryOperation.Value = operation;
        return new RecoveryScope(previous);
    }

    public static void ConfigureSqliteFailureLogging(this DbContextOptionsBuilder options, ILogger logger)
    {
        // EF's standard command failure message omits the exception; its level
        // alone cannot distinguish expected writer contention from corruption.
        // Keep the original three events at Debug (the raw EF logger is normally
        // Warning and above) and emit typed, sanitized diagnostics below.
        options.ConfigureWarnings(warnings => warnings.Log(
            (RelationalEventId.CommandError, LogLevel.Debug),
            (CoreEventId.QueryIterationFailed, LogLevel.Debug),
            (CoreEventId.SaveChangesFailed, LogLevel.Debug)));
        options.LogTo((id, _) => id == RelationalEventId.CommandError || id == CoreEventId.QueryIterationFailed
            || id == CoreEventId.SaveChangesFailed, data =>
        {
            var error = (data as IErrorEventData)?.Exception;
            var sqlite = error == null ? null : SqliteWriteRetry.FindSqlite(error);
            var operation = RecoveryOperation.Value;
            var level = operation != null && sqlite is { SqliteErrorCode: 5 or 6 } ? LogLevel.Debug : LogLevel.Error;
            var command = data as CommandErrorEventData;
            logger.Log(level, data.EventId, "Database operation failed: event={DatabaseEvent}, recovery={RecoveryOperation}, type={ErrorType}, sqlite={Code}/{ExtendedCode}, command={CommandId}, elapsedMs={ElapsedMs}, timeout={Timeout}",
                data.EventId.Name, operation, error?.GetType().Name ?? "Unknown", sqlite?.SqliteErrorCode, sqlite?.SqliteExtendedErrorCode,
                command?.CommandId, command?.Duration.TotalMilliseconds, command?.Command.CommandTimeout);
        });
    }
}
