using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Models;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

public sealed class TorrentAutomationService(TorrentarrConfig config, ITorrentClientRegistry registry,
    IServiceScopeFactory scopes, ILogger<TorrentAutomationService> logger, IConfigReloader? reloader = null,
    IOperationalIssueReporter? issues = null) : BackgroundService
{
    private readonly TorrentarrConfig _config = config;
    private readonly ITorrentClientRegistry _registry = registry;
    private readonly IServiceScopeFactory _scopes = scopes;
    private readonly ILogger<TorrentAutomationService> _logger = logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextInspection = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _inspectionFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _inspectionErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextFullInspection = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastInspection = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (long Revision, ITorrentClient Client)> _inspectionSources = new(StringComparer.OrdinalIgnoreCase);
    private sealed record InventoryObservation(DateTimeOffset Started, long Revision, ITorrentClient Client,
        AutomationInventorySnapshot Torrents);
    private readonly ConcurrentDictionary<string, InventoryObservation> _lastInventory = new(StringComparer.OrdinalIgnoreCase);
    internal bool IsExcluded(string client, string hash, TorrentarrDbContext? db = null, AutomationInventorySnapshot.ReadCache? cache = null)
        => CurrentInventory(client) is { } inventory
        && (db == null ? inventory.Torrents.TryGetValue(hash, out var torrent) : inventory.Torrents.TryGetValue(db, hash, out torrent, cache))
        && torrent.Excluded && ReferenceEquals(inventory, CurrentInventory(client));

    private readonly ConcurrentDictionary<string, byte> _observedFullInventory = new(StringComparer.OrdinalIgnoreCase);
    private InventoryObservation? CurrentInventory(string client)
        => _lastInventory.TryGetValue(client, out var observation) && observation.Torrents.IsAvailable
            && observation.Revision == _config.LatestRevision && ReferenceEquals(observation.Client, _registry.GetClient(client)) ? observation : null;
    private static bool SameRiskTarget(AutomationPartialRisk partial, AutomationInventoryEntry entry)
        => entry.AddedOn > 0 && entry.AddedOn == partial.AddedOn && entry.EndpointBinding == partial.EndpointBinding
            && entry.Category == partial.Category && !entry.Reserved;

    private AutomationPartialRisk? CurrentPartialRisk(string key, TorrentarrDbContext? db = null, AutomationInventorySnapshot.ReadCache? cache = null)
    {
        var separator = key.LastIndexOf('|');
        if (separator <= 0) return null;
        var client = key[..separator];
        var hash = key[(separator + 1)..];
        if (CurrentInventory(client) is not { } inventory
            || !(db == null ? inventory.Torrents.TryGetValue(hash, out var entry) : inventory.Torrents.TryGetValue(db, hash, out entry, cache))
            || entry.Processing?.Partial is not { } partial || !SameRiskTarget(partial, entry)
            || !ReferenceEquals(inventory, CurrentInventory(client))) return null;
        return partial;
    }

    // Partial observations can report risks, but must never become successful inspection evidence.
    private static bool ActualProtectionRisk(ProtectionDecision decision) =>
        decision.NativeStopLimitRisk || decision.StoragePauseRisk || decision.DeadlineMissed
        || decision.DeadlineRisk is "warning" or "critical" or "unachievable"
        || decision.TrackerReviewRequired || decision.TrackerRegistrationRejected
        || !string.IsNullOrWhiteSpace(decision.Tracker) && (TorrentTracker.IsFailureStatus(decision.TrackerStatus)
            || decision.TrackerMessageReported || !string.IsNullOrWhiteSpace(decision.TrackerMessage));

    private static IEnumerable<ProtectionDecision> MergeRisks(IEnumerable<ProtectionDecision> fresh, IEnumerable<ProtectionDecision> previous)
    {
        static object RiskKey(ProtectionDecision decision) => new
        {
            decision.Tracker,
            AccountingBlocked = decision.State == "unknown" && decision.UnknownReason == "tracker-accounting-unconfirmed",
            decision.NativeStopLimitRisk,
            decision.StoragePauseRisk,
            decision.DeadlineRisk,
            decision.DeadlineMissed,
            decision.SeedingInProgress,
            decision.TrackerRegistrationRejected,
            decision.TrackerReviewRequired,
            NetworkStatus = decision.TrackerStatus == 6,
            RegistrationRejected = decision.TrackerRegistrationRejected || TrackerRecovery.IsRegistrationRejection(decision.TrackerStatus, decision.TrackerMessage),
            Cause = decision.TrackerCause ?? TrackerRecovery.Diagnose(decision.TrackerMessage).Cause
        };
        var current = fresh.ToArray();
        var trackers = current.Select(decision => decision.Tracker).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var represented = current.Select(RiskKey).ToHashSet();
        // Keep distinct current tracker-rule obligations even when their risk categories match.
        // Only omit the equivalent earlier observations; retain different unresolved risks.
        return current.Concat(previous.Where(decision => (ActualProtectionRisk(decision)
                || decision.State != "eligible" && !trackers.Contains(decision.Tracker))
            && !represented.Contains(RiskKey(decision))));
    }

    private void PublishIncompleteProtection(string id, ITorrentClient client, TorrentInfo torrent, List<ProtectionDecision> decisions)
    {
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || CurrentInventory(id) is not { } inventory || !ReferenceEquals(inventory.Client, client)
            || !inventory.Torrents.TryGetValue(torrent.Hash, out var entry) || entry.AddedOn <= 0
            || entry.AddedOn != torrent.AddedOn || entry.EndpointBinding != torrent.EndpointBinding || entry.Category != torrent.Category)
            return;
        try { if (client is RegisteredTorrentClient registered) registered.RequireCurrentInventory(); }
        catch (Torrentarr.Infrastructure.Http.RetiredTorrentClientException) { return; }
        var fresh = decisions.Where(ActualProtectionRisk).ToList();
        var partial = new AutomationPartialRisk(entry.AddedOn, entry.EndpointBinding, entry.Category, fresh);
        inventory.Torrents.UpdateProcessing(torrent.Hash, (current, state) => state with
        {
            Partial = state.Partial is { } previous && SameRiskTarget(previous, current)
                ? partial with { Decisions = MergeRisks(fresh, previous.Decisions).ToList() } : partial
        });
    }

    private bool HasIncompleteProtection(string client, TorrentarrDbContext? db = null, AutomationInventorySnapshot.ReadCache? cache = null)
    {
        if (CurrentInventory(client) is not { } inventory) return false;
        using var scope = db == null ? _scopes.CreateScope() : null;
        db ??= scope!.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        return inventory.Torrents.HasPartialRisk(db, cache) && ReferenceEquals(inventory, CurrentInventory(client));
    }

    private bool CurrentInspectionSource(string client) => _inspectionSources.TryGetValue(client, out var source)
        && source.Revision == _config.LatestRevision && ReferenceEquals(source.Client, _registry.GetClient(client));
    internal DateTimeOffset LastInventoryStartedAt(string client) => CurrentInventory(client)?.Started ?? default;
    internal DateTimeOffset CompletedInventoryStartedAt(string client, DateTimeOffset completedAt,
        TorrentarrDbContext? db = null, AutomationInventorySnapshot.ReadCache? cache = null)
        => CurrentInventory(client) is { } inventory && inventory.Started <= completedAt
            && _lastInspection.GetValueOrDefault(client) == completedAt && _inspectionFailures.GetValueOrDefault(client) == 0
            && HasObservedFullInventory(client, db, cache) && ReferenceEquals(inventory, CurrentInventory(client)) ? inventory.Started : default;
    internal AutomationInventoryEntry? ObservedIdentity(TorrentarrDbContext db, string client, string hash,
        AutomationInventorySnapshot.ReadCache? cache = null, CancellationToken ct = default)
        => CurrentInventory(client) is { } inventory && inventory.Torrents.TryGetValue(db, hash, out var identity, cache, ct)
            && ReferenceEquals(inventory, CurrentInventory(client)) ? identity : null;

    internal bool HasObservedFullInventory(string client, TorrentarrDbContext? db = null, AutomationInventorySnapshot.ReadCache? cache = null)
        => CurrentInventory(client) is { } inventory
        && _observedFullInventory.ContainsKey(client) && inventory.Torrents.VerifyComplete(db, cache) && !HasIncompleteProtection(client, db, cache)
        && ReferenceEquals(inventory, CurrentInventory(client));
    internal bool HasCurrentTrackerIssueObservation(TorrentAutomationIssue issue, TorrentarrDbContext? db = null,
        AutomationInventorySnapshot.ReadCache? cache = null)
        => CurrentInventory(issue.ClientInstanceId) is { } inventory
            && (db == null ? inventory.Torrents.TryGetValue(issue.TorrentHash, out var entry)
                : inventory.Torrents.TryGetValue(db, issue.TorrentHash, out entry, cache))
            && entry.AddedOn == issue.AddedOn && entry.Processing?.Inspection is { } observed
            && observed.AddedOn == issue.AddedOn && issue.ObservedAt >= observed.At
            && ReferenceEquals(inventory, CurrentInventory(issue.ClientInstanceId));

    internal (DateTime Started, TorrentInfo Torrent)? VerifiedManagedPause(OperationalIssue issue, TorrentarrDbContext db)
    {
        var clientId = _config.GetAllTorrentClients().Keys.FirstOrDefault(id => id.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase));
        if (clientId == null) return null;
        if (CurrentInventory(clientId) is not { } inventory || inventory.Started.UtcDateTime <= issue.LastObserved
            || !inventory.Torrents.TryGetValue(db, issue.SubjectId, out var entry)
            || !ReferenceEquals(inventory, CurrentInventory(clientId))) return null;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = clientId,
            Hash = entry.Hash,
            AddedOn = entry.AddedOn,
            Name = entry.Hash,
            Category = entry.Category,
            State = entry.State,
            Tags = entry.Tags,
            EndpointBinding = entry.EndpointBinding
        };
        return FreeSpacePauseGuard.IsManagedPause(db, torrent) && ReferenceEquals(inventory, CurrentInventory(clientId))
            ? (inventory.Started.UtcDateTime, torrent) : null;
    }

    internal DateTime? VerifiedDispositionAt(OperationalIssue issue, IEnumerable<string> hashes, long? requiredAddedOn = null)
    {
        if (CurrentInventory(issue.ClientInstance) is not { } inventory || inventory.Started.UtcDateTime <= issue.LastObserved)
            return null;
        var started = inventory.Started;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cache = new AutomationInventorySnapshot.ReadCache();
        foreach (var batch in hashes.Chunk(64))
        {
            cache.ResetEntries();
            if (!inventory.Torrents.Prefetch(db, batch, cache)) return null;
            foreach (var hash in batch)
            {
                if (!inventory.Torrents.TryGetValue(db, hash, out var entry, cache)
                    || requiredAddedOn.HasValue && entry.AddedOn != requiredAddedOn
                    || entry.Processing?.Inspection is not { } observed
                    || observed.AddedOn != entry.AddedOn || observed.At.UtcDateTime <= issue.LastObserved)
                    return null;
                if (observed.At < started) started = observed.At;
            }
        }
        return ReferenceEquals(inventory, CurrentInventory(issue.ClientInstance)) ? started.UtcDateTime : null;
    }

    internal DateTime? VerifiedAffectedRegistrationEntriesAbsent(OperationalIssue issue)
    {
        if (issue.Code != "automation.tracker-registration"
            || CurrentInventory(issue.ClientInstance) is not { } inventory
            || inventory.Started.UtcDateTime <= issue.LastObserved) return null;
        if (!issue.TryReadVerificationEvidence(out var evidence)
            || evidence is not { TorrentHashes: { Length: > 0 } hashes, AffectedTorrents: > 0 } || hashes.Any(string.IsNullOrWhiteSpace)
            || hashes.Distinct(StringComparer.OrdinalIgnoreCase).Count() < evidence.AffectedTorrents) return null;
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cache = new AutomationInventorySnapshot.ReadCache();
        foreach (var batch in hashes.Chunk(64))
        {
            cache.ResetEntries();
            if (!inventory.Torrents.Prefetch(db, batch, cache) || batch.Any(hash => inventory.Torrents.TryGetValue(db, hash, out _, cache)))
                return null;
        }
        return ReferenceEquals(inventory, CurrentInventory(issue.ClientInstance)) ? inventory.Started.UtcDateTime : null;
    }

    internal bool RegistrationEvidenceBlocksVerification(TorrentarrDbContext db, string client, string hash, DateTimeOffset now,
        AutomationInventorySnapshot.ReadCache? cache = null)
    {
        if (CurrentInventory(client) is not { } inventory || !inventory.Torrents.TryGetValue(db, hash, out var entry, cache)) return true;
        var torrent = new TorrentInfo { ClientInstanceId = client, Hash = entry.Hash, AddedOn = entry.AddedOn, EndpointBinding = entry.EndpointBinding };
        return !MaintenanceRecovery.TryReadRegistrationForVerification(db, torrent, out var state)
            || MaintenanceRecovery.RegistrationEvidenceMayBeRecent(state, now) || !ReferenceEquals(inventory, CurrentInventory(client));
    }

    internal DateTime? VerifiedRegistrationDeferral(OperationalIssue issue, TorrentarrDbContext db, TorrentAutomationStatus state)
    {
        var now = Clock.GetUtcNow();
        var cache = new AutomationInventorySnapshot.ReadCache();
        bool Fresh(DateTimeOffset at) => at.UtcDateTime > issue.LastObserved && at <= now && now - at <= TimeSpan.FromMinutes(3);
        if (issue.Code != "automation.tracker-registration" || issue.SubjectType != "tracker" || string.IsNullOrWhiteSpace(issue.SubjectId)
            || _inspectionFailures.GetValueOrDefault(issue.ClientInstance) != 0 || !HasObservedFullInventory(issue.ClientInstance)
            || CurrentInventory(issue.ClientInstance) is not { } inventory || !Fresh(inventory.Started)
            || !issue.TryReadVerificationEvidence(out var evidence)
            || evidence is not { TorrentHashes: { Length: > 0 } hashes, AffectedTorrents: > 0 }
            || hashes.Any(string.IsNullOrWhiteSpace) || hashes.Distinct(StringComparer.OrdinalIgnoreCase).Count() < evidence.AffectedTorrents)
            return null;

        var started = inventory.Started;
        var deferred = false;
        var tracked = state.TrackerIssues.Where(t => t.ClientInstanceId.Equals(issue.ClientInstance, StringComparison.OrdinalIgnoreCase))
            .ToLookup(t => t.TorrentHash, StringComparer.OrdinalIgnoreCase);
        foreach (var batch in hashes.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(64))
        {
            cache.ResetEntries();
            if (!inventory.Torrents.Prefetch(db, batch, cache)) return null;
            foreach (var hash in batch)
            {
                if (!inventory.Torrents.TryGetValue(db, hash, out var entry, cache)) continue;
                if (entry.Reserved) continue;
                if (entry.AddedOn <= 0 || entry.Processing?.Inspection is not { } observation
                    || observation.AddedOn != entry.AddedOn || !Fresh(observation.At)
                    || entry.Processing?.Protection is not { Count: > 0 } decisions
                    || decisions.Any(d => d.TrackerRegistrationRejected || d.TrackerReviewRequired || d.DeadlineMissed
                        || d.DeadlineRisk != "none" || d.NativeStopLimitRisk || TorrentTracker.IsFailureStatus(d.TrackerStatus)
                        || d.TrackerMessageReported || !string.IsNullOrWhiteSpace(d.TrackerMessage)
                        || d.State == "unknown" && d.UnknownReason is not ("tracker-accounting-unconfirmed" or "no-matching-tracker-rule"))
                    // A worker can record a new rejection while this host still has an older tracker list.
                    || tracked[hash].Any(t => t.RequiresAttention || t.ObservedAt != observation.At
                        || !HasCurrentTrackerIssueObservation(t, db, cache))) return null;
                var trackers = observation.Trackers.ToArray();
                // No current failure can be reclassified as a routine deferral, including on an alternative tracker.
                if (trackers.Any(t => t.Status is not (1 or 2) || t.HasMessage || t.Host.Length == 0)) return null;
                var matching = trackers.Where(t => MatchesIssueTracker(issue, entry, t.Host)).ToArray();
                if (matching.Length == 0) return null;
                if (observation.At < started) started = observation.At;
                if (matching.Any(t => t.Healthy)) continue;
                var torrent = new TorrentInfo
                {
                    ClientInstanceId = issue.ClientInstance,
                    Hash = entry.Hash,
                    AddedOn = entry.AddedOn,
                    EndpointBinding = entry.EndpointBinding
                };
                if (RegistrationEvidenceBlocksVerification(db, issue.ClientInstance, entry.Hash, now, cache)) return null;
                if (trackers.Any(t => t.Healthy) && !tracked[hash].Any())
                {
                    deferred = true;
                    continue;
                }

                // A stopped incomplete download cannot announce while the allocator owns its pause. Keep the
                // per-torrent registration evidence, and require the current confirmed pause, not just a tag.
                if (_config.GetTorrentClient(issue.ClientInstance) is not { Disabled: false, AutoResume: true }
                    || !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(entry.State)
                    || entry.Progress is not (>= 0 and < 1) || entry.AmountLeft is not > 0
                    || string.IsNullOrWhiteSpace(entry.EndpointBinding)
                    || !tracked[hash].Any()) return null;
                PauseAttribution pause;
                try { pause = FreeSpacePauseGuard.Read(db, torrent); }
                catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { return null; }
                if (!pause.Owned || !pause.PauseObserved) return null;
                deferred = true;
            }
        }
        return deferred && _inspectionFailures.GetValueOrDefault(issue.ClientInstance) == 0
            && ReferenceEquals(inventory, CurrentInventory(issue.ClientInstance)) ? started.UtcDateTime : null;
    }

    internal static string[]? KnownAffectedHashes(OperationalIssue issue) => issue.SubjectType == "torrent"
        ? string.IsNullOrWhiteSpace(issue.SubjectId) ? null : [issue.SubjectId] : KnownAffectedHashes(RecordedAffectedEvidence(issue));

    internal static IssueEvidence? RecordedAffectedEvidence(OperationalIssue issue)
        => issue.TryReadVerificationEvidence(out var evidence) ? evidence : null;

    internal static string[]? KnownAffectedHashes(IssueEvidence? evidence)
    {
        if (evidence is not { AffectedTorrents: > 0 }) return null;
        var hashes = evidence.TorrentHashes ?? evidence.Files?.Select(file => file?.TorrentHash).ToArray();
        if (hashes == null || hashes.Any(string.IsNullOrWhiteSpace)) return null;
        var known = hashes.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return known.Length >= evidence.AffectedTorrents ? known : null;
    }

    internal static IssueEvidence MergeAffectedScope(IssueEvidence current, IEnumerable<IssueEvidence?> previous)
    {
        var earlier = previous.Select(evidence => (Evidence: evidence, Hashes: KnownAffectedHashes(evidence))).ToArray();
        if (earlier.Length == 0 || KnownAffectedHashes(current) is not { } latest) return current;
        if (earlier.Any(prior => prior.Hashes == null))
        {
            var incomplete = earlier.First(prior => prior.Hashes == null).Evidence;
            // Do not turn a later limited sample into proof of an earlier incomplete affected scope.
            return current with { AffectedTorrents = incomplete?.AffectedTorrents, Files = incomplete?.Files, TorrentHashes = incomplete?.TorrentHashes };
        }
        return current with { TorrentHashes = earlier.SelectMany(prior => prior.Hashes!).Concat(latest).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    // An issue group is only recovered when every recorded affected hash has its own proof.
    internal (DateTime Started, int Absent, int Excluded, int Verified)? VerifiedAffectedScope(OperationalIssue issue,
        Func<string, IReadOnlyList<TrackerHealthEvidence>, bool> verify)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var cache = new AutomationInventorySnapshot.ReadCache();
        if (KnownAffectedHashes(issue) is not { } hashes || CurrentInventory(issue.ClientInstance) is not { } inventory
            || inventory.Started.UtcDateTime <= issue.LastObserved || !HasObservedFullInventory(issue.ClientInstance, db, cache)
            || _inspectionFailures.GetValueOrDefault(issue.ClientInstance) != 0) return null;
        var started = inventory.Started;
        int absent = 0, excluded = 0, verified = 0;
        foreach (var batch in hashes.Chunk(64))
        {
            cache.ResetEntries();
            if (!inventory.Torrents.Prefetch(db, batch, cache)) return null;
            foreach (var hash in batch)
            {
                if (!inventory.Torrents.TryGetValue(db, hash, out var entry, cache)) { absent++; continue; }
                if (entry.Reserved) { excluded++; continue; }
                if (entry.AddedOn <= 0 || entry.Processing?.Inspection is not { } observation
                    || observation.AddedOn != entry.AddedOn || observation.At.UtcDateTime <= issue.LastObserved
                    || !verify(hash, observation.Trackers)) return null;
                verified++;
                if (observation.At < started) started = observation.At;
            }
        }
        return ReferenceEquals(inventory, CurrentInventory(issue.ClientInstance)) && _inspectionFailures.GetValueOrDefault(issue.ClientInstance) == 0
            ? (started.UtcDateTime, absent, excluded, verified) : null;
    }

    private static string IssueTrackerHost(string subject) => TrackerRules.Host(subject.Contains(':')
        && !subject.StartsWith('[') && !subject.Contains("://", StringComparison.Ordinal) ? $"[{subject}]" : subject);

    private bool MatchesIssueTracker(OperationalIssue issue, AutomationInventoryEntry entry, string host)
    {
        var subject = IssueTrackerHost(issue.SubjectId);
        if (host.Length == 0 || subject.Length == 0) return false;
        if (host == subject) return true;
        var torrent = new TorrentInfo { ClientInstanceId = issue.ClientInstance, Hash = entry.Hash, Category = entry.Category };
        return TrackerRules.ForTorrent(_config, torrent).Any(rule => TrackerRules.Host(rule.Uri) == subject
            && TrackerRules.HostMatches(host, subject));
    }

    internal static bool VerifiedCanonicalAccountingStandby(OperationalIssue issue,
        IReadOnlyList<TorrentTracker> observations, IEnumerable<TrackerConfig> rules)
        => VerifiedCanonicalAccountingStandby(issue, observations.Where(t => t.Tier >= 0)
            .Select(t => TrackerHealthEvidence.From(t)).ToArray(), rules);

    private static bool VerifiedCanonicalAccountingStandby(OperationalIssue issue,
        IReadOnlyList<TrackerHealthEvidence> observations, IEnumerable<TrackerConfig> rules)
    {
        if (issue.Code != "automation.tracker-accounting" || issue.SubjectType != "tracker") return false;
        var subject = IssueTrackerHost(issue.SubjectId);
        if (subject.Length == 0) return false;
        var canonical = rules.Where(rule => TrackerRules.Host(rule.Uri) == subject).ToArray();
        return canonical.Length > 0 && canonical.All(rule =>
        {
            var matching = observations.Where(tracker => TrackerRules.Matches(rule, tracker.Host)).ToArray();
            return matching.Any(tracker => tracker.Healthy && TrackerRules.HostMatches(tracker.Host, subject))
                && matching.All(tracker => tracker.Status is 1 or 2 && !tracker.HasMessage);
        });
    }

    internal (DateTime Started, string Resolution)? VerifiedTrackerRecovery(OperationalIssue issue,
        IReadOnlyList<OperationalIssueReport>? visibleReplacements = null)
    {
        var consolidated = false;
        var verifiedStandby = false;
        var proof = VerifiedAffectedScope(issue, (hash, observations) =>
        {
            if (CurrentInventory(issue.ClientInstance) is not { } inventory || !inventory.Torrents.TryGetValue(hash, out var entry)) return false;
            if (issue.Code == "automation.client-network" && visibleReplacements != null)
            {
                var real = observations.ToArray();
                var target = new TorrentInfo { ClientInstanceId = issue.ClientInstance, Hash = hash, Category = entry.Category };
                var scoped = TrackerRules.ForTorrent(_config, target).ToArray();
                bool Healthy(TrackerHealthEvidence t) => t.Healthy;
                foreach (var tracker in real)
                {
                    var host = tracker.Host;
                    if (host.Length == 0) return false;
                    if (Healthy(tracker)) continue;
                    var matching = scoped.Where(rule => TrackerRules.Matches(rule, host)).ToArray();
                    if (matching.Length > 0 && matching.All(rule => rule.Aliases.Count > 0
                        && real.Any(t => Healthy(t) && TrackerRules.Matches(rule, t.Host)))) continue;
                    // A distinct current failure may outlive the shared outage. Every failed announce
                    // must be replaced visibly for this exact client, hash and scoped tracker.
                    if (!TorrentTracker.IsFailureStatus(tracker.Status) && !tracker.HasMessage) return false;
                    if (!visibleReplacements.Any(report => report.SubjectType == "tracker"
                        && ClientIdentityQuery.Matches(report.ClientInstance, issue.ClientInstance)
                        && report.Evidence?.TorrentHashes?.Contains(hash, StringComparer.OrdinalIgnoreCase) == true
                        && (IssueTrackerHost(report.SubjectId) == host || matching.Any(rule => TrackerRules.Host(rule.Uri) == IssueTrackerHost(report.SubjectId))))) return false;
                    consolidated = true;
                }
                return real.Length > 0;
            }
            var trackers = observations.Where(t => issue.SubjectType != "tracker"
                || MatchesIssueTracker(issue, entry, t.Host)).ToArray();
            // Client-wide or tracker-group failures require all matching current trackers to work, not an unrelated alternate tracker.
            if (issue.SubjectType == "torrent") return trackers.Any(t => t.Healthy);
            if (trackers.Length > 0 && trackers.All(t => t.Healthy)) return true;
            if (issue.SubjectType != "tracker") return false;
            var torrent = new TorrentInfo { ClientInstanceId = issue.ClientInstance, Hash = hash, Category = entry.Category };
            var rules = TrackerRules.ForTorrent(_config, torrent).Where(rule => TrackerRules.Matches(rule, IssueTrackerHost(issue.SubjectId))).ToArray();
            if (VerifiedCanonicalAccountingStandby(issue, observations, rules))
            {
                verifiedStandby = true;
                return true;
            }
            // Only an explicit equivalent tracker rule can recover a different hostname. Unrelated alternates cannot.
            return rules.Length > 0 && rules.All(rule => rule.Aliases.Count > 0
                && observations.Any(t => t.Healthy && TrackerRules.Matches(rule, t.Host)));
        });
        if (proof is not { } result) return null;
        if (consolidated) return (result.Started, "Verified affected tracker disposition and consolidated remaining failures into visible tracker issues; HnR protection remains active");
        if (verifiedStandby) return (result.Started, "Verified a working configured canonical tracker where affected entries remain; any uncontacted matching endpoints remain unverified. Tracker-account clearance was not established; HnR protection remains active.");
        if (result.Excluded > 0) return (result.Started, "Verified affected tracker recovery, absence or explicit exclusion; HnR protection remains active");
        return (result.Verified > 0, result.Absent > 0) switch
        {
            (true, true) => (result.Started, "Verified tracker recovery and confirmed affected entry removal in the client"),
            (true, false) => (result.Started, "Verified a working tracker in the client"),
            (false, true) => (result.Started, "Confirmed affected entries are absent and no remaining issue was found in the client"),
            _ => null
        };
    }

    internal DateTimeOffset? UpcomingRecoveryStart(string client, TorrentInfo torrent, DateTimeOffset now)
    {
        if (torrent.IsAutomationExcluded() || CurrentInventory(client) is not { } inventory
            || !inventory.Torrents.TryGetValue(torrent.Hash, out var entry)) return null;
        return RecoveryStart(entry, torrent, now);
    }

    internal Dictionary<string, DateTimeOffset> UpcomingRecoveryStarts(TorrentarrDbContext db, string client,
        IEnumerable<TorrentInfo> torrents, DateTimeOffset now, CancellationToken ct)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (CurrentInventory(client) is not { } inventory) return result;
        var cache = new AutomationInventorySnapshot.ReadCache();
        foreach (var batch in torrents.Where(torrent => !torrent.IsAutomationExcluded()).Chunk(64))
        {
            cache.ResetEntries();
            if (!ReferenceEquals(inventory, CurrentInventory(client))
                || !inventory.Torrents.Prefetch(db, batch.Select(torrent => torrent.Hash), cache, ct)) break;
            foreach (var torrent in batch)
                if (inventory.Torrents.TryGetValue(db, torrent.Hash, out var entry, cache, ct)
                    && ReferenceEquals(inventory, CurrentInventory(client)) && RecoveryStart(entry, torrent, now) is { } deadline)
                    result[torrent.Hash] = deadline;
        }
        return result;
    }

    private static DateTimeOffset? RecoveryStart(AutomationInventoryEntry entry, TorrentInfo torrent, DateTimeOffset now)
    {
        if (entry.AddedOn != torrent.AddedOn || entry.Processing?.Inspection is not { } inspection || inspection.AddedOn != torrent.AddedOn
            || now < inspection.At || now - inspection.At > TimeSpan.FromMinutes(3)
            || entry.Processing?.Protection is not { } decisions) return null;
        return decisions.Where(d => d.State != "eligible" && d.Deadline > now && d.LatestRecoveryStart <= now.AddHours(24))
            .Min(d => d.LatestRecoveryStart);
    }

    private long _inspectionRevision = -1;
    private long _inspectionSweep;
    private long _appliedRevision;

    // A confirmed request awaiting its normal verification window is progress, not an issue.
    private static bool IsAcceptedRecheckInProgress(RecoveryIncident state, DateTimeOffset now)
        => state.Stage is "requested" or "checking" && state.DispatchConfirmed == true && !state.DispatchPending
            && state.Attempts > 0 && Guid.TryParseExact(state.DispatchToken, "N", out _)
            && state.RequestedAt is { } requested && state.DispatchStartedAt is { } dispatched
            && state.RequestExpiresAt is { } deadline && requested <= dispatched && dispatched <= now
            && dispatched < deadline && now <= deadline && (state.LastObserved == null || state.LastObserved <= now)
            && state.CompletedAt == null && state.FailureSince == null && state.HealthySince == null
            && (state.Stage == "checking" ? state.FullCheckObserved && state.CheckingAt.HasValue
                : !state.FullCheckObserved && state.CheckingAt == null);

    private (TorrentInfo Torrent, DateTimeOffset Started)? CurrentRecoveryObservation(TorrentarrDbContext db, string clientId, string hash,
        AutomationInventorySnapshot.ReadCache? cache = null)
    {
        cache ??= new AutomationInventorySnapshot.ReadCache();
        if (!_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || _inspectionFailures.GetValueOrDefault(clientId) != 0 || !HasObservedFullInventory(clientId, db, cache)
            || CurrentInventory(clientId) is not { } inventory || !inventory.Torrents.TryGetValue(db, hash, out var entry, cache)
            || !_lastInspection.TryGetValue(clientId, out var completed)
            || CompletedInventoryStartedAt(clientId, completed, db, cache) != inventory.Started
            || entry.NativeObservationStartedAt is not { } started || started < inventory.Started || started > completed
            || CurrentPartialRisk(clientId + "|" + hash, db, cache) != null) return null;
        var torrent = new TorrentInfo
        {
            ClientInstanceId = clientId,
            Hash = entry.Hash,
            AddedOn = entry.AddedOn,
            Name = entry.Hash,
            Category = entry.Category,
            State = entry.State,
            Tags = entry.Tags,
            EndpointBinding = entry.EndpointBinding,
            Progress = entry.Progress,
            ReportedHasMetadata = entry.HasMetadata,
            NativeObservationStartedAt = started
        };
        if (entry.AmountLeft.HasValue) torrent.AmountLeft = entry.AmountLeft.Value;
        return TorrentLibraryIdentity.IsBound(torrent) && !torrent.IsAutomationExcluded()
            && ReferenceEquals(inventory, CurrentInventory(clientId))
            && CompletedInventoryStartedAt(clientId, completed, db, cache) == inventory.Started ? (torrent, inventory.Started) : null;
    }

    private DateTimeOffset? RecoveryPauseDeferredAt(TorrentarrDbContext db, string client, string hash,
        MaintenanceOperation operation, RecoveryIncident state, DateTimeOffset now, AutomationInventorySnapshot.ReadCache cache)
    {
        if (operation != MaintenanceOperation.RepairPaused || state.Stage != "unconfirmed" || state.DispatchPending
            || state.FailureSince != null || _config.GetTorrentClient(client) is not { Disabled: false, AutoResume: true }
            || !_config.IsOperationCurrent() || ConfigMutationGuard.IsRenamePending()
            || _inspectionFailures.GetValueOrDefault(client) != 0 || CurrentInventory(client) is not { } inventory
            || !inventory.Torrents.TryGetValue(db, hash, out var entry, cache) || entry.NativeObservationStartedAt is not { } observed
            || observed < inventory.Started || observed > now || now - observed > TimeSpan.FromMinutes(6)
            || MaintenanceRecovery.EvidenceWatermark(state) > observed || entry.AddedOn != state.AddedOn
            || entry.EndpointBinding != state.EndpointBinding || entry.Excluded || entry.Reserved
            || !TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(entry.State)
            || entry.Progress is not (>= 0 and < 1) || entry.AmountLeft is not > 0) return null;
        // Presentation does not require the unrelated tracker sweep to finish. Issue resolution still requires
        // a complete verified inventory in OperationalIssueMonitor, and the recovery receipt stays intact.
        var torrent = new TorrentInfo
        {
            ClientInstanceId = client,
            Hash = entry.Hash,
            AddedOn = entry.AddedOn,
            EndpointBinding = entry.EndpointBinding,
            State = entry.State,
            Tags = entry.Tags
        };
        if (!TorrentLibraryIdentity.IsBound(torrent) || torrent.IsAutomationExcluded()) return null;
        try
        {
            var pause = FreeSpacePauseGuard.Read(db, torrent);
            return pause.Owned && pause.PauseObserved && ReferenceEquals(inventory, CurrentInventory(client)) ? inventory.Started : null;
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or InvalidDataException) { return null; }
    }

    private static DateTimeOffset? HealthyResetUntil(RecoveryIncident state, ErrorRecoveryConfig cfg, TorrentInfo torrent,
        DateTimeOffset inventoryStarted, DateTimeOffset now)
    {
        // Presentation only. The accepted command may have completed between observations, but
        // only the existing uninterrupted healthy-observation reset may retire its durable claim.
        if (state.Stage != "unconfirmed" || state.DispatchConfirmed != true || state.DispatchPending || state.Attempts <= 0
            || !Guid.TryParseExact(state.DispatchToken, "N", out _) || state.AddedOn != torrent.AddedOn
            || state.EndpointBinding != torrent.EndpointBinding || !TorrentLibraryIdentity.IsBound(torrent)
            || state.AddedOn is <= 0 or > 253402300799 || state.FullCheckObserved || state.CheckingAt != null
            || state.CompletedAt != null || state.FailureSince != null || cfg.HealthyResetMinutes <= 0
            || state.RequestedAt is not { } requested || state.DispatchStartedAt is not { } dispatched
            || state.RequestExpiresAt is not { } deadline || state.HealthySince is not { } healthy || state.LastObserved is not { } last
            || requested < DateTimeOffset.FromUnixTimeSeconds(state.AddedOn) || requested > dispatched || dispatched >= deadline
            || deadline >= healthy || healthy > last || last > now || inventoryStarted > last
            || last != torrent.NativeObservationStartedAt
            || now - inventoryStarted > TimeSpan.FromMinutes(6) || now - last > TimeSpan.FromMinutes(6)
            || torrent.Progress != 1 || torrent.ObservedAmountLeft != 0 || torrent.ReportedHasMetadata == false
            || torrent.State?.ToLowerInvariant() is not ("uploading" or "stalledup" or "queuedup" or "forcedup")
            || MaintenanceRecovery.IsErrorState(torrent, cfg)) return null;
        try
        {
            var reset = healthy.AddMinutes(cfg.HealthyResetMinutes);
            return now < reset ? reset : null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal void DescribeHealthyRecoveryProgress(TorrentarrDbContext db, IReadOnlyList<OperationalIssue> items, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!db.Database.IsRelational() || !items.Any(i => i.ResolvedAt == null && i.Code == "automation.recovery")) return;
        var budget = System.Diagnostics.Stopwatch.StartNew();
        var previousTimeout = db.Database.GetCommandTimeout();
        try
        {
            db.Database.SetCommandTimeout(1);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                // Soft admission budget: reserve one second for SQLite busy retries; a synchronous storage stall may outlast it.
                if (budget.Elapsed > TimeSpan.FromSeconds(1)) break;
                item.RepairProgress = VerifiedHealthyRecoveryProgress(db, item, now, budget, ct) ?? item.RepairProgress;
            }
        }
        finally { db.Database.SetCommandTimeout(previousTimeout); }
    }

    private OperationalRepairProgress? VerifiedHealthyRecoveryProgress(TorrentarrDbContext db, OperationalIssue issue, DateTimeOffset now,
        System.Diagnostics.Stopwatch budget, CancellationToken ct)
    {
        if (issue.ResolvedAt != null || issue.Code != "automation.recovery" || issue.SubjectType != "torrent"
            || !issue.TryReadVerificationEvidence(out var evidence) || evidence?.Operations is not { Length: > 0 } operations
            || operations.Any(operation => operation is not ("ErrorRecovery" or "RepairPaused"))
            || CurrentRecoveryObservation(db, issue.ClientInstance, issue.SubjectId) is not { } observation
            || _config.GetTorrentClient(issue.ClientInstance) is not { Disabled: false } cfg) return null;
        try
        {
            using var recovery = SqliteFailureLogging.EnterRecovery("healthy recovery progress display");
            var proofs = new List<(DateTimeOffset Observed, DateTimeOffset Reset)>();
            foreach (var operation in new[] { "ErrorRecovery", "RepairPaused" })
            {
                ct.ThrowIfCancellationRequested();
                if (budget.Elapsed > TimeSpan.FromSeconds(1)) return null;
                var state = MaintenanceRecovery.Read(db, observation.Torrent, operation);
                ct.ThrowIfCancellationRequested();
                if (budget.Elapsed > TimeSpan.FromSeconds(2)) return null;
                if (!operations.Contains(operation, StringComparer.Ordinal) && state.Stage == "new") continue;
                if (HealthyResetUntil(state, cfg.Maintenance.ErrorRecovery, observation.Torrent, observation.Started, now) is not { } reset
                    || state.RequestExpiresAt is not { } deadline || issue.LastObserved < deadline.UtcDateTime
                    || state.LastObserved is not { } last || last.UtcDateTime <= issue.LastObserved) return null;
                proofs.Add((last, reset));
            }
            return proofs.Count > 0 && CurrentRecoveryObservation(db, issue.ClientInstance, issue.SubjectId) is { } current
                && current.Started == observation.Started && current.Torrent.AddedOn == observation.Torrent.AddedOn
                && current.Torrent.EndpointBinding == observation.Torrent.EndpointBinding
                && current.Torrent.NativeObservationStartedAt == observation.Torrent.NativeObservationStartedAt
                ? new("waiting", proofs.Min(proof => proof.Observed), proofs.Max(proof => proof.Reset)) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Newtonsoft.Json.JsonException
            or Microsoft.Data.Sqlite.SqliteException or ConfigurationBusyException)
        { ct.ThrowIfCancellationRequested(); return null; }
    }

    public TorrentAutomationStatus GetStatus() => GetStatus(includeProtectionSummary: true);

    public Task<TorrentAutomationStatus> GetStatusAsync(CancellationToken ct) => HydrateStatusAsync(GetStatus(), ct);

    internal async Task<TorrentAutomationStatus> HydrateStatusAsync(TorrentAutomationStatus status, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var reader = scope.ServiceProvider.GetService<TorrentStatisticsSnapshots>();
        var protection = status.Protection;
        foreach (var item in protection)
        {
            item.TorrentName = item.TorrentHash;
            item.ObservedSeedSeconds = item.RemainingSeedSeconds = -1;
            item.EstimatedLocalClearance = item.EstimatedCompletion = null;
        }
        var clients = protection.Select(item => item.ClientInstanceId)
            .Concat(status.TrackerIssues.Select(item => item.ClientInstanceId))
            .Concat(status.Recovery.Select(item => item.ClientInstanceId)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var client in clients)
        {
            if (reader == null || _registry.GetClient(client) is not { } native
                || CurrentInventory(client) is not { } inventory) continue;
            var fresh = await reader.GetAsync(client, _config, native, ct);
            if (fresh.ObservedAt == null || !ReferenceEquals(inventory, CurrentInventory(client))) continue;
            var byHash = fresh.Torrents.ToLookup(torrent => torrent.Hash, StringComparer.OrdinalIgnoreCase);
            var cache = new AutomationInventorySnapshot.ReadCache();
            var items = protection.Where(item => item.ClientInstanceId.Equals(client, StringComparison.OrdinalIgnoreCase))
                .ToLookup(item => item.TorrentHash, StringComparer.OrdinalIgnoreCase);
            var trackers = status.TrackerIssues.Select((item, index) => (item, index))
                .Where(pair => pair.item.ClientInstanceId.Equals(client, StringComparison.OrdinalIgnoreCase))
                .ToLookup(pair => pair.item.TorrentHash, StringComparer.OrdinalIgnoreCase);
            var recovery = status.Recovery.Where(item => item.ClientInstanceId.Equals(client, StringComparison.OrdinalIgnoreCase))
                .ToLookup(item => item.TorrentHash, StringComparer.OrdinalIgnoreCase);
            var hashes = items.Select(group => group.Key).Concat(trackers.Select(group => group.Key))
                .Concat(recovery.Select(group => group.Key)).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var batch in hashes.Chunk(64))
            {
                cache.ResetEntries();
                if (!inventory.Torrents.Prefetch(db, batch, cache, ct)) break;
                foreach (var hash in batch)
                {
                    if (byHash[hash].ToArray() is not [var torrent]
                        || ObservedIdentity(db, client, hash, cache, ct) is not { } entry
                        || entry.AddedOn != torrent.AddedOn || entry.EndpointBinding != torrent.EndpointBinding) continue;
                    foreach (var item in items[hash])
                    {
                        if (item.VerifiedAddedOn != torrent.AddedOn || item.VerifiedEndpointBinding != torrent.EndpointBinding) continue;
                        item.TorrentName = torrent.Name;
                        item.ObservedSeedSeconds = torrent.SeedingTime >= 0 ? torrent.SeedingTime : -1;
                        if (item.RequiredSeedSeconds >= 0 && torrent.SeedingTime >= 0)
                        {
                            item.RemainingSeedSeconds = Math.Max(0, item.RequiredSeedSeconds - torrent.SeedingTime);
                            if (item.RatioClearsTimeAt is { } ratio && torrent.Progress == 1
                                && double.IsFinite(torrent.Ratio) && torrent.Ratio >= ratio) item.RemainingSeedSeconds = 0;
                        }
                        if (item.SeedingInProgress && item.RemainingSeedSeconds >= 0
                            && item.ClearanceGraceSeconds is { } grace && TrackerProtectionEvaluator.IsActivelySeeding(torrent, fresh.ObservedAt.Value))
                            item.EstimatedLocalClearance = fresh.ObservedAt.Value.AddSeconds(item.RemainingSeedSeconds + grace);
                        if (item.LatestCompletion.HasValue && torrent.Progress < 1
                            && torrent.Eta > 0 && torrent.Eta < TimeSpan.FromDays(36500).TotalSeconds)
                            item.EstimatedCompletion = fresh.ObservedAt.Value.AddSeconds(torrent.Eta);
                    }
                    foreach (var (item, index) in trackers[hash])
                        if (item.AddedOn == torrent.AddedOn && HasCurrentTrackerIssueObservation(item, db, cache))
                            status.TrackerIssues[index] = item with { TorrentName = torrent.Name };
                    foreach (var item in recovery[hash])
                        if (item.VerifiedAddedOn == torrent.AddedOn && item.VerifiedEndpointBinding == torrent.EndpointBinding)
                            item.TorrentName = torrent.Name;
                }
            }
        }
        return status;
    }

    internal TorrentAutomationStatus GetStatus(bool includeProtectionSummary)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        using var inventoryScope = _scopes.CreateScope();
        var inventoryDb = inventoryScope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
        var inventoryCache = new AutomationInventorySnapshot.ReadCache();
        // Old ledger rows are useful recovery evidence, but only a verified current incarnation
        // belongs in the active issue count. A missing observation is not proof of recovery.
        const string unverified = " Awaiting verification against the current torrent inventory and observations.";
        var clients = _config.GetAllTorrentClients();
        string CanonicalClientId(string id) => clients.Keys.FirstOrDefault(key => key.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? id;
        var unreadable = new List<UnreadableAutomationEvidence>();
        const string unreadableReason = "Saved automation evidence is unreadable. Previous evidence is retained; inspect the maintenance database before retrying.";
        static bool HasLedgerKeyScope(string[] parts, string code)
            => (parts.Length == 3 || code == "automation.recovery" && parts.Length == 4
                    && parts[2].StartsWith("endpoint:", StringComparison.Ordinal))
                && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]);
        void RecordUnreadable(string[] parts, string code, MaintenanceOperation? operation = null)
        {
            if (!HasLedgerKeyScope(parts, code))
            {
                _logger.LogDebug("Unreadable automation evidence has an unrecognized key format for {Code}", code);
                return;
            }
            var client = CanonicalClientId(parts[0]);
            if (clients.GetValueOrDefault(client) is not { Disabled: false }) return;
            if (parts.Length == 4 && CurrentInventory(client) is { } inventory && inventory.Torrents.TryGetValue(inventoryDb, parts[1], out var entry, inventoryCache)
                && MaintenanceRecovery.KnownDifferentEndpoints(entry.EndpointBinding, parts[2]["endpoint:".Length..])
                && ReferenceEquals(inventory, CurrentInventory(client))) return;
            var evidence = new UnreadableAutomationEvidence(client, parts[1], code, operation);
            if (!unreadable.Contains(evidence)) unreadable.Add(evidence);
        }
        static T? ReadLedger<T>(string data) where T : class
        {
            try { return Newtonsoft.Json.JsonConvert.DeserializeObject<T>(data); }
            catch (Newtonsoft.Json.JsonException) { return null; }
        }
        bool? CurrentIdentity(string client, string hash, long addedOn, DateTimeOffset? observedAt, bool requireEndpoint = false, string? endpoint = null)
        {
            if (clients.GetValueOrDefault(client) is not { Disabled: false }) return false;
            var clientId = CanonicalClientId(client);
            if (CurrentInventory(clientId) is not { } inventory || _inspectionFailures.GetValueOrDefault(clientId) > 0) return null;
            if (!inventory.Torrents.TryGetValue(inventoryDb, hash, out var torrent, inventoryCache))
                return !ReferenceEquals(inventory, CurrentInventory(clientId)) || observedAt > inventory.Started ? null : false;
            if (!ReferenceEquals(inventory, CurrentInventory(clientId))) return null;
            if (requireEndpoint && torrent.EndpointBinding != endpoint)
            {
                if (MaintenanceRecovery.KnownDifferentEndpoints(torrent.EndpointBinding, endpoint)) return observedAt > inventory.Started ? null : false;
                if (!QueueReceiptEndpointScope.Known(torrent.EndpointBinding) || !QueueReceiptEndpointScope.Known(endpoint)) return null;
            }
            if (torrent.AddedOn <= 0 || addedOn <= 0) return null;
            if (torrent.AddedOn != addedOn) return observedAt > inventory.Started ? null : false;
            return !requireEndpoint || QueueReceiptEndpointScope.Known(torrent.EndpointBinding) && QueueReceiptEndpointScope.Known(endpoint) ? true : null;
        }
        static string RecoveryScope(string[] parts, MaintenanceOperation operation) => MaintenancePersistence.Key(parts[0], parts[1], operation.ToString());
        var persistedRecoveryRows = db.MaintenanceState.AsNoTracking().Where(s => s.Key.EndsWith("|recovery:ErrorRecovery") || s.Key.EndsWith("|recovery:RepairPaused"));
        // Both existing suffixes imply this predicate; it enables the SQLite partial recovery index.
        if (db.Database.IsSqlite()) persistedRecoveryRows = persistedRecoveryRows.Where(s => s.Key.ToLower().Contains("|recovery:"));
        var parsedRecoveryRows = persistedRecoveryRows.AsEnumerable()
            .Select(s => (Parts: s.Key.Split('|'), Operation: s.Key.EndsWith("|recovery:RepairPaused", StringComparison.Ordinal)
                ? MaintenanceOperation.RepairPaused : MaintenanceOperation.ErrorRecovery, State: ReadLedger<RecoveryIncident>(s.Data)))
            .Where(s =>
            {
                if (HasLedgerKeyScope(s.Parts, "automation.recovery") && s.State is { Reason: not null, Stage: not null, TorrentName: not null }
                    && (s.Parts.Length == 3 ? !MaintenanceRecovery.MalformedEndpointBinding(s.State.EndpointBinding)
                        : QueueReceiptEndpointScope.Known(s.State.EndpointBinding) && s.State.EndpointBinding == s.Parts[2]["endpoint:".Length..])) return true;
                RecordUnreadable(s.Parts, "automation.recovery", s.Operation); return false;
            }).ToList();
        var unreadableRecovery = unreadable.Where(evidence => evidence.Code == "automation.recovery" && evidence.Operation.HasValue)
            .Select(evidence => MaintenancePersistence.Key(evidence.ClientInstanceId, evidence.TorrentHash, evidence.Operation!.Value.ToString())).ToHashSet(StringComparer.Ordinal);
        var recoveryRows = parsedRecoveryRows.Select(s =>
        {
            var state = MaintenanceRecovery.HoldUnprovenCheck(s.State!);
            var identity = CurrentIdentity(s.Parts[0], s.Parts[1], state.AddedOn, MaintenanceRecovery.EvidenceWatermark(state), true, state.EndpointBinding);
            return (s.Parts, s.Operation, State: state,
                Identity: identity == true && unreadableRecovery.Contains(RecoveryScope(s.Parts, s.Operation)) ? null : identity);
        }).ToList();
        var verifiedRecovery = recoveryRows.Where(s => s.Parts.Length > 3 && s.Identity == true)
            .Select(s => RecoveryScope(s.Parts, s.Operation)).ToHashSet(StringComparer.Ordinal);
        // Collect description failures before evaluating healthy sibling flags; database row order is not evidence.
        var describedRecovery = recoveryRows
            .Where(s => !IsExcluded(s.Parts[0], s.Parts[1], inventoryDb, inventoryCache) && (s.State.Stage != "new" || s.State.Reason.Length > 0)
                && (s.Parts.Length > 3 || !verifiedRecovery.Contains(RecoveryScope(s.Parts, s.Operation))))
            .Where(s => s.Identity != false)
            .Select(s =>
            {
                string? reason;
                var now = Clock.GetUtcNow();
                try
                {
                    reason = MaintenanceRecovery.DescribeRecovery(s.State,
                        _config.GetTorrentClient(s.Parts[0])?.Maintenance.ErrorRecovery ?? new ErrorRecoveryConfig(), now);
                }
                catch (ArgumentOutOfRangeException) // A saved timestamp may parse but overflow the recovery window.
                {
                    RecordUnreadable(s.Parts, "automation.recovery", s.Operation); reason = null;
                }
                return (Row: s, Reason: reason, Now: now);
            }).ToList();
        var recovery = describedRecovery.Where(item => item.Reason != null).Select(item =>
            {
                var s = item.Row;
                var now = item.Now;
                var clientId = CanonicalClientId(s.Parts[0]);
                var healthyReset = s.Identity == true && s.State.Stage == "unconfirmed"
                    && CurrentRecoveryObservation(inventoryDb, clientId, s.Parts[1], inventoryCache) is { } observation
                    && !unreadable.Any(e => e.Code == "automation.recovery" && e.ClientInstanceId.Equals(clientId, StringComparison.OrdinalIgnoreCase)
                        && e.TorrentHash.Equals(s.Parts[1], StringComparison.OrdinalIgnoreCase))
                    && _config.GetTorrentClient(clientId) is { Disabled: false } cfg
                    && HealthyResetUntil(s.State, cfg.Maintenance.ErrorRecovery, observation.Torrent, observation.Started, now).HasValue;
                var deferredByFreeSpace = s.Identity == true && !unreadable.Any(e => e.Code == "automation.recovery"
                    && e.ClientInstanceId.Equals(clientId, StringComparison.OrdinalIgnoreCase)
                    && e.TorrentHash.Equals(s.Parts[1], StringComparison.OrdinalIgnoreCase))
                    ? RecoveryPauseDeferredAt(inventoryDb, clientId, s.Parts[1], s.Operation, s.State, now, inventoryCache) : null;
                return new MaintenanceRecoveryStatus
                {
                    ClientInstanceId = clientId,
                    TorrentHash = s.Parts[1],
                    TorrentName = s.State.TorrentName,
                    VerifiedAddedOn = s.Identity == true ? s.State.AddedOn : null,
                    VerifiedEndpointBinding = s.Identity == true ? s.State.EndpointBinding : null,
                    Stage = s.State.Stage,
                    Attempts = s.State.Attempts,
                    RequiresAttention = s.Identity == true && !IsAcceptedRecheckInProgress(s.State, now) && !healthyReset && deferredByFreeSpace == null,
                    DeferredByFreeSpaceAt = deferredByFreeSpace,
                    FailureSince = s.State.FailureSince,
                    Operation = s.Operation,
                    Reason = item.Reason + $" Last observation: {s.State.LastObserved:O}." + (s.Identity == null ? unverified : "")
                        + (deferredByFreeSpace.HasValue ? " Free-space protection owns the pause; recovery evidence is retained until normal processing can resume." : "")
                };
            }).ToList();
        var trackerIssues = db.MaintenanceState.AsNoTracking().Where(s => s.Key.EndsWith("|tracker-issue")).AsEnumerable()
            .Select(s => (Parts: s.Key.Split('|'), Issue: ReadLedger<TorrentAutomationIssue>(s.Data)))
            .Where(s =>
            {
                if (HasLedgerKeyScope(s.Parts, "automation.tracker") && s.Issue is { ClientInstanceId: not null, TorrentHash: not null, TorrentName: not null, Reason: not null }
                    && s.Issue.ClientInstanceId.Equals(s.Parts[0], StringComparison.OrdinalIgnoreCase)
                    && s.Issue.TorrentHash.Equals(s.Parts[1], StringComparison.OrdinalIgnoreCase)) return true;
                RecordUnreadable(s.Parts, "automation.tracker"); return false;
            })
            .Select(s => s.Issue! with { ClientInstanceId = CanonicalClientId(s.Issue!.ClientInstanceId) })
            .Where(s => !s.Cleared && !IsExcluded(s.ClientInstanceId, s.TorrentHash, inventoryDb, inventoryCache))
            .Select(s => (Issue: s, Identity: CurrentIdentity(s.ClientInstanceId, s.TorrentHash, s.AddedOn, s.ObservedAt)))
            .Where(s => s.Identity != false)
            .Select(s => s.Identity == true && HasCurrentTrackerIssueObservation(s.Issue, inventoryDb, inventoryCache)
                ? s.Issue : s.Issue with { RequiresAttention = false, Reason = s.Issue.Reason + unverified }).ToList();
        foreach (var row in db.MaintenanceState.AsNoTracking().Where(s => s.Key.EndsWith("|tracker-registration")))
            if (ReadLedger<RegistrationObservation>(row.Data) is not { TrackerKey: not null })
                RecordUnreadable(row.Key.Split('|'), "automation.tracker-registration");
        foreach (var evidence in unreadable)
        {
            if (evidence.Code == "automation.tracker")
                trackerIssues.Add(new(evidence.ClientInstanceId, evidence.TorrentHash, "", unreadableReason, 0) { RequiresAttention = false });
            else if (evidence.Code == "automation.recovery") recovery.Add(new()
            {
                ClientInstanceId = evidence.ClientInstanceId,
                TorrentHash = evidence.TorrentHash,
                Operation = evidence.Operation ?? MaintenanceOperation.ErrorRecovery,
                Stage = "evidence-unavailable",
                Reason = unreadableReason,
                RequiresAttention = false
            });
        }
        var protection = new List<ProtectionDecision>();
        foreach (var client in clients.Keys)
        {
            if (CurrentInventory(client) is not { } inventory) continue;
            foreach (var batch in inventory.Torrents.ProtectionHashes(inventoryDb, inventoryCache).Chunk(64))
            {
                inventoryCache.ResetEntries();
                if (!inventory.Torrents.Prefetch(inventoryDb, batch, inventoryCache)) break;
                foreach (var hash in batch)
                {
                    if (!inventory.Torrents.TryGetValue(inventoryDb, hash, out var entry, inventoryCache)
                        || !ReferenceEquals(inventory, CurrentInventory(client))) continue;
                    var processing = entry.Processing;
                    var verified = processing?.Inspection is { } tracker && tracker.AddedOn == entry.AddedOn
                        ? processing.Protection ?? [] : [];
                    var decisions = processing?.Partial is { } partial && SameRiskTarget(partial, entry)
                        ? MergeRisks(partial.Decisions, verified) : verified;
                    foreach (var decision in decisions)
                    {
                        if (!includeProtectionSummary) { protection.Add(decision); continue; }
                        var presentation = decision.Copy();
                        presentation.VerifiedAddedOn = entry.AddedOn;
                        presentation.VerifiedEndpointBinding = entry.EndpointBinding;
                        protection.Add(presentation);
                    }
                }
            }
        }
        var protectionIssues = includeProtectionSummary ? OperationalIssueMonitor.TrackerAccountingIssues(protection)
            .Concat(OperationalIssueMonitor.ProtectionIssues(protection))
            .Select(r => new ProtectionIssueSummary(r.ClientInstance, r.Code, r.SubjectId, r.Title, r.Evidence?.AffectedTorrents ?? 1)).ToList() : null;
        return new()
        {
            ProtectionIssues = protectionIssues,
            UnreadableEvidence = unreadable,
            TrackerIssues = trackerIssues,
            Protection = protection,
            Recovery = recovery,
            Inspections = _config.GetAllTorrentClients().Keys.Select(id =>
            {
                var current = CurrentInspectionSource(id);
                var cacheUnavailable = current && _registry.GetClient(id) is { } client && CurrentCacheUnavailable(id, client);
                return new MaintenanceInspectionStatus
                {
                    ClientInstanceId = id,
                    LastSucceededAt = current && CurrentInventory(id) != null && _lastInspection.TryGetValue(id, out var at) ? at : null,
                    NextAttempt = current && _nextInspection.TryGetValue(id, out var next) ? next : null,
                    ConsecutiveFailures = current ? Math.Max(_inspectionFailures.GetValueOrDefault(id), cacheUnavailable ? 1 : 0) : 0,
                    LastError = current ? _inspectionErrors.GetValueOrDefault(id) ?? (cacheUnavailable ? InventoryCacheUnavailable : null) : null
                };
            }).ToList()
        };
    }

    internal TimeSpan InspectionBudget { get; set; } = TimeSpan.FromSeconds(55);

    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await InspectProtectionAsync(ct); reloader?.Acknowledge("torrent-protection", _appliedRevision); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Protection inspection failed; protection remains conservative"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), Clock, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private const string InventoryCacheUnavailable = "The latest protection inventory could not be cached or read; a fresh inspection will retry.";

    private bool CurrentCacheUnavailable(string id, ITorrentClient client)
        => _lastInventory.TryGetValue(id, out var observation) && observation.Revision == _config.LatestRevision
            && ReferenceEquals(observation.Client, client) && !observation.Torrents.IsAvailable;

    private void ScheduleCacheRetry(string id)
    {
        if (_inspectionErrors.ContainsKey(id)) return;
        _inspectionFailures.AddOrUpdate(id, 1, (_, failures) => Math.Min(6, failures + 1));
        _inspectionErrors[id] = InventoryCacheUnavailable;
        var retry = Clock.GetUtcNow().AddMinutes(1);
        _nextInspection.AddOrUpdate(id, retry, (_, previous) => previous < retry ? previous : retry);
        _nextFullInspection.AddOrUpdate(id, retry, (_, previous) => previous < retry ? previous : retry);
    }

    private bool _inventoryPrunePending;

    internal async Task InspectProtectionAsync(CancellationToken ct)
    {
        using var configuration = _config.BeginOperation();
        using var processing = ConfigMutationGuard.EnterProcessing();
        var revisionChanged = _inspectionRevision != _config.Revision;
        if (revisionChanged)
        {
            _nextInspection.Clear(); _nextFullInspection.Clear();
            _lastInventory.Clear(); _observedFullInventory.Clear();
            _lastInspection.Clear(); _inspectionFailures.Clear(); _inspectionErrors.Clear(); _inspectionSources.Clear();
            _inspectionRevision = _config.Revision;
            _inventoryPrunePending = true;
        }
        await Task.WhenAll(_config.GetAllTorrentClients().Select(async configuredClient =>
        {
            var (id, cfg) = configuredClient;
            var client = _registry.GetClient(id);
            if (_inspectionSources.TryGetValue(id, out var previousSource) && client != null && !ReferenceEquals(previousSource.Client, client))
            {
                _inspectionSources.TryRemove(id, out _);
                _lastInventory.TryRemove(id, out _);
                _nextInspection.TryRemove(id, out _);
                _nextFullInspection.TryRemove(id, out _);
                _lastInspection.TryRemove(id, out _);
                _inspectionFailures.TryRemove(id, out _);
                _inspectionErrors.TryRemove(id, out _);
                _observedFullInventory.TryRemove(id, out _);
            }
            if (client != null && CurrentCacheUnavailable(id, client)) ScheduleCacheRetry(id);
            if (cfg.Disabled || _nextInspection.GetValueOrDefault(id) > Clock.GetUtcNow())
            {
                _logger.LogTrace("Protection inspection deferred for {ClientInstance}: disabled={Disabled}; connected={Connected}; nextAttempt={NextAttempt:O}", id, cfg.Disabled, client != null, _nextInspection.GetValueOrDefault(id));
                return;
            }
            ct.ThrowIfCancellationRequested();
            // No session yet (including during startup) says nothing about persisted torrent evidence.
            if (client == null) return;
            _inspectionSources[id] = (_config.Revision, client);
            using var inspectionScope = _logger.BeginScope(new Dictionary<string, object> { ["Operation"] = "ProtectionInspection", ["ClientInstance"] = id, ["CycleId"] = Guid.NewGuid().ToString("N") });
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            _logger.LogInformation("Protection inspection started for {ClientInstance}", id);
            var inspectionStarted = Clock.GetUtcNow();
            using var deadline = new CancellationTokenSource(InspectionBudget, Clock);
            using var inspection = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var completed = 0;
            using var scope = _scopes.CreateScope();
            TorrentarrDbContext? db = null;
            InventoryObservation? published = null;
            List<TorrentInfo>? inventory = null;
            Action? reportCompleted = null;
            void RecordCoverage()
            {
                if (inventory != null && !HasObservedFullInventory(id) && inventory.All(t =>
                {
                    return published is { } current && current.Torrents.TryGetValue(t.Hash, out var entry) && entry.Processing?.Inspection is { } observed
                        && observed.AddedOn == t.AddedOn && entry.Processing.Protection != null && entry.Processing.Partial == null;
                })) _observedFullInventory.TryAdd(id, 0);
            }
            try
            {
                db = scope.ServiceProvider.GetRequiredService<TorrentarrDbContext>();
                var seeding = scope.ServiceProvider.GetRequiredService<ISeedingService>() as SeedingService;
                var urgent = false;
                var trackerRetries = 0;
                var full = _nextFullInspection.GetValueOrDefault(id) <= Clock.GetUtcNow();
                var inspectionCt = inspection.Token;
                inspectionCt.ThrowIfCancellationRequested();
                var torrents = inventory = await AutomationInventoryObservation.ReadAsync(db, _config, id, client, null,
                    Clock, inspectionCt, _logger, issues);
                try
                {
                    using var recovery = SqliteFailureLogging.EnterRecovery("native duplicate discovery observation");
                    await NativeDuplicateRetirement.StageAsync(db, _config, _registry, client, id, torrents, inspectionCt);
                }
                catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException)
                { _logger.LogDebug("Native duplicate discovery deferred ({ErrorType}); no record removal authorized.", ex.GetType().Name); }
                if (full)
                {
                    try
                    {
                        using var recovery = SqliteFailureLogging.EnterRecovery("shared storage discovery observation");
                        await SharedStorageGuard.ScheduleNativeSuspectsAsync(db, _config, _registry, client, id, torrents,
                            torrents.FirstOrDefault()?.NativeObservationStartedAt?.UtcDateTime ?? Clock.GetUtcNow().UtcDateTime, inspectionCt);
                    }
                    catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug("Shared storage discovery deferred ({ErrorType}); direct actions still require inspection", ex.GetType().Name);
                    }
                }
                try
                {
                    using var recovery = SqliteFailureLogging.EnterRecovery("import payload check observation");
                    await ArrImportService.ObservePayloadChecksAsync(db, _config, id, torrents,
                        torrents.FirstOrDefault()?.NativeObservationStartedAt ?? Clock.GetUtcNow(), inspectionCt, _logger);
                    await NativeAliasRecovery.ObserveChecksAsync(db, _config, _registry, id, torrents,
                        torrents.FirstOrDefault()?.NativeObservationStartedAt ?? Clock.GetUtcNow(), _logger, inspectionCt);
                }
                catch (Exception ex) when (ex is IOException or System.Data.Common.DbException or UnauthorizedAccessException)
                { _logger.LogDebug("Import payload check observation deferred ({ErrorType}); protection inspection continues", ex.GetType().Name); }
                var snapshot = new AutomationInventorySnapshot(id, _scopes);
                var previousInventory = CurrentInventory(id);
                var previousReadCache = new AutomationInventorySnapshot.ReadCache();
                foreach (var batch in torrents.Chunk(64))
                {
                    previousReadCache.ResetEntries();
                    var canReuse = previousInventory != null && ReferenceEquals(previousInventory, CurrentInventory(id))
                        && previousInventory.Torrents.Prefetch(db, batch.Select(torrent => torrent.Hash), previousReadCache, inspectionCt);
                    foreach (var torrent in batch)
                    {
                        var previous = canReuse && previousInventory!.Torrents.TryGetValue(db, torrent.Hash, out var before, previousReadCache, inspectionCt)
                            && before.AddedOn > 0 && before.AddedOn == torrent.AddedOn && before.EndpointBinding == torrent.EndpointBinding
                            && before.Category == torrent.Category && !before.Excluded ? before.Processing : null;
                        snapshot.Add(torrent, previous);
                    }
                }
                // Lost or unreadable prior tracker coverage must trigger a full fresh sweep, not an empty urgent-only pass.
                if (previousInventory == null || !ReferenceEquals(previousInventory, CurrentInventory(id)))
                {
                    snapshot.ResetProcessing();
                    _observedFullInventory.TryRemove(id, out _);
                    full = true;
                }
                var entries = snapshot.WorkingEntries;
                published = new(inspectionStarted, _config.Revision, client, snapshot);
                _lastInventory[id] = published;
                inventory = torrents = torrents.Where(t => !entries[t.Hash].Excluded).ToList();
                var prefix = id.ToUpperInvariant() + "|";
                var oldTrackerIssues = await db.MaintenanceState.AsNoTracking().Where(s => s.Key.StartsWith(prefix)
                    && (s.Key.EndsWith("|tracker-issue") || s.Key.EndsWith("|tracker-retry") || s.Key.EndsWith("|tracker-registration")))
                    .Select(s => s.Key).ToListAsync(inspectionCt);
                var pendingRegistrations = oldTrackerIssues.Where(k => k.EndsWith("|tracker-registration", StringComparison.Ordinal))
                    .Select(k => k.Split('|')[1]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                IEnumerable<ProtectionDecision> Previous(TorrentInfo torrent)
                    => (entries[torrent.Hash].Processing?.Protection ?? []).Concat(CurrentPartialRisk(id + "|" + torrent.Hash)?.Decisions ?? []);
                long LastAttempt(TorrentInfo torrent) => entries[torrent.Hash].Processing?.Attempt is { } attempt
                    && attempt.AddedOn == torrent.AddedOn ? attempt.Sweep : 0;
                bool PreviousRejection(TorrentInfo t) => pendingRegistrations.Contains(t.Hash)
                    || entries[t.Hash].Processing?.Inspection is { } inspection
                    && inspection.AddedOn == t.AddedOn
                    && inspection.Trackers.Any(tracker => tracker.Unregistered);
                var activeTrackerIssueQuery = db.OperationalIssues.AsNoTracking().Where(i => i.ResolvedAt == null
                    && (i.Code.StartsWith("automation.tracker") || i.Code == "automation.client-network"));
                var sqlite = db.Database.IsSqlite();
                if (sqlite)
                {
                    ClientIdentityQuery.Prepare(db);
                    activeTrackerIssueQuery = activeTrackerIssueQuery.Where(i => ClientIdentityQuery.Matches(i.ClientInstance, id));
                }
                var activeTrackerIssues = (await activeTrackerIssueQuery.ToListAsync(inspectionCt))
                    .Where(i => sqlite || i.ClientInstance.Equals(id, StringComparison.OrdinalIgnoreCase));
                var affected = activeTrackerIssues.SelectMany(i => (KnownAffectedHashes(i) ?? []).Select(hash => (Hash: hash, i.LastObserved)))
                    .GroupBy(i => i.Hash, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(i => i.LastObserved), StringComparer.OrdinalIgnoreCase);
                bool NeedsIssueVerification(TorrentInfo t) => affected.TryGetValue(t.Hash, out var lastObserved)
                    && (entries[t.Hash].Processing?.Inspection is not { } observed
                        || observed.AddedOn != t.AddedOn || observed.At.UtcDateTime <= lastObserved);
                if (!full) torrents = torrents.Where(t => CurrentPartialRisk(id + "|" + t.Hash) != null
                    || Previous(t).Any(NeedsFreshInspection) || PreviousRejection(t) || NeedsIssueVerification(t)).ToList();
                // Reserve bounded groups for both kinds of recovery while keeping the rest of the sweep fair.
                var approachingDeadline = torrents.Select(t => (Torrent: t, RecoveryStart: UpcomingRecoveryStart(id, t, inspectionStarted)))
                    .Where(t => t.RecoveryStart.HasValue).OrderBy(t => LastAttempt(t.Torrent))
                    .ThenBy(t => t.RecoveryStart).Take(16).Select(t => t.Torrent);
                var pendingRegistration = torrents.Where(t => PreviousRejection(t) || NeedsIssueVerification(t)).OrderBy(LastAttempt).Take(16);
                torrents = approachingDeadline.Concat(pendingRegistration).Concat(torrents.OrderBy(LastAttempt)
                    .ThenByDescending(t => Previous(t).Any(d => d.DeadlineRisk != "none"))
                    .ThenByDescending(t => cfg.Maintenance.ErrorRecovery.States.Contains(t.State, StringComparer.OrdinalIgnoreCase)))
                    .DistinctBy(t => t.Hash, StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var stale in oldTrackerIssues.Where(k => !entries.ContainsKey(k.Split('|')[1])))
                    await MaintenancePersistence.DeleteAsync(db, stale, inspectionCt);
                using var fetches = new SemaphoreSlim(3);
                using var observations = new SemaphoreSlim(1);
                var sweep = Interlocked.Increment(ref _inspectionSweep);
                await Task.WhenAll(torrents.Select(async torrent =>
                {
                    torrent.ClientInstanceId = id;
                    var key = id + "|" + torrent.Hash;
                    var fresh = seeding?.HasConfiguredProtection(torrent) == true || cfg.Maintenance.ErrorRecovery.States.Contains(torrent.State, StringComparer.OrdinalIgnoreCase)
                        || CurrentPartialRisk(key) != null || Previous(torrent).Any(NeedsFreshInspection) || PreviousRejection(torrent) || NeedsIssueVerification(torrent);
                    List<TorrentTracker> trackers;
                    var freshTrackers = false;
                    var fetchedAt = Clock.GetUtcNow();
                    _logger.LogTrace("Protection tracker observation requested for {Hash}: freshRequired={FreshRequired}; privacyKnown={PrivacyKnown}", torrent.Hash, fresh, torrent.IsPrivate.HasValue);
                    await fetches.WaitAsync(inspectionCt);
                    try
                    {
                        inspectionCt.ThrowIfCancellationRequested();
                        snapshot.UpdateProcessing(torrent.Hash, (_, state) => state with { Attempt = new(sweep, torrent.AddedOn) });
                        fetchedAt = Clock.GetUtcNow();
                        await TrackerObservation.RefreshPropertiesAsync(client, torrent, inspectionCt, readPrivacy: true, readSeedingTime: true);
                        trackers = await TrackerObservation.ReadAsync(client, torrent, inspectionCt);
                        freshTrackers = true;
                    }
                    catch (NativeTorrentAbsentException) { snapshot.DiscardConfirmedAbsent(torrent); return; }
                    finally { fetches.Release(); }
                    // Persist completed observations before a slow or cancelled fetch ends the sweep.
                    var observing = false;
                    List<ProtectionDecision>? decisions = null;
                    try
                    {
                        await observations.WaitAsync(inspectionCt);
                        observing = true;
                        TorrentStateCommands.Reconcile(db, torrent, inspectionStarted.UtcTicks, nonStorageOnly: true);
                        foreach (var operation in new[] { MaintenanceOperation.ErrorRecovery, MaintenanceOperation.RepairPaused })
                        {
                            var failed = operation == MaintenanceOperation.ErrorRecovery && MaintenanceRecovery.IsError(torrent, cfg.Maintenance);
                            if (failed || MaintenanceRecovery.Read(db, torrent, operation.ToString()).Stage != "new")
                                await MaintenanceRecovery.ObserveAsync(db, torrent, operation.ToString(), failed,
                                    cfg.Maintenance.ErrorRecovery, torrent.NativeObservationStartedAt, inspectionCt, _logger, issues);
                        }
                        if (freshTrackers && MaintenanceRequirements.Enabled(MaintenanceOperation.UnregisteredCleanup, cfg.Maintenance))
                        {
                            urgent |= PreviousRejection(torrent)
                                || trackers.Any(t => MaintenanceRecovery.MatchesUnregistered(t, cfg.Maintenance.Unregistered));
                            await MaintenanceRecovery.ObserveRegistrationAsync(db, torrent, trackers, cfg.Maintenance.Unregistered, fetchedAt, inspectionCt);
                        }

                        if (seeding != null)
                        {
                            if (!_config.IsOperationCurrent()) throw new OperationCanceledException("Configuration changed during inspection.");

                            if (freshTrackers)
                            {
                                try { await seeding.ObserveTrackerIssueAsync(torrent, trackers, inspectionCt, fetchedAt); }
                                catch (SqliteWriteBusyException) { }
                            }
                            decisions = seeding.GetProtectionDecisions(torrent, trackers, observe: true);
                            var rejected = decisions.Where(d => TrackerRecovery.IsRegistrationRejection(d.TrackerStatus, d.TrackerMessage)).ToArray();
                            foreach (var decision in rejected)
                            {
                                decision.TrackerRegistrationRejected = true;
                                decision.TrackerReviewRequired = decisions.Any(d => d.State != "eligible");
                            }
                            var paused = TorrentStateCommands.IsPaused(torrent);
                            var managedPause = paused && decisions.Any(d => d.State != "eligible") && FreeSpacePauseGuard.IsOwnedOrMarked(db, torrent);
                            foreach (var decision in decisions)
                            {
                                if (decision.State != "eligible" && paused)
                                {
                                    decision.StoragePauseRisk = managedPause;
                                    if (decision.StoragePauseRisk)
                                        decision.Reason += " Paused by the free-space allocator while waiting for capacity; tracker obligations remain outstanding.";
                                    else
                                    {
                                        var owner = MaintenancePersistence.Read<PauseAttribution>(db, MaintenancePersistence.Key(id, torrent.Hash, "routine-pause"));
                                        if (!owner.Owned || !owner.Matches(torrent))
                                            decision.Reason += cfg.AutoResume
                                                ? " Pause is not owned by Torrentarr. Automatic resumption requires fresh safety checks and the configured policy."
                                                : " Pause is not owned by Torrentarr. Automatic resumption is disabled.";
                                    }
                                }
                                urgent |= NeedsFreshInspection(decision);
                            }
                            await seeding.ReconcileProtectionLimitsFromDecisionsAsync(torrent, decisions, inspectionCt);
                            if (await TrackerRecovery.RecoverAsync(db, _config, cfg, client, torrent, trackers, decisions,
                                Clock.GetUtcNow(), trackerRetries < 2, inspectionCt, _registry)) trackerRetries++;
                            if (freshTrackers)
                            {
                                try
                                {
                                    var idleLimit = await PersistedTorrentTimers.RetryAsync(db, torrent, () => seeding.IdleSeedingLimitAt(torrent, trackers, fetchedAt), inspectionCt, _logger, issues);
                                    foreach (var decision in decisions) decision.IdleSeedingLimitAt = idleLimit;
                                }
                                catch (SqliteWriteBusyException) { /* Fresh protection remains valid; no idle deadline is authorized. */ }
                            }
                            if (rejected.Length > 0)
                            {
                                var status = seeding.DescribeTrackerRejection(torrent, cfg, trackers,
                                    trackers.Any(t => MaintenanceRecovery.MatchesUnregistered(t, cfg.Maintenance.Unregistered))).Reason;
                                foreach (var decision in rejected)
                                {
                                    decision.RecoveryStatus = status;
                                    decision.NextTrackerRetry = null;
                                }
                            }
                        }
                        snapshot.UpdateProcessing(torrent.Hash, (_, state) => state with
                        {
                            Protection = decisions ?? state.Protection,
                            Inspection = new(fetchedAt, trackers.Where(tracker => tracker.Tier >= 0)
                                .Select(tracker => TrackerHealthEvidence.From(tracker, MaintenanceRecovery.MatchesUnregistered(tracker, cfg.Maintenance.Unregistered))).ToList(), torrent.AddedOn),
                            Partial = freshTrackers && seeding != null ? null : state.Partial
                        });
                        completed++;
                    }
                    catch (NativeTorrentAbsentException) { snapshot.DiscardConfirmedAbsent(torrent); }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        if (freshTrackers && seeding != null)
                        {
                            var observedRisks = decisions ?? seeding.IncompleteRegistrationRisks(torrent, trackers);
                            // A fresh terminal rejection is useful even if the budget expired while waiting to persist it.
                            // An admitted observation failure also remains incomplete when no new risk is known.
                            if (observing || observedRisks.Count > 0) PublishIncompleteProtection(id, client, torrent, observedRisks);
                        }
                        throw;
                    }
                    finally { if (observing) observations.Release(); }
                }));
                inventory = torrents = torrents.Where(torrent => entries.ContainsKey(torrent.Hash)).ToList();
                RecordCoverage();
                _lastInspection[id] = Clock.GetUtcNow();
                _inspectionFailures[id] = 0;
                _inspectionErrors.TryRemove(id, out _);
                var interval = TimeSpan.FromSeconds(cfg.TorrentScanIntervalSeconds);
                var elapsed = Clock.GetUtcNow() - inspectionStarted;
                if (full) _nextFullInspection[id] = inspectionStarted + interval * (elapsed.Ticks / interval.Ticks + 1);
                var nextUrgent = inspectionStarted.AddMinutes(1);
                _nextInspection[id] = urgent && nextUrgent < _nextFullInspection[id] ? nextUrgent : _nextFullInspection[id];
                var inventoryCount = entries.Count;
                var inspectedCount = torrents.Count;
                reportCompleted = () => _logger.LogInformation("Protection inspection completed: full={Full}; inventory={InventoryCount}; inspected={InspectedCount}; urgent={Urgent}; elapsed={ElapsedMs:F1}ms; nextAttempt={NextAttempt:O}; cached={Cached}",
                    full, inventoryCount, inspectedCount, urgent, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    _nextInspection.GetValueOrDefault(id), CurrentInventory(id) != null);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested && completed > 0)
            {
                RecordCoverage();
                if (!HasIncompleteProtection(id))
                {
                    _lastInspection[id] = Clock.GetUtcNow();
                    _inspectionFailures.TryRemove(id, out _);
                    _inspectionErrors.TryRemove(id, out _);
                    _nextInspection[id] = _lastInspection[id];
                }
                else
                {
                    var failures = _inspectionFailures.GetValueOrDefault(id);
                    if (failures == 0)
                    {
                        failures = _inspectionFailures[id] = 1;
                        _inspectionErrors[id] = "Protection inspection reached its budget while required protection reconciliation remains unconfirmed.";
                    }
                    _nextInspection[id] = Clock.GetUtcNow().AddMinutes(Math.Min(30, Math.Pow(2, failures - 1)));
                }
                _nextFullInspection[id] = _nextInspection[id];
                _logger.LogInformation("Protection inspection reached its budget after observing {Count} torrents for {Instance}", completed, id);
            }
            catch (ConfigurationBusyException ex) when (AutomationInventoryObservation.IsConfigurationDeferral(ex))
            {
                // A superseded inventory is neither a failed inspection nor evidence against the new endpoint.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _inspectionErrors[id] = DiagnosticText.Error(ex);
                var failures = _inspectionFailures.AddOrUpdate(id, 1, (_, n) => Math.Min(6, n + 1));
                _nextInspection[id] = Clock.GetUtcNow().AddMinutes(Math.Min(30, Math.Pow(2, failures - 1)));
                _logger.LogWarning("Protection inspection delayed for {Instance}; existing protection retained. {Error}", id, _inspectionErrors[id]);
            }
            finally
            {
                inventory = null;
                if (published != null && db != null)
                {
                    using var cacheDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var cacheLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, cacheDeadline.Token);
                    try { published.Torrents.Finish(db, () => ReferenceEquals(published, CurrentInventory(id)), cacheLifetime.Token); }
                    catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
                    {
                        if (published.Torrents.IsAvailable)
                            _logger.LogWarning("Inspection inventory cache published but staging cleanup failed for {Instance}: {Error}", id, DiagnosticText.Error(ex));
                        else _logger.LogWarning("Inspection inventory cache unavailable for {Instance}: {Error}", id, DiagnosticText.Error(ex));
                    }
                    if (!ct.IsCancellationRequested && _config.IsOperationCurrent() && CurrentCacheUnavailable(id, client))
                        ScheduleCacheRetry(id);
                }
                reportCompleted?.Invoke();
            }
        }));
        if (_inventoryPrunePending && !ct.IsCancellationRequested && _config.IsOperationCurrent())
        {
            using var scope = _scopes.CreateScope();
            try
            {
                using var recovery = SqliteFailureLogging.EnterRecovery("retired inventory cache pruning");
                if (scope.ServiceProvider.GetService<TorrentarrDbContext>() is { } db)
                {
                    AutomationInventorySnapshot.PruneRemovedClients(db,
                        _config.GetAllTorrentClients().Where(pair => !pair.Value.Disabled).Select(pair => pair.Key));
                    if (_config.IsOperationCurrent()) _inventoryPrunePending = false;
                }
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                _logger.LogDebug("Could not prune retired inspection cache pages: {Error}", DiagnosticText.Error(ex));
            }
        }
        _appliedRevision = _config.Revision;
    }

    internal static bool NeedsFreshInspection(ProtectionDecision decision)
        => decision.State == "unknown" || decision.DeadlineRisk is "warning" or "critical" or "unachievable" || decision.NativeStopLimitRisk || decision.StoragePauseRisk
            || decision.TrackerRegistrationLost || TrackerRecovery.TorrentRegistrationLost(decision.TrackerStatus, decision.TrackerMessage);

}
