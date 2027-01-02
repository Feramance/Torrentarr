using Torrentarr.Core.Models;
using Torrentarr.Core.Configuration;

namespace Torrentarr.Infrastructure.Services;

// Presentation metrics only. Retain category names and scalar totals, never the full native inventory.
internal sealed class TorrentCategoryAggregate
{
    internal readonly HashSet<string> ActualCategories = new(StringComparer.Ordinal);
    internal int AllCount, Count, Seeding, Downloading;
    internal long Size;
    private double _ratioSum, _seedingTime, _activeSeedTime;
    private int _seedingTimeCount, _activeSeedTimeCount;
    internal double AverageRatio => Count == 0 ? 0 : _ratioSum / Count;
    internal double AverageSeedingTime => Count == 0 ? 0 : _seedingTimeCount == 0 ? -1 : _seedingTime / _seedingTimeCount;
    internal double AverageActiveSeedingDays => Seeding == 0 ? 0 : _activeSeedTimeCount == 0 ? -1 : _activeSeedTime / _activeSeedTimeCount;
    internal void Observe(TorrentInfo torrent, bool visible = true)
    {
        AllCount++;
        if (!string.IsNullOrWhiteSpace(torrent.Category)) ActualCategories.Add(torrent.Category);
        if (!visible) return;
        Count++; Size = checked(Size + torrent.Size); _ratioSum += torrent.Ratio;
        if (TorrentPolicyHelper.IsActiveDownloadingStateForFreeSpace(torrent.State)) Downloading++;
        if (torrent.SeedingTime >= 0) { _seedingTime += torrent.SeedingTime; _seedingTimeCount++; }
        if (!torrent.IsSeeding) return;
        Seeding++;
        if (torrent.SeedingTime >= 0) { _activeSeedTime += torrent.SeedingTime / 86400d; _activeSeedTimeCount++; }
    }
}
