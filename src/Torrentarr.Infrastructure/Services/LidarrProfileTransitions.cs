using System.Diagnostics;

namespace Torrentarr.Infrastructure.Services;

// Registered only in a dedicated Arr worker. A restart loses optimization, not profile intent.
public sealed class LidarrProfileTransitions
{
    internal sealed record Receipt(long Revision, int From, int To, HashSet<(int Id, string ForeignId)> Children,
        long RecordedAt);

    private readonly Dictionary<(string Instance, int Artist), Receipt> _pending = [];
    private readonly object _gate = new();

    internal void Remember(string instance, int artist, Receipt receipt)
    {
        lock (_gate)
        {
            if (_pending.Count >= 32) _pending.Clear();
            _pending[(instance, artist)] = receipt;
        }
    }

    internal Dictionary<int, Receipt> TakeForCatalog(string instance, long revision)
    {
        lock (_gate)
        {
            var receipts = new Dictionary<int, Receipt>();
            foreach (var key in _pending.Keys.Where(key => key.Instance == instance).ToArray())
            {
                if (Take(instance, key.Artist, revision) is { } receipt) receipts.Add(key.Artist, receipt);
            }
            return receipts;
        }
    }

    internal void Discard(string instance, int artist)
    {
        lock (_gate) _pending.Remove((instance, artist));
    }

    internal Receipt? Take(string instance, int artist, long revision)
    {
        lock (_gate)
        {
            return _pending.Remove((instance, artist), out var receipt)
                && receipt.Revision == revision && Stopwatch.GetElapsedTime(receipt.RecordedAt) <= TimeSpan.FromMinutes(10)
                ? receipt : null;
        }
    }
}
