using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Torrentarr.Infrastructure.ApiClients.Arr;
using RestSharp;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Narrow execution-context scopes attribute real command responses to their submitter.</summary>
internal sealed class ArrActivityTracking : IDisposable
{
    private sealed record Context(TorrentarrDbContext? Db, ILogger? Logger, string Instance,
        ArrInstanceConfig? Config, string Kind, string Hash, string Client, Action<int, long?, string?>? Receipt = null,
        Action<Func<Task>>? SearchCompletion = null, Func<Task<bool>>? SearchPreparation = null, Action? SearchRecovery = null, Action? CandidateRejection = null, long? TorrentAddedOn = null, string? ClientEndpointBinding = null, IReadOnlyCollection<string>? PeerServers = null);
    private static readonly AsyncLocal<Context?> Current = new();
    internal sealed record CommandSubmission(string Id, long SubmittedAt, string? Name, long? NativeQueuedAt = null,
        long? TorrentAddedOn = null, string? ClientEndpointBinding = null);
    private static readonly AsyncLocal<CommandSubmission?> CurrentSubmission = new();
    // A response and its optional history/activity observers share one incarnation.
    // Weak keys release the evidence with the response, not across processing loops.
    private static readonly ConditionalWeakTable<RestResponse, CommandSubmission> ResponseSubmissions = new();
    private sealed class SubmissionScope(CommandSubmission? previous) : IDisposable
    { public void Dispose() => CurrentSubmission.Value = previous; }
    internal static IDisposable ForSubmission(string id, long submittedAt, string? name)
    {
        var previous = CurrentSubmission.Value;
        CurrentSubmission.Value = new(id, submittedAt, name, TorrentAddedOn: Current.Value?.TorrentAddedOn,
            ClientEndpointBinding: Current.Value?.ClientEndpointBinding);
        return new SubmissionScope(previous);
    }

    internal static CommandSubmission? PrepareCommand(RestRequest request, string? name = null)
    {
        if (request.Method != Method.Post || !request.Resource.TrimEnd('/').EndsWith("/command", StringComparison.OrdinalIgnoreCase)) return null;
        if (CurrentSubmission.Value is { } durable) return durable;
        if (name == null)
        {
            try
            {
                var value = request.Parameters.FirstOrDefault(parameter => parameter.Type == ParameterType.RequestBody)?.Value;
                if (value != null) name = (value is string json ? JObject.Parse(json) : JObject.FromObject(value))["name"]?.Value<string>();
            }
            catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or ArgumentException) { }
        }
        return new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), name,
            TorrentAddedOn: Current.Value?.TorrentAddedOn, ClientEndpointBinding: Current.Value?.ClientEndpointBinding);
    }

    internal static CommandSubmission? BindResponse(RestResponse response, CommandSubmission? submission)
    {
        if (submission == null || !response.IsSuccessful) return null;
        return ResponseSubmissions.GetValue(response, _ => submission with { NativeQueuedAt = ArrCommandReceipt.ReadQueuedAt(response.Content) });
    }

    internal static string ClientInstance => Current.Value?.Client ?? "";
    internal static string TorrentHash => Current.Value?.Hash ?? "";
    private readonly Context? _previous;
    private ArrActivityTracking(Context value) { _previous = Current.Value; Current.Value = value; }
    internal static IDisposable ForClient(string? client) => new ArrActivityTracking(
        new(null, null, "", null, "", "", client ?? ""));
    internal static IDisposable Begin(TorrentarrDbContext db, ILogger logger, string instance,
        ArrInstanceConfig config, string kind, string hash = "", Action<int, long?, string?>? receipt = null,
            Action<Func<Task>>? searchCompletion = null, Func<Task<bool>>? searchPreparation = null, Action? searchRecovery = null,
            Action? candidateRejection = null, long? torrentAddedOn = null, string? clientEndpointBinding = null,
            IReadOnlyCollection<string>? peerServers = null) => new ArrActivityTracking(
            new(db, logger, instance, config, kind, hash, Current.Value?.Client ?? "", receipt, searchCompletion, searchPreparation, searchRecovery, candidateRejection, torrentAddedOn, clientEndpointBinding, peerServers));
    internal static Task<bool> PrepareNewSearchAsync() => Current.Value?.SearchPreparation?.Invoke() ?? Task.FromResult(true);
    internal static void CompleteSearchAfterProgress(Func<Task> complete) => Current.Value?.SearchCompletion?.Invoke(complete);
    internal static void RecordCandidateRejection() => Current.Value?.CandidateRejection?.Invoke();
    internal static void RecordSearchRecovery() => Current.Value?.SearchRecovery?.Invoke();
    public void Dispose() => Current.Value = _previous;
    internal static string ServerKey(ArrInstanceConfig config) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(config.URI.TrimEnd('/'))));

    internal static async Task RecordAcceptedAsync(RestRequest request, RestResponse response, CancellationToken ct)
    {
        var context = Current.Value;
        if (context?.Db == null || context.Config == null || !context.Db.Database.IsSqlite()
            || request.Method != Method.Post || !request.Resource.TrimEnd('/').EndsWith("/command") || !response.IsSuccessful) return;
        try
        {
            var id = ArrCommandReceipt.ReadId(response.Content) ?? throw new IOException("Invalid command receipt.");
            var submission = ResponseSubmissions.TryGetValue(response, out var saved) ? saved : BindResponse(response, PrepareCommand(request));
            await RecordObservedCommandAsync(id, submission?.SubmittedAt, ct, submission);
        }
        catch (Exception ex)
        {
            context.Logger?.LogDebug("Activity response unreadable for {Instance}; error={ErrorType}",
                DiagnosticText.Safe(context.Instance), ex.GetType().Name);
        }
    }

    internal static async Task RecordObservedCommandAsync(int id, long? submittedAt, CancellationToken ct, CommandSubmission? submission = null, bool legacyRecovery = false)
    {
        var context = Current.Value;
        if (id <= 0 || context?.Db == null || context.Config == null || !context.Db.Database.IsSqlite()) return;
        try
        {
            var server = ServerKey(context.Config);

            context.Receipt?.Invoke(id, submittedAt, submission?.Id);
            var validSubmission = submittedAt is > 0 && submission != null && !string.IsNullOrWhiteSpace(submission.Id);
            if (!validSubmission && !legacyRecovery) return;
            var hash = context.Hash.ToUpperInvariant();
            var previousTimeout = context.Db.Database.GetCommandTimeout();
            try
            {
                // Optional statistics must not hold up normal worker writes on a busy SQLite database.
                using var recovery = SqliteFailureLogging.EnterRecovery("Arr activity submission history");
                context.Db.Database.SetCommandTimeout(1);
                await using var transaction = context.Db.Database.CurrentTransaction == null
                    ? await context.Db.Database.BeginTransactionAsync(ct) : null;
                var peerServers = System.Text.Json.JsonSerializer.Serialize(await ArrCommandIncarnation.ResolvePeerServerKeysAsync(
                    context.Db, context.Config, null, ct, context.PeerServers));
                if (legacyRecovery)
                {
                    var existing = await context.Db.ArrActivityOperations.AsNoTracking().Where(operation => operation.Instance == context.Instance
                        && operation.Server == server && operation.Type == context.Config.Type && operation.CommandId == id)
                        .Select(operation => operation.SubmissionId).ToArrayAsync(ct);
                    if (!validSubmission || !existing.Contains(submission!.Id)
                        && existing.Any(value => value == "" || value.StartsWith("legacy:", StringComparison.Ordinal)))
                    {
                        // An old accepted claim may already have its legacy activity row. Do not
                        // fabricate a second dispatch or guess equivalence from timestamp alone.
                        await context.Db.Database.ExecuteSqlInterpolatedAsync($"""
                            UPDATE torrentarr_arr_operations SET ReusedCommandId=1 WHERE
                            Server IN (SELECT value FROM json_each({peerServers})) AND Type={context.Config.Type} AND CommandId={id}
                            """, ct);
                        if (transaction != null) await transaction.CommitAsync(ct);
                        return;
                    }
                }
                if (submission == null || submittedAt is not long submitted || !validSubmission) return;
                await context.Db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_arr_operations (Instance,CommandId,Type,Kind,Server,ClientInstance,DownloadId,SubmittedAt,Outcome,SubmissionId,CommandName,NativeQueuedAt,TorrentAddedOn,ClientEndpointBinding,ReusedCommandId)
                    VALUES ({context.Instance},{id},{context.Config.Type},{context.Kind},{server},{context.Client},{hash},{submitted},'pending',
                        {submission.Id},{submission.Name},{submission.NativeQueuedAt},{submission.TorrentAddedOn},{submission.ClientEndpointBinding},
                        EXISTS (SELECT 1 FROM torrentarr_arr_operations WHERE Server IN (SELECT value FROM json_each({peerServers})) AND Type={context.Config.Type}
                            AND CommandId={id} AND (Server<>{server} OR Instance<>{context.Instance} OR SubmissionId<>{submission.Id})))
                    ON CONFLICT(Instance,Server,Type,CommandId,SubmissionId) DO UPDATE SET
                        IdentityConflict=CASE WHEN SubmittedAt<>excluded.SubmittedAt OR Kind<>excluded.Kind OR ClientInstance<>excluded.ClientInstance
                            OR DownloadId<>excluded.DownloadId OR TorrentAddedOn IS NOT excluded.TorrentAddedOn
                            OR ClientEndpointBinding IS NOT excluded.ClientEndpointBinding
                            OR CommandName IS NOT NULL AND excluded.CommandName IS NOT NULL AND CommandName<>excluded.CommandName
                            OR NativeQueuedAt IS NOT NULL AND excluded.NativeQueuedAt IS NOT NULL AND NativeQueuedAt<>excluded.NativeQueuedAt
                            THEN 1 ELSE IdentityConflict END,
                        CommandName=COALESCE(CommandName,excluded.CommandName), NativeQueuedAt=COALESCE(NativeQueuedAt,excluded.NativeQueuedAt)
                    """, ct);
                await context.Db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE torrentarr_arr_operations SET ReusedCommandId=1 WHERE Server IN (SELECT value FROM json_each({peerServers})) AND Type={context.Config.Type}
                        AND CommandId={id} AND EXISTS (SELECT 1 FROM torrentarr_arr_operations WHERE
                            Server IN (SELECT value FROM json_each({peerServers})) AND Type={context.Config.Type} AND CommandId={id}
                            AND (Server<>{server} OR Instance<>{context.Instance} OR SubmissionId<>{submission.Id}))
                    """, ct);
                if (transaction != null) await transaction.CommitAsync(ct);
            }
            finally { context.Db.Database.SetCommandTimeout(previousTimeout); }
        }
        catch (Exception ex)
        {
            context.Logger?.LogDebug("Activity submission tracking unavailable for {Instance}; error={ErrorType}",
                DiagnosticText.Safe(context.Instance), ex.GetType().Name);
        }
    }
}
