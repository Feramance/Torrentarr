using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Services;

namespace Torrentarr.Infrastructure.Database;

internal static class SqliteWriteRetry
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly ConditionalWeakTable<IOperationalIssueReporter, Dictionary<(string, string, string), Contention>> Incidents = new();

    // A caller that classifies expected SQLite contention at its own boundary can
    // use the provider directly instead of generating an EF error for each attempt.
    // Preserve the caller's connection, transaction and configured command deadline.
    internal static int ExecuteProviderCommand(TorrentarrDbContext db, string sql, params (string Name, object Value)[] parameters)
    {
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var opened = connection.State != System.Data.ConnectionState.Open;
        if (opened) db.Database.OpenConnection();
        try
        {
            using var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandTimeout = db.Database.GetCommandTimeout() ?? connection.DefaultTimeout;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
            return command.ExecuteNonQuery();
        }
        finally { if (opened) db.Database.CloseConnection(); }
    }

    internal static async Task<T> RunAsync<T>(TorrentarrDbContext db, string operation, Func<CancellationToken, Task<T>> write,
        CancellationToken ct, ILogger? logger = null, IOperationalIssueReporter? issues = null, string instance = "", string client = "",
        Func<T, bool>? completedWrite = null)
    {
        if (!db.Database.IsSqlite()) return await write(ct);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var previousTimeout = connection.DefaultTimeout;
        var previousCommandTimeout = db.Database.GetCommandTimeout();
        var started = Stopwatch.StartNew();
        var attempts = 0;
        SqliteException? busy = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Budget);
        try
        {
            connection.DefaultTimeout = 1;
            db.Database.SetCommandTimeout(1);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (busy != null && Budget - started.Elapsed < TimeSpan.FromSeconds(1)) break;
                attempts++;
                var attempt = Stopwatch.StartNew();
                T result;
                try
                {
                    using var recovery = SqliteFailureLogging.EnterRecovery(operation);
                    result = await write(deadline.Token);
                }
                catch (Exception ex) when (FindSqlite(ex) is { SqliteErrorCode: 5 or 6 } failure)
                {
                    busy = failure;
                    logger?.LogDebug("SQLite write contention: operation={Operation}, instance={Instance}, client={Client}, pid={ProcessId}, attempt={Attempt}, sqlite={Code}/{ExtendedCode}, elapsedMs={ElapsedMs:F0}",
                        operation, instance, client, Environment.ProcessId, attempts, failure.SqliteErrorCode, failure.SqliteExtendedErrorCode, attempt.Elapsed.TotalMilliseconds);
                    if (Budget - started.Elapsed < TimeSpan.FromSeconds(1)) break;
                    await Task.Delay(Random.Shared.Next(70, 180), ct);
                    continue;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested && busy != null)
                {
                    break;
                }
                catch (Exception ex) when (FindSqlite(ex) is { } failure)
                {
                    logger?.LogWarning("SQLite write failed: operation={Operation}, instance={Instance}, client={Client}, pid={ProcessId}, sqlite={Code}/{ExtendedCode}",
                        operation, instance, client, Environment.ProcessId, failure.SqliteErrorCode, failure.SqliteExtendedErrorCode);
                    throw;
                }
                var completed = completedWrite?.Invoke(result) != false;
                if (busy != null && completed)
                    logger?.LogInformation("SQLite write recovered after contention: operation={Operation}, instance={Instance}, client={Client}, pid={ProcessId}, attempts={Attempts}, sqlite={Code}/{ExtendedCode}, elapsedMs={ElapsedMs:F0}",
                        operation, instance, client, Environment.ProcessId, attempts, busy.SqliteErrorCode, busy.SqliteExtendedErrorCode, started.Elapsed.TotalMilliseconds);
                else
                    logger?.LogDebug("SQLite write finished: operation={Operation}, instance={Instance}, client={Client}, pid={ProcessId}, attempts={Attempts}, elapsedMs={ElapsedMs:F0}",
                        operation, instance, client, Environment.ProcessId, attempts, started.Elapsed.TotalMilliseconds);
                if (completed) await ReportAsync(issues, operation, instance, client, null, ct);
                return result;
            }
        }
        finally
        {
            db.Database.SetCommandTimeout(previousCommandTimeout);
            connection.DefaultTimeout = previousTimeout;
        }

        ct.ThrowIfCancellationRequested();
        var exhausted = new SqliteWriteBusyException(operation, busy!);
        var warningLogger = logger == null || ReferenceEquals(logger, NullLogger.Instance)
            ? db.GetService<ILoggerFactory>().CreateLogger(typeof(SqliteWriteRetry).FullName!) : logger;
        warningLogger.LogWarning("SQLite write deferred: operation={Operation}, instance={Instance}, client={Client}, pid={ProcessId}, attempts={Attempts}, sqlite={Code}/{ExtendedCode}, elapsedMs={ElapsedMs:F0}",
            operation, instance, client, Environment.ProcessId, attempts, busy!.SqliteErrorCode, busy.SqliteExtendedErrorCode, started.Elapsed.TotalMilliseconds);
        await ReportAsync(issues, operation, instance, client, exhausted, ct);
        throw exhausted;
    }

    internal static SqliteException? FindSqlite(Exception error)
    {
        for (Exception? current = error; current != null; current = current.InnerException)
            if (current is SqliteException sqlite) return sqlite;
        return null;
    }

    private static Task ReportAsync(IOperationalIssueReporter? reporter, string operation, string instance, string client,
        SqliteWriteBusyException? error, CancellationToken ct)
    {
        if (reporter == null) return Task.CompletedTask;
        var states = Incidents.GetOrCreateValue(reporter);
        var key = (operation, instance, client);
        var now = DateTime.UtcNow;
        var issue = new OperationalIssueReport("database.write-contention", "system", "SQLite write contention",
            "The affected database operation was deferred. Existing observations and protection claims are retained.",
            "Check database logs for overlapping writes by operation and instance.", ArrInstance: instance, ClientInstance: client,
            SubjectId: operation, Severity: "warning");
        lock (states)
        {
            if (error == null)
            {
                if (!states.TryGetValue(key, out var state)) states[key] = state = new();
                if (state.Verified && state.ReportedAt == null) return Task.CompletedTask;
                state.Verified = true;
                if (state.ReportedAt != null)
                {
                    state.ReportedAt = null;
                    state.Failures.Clear();
                }
            }
            else
            {
                if (!states.TryGetValue(key, out var state)) states[key] = state = new();
                while (state.Failures.TryPeek(out var oldest) && now - oldest > FailureWindow) state.Failures.Dequeue();
                state.Failures.Enqueue(now);
                if (state.Failures.Count < 3 || state.ReportedAt is { } last && now - last < FailureWindow) return Task.CompletedTask;
                state.ReportedAt = now;
                issue = issue.WithFailure(error.Diagnosis);
            }
            if (reporter is OperationalIssueReporter buffered)
            {
                buffered.QueueDatabaseIssue(issue, error == null);
                return Task.CompletedTask;
            }
        }
        return error == null ? reporter.ResolveAsync(issue, ct) : reporter.ReportAsync(issue, ct);
    }

    private sealed class Contention
    {
        public readonly Queue<DateTime> Failures = new();
        public DateTime? ReportedAt;
        public bool Verified;
    }
}

internal sealed class SqliteWriteBusyException(string operation, SqliteException cause)
    : IOException($"SQLite remained busy during {operation}.", cause), IFailureDiagnostic
{
    public FailureDiagnosis Diagnosis { get; } = FailureDiagnostics.Create("SQLite", operation, "database-busy",
        transport: $"{cause.SqliteErrorCode}/{cause.SqliteExtendedErrorCode}");
}
