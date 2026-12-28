using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

// Older batch failures have an exact issue subject, but individual receipts may recover on different cycles.
internal sealed class ProfileRestoreGroupRecovery(TorrentarrDbContext db, string server, DateTime verificationStarted,
    IReadOnlyList<ProfileRestoreGroupRecovery.Group> groups, IReadOnlyDictionary<string, string> persisted)
{
    internal sealed record Group(OperationalIssue Issue, HashSet<int> Owners, DateTime? ExactSwitchTime = null);
    internal const string Verified = "verified-profile-restore";

    internal static async Task<ProfileRestoreGroupRecovery> ReadAsync(TorrentarrDbContext db, string instance,
        string server, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var active = await db.OperationalIssues.AsNoTracking().Where(i => i.ArrInstance == instance && i.ClientInstance == ""
            && i.ResolvedAt == null && i.Code == "profile.restore" && i.SubjectType == "profile")
            .ToListAsync(ct);
        var groups = new List<Group>();
        foreach (var issue in active)
        {
            if (issue.FirstObserved == default || issue.FirstObserved > started || !issue.TryReadVerificationEvidence(out _)) continue;
            if (TryReadScopedOwner(issue.SubjectId, out var scopedOwner, out var switchTime))
            {
                if (switchTime <= issue.FirstObserved) groups.Add(new(issue, [scopedOwner], switchTime));
                continue;
            }
            var owners = new HashSet<int>();
            var valid = issue.SubjectId.Split(',').All(part => TryReadOwner(part, out var owner) && owners.Add(owner));
            if (valid && owners.Count > 0) groups.Add(new(issue, owners));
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
        => $"profile-restore-group:{group.Issue.Id}:{group.Issue.FirstObserved.Ticks}:{server}:{owner}";

    private bool IsVerified(Group group, int owner)
        => persisted.TryGetValue(Key(group, server, owner), out var value) && value == Verified;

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
    internal List<MaintenanceState> StageVerified(int owner, DateTime? switchedAt)
    {
        var added = new List<MaintenanceState>();
        foreach (var group in groups.Where(group => Covers(group, owner, switchedAt)))
        {
            var key = Key(group, server, owner);
            if (persisted.ContainsKey(key)) continue; // Malformed historical proof is held, not overwritten.
            var proof = new MaintenanceState { Key = key, Data = Verified };
            db.MaintenanceState.Add(proof);
            added.Add(proof);
        }
        return added;
    }

    internal async Task ResolveCompletedAsync(IOperationalIssueReporter? reporter, CancellationToken ct)
    {
        if (reporter == null || groups.Count == 0) return;
        var keys = groups.SelectMany(group => group.Owners.Select(owner => Key(group, server, owner))).ToArray();
        var verified = (await db.MaintenanceState.AsNoTracking().Where(state => keys.Contains(state.Key) && state.Data == Verified)
            .Select(state => state.Key).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        foreach (var group in groups.Where(group => group.Owners.All(owner => verified.Contains(Key(group, server, owner)))))
        {
            var old = group.Issue;
            await reporter.ResolveVerifiedAsync(new(old.Code, old.Category, old.Title, old.Impact, old.Remediation,
                old.ArrInstance, old.ClientInstance, old.SubjectType, old.SubjectId, old.Severity, old.Target),
                verificationStarted, "Verified every owner in the original profile restoration scope", ct);
        }
    }
}
