using FluentAssertions;
using Torrentarr.Core.Configuration;
using Torrentarr.Infrastructure.Services;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.Services;

public class ArrConnectionTestCredentialsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolvesUnchangedSavedIdentityAndKeepsExplicitCredentials(bool explicitKey)
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-one"] = new()
        {
            Type = "radarr",
            URI = "https://fixture.test/radarr",
            APIKey = "fixture-secret",
            SkipTLSVerify = false
        };

        string? uri = explicitKey ? "https://fixture.test/edited" : "https://FIXTURE.test/radarr/";
        string? key = explicitKey ? "new-fixture-key" : null;
        bool? skipTls = explicitKey;
        ArrConnectionTestCredentials.Resolve(config, "Radarr-one", "RADARR", ref uri, ref key, ref skipTls).Should().BeNull();
        uri.Should().Be(explicitKey ? "https://fixture.test/edited" : "https://fixture.test/radarr");
        key.Should().Be(explicitKey ? "new-fixture-key" : "fixture-secret");
        skipTls.Should().Be(explicitKey);
    }
}
