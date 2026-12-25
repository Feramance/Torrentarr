using System.Collections.Concurrent;

namespace Torrentarr.Infrastructure.Services;

// Shared across executor scopes so a new search cycle cannot discard an outstanding delay.
public sealed class SearchSubmissionTiming
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    internal SemaphoreSlim Gate(string instance) => _gates.GetOrAdd(instance, _ => new(1, 1));

    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSubmissions = new(StringComparer.OrdinalIgnoreCase);

    public TimeSpan RemainingDelay(string instance, DateTimeOffset now, TimeSpan interval)
    {
        var remaining = _lastSubmissions.TryGetValue(instance, out var last) ? last + interval - now : TimeSpan.Zero;
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    public void Record(string instance, DateTimeOffset completedAt) => _lastSubmissions[instance] = completedAt;

    internal readonly record struct CandidateScope(string Instance, string Server, string Command, string Subject);

    internal const int RejectionLimit = 2048;
    private readonly Dictionary<CandidateScope, DateTimeOffset> _rejected = [];

    internal bool WasRejected(CandidateScope scope)
    {
        lock (_rejected) return _rejected.ContainsKey(scope);
    }

    internal bool RejectionCoolingDown(CandidateScope scope, DateTimeOffset now)
    {
        lock (_rejected) return _rejected.TryGetValue(scope, out var until) && now < until;
    }

    internal void RememberRejection(CandidateScope scope, DateTimeOffset now, int tickSeconds)
    {
        lock (_rejected)
        {
            if (_rejected.Count >= RejectionLimit && !_rejected.ContainsKey(scope))
                _rejected.Remove(_rejected.MinBy(entry => entry.Value).Key);
            _rejected[scope] = now.AddSeconds(Math.Max(900L, 2L * tickSeconds));
        }
    }

    internal void ClearRejection(CandidateScope scope)
    {
        lock (_rejected) _rejected.Remove(scope);
    }
}
