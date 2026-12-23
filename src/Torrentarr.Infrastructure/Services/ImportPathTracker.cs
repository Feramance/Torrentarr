using System.Collections.Concurrent;
using Torrentarr.Core.Services;

namespace Torrentarr.Infrastructure.Services;

public class ImportPathTracker : IImportPathTracker
{
    private readonly ConcurrentDictionary<(string Instance, string Path), string> _scanned = new();
    private readonly Dictionary<(string Instance, string Hash), DateTimeOffset> _hashes = new();
    private readonly object _gate = new();
    private static string Instance(string id) => id.ToUpperInvariant();
    private static string PathKey(string path) => OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;

    public bool IsPathAlreadyScanned(string instanceId, string normalizedPath) =>
        GetScannedHash(instanceId, normalizedPath) != null;

    public string? GetScannedHash(string instanceId, string normalizedPath)
    {
        lock (_gate) return string.IsNullOrEmpty(normalizedPath) ? null : _scanned.GetValueOrDefault((Instance(instanceId), PathKey(normalizedPath)));
    }

    public void InvalidateTorrent(string instanceId, string hash)
    {
        lock (_gate)
        {
            foreach (var entry in _scanned.Where(p => p.Key.Instance == Instance(instanceId) && p.Value.Equals(hash, StringComparison.OrdinalIgnoreCase)))
                _scanned.TryRemove(entry.Key, out _);
            _hashes.Remove((Instance(instanceId), hash.ToUpperInvariant()));
        }
    }

    public void Clear()
    {
        lock (_gate) { _scanned.Clear(); _hashes.Clear(); }
    }

    public bool IsHashAlreadyScanned(string instanceId, string hash)
    {
        lock (_gate) return !string.IsNullOrEmpty(hash) && _hashes.ContainsKey((Instance(instanceId), hash.ToUpperInvariant()));
    }

    public DateTimeOffset? GetScanStartedAt(string instanceId, string hash)
    {
        lock (_gate) return _hashes.TryGetValue((Instance(instanceId), hash.ToUpperInvariant()), out var started) ? started : null;
    }

    public void MarkScanned(string instanceId, string normalizedPath, string hash, DateTimeOffset? submittedAt = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(normalizedPath))
                _scanned[(Instance(instanceId), PathKey(normalizedPath))] = hash;
            if (!string.IsNullOrEmpty(hash)) _hashes[(Instance(instanceId), hash.ToUpperInvariant())] = submittedAt ?? DateTimeOffset.UtcNow;
        }
    }

    public void PruneMissingPathsUnder(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return;
        var prefix = PathKey(Path.TrimEndingDirectorySeparator(root)) + Path.DirectorySeparatorChar;
        lock (_gate)
        {
            foreach (var entry in _scanned)
                if ((entry.Key.Path == PathKey(root) || entry.Key.Path.StartsWith(prefix, StringComparison.Ordinal))
                    && !File.Exists(entry.Key.Path) && !Directory.Exists(entry.Key.Path))
                {
                    _scanned.TryRemove(entry.Key, out _);
                    if (!_scanned.Any(p => p.Key.Instance == entry.Key.Instance && p.Value.Equals(entry.Value, StringComparison.OrdinalIgnoreCase)))
                        _hashes.Remove((entry.Key.Instance, entry.Value.ToUpperInvariant()));
                }
        }
    }
}
