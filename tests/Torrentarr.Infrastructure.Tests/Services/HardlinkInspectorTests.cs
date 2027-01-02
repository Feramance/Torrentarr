using System.Diagnostics;
using FluentAssertions;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

[CollectionDefinition(nameof(HardlinkInspectorTests), DisableParallelization = true)]
public sealed class HardlinkInspectorTestCollection;

[Collection(nameof(HardlinkInspectorTests))]
public sealed class HardlinkInspectorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hardlink-stat-" + Guid.NewGuid().ToString("N"));
    private readonly string? _originalPath = Environment.GetEnvironmentVariable("PATH");
    private readonly string _file;
    private readonly string _pidPath;

    public HardlinkInspectorTests()
    {
        Directory.CreateDirectory(_root);
        _file = Path.Combine(_root, "fixture with spaces.mkv");
        _pidPath = Path.Combine(_root, "stat.pid");
        File.WriteAllText(_file, "test");
        if (!OperatingSystem.IsWindows())
            Environment.SetEnvironmentVariable("PATH", _root + Path.PathSeparator + _originalPath);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledStatIsKilledAndReaped(bool closedPipes)
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX stat executable."); return; }
        WriteStat(closedPipes ? "exec 1>&- 2>&-\nexec sleep 30" : "exec sleep 30");
        using var cancellation = new CancellationTokenSource();
        var inspection = new HardlinkInspector().GetLinkCountAsync(_file, cancellation.Token);
        Process? child = null;
        try
        {
            child = await ReadChildAsync();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inspection);
            child.HasExited.Should().BeTrue("the cancelled stat child must be terminated and reaped");
        }
        finally
        {
            cancellation.Cancel();
            await StopChildAsync(child);
        }
    }

    [SkippableFact]
    public async Task StatDrainsStderrWhileReadingLinkCount()
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX stat executable."); return; }
        WriteStat("""
            while [ ! -f "$0.start" ]; do sleep 0.02; done
            i=0
            while [ "$i" -lt 8192 ]; do
                printf '%064d\n' "$i" >&2
                i=$((i+1))
            done
            printf '2\n'
            """);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var inspection = new HardlinkInspector().GetLinkCountAsync(_file, cancellation.Token);
        Process? child = null;
        try
        {
            child = await ReadChildAsync();
            File.WriteAllText(Path.Combine(_root, "stat.start"), "ready");
            (await inspection).Should().Be(2);
            child.HasExited.Should().BeTrue();
        }
        finally
        {
            cancellation.Cancel();
            await StopChildAsync(child);
        }
    }

    [SkippableTheory]
    [InlineData("printf ' 3\\n'", 3)]
    [InlineData("printf '3\\n'; exit 1", null)]
    [InlineData("printf 'not a count\\n'", null)]
    public async Task StatPreservesArgumentsAndExitSemantics(string command, int? expected)
    {
        if (OperatingSystem.IsWindows()) { Skip.If(true, "Uses a temporary POSIX stat executable."); return; }
        WriteStat(command);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        (await new HardlinkInspector().GetLinkCountAsync(_file, cancellation.Token)).Should().Be(expected);
    }

    private void WriteStat(string command)
    {
        var stat = Path.Combine(_root, "stat");
        File.WriteAllText(stat, """
            #!/bin/sh
            [ "$#" -eq 3 ] && [ -f "$3" ] || exit 10
            case "$(uname -s)" in
              Darwin) [ "$1" = '-f' ] && [ "$2" = '%l' ] || exit 11 ;;
              *) [ "$1" = '-c' ] && [ "$2" = '%h' ] || exit 12 ;;
            esac
            printf '%s' "$$" > "$(dirname "$0")/stat.pid"
            """ + "\n" + command + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private async Task<Process> ReadChildAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(_pidPath) || new FileInfo(_pidPath).Length == 0)
            await Task.Delay(20, timeout.Token);
        var pid = int.Parse(await File.ReadAllTextAsync(_pidPath, timeout.Token));
        return Process.GetProcessById(pid);
    }

    private static async Task StopChildAsync(Process? child)
    {
        if (child == null) return;
        using (child)
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    public void Dispose()
    {
        if (!OperatingSystem.IsWindows()) Environment.SetEnvironmentVariable("PATH", _originalPath);
        Directory.Delete(_root, true);
    }
}
