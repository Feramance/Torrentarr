using FluentAssertions;
using Newtonsoft.Json.Linq;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ConfigRenameHelperTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Rename_RestoresOnlyPlaceholders_AndKeepsExplicitSecrets(bool wholeSection)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new()
        {
            Password = "password",
        };
        var renamed = JObject.FromObject(config.TorrentClients["qBit"]);
        renamed["Password"] = "[redacted]";
        var changes = wholeSection ? new JObject { ["TorrentClient.qBit-renamed"] = renamed }
            : new JObject
            {
                ["TorrentClient.qBit-renamed.Password"] = "[redacted]",
            };
        ConfigRenameHelper.PreserveSecrets(config, changes, new JObject { ["qBit"] = "qBit-renamed" });
        (wholeSection ? changes["TorrentClient.qBit-renamed"]!["Password"] : changes["TorrentClient.qBit-renamed.Password"])!
            .Value<string>().Should().Be("[redacted]");
        changes["TorrentClient.qBit-renamed.Password"] = "new-password";
        ConfigRenameHelper.PreserveSecrets(config, changes, new JObject { ["qBit"] = "qBit-renamed" });
        changes["TorrentClient.qBit-renamed.Password"]!.Value<string>().Should().Be("new-password");
        config.TorrentClients["qBit"].Password.Should().Be("password");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalRename_RestoresNestedSecretsAndKeepsExplicitPassword(bool dotted)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["old"] = new()
        {
            Password = "secret",
        };
        var section = JObject.FromObject(config.TorrentClients["old"], Newtonsoft.Json.JsonSerializer.Create(new Newtonsoft.Json.JsonSerializerSettings
        { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() }));
        section["password"] = "[redacted]";
        var changes = dotted ? new JObject { ["TorrentClient.new"] = section }
            : new JObject { ["TorrentClient"] = new JObject { ["new"] = section } };
        ConfigRenameHelper.PreserveSecrets(config, changes, new JObject { ["old"] = "new" });
        section["password"]!.Value<string>().Should().Be("[redacted]");
        changes["TorrentClient.new.Password"].Should().BeNull();
        changes["TorrentClient.new.Password"] = "replacement";
        ConfigRenameHelper.PreserveSecrets(config, changes, new JObject { ["old"] = "new" });
        changes["TorrentClient.new.Password"]!.Value<string>().Should().Be("replacement");
    }

    [Fact]
    public void ArrRename_PreservesExistingApiKey()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-old"] = new() { APIKey = "secret" };
        var changes = new JObject { ["Radarr-new.APIKey"] = "[redacted]" };
        ConfigRenameHelper.PreserveSecrets(config, changes, new JObject { ["Radarr-old"] = "Radarr-new" });
        changes["Radarr-new.APIKey"]!.Value<string>().Should().Be("[redacted]");
    }

    [Theory]
    [InlineData("qBit-existing")]
    [InlineData("qBit-invalid.name")]
    public void Rename_RejectsInvalidDestination(string destination)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new();
        config.TorrentClients["qBit-existing"] = new();
        var action = () => ConfigRenameHelper.PreserveSecrets(config, new JObject(), new JObject { ["qBit"] = destination });
        action.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("TORRENTARR_CLIENT_TESTSOURCE_HOST")]
    [InlineData("TORRENTARR_CLIENT_TESTDESTINATION_PASSWORD")]
    public void ClientRenameRequiresRemovingEnvironmentScopeFirst(string variable)
    {
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "fixture");
            var config = new TorrentarrConfig();
            config.TorrentClients["testsource"] = new() { Password = "file-password" };
            var changes = new JObject { ["TorrentClient.testdestination.Password"] = "[redacted]" };
            var renames = new JObject { ["testsource"] = "testdestination" };
            FluentActions.Invoking(() => ConfigRenameHelper.PreserveSecrets(config, changes, renames))
                .Should().Throw<ArgumentException>().WithMessage("*environment overrides*before renaming*");
            changes["TorrentClient.testdestination.Password"]!.Value<string>().Should().Be("[redacted]");
            Environment.SetEnvironmentVariable(variable, null);
            ConfigRenameHelper.PreserveSecrets(config, changes, renames);
            changes["TorrentClient.testdestination.Password"]!.Value<string>().Should().Be("[redacted]");
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousArrAndClientRenameCannotCopyCredentials(bool sameSource)
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["Radarr-source"] = new() { Password = "secret" };
        config.ArrInstances[sameSource ? "radarr-source" : "radarr-destination"] = new() { Type = "radarr", APIKey = "arr-secret" };
        var changes = new JObject();
        FluentActions.Invoking(() => ConfigRenameHelper.PreserveSecrets(config, changes,
            new JObject { ["Radarr-source"] = "Radarr-destination" }))
            .Should().Throw<ArgumentException>().WithMessage("*ambiguous*Arr and torrent client IDs*");
        changes.Should().BeEmpty();
    }

    [Fact]
    public void ArrIdentityRenameCannotReuseAnExistingCaseAlias()
    {
        var config = new TorrentarrConfig();
        config.ArrInstances["Radarr-source"] = new() { Type = "radarr", APIKey = "fixture-secret" };
        config.ArrInstances["radarr-destination"] = new() { Type = "radarr" };
        var changes = new JObject();
        FluentActions.Invoking(() => ConfigRenameHelper.PreserveSecrets(config, changes,
            new JObject { ["Radarr-source"] = "Radarr-destination" })).Should().Throw<ArgumentException>();
        changes.Should().BeEmpty();
    }
}
