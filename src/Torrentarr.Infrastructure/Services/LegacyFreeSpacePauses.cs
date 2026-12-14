using System.Globalization;
using System.Text.RegularExpressions;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

internal static class LegacyFreeSpacePauses
{
    private static readonly Regex Evaluation = new(
        """FreeSpace: \["(?<client>[^"]+)"\] Evaluating \[.*?\] \("(?<hash>[a-fA-F0-9]+)"\): state="(?<state>[^"]+)", marker=(?<marked>True|False),""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Action = new(
        """FreeSpace: \["(?<client>[^"]+)"\] (?<action>Paused|Resumed) "(?<hash>[a-fA-F0-9]+)":""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private enum Evidence { None, Paused, CheckingWithMarker, LostMarker, StoppedAfterCheck }

    internal static IReadOnlyList<FreeSpaceTorrent> Find(IEnumerable<string> lines,
        IReadOnlyList<FreeSpaceTorrent> candidates, CancellationToken ct = default)
    {
        var byHash = candidates.ToLookup(c => c.Torrent.Hash, StringComparer.OrdinalIgnoreCase);
        var evidence = candidates.ToDictionary(c => c, _ => Evidence.None);
        foreach (var line in lines)
        {
            ct.ThrowIfCancellationRequested();
            if (!line.Contains("FreeSpace: [", StringComparison.Ordinal)) continue;
            var action = Action.Match(line);
            var match = action.Success ? action : Evaluation.Match(line);
            if (!match.Success) continue;
            var torrents = byHash[match.Groups["hash"].Value];
            if (!torrents.Any() || line.Length < 20 ||
                !DateTimeOffset.TryParseExact(line.AsSpan(1, 19), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out var time)) continue;
            foreach (var item in torrents)
            {
                if (!item.InstanceName.Equals(match.Groups["client"].Value, StringComparison.OrdinalIgnoreCase)
                    || item.Torrent.AddedOn <= 0 || time.ToUnixTimeSeconds() <= item.Torrent.AddedOn) continue;
                if (action.Success)
                {
                    evidence[item] = action.Groups["action"].Value == "Paused" ? Evidence.Paused : Evidence.None;
                    continue;
                }

                var state = match.Groups["state"].Value;
                var marked = match.Groups["marked"].Value == "True";
                var previous = evidence[item];
                if (TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(state))
                    evidence[item] = Evidence.None;
                else if (state.Equals("checkingDL", StringComparison.OrdinalIgnoreCase))
                {
                    if (marked && previous == Evidence.Paused) evidence[item] = Evidence.CheckingWithMarker;
                    if (!marked && previous == Evidence.CheckingWithMarker) evidence[item] = Evidence.LostMarker;
                }
                else if (TorrentPolicyHelper.IsPausedDownloadStateForFreeSpace(state))
                {
                    if (!marked && previous is Evidence.CheckingWithMarker or Evidence.LostMarker)
                        evidence[item] = Evidence.StoppedAfterCheck;
                    else if (!marked && previous == Evidence.Paused)
                        evidence[item] = Evidence.None;
                }
                else if (!state.Contains("checking", StringComparison.OrdinalIgnoreCase))
                    evidence[item] = Evidence.None;
            }
        }
        return candidates.Where(item => evidence[item] == Evidence.StoppedAfterCheck).ToList();
    }

    internal static IEnumerable<string> ReadLogs(string directory)
    {
        foreach (var path in Directory.EnumerateFiles(directory, "freespace-*.log")
                     .OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line) yield return line;
        }
    }
}
