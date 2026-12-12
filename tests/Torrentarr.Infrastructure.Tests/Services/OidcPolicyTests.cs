using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class OidcPolicyTests
{
    [Fact]
    public async Task ReloadCannotReachItsBroadcastWhileAnOldStreamIsStillAuthorized()
    {
        var config = new TorrentarrConfig();
        var policy = new WebUIAuthentication.OidcPolicy(config);
        var original = policy.Current();
        using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(original.Revoked.Token);
        var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCancellation = new ManualResetEventSlim();

        // Cancellation runs callbacks in reverse registration order. Pause it before it reaches the stream.
        using var pause = original.Revoked.Token.Register(() =>
        {
            cancellationStarted.SetResult();
            if (!allowCancellation.Wait(TimeSpan.FromSeconds(15)))
                throw new TimeoutException("Timed out waiting to release OIDC cancellation.");
        });

        config.WebUI = new WebUIConfig { OIDCEnabled = true };
        var firstObserver = Task.Run(policy.Current);
        Task<bool>? reload = null;
        try
        {
            await cancellationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            streamLifetime.IsCancellationRequested.Should().BeFalse();

            var reloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            reload = Task.Factory.StartNew(() =>
            {
                reloadStarted.SetResult();
                policy.Current();
                return streamLifetime.IsCancellationRequested;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await reloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var tryBroadcast = () => reload.WaitAsync(TimeSpan.FromMilliseconds(250));
            await tryBroadcast.Should().ThrowAsync<TimeoutException>();
        }
        finally
        {
            allowCancellation.Set();
            await firstObserver.WaitAsync(TimeSpan.FromSeconds(10));
            if (reload != null) await reload.WaitAsync(TimeSpan.FromSeconds(10));
        }

        (await reload!).Should().BeTrue();
    }
}
