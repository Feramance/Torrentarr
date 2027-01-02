using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// Older batch failures have an exact issue subject, but individual receipts may recover on different cycles.
internal sealed class ProfileGroupRecovery(TorrentarrDbContext db, string server, DateTime verificationStarted,
    IReadOnlyList<ProfileGroupRecovery.Group> groups, IReadOnlyDictionary<string, string> persisted)
{
    internal sealed record Group(OperationalIssue Issue, HashSet<int> Owners, DateTime? ExactSwitchTime = null);
    internal const string Verified = "verified-profile-restore";
    private const string RestorePrefix = "profile-restore-group:";
    private const string PreparePrefix = "profile-prepare-group:";
    internal const string Prepared = "verified-profile-prepare";
    internal const string PreparationRestored = "verified-profile-preparation-restored";
    private static bool IsValidProof(string code, string value) => code == "profile.prepare"
        ? value is Prepared or PreparationRestored : value == Verified;
    private static string Prefix(string code) => code == "profile.prepare" ? PreparePrefix : RestorePrefix;
    private static string ProofValue(string code) => code == "profile.prepare" ? Prepared : Verified;

    internal static async Task<ProfileGroupRecovery> ReadAsync(TorrentarrDbContext db, string instance,
        string server, CancellationToken ct, bool prepare = false)
    {
        var started = DateTime.UtcNow;
        var code = prepare ? "profile.prepare" : "profile.restore";
        var active = await db.OperationalIssues.AsNoTracking().Where(i => i.ArrInstance == instance && i.ClientInstance == ""
            && i.ResolvedAt == null && i.Code == code && i.SubjectType == "profile" && (!prepare || i.SubjectId.Contains(",")))
            .ToListAsync(ct);
        var groups = new List<Group>();
        foreach (var issue in active)
        {
            if (issue.FirstObserved == default || issue.FirstObserved > started || !issue.TryReadVerificationEvidence(out _)) continue;
            if (!prepare && TryReadScopedOwner(issue.SubjectId, out var scopedOwner, out var switchTime))
            {
                if (switchTime <= issue.FirstObserved) groups.Add(new(issue, [scopedOwner], switchTime));
                continue;
            }
            var owners = new HashSet<int>();
            var valid = issue.SubjectId.Split(',').All(part => TryReadOwner(part, out var owner) && owners.Add(owner));
            if (valid && owners.Count > (prepare ? 1 : 0)) groups.Add(new(issue, owners));
        }
        var keys = groups.SelectMany(group => group.Owners.Select(owner => Key(group, server, owner))).ToArray();
        var evidence = keys.Length == 0 ? new Dictionary<string, string>() : await db.MaintenanceState.AsNoTracking()
            .Where(state => keys.Contains(state.Key)).ToDictionaryAsync(state => state.Key, state => state.Data, ct);
        return new(db, server, started, groups, evidence);
    }

    internal static string OwnerSubject(int id, DateTime? switchedAt) => switchedAt is { } time && time.Ticks > 0
        ? $"owner:{id.ToString(CultureInfo.InvariantCulture)}:{time.Ticks.ToString(CultureInfo.InvariantCulture)}" : id.ToString(CultureInfo.InvariantCulture);

    private static bool TryReadOwner(string part, out int owner)
        => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out owner) && owner > 0
            && part == owner.ToString(CultureInfo.InvariantCulture);

    private static bool TryReadScopedOwner(string subject, out int owner, out DateTime switchTime)
    {
        owner = 0;
        switchTime = default;
        var parts = subject.Split(':');
        if (parts.Length != 3 || parts[0] != "owner" || !TryReadOwner(parts[1], out owner)
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks <= 0 || ticks > DateTime.MaxValue.Ticks || parts[2] != ticks.ToString(CultureInfo.InvariantCulture)) return false;
        switchTime = new DateTime(ticks, DateTimeKind.Utc);
        return true;
    }

    private static string Key(Group group, string server, int owner)
        => FormattableString.Invariant($"{Prefix(group.Issue.Code)}{group.Issue.Id}:{group.Issue.FirstObserved.Ticks}:{server}:{owner}");

    internal static async Task StageExpiredProofsAsync(TorrentarrDbContext db, IReadOnlyDictionary<long, string> expiredIssueCodes, CancellationToken ct)
    {
        if (expiredIssueCodes.Count == 0) return;
        var proofs = await db.MaintenanceState.Where(state => state.Data == Verified && state.Key.StartsWith(RestorePrefix)
            || (state.Data == Prepared || state.Data == PreparationRestored) && state.Key.StartsWith(PreparePrefix)).ToListAsync(ct);
        db.MaintenanceState.RemoveRange(proofs.Where(proof =>
        {
            var code = proof.Data is Prepared or PreparationRestored ? "profile.prepare" : "profile.restore";
            var parts = proof.Key[Prefix(code).Length..].Split(':');
            return parts.Length == 6 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var issueId)
                && issueId > 0 && parts[0] == issueId.ToString(CultureInfo.InvariantCulture)
                && expiredIssueCodes.TryGetValue(issueId, out var expiredCode) && expiredCode == code
                && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ticks > 0 && ticks <= DateTime.MaxValue.Ticks && parts[1] == ticks.ToString(CultureInfo.InvariantCulture)
                && parts[2] is "radarr" or "sonarr" or "lidarr" or "readarr"
                && parts[3].Length == 64 && parts[3].All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F')
                && parts[4].Length == 0 && TryReadOwner(parts[5], out _);
        }));
    }

    private bool IsVerified(Group group, int owner)
        => persisted.TryGetValue(Key(group, server, owner), out var value) && IsValidProof(group.Issue.Code, value);

    private static bool Covers(Group group, int owner, DateTime? switchedAt)
        => group.Owners.Contains(owner) && (group.ExactSwitchTime is { } exact ? switchedAt == exact
            : switchedAt == null || switchedAt <= group.Issue.FirstObserved);

    internal bool Pending(int owner, DateTime? switchedAt)
        => groups.Any(group => Covers(group, owner, switchedAt) && !IsVerified(group, owner));

    internal HashSet<int> PendingOwners => groups.SelectMany(group => group.Owners.Where(owner => !IsVerified(group, owner))).ToHashSet();

    internal async Task<HashSet<int>> EligibleOwnersAsync<T>(string instance, CancellationToken ct) where T : class
    {
        var pending = PendingOwners;
        if (pending.Count == 0) return [];
        var receipts = await db.Set<T>().AsNoTracking().Where(e => EF.Property<string>(e, "ArrInstance") == instance
            && pending.Contains(EF.Property<int>(e, "ArrId")) && EF.Property<int?>(e, "OriginalProfileId") != null)
            .Select(e => new
            {
                Owner = EF.Property<int>(e, "ArrId"),
                Switched = EF.Property<DateTime?>(e, "LastProfileSwitchTime"),
                Binding = EF.Property<string?>(e, "ProfileRecoveryBinding")
            }).ToListAsync(ct);
        return receipts.Where(row => row.Binding?.StartsWith(server, StringComparison.Ordinal) == true && Pending(row.Owner, row.Switched))
            .Select(row => row.Owner).ToHashSet();
    }

    // Attach the proof to the same EF save that clears the original profile receipt.
    internal List<MaintenanceState> StageVerified(int owner, DateTime? switchedAt, bool preparationRestored = false)
    {
        var added = new List<MaintenanceState>();
        foreach (var group in groups.Where(group => Covers(group, owner, switchedAt)))
        {
            var key = Key(group, server, owner);
            if (persisted.ContainsKey(key)) continue; // Malformed historical proof is held, not overwritten.
            var proof = new MaintenanceState
            {
                Key = key,
                Data = preparationRestored && group.Issue.Code == "profile.prepare"
                ? PreparationRestored : ProofValue(group.Issue.Code)
            };
            db.MaintenanceState.Add(proof);
            added.Add(proof);
        }
        return added;
    }

    internal async Task ResolveCompletedAsync(IOperationalIssueReporter? reporter, CancellationToken ct)
    {
        if (reporter == null || groups.Count == 0) return;
        var keys = groups.SelectMany(group => group.Owners.Select(owner => Key(group, server, owner))).ToArray();
        var verified = await db.MaintenanceState.AsNoTracking().Where(state => keys.Contains(state.Key))
            .ToDictionaryAsync(state => state.Key, state => state.Data, ct);
        foreach (var group in groups.Where(group => group.Owners.All(owner => verified.TryGetValue(Key(group, server, owner), out var value)
            && IsValidProof(group.Issue.Code, value))))
        {
            var old = group.Issue;
            var preparationRestored = old.Code == "profile.prepare" && group.Owners.Any(owner => verified[Key(group, server, owner)] == PreparationRestored);
            await reporter.ResolveVerifiedAsync(new(old.Code, old.Category, old.Title, old.Impact, old.Remediation,
                old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target),
                verificationStarted, preparationRestored ? "Verified every owner prepared or its saved profile receipt safely restored"
                    : old.Code == "profile.prepare" ? "Verified every owner in the original profile preparation scope"
                    : "Verified every owner in the original profile restoration scope", ct);
        }
    }
}
