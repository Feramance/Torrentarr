using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Numeric Arr command IDs can be reused after a reset; never infer a unique incarnation from ambiguity.</summary>
internal static class ArrCommandIncarnation
{
    internal static bool Legacy(ArrActivityOperation operation) => string.IsNullOrEmpty(operation.SubmissionId)
        || operation.SubmissionId.StartsWith("legacy:", StringComparison.Ordinal);

    internal const string LegacyHistoryPrefix = "legacy:history:";
    private static bool LegacyHistory(ArrActivityOperation operation) => operation.SubmissionId.StartsWith(LegacyHistoryPrefix, StringComparison.Ordinal);

    internal static bool CompatibleEvidence(ArrActivityOperation first, ArrActivityOperation second)
        => (string.IsNullOrEmpty(first.CommandName) || string.IsNullOrEmpty(second.CommandName)
            || string.Equals(first.CommandName, second.CommandName, StringComparison.OrdinalIgnoreCase))
            && (first.NativeQueuedAt == null || second.NativeQueuedAt == null || first.NativeQueuedAt == second.NativeQueuedAt);

    // A single old history row with the exact legacy activity timestamp can be the same
    // invocation. Multiple independently recorded old siblings must remain ambiguous.
    internal static IEnumerable<ArrActivityOperation> NormalizeKnown(IEnumerable<ArrActivityOperation> candidates)
    {
        var groups = candidates.DistinctBy(operation => (operation.Instance, operation.Server, operation.Type,
                operation.CommandId, operation.SubmissionId))
            .GroupBy(operation => (operation.Instance, operation.Server, operation.Type, operation.CommandId));
        foreach (var group in groups)
        {
            var rows = group.ToArray();
            foreach (var row in rows)
            {
                if (LegacyHistory(row) && row.SubmittedAt > 0
                    && rows.Count(peer => LegacyHistory(peer) && peer.SubmittedAt == row.SubmittedAt && peer.Kind == row.Kind) == 1
                    && rows.Count(peer => !LegacyHistory(peer) && Legacy(peer) && peer.SubmittedAt == row.SubmittedAt && peer.Kind == row.Kind
                        && CompatibleEvidence(peer, row)) == 1)
                    continue;
                yield return row;
            }
        }
    }

    private static bool ExpectedName(ArrActivityOperation operation, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (!string.IsNullOrEmpty(operation.CommandName)) return string.Equals(name, operation.CommandName, StringComparison.OrdinalIgnoreCase);
        if (operation.Kind == "import") return name.Equals("ManualImport", StringComparison.OrdinalIgnoreCase);
        if (operation.Kind != "search") return false;
        return operation.Type.ToLowerInvariant() switch
        {
            "radarr" => name.Equals("MoviesSearch", StringComparison.OrdinalIgnoreCase),
            "sonarr" => new[] { "SeriesSearch", "SeasonSearch", "EpisodeSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            "lidarr" => new[] { "AlbumSearch", "ArtistSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            "readarr" => new[] { "BookSearch", "AuthorSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool Plausible(ArrActivityOperation operation, JToken command, bool forProof = false)
    {
        // An old generic command with no recorded name cannot establish its own terminal outcome,
        // but remains a competing invocation when the same native ID could refer to it.
        var unknownGeneric = operation.Kind == "command" && string.IsNullOrEmpty(operation.CommandName);
        if (!ExpectedName(operation, command["name"]?.Value<string>()) && !(unknownGeneric && !forProof)) return false;
        if (command["queued"] is not { Type: not JTokenType.Null } queued) return true;
        var observed = ArrEvidenceJson.ExplicitTime(queued)?.ToUnixTimeSeconds() ?? -1;
        if (observed < 0) return false;
        // Missing historical time is not proof another accepted invocation was different.
        if (operation.SubmittedAt is <= 0 or > 253402300799) return !forProof;
        return operation.NativeQueuedAt is long native ? observed == native
            : Math.Abs(observed - operation.SubmittedAt) <= 60;
    }

    internal static bool CanObserve(ArrActivityOperation operation, JToken? command, IReadOnlyList<ArrActivityOperation> group)
    {
        if (operation.IdentityConflict || operation.SubmittedAt is <= 0 or > 253402300799) return false;
        var reused = operation.ReusedCommandId || group.Count > 1;
        if (command == null) return !reused;
        if (!Plausible(operation, command, forProof: true)) return false;
        if (!reused) return true;
        if (command["queued"] is not { Type: not JTokenType.Null }) return false;
        // If older siblings were pruned, only the previously verified native timestamp is positive evidence.
        if (group.Count < 2 && operation.NativeQueuedAt == null) return false;
        return group.Count(candidate => Plausible(candidate, command)) == 1;
    }

    // Search rest is stronger than displaying a terminal history row. If reuse is
    // discovered later, require the uniquely matching positive native acceptance time.
    internal static bool CanUseTerminalProof(ArrActivityOperation operation, IReadOnlyList<ArrActivityOperation> group)
    {
        if (operation.IdentityConflict) return false;
        if (!operation.ReusedCommandId && group.Count <= 1) return true;
        if (operation.NativeQueuedAt is not (>= 1 and <= 253402300799) || string.IsNullOrEmpty(operation.CommandName)) return false;
        var command = new JObject
        {
            ["name"] = operation.CommandName,
            ["queued"] = DateTimeOffset.FromUnixTimeSeconds(operation.NativeQueuedAt.Value).ToString("O")
        };
        return CanObserve(operation, command, group);
    }

    internal static ArrActivityOperation? MatchSubmission(IEnumerable<ArrActivityOperation> candidates, int id,
        long? submittedAt, string? submissionId)
    {
        if (submittedAt is not > 0) return null;
        var sameId = candidates.Where(operation => operation.CommandId == id).ToArray();
        if (submissionId == null)
        {
            // Legacy decisions carry no stable submission ID. Never attribute them to a newer modern row.
            if (sameId.Length != 1 || !Legacy(sameId[0]) || sameId[0].ReusedCommandId || sameId[0].IdentityConflict) return null;
            return sameId[0].SubmittedAt == submittedAt ? sameId[0] : null;
        }
        var matches = sameId.Where(operation => operation.SubmissionId == submissionId
            && !operation.IdentityConflict && operation.SubmittedAt == submittedAt).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
