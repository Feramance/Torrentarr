using FluentAssertions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ConfigCredentialPreservationTests
{
    [Fact]
    public void LiteralClientIdAndVerifiedRenameRetainOnlyTheirOwnCredentials()
    {
        var current = new TorrentarrConfig();
        current.ArrInstances["Radarr-old"] = new()
        {
            APIKey = "arr-key",
            Search = new() { Ombi = new() { OmbiAPIKey = "ombi-key" }, Overseerr = new() { OverseerrAPIKey = "overseerr-key" } }
        };
        current.TorrentClients["seed.box"] = new() { Password = "owner-secret", APIKey = "owner-key" };
        current.TorrentClients["other"] = new() { Password = "other-secret" };
        var candidate = new TorrentarrConfig();
        candidate.TorrentClients["SEED.BOX"] = new() { Password = "[redacted]", APIKey = "" };
        candidate.TorrentClients["other"] = new() { Password = "new-password" };
        candidate.ArrInstances["Radarr-new"] = new()
        {
            APIKey = "[redacted]",
            Search = new() { Ombi = new() { OmbiAPIKey = "[redacted]" }, Overseerr = new() { OverseerrAPIKey = "[redacted]" } }
        };
        ConfigRenameHelper.PreserveRedactedSecrets(current, candidate, new JObject { ["Radarr-old"] = "Radarr-new" });
        candidate.TorrentClients["SEED.BOX"].Password.Should().Be("owner-secret");
        candidate.TorrentClients["SEED.BOX"].APIKey.Should().BeEmpty();
        candidate.TorrentClients["other"].Password.Should().Be("new-password");
        candidate.ArrInstances["Radarr-new"].APIKey.Should().Be("arr-key");
        candidate.ArrInstances["Radarr-new"].Search.Ombi!.OmbiAPIKey.Should().Be("ombi-key");
        candidate.ArrInstances["Radarr-new"].Search.Overseerr!.OverseerrAPIKey.Should().Be("overseerr-key");
    }

    [Theory]
    [InlineData("client")]
    [InlineData("arr")]
    [InlineData("oidc")]
    [InlineData("ombi")]
    [InlineData("already-redacted")]
    public void UnboundPlaceholderCannotCreateCredential(string scope)
    {
        var current = new TorrentarrConfig();
        current.TorrentClients["existing"] = new() { Password = "private" };
        current.ArrInstances["Radarr-existing"] = new() { APIKey = "private" };
        var candidate = new TorrentarrConfig();
        if (scope == "client") candidate.TorrentClients["new"] = new() { Password = "[redacted]" };
        if (scope == "arr") candidate.ArrInstances["Radarr-new"] = new() { APIKey = "[redacted]" };
        if (scope == "oidc") candidate.WebUI.OIDC = new() { ClientSecret = "[redacted]" };
        if (scope == "ombi") candidate.ArrInstances["Radarr-existing"] = new() { Search = new() { Ombi = new() { OmbiAPIKey = "[redacted]" } } };
        if (scope == "already-redacted") { current.WebUI.Token = "[redacted]"; candidate.WebUI.Token = "[redacted]"; }
        FluentActions.Invoking(() => ConfigRenameHelper.PreserveRedactedSecrets(current, candidate)).Should()
            .Throw<ArgumentException>().WithMessage("*same configuration scope*");
    }
}
