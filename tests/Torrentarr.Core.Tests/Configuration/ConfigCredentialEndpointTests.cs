using FluentAssertions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

[Collection("Configuration environment")]
public class ConfigCredentialEndpointTests
{
    [Theory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("username")]
    [InlineData("auth")]
    [InlineData("tls")]
    [InlineData("arr")]
    [InlineData("arr-tls")]
    [InlineData("ombi")]
    [InlineData("ombi-tls")]
    [InlineData("overseerr")]
    [InlineData("overseerr-tls")]
    [InlineData("oidc")]
    [InlineData("oidc-client")]
    public void ChangedConnectionRejectsOldRedactedCredentialButAcceptsExplicitReentry(string change)
    {
        var prior = Fixture("private");
        var candidate = Fixture("[redacted]");
        Change(candidate, change);
        FluentActions.Invoking(() => ConfigRenameHelper.PreserveRedactedSecrets(prior, candidate)).Should()
            .Throw<ArgumentException>().WithMessage("*changed connection settings*").And.Message.Should().NotContain("private");
        var explicitInput = Fixture("private");
        Change(explicitInput, change);
        ConfigRenameHelper.PreserveRedactedSecrets(prior, explicitInput);
        var cleared = Fixture("");
        Change(cleared, change);
        ConfigRenameHelper.PreserveRedactedSecrets(prior, cleared);
    }

    [Theory]
    [InlineData("")]
    [InlineData("CHANGE_ME")]
    public void DefaultOrEmptyCredentialDoesNotPreventFirstConnectionSetup(string placeholder)
    {
        var prior = Fixture(placeholder);
        var candidate = Fixture("[redacted]");
        candidate.TorrentClients["seed"].Host = "new.example";
        candidate.ArrInstances["Radarr-fixture"].URI = "https://new.example";
        ConfigRenameHelper.PreserveRedactedSecrets(prior, candidate);
        candidate.TorrentClients["seed"].Password.Should().Be(placeholder);
        candidate.ArrInstances["Radarr-fixture"].APIKey.Should().Be(placeholder);
    }

    [Fact]
    public void EquivalentEndpointAndUnrelatedPresentationChangesKeepInheritedCredential()
    {
        var prior = Fixture("private");
        var candidate = Fixture("[redacted]");
        candidate.TorrentClients["seed"].Host = "http://OLD.EXAMPLE";
        candidate.TorrentClients["seed"].Disabled = true;
        candidate.ArrInstances["Radarr-fixture"].URI = "HTTPS://OLD.EXAMPLE/";
        candidate.ArrInstances["Radarr-fixture"].Search.SearchRequestsEvery = 42;
        candidate.WebUI.OIDC!.CallbackPath = "/changed-callback";
        ConfigRenameHelper.PreserveRedactedSecrets(prior, candidate);
        candidate.TorrentClients["seed"].Password.Should().Be("private");
        candidate.ArrInstances["Radarr-fixture"].APIKey.Should().Be("private");
        candidate.WebUI.OIDC.ClientSecret.Should().Be("private");
    }

    [Fact]
    public void RenameDoesNotInjectRawCredentialBeforeEndpointValidation()
    {
        var prior = Fixture("private");
        var renames = new JObject { ["seed"] = "renamed" };
        var changes = new JObject { ["TorrentClient.seed"] = null, ["TorrentClient.renamed.Host"] = "new.example" };
        ConfigRenameHelper.PreserveSecrets(prior, changes, renames);
        changes["TorrentClient.renamed.Password"]!.Value<string>().Should().Be("[redacted]");
        changes["TorrentClient.renamed.APIKey"]!.Value<string>().Should().Be("[redacted]");
        changes.ToString().Should().NotContain("private");
        var candidate = Fixture("[redacted]");
        var client = candidate.TorrentClients["seed"];
        candidate.TorrentClients.Remove("seed");
        candidate.TorrentClients["renamed"] = client;
        client.Host = "new.example";
        FluentActions.Invoking(() => ConfigRenameHelper.PreserveRedactedSecrets(prior, candidate, renames)).Should()
            .Throw<ArgumentException>().WithMessage("*changed connection settings*");
        client.Host = prior.TorrentClients["seed"].Host;
        ConfigRenameHelper.PreserveRedactedSecrets(prior, candidate, renames);
        client.Password.Should().Be("private");
    }

    private static TorrentarrConfig Fixture(string secret)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["seed"] = new() { Host = "old.example", Password = secret, APIKey = secret };
        config.ArrInstances["Radarr-fixture"] = new()
        {
            Type = "radarr",
            URI = "https://old.example",
            APIKey = secret,
            Search = new() { Ombi = new() { OmbiURI = "https://ombi.example", OmbiAPIKey = secret }, Overseerr = new() { OverseerrURI = "https://seerr.example", OverseerrAPIKey = secret } }
        };
        config.WebUI.OIDC = new() { Authority = "https://id.example", ClientId = "client", ClientSecret = secret };
        return config;
    }

    private static void Change(TorrentarrConfig config, string change)
    {
        var client = config.TorrentClients["seed"];
        var arr = config.ArrInstances["Radarr-fixture"];
        switch (change)
        {
            case "host": client.Host = "new.example"; break;
            case "port": client.Port = 1234; break;
            case "username": client.UserName = "new-user"; break;
            case "auth": client.AuthMode = "api-key"; break;
            case "tls": client.SkipTLSVerify = true; break;
            case "arr": arr.URI = "https://new.example"; break;
            case "arr-tls": arr.SkipTLSVerify = true; break;
            case "ombi": arr.Search.Ombi!.OmbiURI = "https://new.example"; break;
            case "ombi-tls": arr.Search.Ombi!.SkipTLSVerify = true; break;
            case "overseerr": arr.Search.Overseerr!.OverseerrURI = "https://new.example"; break;
            case "overseerr-tls": arr.Search.Overseerr!.SkipTLSVerify = true; break;
            case "oidc": config.WebUI.OIDC!.Authority = "https://new.example"; break;
            case "oidc-client": config.WebUI.OIDC!.ClientId = "other-client"; break;
        }
    }
}
