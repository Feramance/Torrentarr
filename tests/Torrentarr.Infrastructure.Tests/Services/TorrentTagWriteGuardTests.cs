using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class TorrentTagWriteGuardTests
{
    [Fact]
    public async Task MigrationDefersOnlyTagWritesForItsEndpoint()
    {
        var directory = Path.Combine(Path.GetTempPath(), "tag-guard-" + Guid.NewGuid());
        var migration = new TorrentTagWriteGuard("same-endpoint", directory);
        var worker = new TorrentTagWriteGuard("same-endpoint", directory);
        var otherWorker = new TorrentTagWriteGuard("different-endpoint", directory);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = migration.RunAsync(true, async () =>
        {
            held.SetResult();
            await release.Task.WaitAsync(timeout.Token);
            return true;
        }, false, timeout.Token);
        try
        {
            await held.Task.WaitAsync(timeout.Token);
            Assert.False(await worker.RunAsync(false, () => Task.FromResult(true), false, timeout.Token));
            Assert.True(await otherWorker.RunAsync(false, () => Task.FromResult(true), false, timeout.Token));
            Assert.True(await ConfigMutationGuard.RunPublicationAsync(Path.Combine(directory, "config.toml"),
                () => Task.FromResult(true), timeout.Token));
        }
        finally
        {
            release.TrySetResult();
            await run;
            Directory.Delete(directory, recursive: true);
        }
    }
}
