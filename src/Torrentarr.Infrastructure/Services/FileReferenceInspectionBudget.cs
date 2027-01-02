namespace Torrentarr.Infrastructure.Services;

// Native inventory is expensive; finish an admitted read, then defer remaining mutations to a fresh run.
internal sealed class FileReferenceInspectionBudget
{
    private int _scans;
    private TimeSpan _elapsed;
    internal bool TryStart()
    {
        if (_scans >= 16 || _elapsed >= TimeSpan.FromSeconds(30)) return false;
        _scans++;
        return true;
    }

    internal void Record(long started) => _elapsed += System.Diagnostics.Stopwatch.GetElapsedTime(started);
}

internal sealed class FileReferenceInspectionDeferredException(string message, bool routine = false) : IOException(message)
{
    internal bool Routine { get; } = routine;
}
