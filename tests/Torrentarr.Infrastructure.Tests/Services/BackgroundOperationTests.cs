using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.Endpoints;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class BackgroundOperationTests
{
    [Fact]
    public async Task DuplicateSubmissionReusesActiveJob()
    {
        using var jobs = new BackgroundOperation<int>(NullLogger<BackgroundOperation<int>>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await jobs.StartAsync(timeout.Token);
        var accepted = jobs.Submit("confirmed", ct => release.Task.WaitAsync(ct));
        Assert.NotNull(accepted);
        Assert.Equal(accepted.Id, jobs.Submit("confirmed", _ => throw new InvalidOperationException())?.Id);
        Assert.Null(jobs.Submit("different", _ => Task.FromResult(2)));
        release.SetResult(1);
        while (jobs.Status?.State != "completed") await Task.Delay(20, timeout.Token);
        Assert.Equal(1, jobs.Status!.Result);
        await jobs.StopAsync(timeout.Token);
    }

    [Fact]
    public void RenameRebasePreservesUnrelatedChangesAndRejectsOverlaps()
    {
        var baseline = JObject.Parse("""{"Settings":{"A":0,"B":0},"Clients":{"before":{"Host":"fixture"}}}""");
        var candidate = JObject.Parse("""{"Settings":{"A":1,"B":0},"Clients":{"after":{"Host":"fixture"}}}""");
        var latest = JObject.Parse("""{"Settings":{"A":0,"B":2},"Clients":{"before":{"Host":"fixture"}}}""");
        var rebased = ConfigurationRenameEndpoints.Rebase(baseline, candidate, latest);
        Assert.Equal(1, rebased["Settings"]!["A"]!.Value<int>());
        Assert.Equal(2, rebased["Settings"]!["B"]!.Value<int>());
        Assert.NotNull(rebased["Clients"]!["after"]);
        latest["Clients"]!["before"]!["Host"] = "changed";
        Assert.Throws<BackgroundOperationException>(() => ConfigurationRenameEndpoints.Rebase(baseline, candidate, latest));
    }
}
