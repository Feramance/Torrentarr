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

    [Theory]
    [InlineData("TorrentClients['seed.box']", "Host", "Password")]
    [InlineData("TorrentClients['seed.box']", "Password", "Host")]
    [InlineData("TorrentClients['seed.box']", "Host", "Port")]
    [InlineData("ArrInstances.Radarr.EntrySearch.Ombi", "OmbiURI", "OmbiAPIKey")]
    [InlineData("ArrInstances.Radarr.EntrySearch.Ombi", "SkipTLSVerify", "OmbiAPIKey")]
    [InlineData("ArrInstances.Radarr.EntrySearch.Overseerr", "OverseerrAPIKey", "SkipTLSVerify")]
    [InlineData("ArrInstances.Radarr", "APIKey", "URI")]
    [InlineData("WebUI.OIDC", "Authority", "ClientSecret")]
    public void QueuedRenameRejectsDisjointCredentialConnectionEdits(string scope, string requestedField, string latestField)
    {
        var baseline = CredentialSnapshot();
        var candidate = WithRename(baseline);
        var latest = (JObject)baseline.DeepClone();
        candidate.SelectToken(scope)![requestedField] = "candidate";
        latest.SelectToken(scope)![latestField] = "latest";
        Assert.Throws<BackgroundOperationException>(() => ConfigurationRenameEndpoints.Rebase(baseline, candidate, latest));
    }

    [Fact]
    public void QueuedRenameRebaseAllowsUnrelatedAndMatchingConnectionChanges()
    {
        var baseline = CredentialSnapshot();
        var candidate = WithRename(baseline);
        var latest = (JObject)baseline.DeepClone();
        candidate["TorrentClients"]!["seed.box"]!["Host"] = "new";
        candidate["ArrInstances"]!["Radarr"]!["URI"] = "new";
        latest["TorrentClients"]!["seed.box"]!["Host"] = "new";
        latest["TorrentClients"]!["seed.box"]!["Disabled"] = true;
        latest["ArrInstances"]!["Radarr"]!["EntrySearch"]!["SearchRequestsEvery"] = 42;
        latest["Settings"]!["LoopSleepTimer"] = 17;
        var merged = ConfigurationRenameEndpoints.Rebase(baseline, candidate, latest);
        Assert.Equal("new", merged["TorrentClients"]!["seed.box"]!["Host"]!.Value<string>());
        Assert.Equal("old-secret", merged["TorrentClients"]!["seed.box"]!["Password"]!.Value<string>());
        Assert.True(merged["TorrentClients"]!["seed.box"]!["Disabled"]!.Value<bool>());
        Assert.Equal("new", merged["ArrInstances"]!["Radarr"]!["URI"]!.Value<string>());
        Assert.Equal(42, merged["ArrInstances"]!["Radarr"]!["EntrySearch"]!["SearchRequestsEvery"]!.Value<int>());
        Assert.Equal(17, merged["Settings"]!["LoopSleepTimer"]!.Value<int>());
        Assert.Null(merged["TorrentClients"]!["before"]);
        Assert.NotNull(merged["TorrentClients"]!["after"]);
    }

    [Fact]
    public void QueuedRenameRejectsChangedSourceEvenWhenAnotherFieldWasRenamed()
    {
        var baseline = CredentialSnapshot();
        var candidate = WithRename(baseline);
        var latest = (JObject)baseline.DeepClone();
        latest["TorrentClients"]!["before"]!["Password"] = "changed";
        Assert.Throws<BackgroundOperationException>(() => ConfigurationRenameEndpoints.Rebase(baseline, candidate, latest));
    }

    private static JObject CredentialSnapshot() => JObject.Parse("""
        {"Settings":{"LoopSleepTimer":5},"TorrentClients":{"before":{"Host":"old","Password":"old-secret"},"seed.box":{"Host":"old","Port":8080,"Password":"old-secret","Disabled":false}},
        "ArrInstances":{"Radarr":{"URI":"old","APIKey":"old-key","EntrySearch":{"SearchRequestsEvery":5,"Ombi":{"OmbiURI":"old","OmbiAPIKey":"old-key","SkipTLSVerify":false},"Overseerr":{"OverseerrURI":"old","OverseerrAPIKey":"old-key","SkipTLSVerify":false}}}},
        "WebUI":{"OIDC":{"Authority":"old","ClientSecret":"old-secret"}}}
        """);

    private static JObject WithRename(JObject baseline)
    {
        var candidate = (JObject)baseline.DeepClone();
        var clients = (JObject)candidate["TorrentClients"]!;
        clients["after"] = clients["before"]!.DeepClone();
        clients.Remove("before");
        return candidate;
    }

}
