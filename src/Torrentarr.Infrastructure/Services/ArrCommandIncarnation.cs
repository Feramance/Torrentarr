using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.Database.Models;

namespace Torrentarr.Infrastructure.Services;

/// <summary>Numeric Arr command IDs can be reused after a reset; never infer a unique incarnation from ambiguity.</summary>
internal static class ArrCommandIncarnation
{
    internal static bool Legacy(ArrActivityOperation operation) => string.IsNullOrEmpty(operation.SubmissionId)
        || operation.SubmissionId.StartsWith("legacy:", StringComparison.Ordinal);

    private static bool ExpectedName(ArrActivityOperation operation, string? name)
    {
        if (string.IsNullOrEmpty(name)) return string.IsNullOrEmpty(operation.CommandName);
        if (!string.IsNullOrEmpty(operation.CommandName)) return string.Equals(name, operation.CommandName, StringComparison.OrdinalIgnoreCase);
        if (operation.Kind == "import") return name.Equals("ManualImport", StringComparison.OrdinalIgnoreCase);
        if (operation.Kind != "search") return true;
        return operation.Type.ToLowerInvariant() switch
        {
            "radarr" => name.Equals("MoviesSearch", StringComparison.OrdinalIgnoreCase),
            "sonarr" => new[] { "SeriesSearch", "SeasonSearch", "EpisodeSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            "lidarr" => new[] { "AlbumSearch", "ArtistSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            "readarr" => new[] { "BookSearch", "AuthorSearch" }.Contains(name, StringComparer.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static bool Plausible(ArrActivityOperation operation, JToken command)
    {
        if (!ExpectedName(operation, command["name"]?.Value<string>())) return false;
        if (command["queued"] is not { Type: not JTokenType.Null } queued) return true;
        var observed = ArrActivityCollector.EvidenceTimestamp(queued);
        if (observed < 0 || operation.SubmittedAt is <= 0 or > 253402300799) return false;
        return operation.NativeQueuedAt is long native ? observed == native
            : Math.Abs(observed - operation.SubmittedAt) <= 60;
    }

    internal static bool CanObserve(ArrActivityOperation operation, JToken? command, IReadOnlyList<ArrActivityOperation> group)
    {
        if (operation.IdentityConflict) return false;
        var reused = operation.ReusedCommandId || group.Count > 1;
        if (command == null) return !reused;
        if (!Plausible(operation, command)) return false;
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
