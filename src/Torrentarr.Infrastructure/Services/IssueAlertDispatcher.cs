using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public sealed class IssueAlertDispatcher(IServiceScopeFactory scopes, TorrentarrConfig config,
    ILogger<IssueAlertDispatcher> logger) : BackgroundService
{
    internal const string CursorKey = "issue-alert-dispatch";
    private static readonly TimeSpan WorkerGrace = TimeSpan.FromSeconds(30);
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(8) };
    private DateTime _pruneAfter;

    internal sealed class Cursor
    {
        public string Policy { get; set; } = "";
        public string Installation { get; set; } = "";
        public long ActivatedAfter { get; set; }
        public DateTime ActivatedAt { get; set; }
        public long Through { get; set; }
        public int Attempts { get; set; }
        public long AttemptEventId { get; set; }
        public DateTime RetryAt { get; set; }
        public string? WriteId { get; set; }
    }

    internal sealed record Payload(string EventId, string Type, string Severity, string Instance, string State, string Summary, long? IssueId);
    internal static string TypeFor(string code) => code switch
    {
        "worker.lifecycle" => "worker",
        "automation.protection" or "automation.tracker-accounting" or "automation.client-network"
            or "automation.tracker-peer-limit" or "automation.tracker-registration" => "tracker",
        _ => "import"
    };

    internal static async Task<bool> SendAsync(Uri destination, Payload payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, destination) { Content = JsonContent.Create(payload) };
        request.Headers.Add("Idempotency-Key", payload.EventId);
        try
        {
            using var result = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return result.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    internal async Task DispatchAsync(TorrentarrDbContext db, SettingsConfig settings, DateTime now,
        Func<Uri, Payload, CancellationToken, Task<bool>> send, CancellationToken ct)
    {
        using var operation = config.BeginOperation();
        using var cycle = config.BeginCycle(ct);
        try { await DispatchCurrentAsync(db, settings, now, send, cycle.Token); }
        catch (OperationCanceledException) when (cycle.ConfigurationChanged.IsCancellationRequested && !cycle.Lifetime.IsCancellationRequested) { }
    }

    private static (Uri? Destination, string[] Types, string Policy) ReadPolicy(SettingsConfig settings)
    {
        var destination = settings.IssueAlertsEnabled ? ConfigValidationHelper.IssueAlertDestination(settings) : null;
        string[] types = settings.IssueAlertTypes?.Distinct().Order().ToArray() ?? [];
        var policy = destination == null || types.Length == 0 ? "disabled"
            : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Destination = destination.AbsoluteUri, Types = types })));
        return (destination, types, policy);
    }

    private async Task DispatchCurrentAsync(TorrentarrDbContext db, SettingsConfig settings, DateTime now,
        Func<Uri, Payload, CancellationToken, Task<bool>> send, CancellationToken ct)
    {
        var (destination, types, policy) = ReadPolicy(settings);
        bool CurrentPolicy() => config.IsOperationCurrent() && config.IsSettingsCurrent(settings)
            && !ConfigMutationGuard.IsRenamePending() && ReadPolicy(settings).Policy == policy;
        bool PublishedPolicyCurrent()
        {
            if (!CurrentPolicy()) return false;
            try { return ConfigMutationGuard.AdmitAction(CurrentPolicy, ct); }
            catch (ConfigurationBusyException) { return false; }
        }
        if (!PublishedPolicyCurrent()) return;
        var stored = db.MaintenanceState.AsNoTracking().Where(row => row.Key == CursorKey).Select(row => row.Data);
        var raw = await stored.SingleOrDefaultAsync(ct);
        var cursor = raw == null ? new Cursor() : Newtonsoft.Json.JsonConvert.DeserializeObject<Cursor>(raw)
            ?? throw new InvalidDataException("Invalid issue alert cursor.");

        string SerializeCursor()
        {
            // Each exact write is unique so recovery cannot undo someone else's attempt.
            cursor.WriteId = Guid.NewGuid().ToString("N");
            return Newtonsoft.Json.JsonConvert.SerializeObject(cursor);
        }

        async Task<bool> StoreCurrentAsync()
        {
            if (!PublishedPolicyCurrent()) return false;
            var previous = raw;
            var claim = SerializeCursor();
            var kept = false;
            try
            {
                var count = previous == null ? await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO torrentarr_maintenance_state (Key, Data) VALUES ({CursorKey}, {claim}) ON CONFLICT(Key) DO NOTHING
                    """, ct) : await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE torrentarr_maintenance_state SET Data={claim} WHERE Key={CursorKey} AND Data={previous}
                    """, ct);
                if (count != 1 || !PublishedPolicyCurrent()) return false;
                raw = claim;
                kept = true;
                return true;
            }
            finally
            {
                // A write can finish after a revision invalidates its caller. No POST was admitted.
                if (!kept) await MaintenancePersistence.FinishClaimAsync(db, CursorKey, claim, previous);
            }
        }

        void Advance(long id)
        {
            cursor.Through = id;
            cursor.Attempts = 0;
            cursor.AttemptEventId = 0;
            cursor.RetryAt = default;
        }
        if (cursor.Policy != policy)
        {
            cursor.Installation = cursor.Installation.Length == 0 ? Guid.NewGuid().ToString("N") : cursor.Installation;
            cursor.Policy = policy;
            cursor.ActivatedAfter = cursor.Through = await db.IssueAlertEvents.MaxAsync(e => (long?)e.Id, ct) ?? 0;
            cursor.ActivatedAt = now;
            cursor.Attempts = 0;
            cursor.AttemptEventId = 0;
            cursor.RetryAt = default;
            if (!await StoreCurrentAsync()) return;
        }
        if (!CurrentPolicy()) return;
        if (now >= _pruneAfter)
        {
            var cutoff = now.AddDays(-30);
            await db.IssueAlertEvents.Where(e => e.ObservedAt < cutoff && (e.State != "opened"
                || !db.OperationalIssues.Any(i => i.Id == e.IssueId && i.FirstObserved == e.OpenedAt && i.ResolvedAt == null)))
                .ExecuteDeleteAsync(ct);
            _pruneAfter = now.AddHours(1);
        }
        if (!CurrentPolicy() || policy == "disabled" || destination == null || now < cursor.RetryAt) return;

        var events = await db.IssueAlertEvents.AsNoTracking().Where(e => e.Id > cursor.Through)
            .OrderBy(e => e.Id).Take(25).ToListAsync(ct);
        foreach (var entry in events)
        {
            if (!CurrentPolicy()) break;
            if (cursor.AttemptEventId != entry.Id)
            {
                cursor.Attempts = 0;
                cursor.AttemptEventId = entry.Id;
            }
            var type = TypeFor(entry.Code);
            var eligible = types.Contains(type) && entry.OpenedAt >= cursor.ActivatedAt;
            if (eligible && entry.State == "resolved")
                eligible = entry.OpeningId > cursor.ActivatedAfter;
            if (eligible && type == "worker")
            {
                var deadline = entry.OpenedAt + WorkerGrace;
                if (entry.State == "opened")
                {
                    eligible = !await db.IssueAlertEvents.AnyAsync(e => e.OpeningId == entry.Id && e.ObservedAt < deadline, ct);
                    if (eligible && now < deadline) break;
                }
                else
                    eligible = entry.ObservedAt >= deadline;
            }
            if (eligible && cursor.Attempts < 4)
            {
                var summary = entry.State == "resolved" ? "Operational issue resolved." : type switch
                {
                    "worker" => "A worker is not making healthy progress.",
                    "tracker" => "A tracker obligation may be at risk. Review available protection evidence in Torrentarr.",
                    _ => "An Arr import is blocked or its progress could not be verified."
                };
                var severity = entry.Severity == "warning" ? "warning" : "error";
                var payload = new Payload($"{cursor.Installation}:{entry.Id}", type, severity,
                    DiagnosticText.Safe(entry.Instance), entry.State, summary, entry.IssueId);
                var previous = raw;
                cursor.Attempts++;
                cursor.RetryAt = now.AddSeconds(15 * (1 << (cursor.Attempts - 1)));
                if (!await StoreCurrentAsync()) return;
                var attempt = raw!;
                var admitted = false;
                bool accepted;
                try
                {
                    if (stored.SingleOrDefault() != attempt) return;
                    var pending = ConfigMutationGuard.AdmitAction<Task<bool>?>(() =>
                    {
                        if (!CurrentPolicy()) return null;
                        admitted = true;
                        // Configuration invalidation stops unsent actions, not the response of an admitted POST.
                        return send(destination, payload, ConfigMutationGuard.DispatchedActionToken(ct));
                    }, ct);
                    if (pending == null) return;
                    accepted = await pending;
                }
                catch (ConfigurationBusyException) when (!admitted) { return; }
                finally
                {
                    if (!admitted) await MaintenancePersistence.FinishClaimAsync(db, CursorKey, attempt, previous);
                }
                if (!accepted)
                {
                    logger.LogWarning("Issue webhook event {EventId} failed on attempt {Attempt}", payload.EventId, cursor.Attempts);
                    if (cursor.Attempts < 4) break;
                }

                // Preserve an acknowledged (or exhausted) POST outcome even if configuration changed while it was in flight.
                Advance(entry.Id);
                var settled = SerializeCursor();
                if (!await MaintenancePersistence.FinishClaimAsync(db, CursorKey, attempt, settled)) return;
                raw = settled;
                continue;
            }
            Advance(entry.Id);
            if (!await StoreCurrentAsync()) return;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                await DispatchAsync(db, config.Settings, DateTime.UtcNow, SendAsync, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Issue webhook dispatch unavailable ({ErrorType})", ex.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
