using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class MaintenanceConfigValidationTests
{
    [Fact]
    public void NullMaintenance_ReturnsValidationError()
    {
        var config = new TorrentarrConfig();
        config.TorrentClients["one"] = new() { Maintenance = null! };
        ConfigValidationHelper.ValidateTorrentClients(config).Ok.Should().BeFalse();
    }

    [Theory]
    [InlineData("PrivateTag", "alpha,beta", false)]
    [InlineData("TrackerErrorTag", "alpha, beta", false)]
    [InlineData("Hardlinks.Tag", "alpha,beta", false)]
    [InlineData("Hardlinks.Tag", " ", false)]
    [InlineData("PrivateTag", " private label ", true)]
    [InlineData("TrackerErrorTag", " issue ", true)]
    [InlineData("Hardlinks.Tag", " noHL ", true)]
    public void SingleMaintenanceTagSaveRejectsAmbiguousNamesWithoutBreakingLegacyLoad(string field, string value, bool valid)
    {
        var config = new TorrentarrConfig();
        var client = new TorrentClientInstanceConfig { Host = "localhost" };
        config.TorrentClients["one"] = client;
        client.Maintenance.Enabled = true;
        client.Maintenance.Hardlinks.Enabled = true;
        if (field == "PrivateTag") client.Maintenance.AutomaticManagement.PrivateTag = value;
        else if (field == "TrackerErrorTag") client.Maintenance.AutomaticManagement.TrackerErrorTag = value;
        else client.Maintenance.Hardlinks.Tag = value;
        MaintenanceConfigValidation.Validate(client.Maintenance).Should().BeNull("legacy disk configuration remains loadable for repair");
        var result = ConfigValidationHelper.ValidateTorrentClients(config);
        result.Ok.Should().Be(valid);
        if (!valid) result.Error.Should().Contain(field);
    }

    [Theory]
    [InlineData("relative", false)]
    [InlineData("/downloads/../etc", false)]
    [InlineData("/downloads", true)]
    [InlineData("C:\\Downloads", true)]
    public void Mapping_RequiresAbsolutePathsWithoutTraversal(string clientPath, bool valid)
    {
        var config = new MaintenanceConfig { PathMappings = [new() { ClientPath = clientPath, LocalPath = Path.GetTempPath() }] };
        (MaintenanceConfigValidation.Validate(config) == null).Should().Be(valid);
    }

    [Fact]
    public void Mappings_RejectNormalizedDuplicates()
    {
        var config = new MaintenanceConfig { PathMappings = [new() { ClientPath = "C:\\Downloads", LocalPath = Path.GetTempPath() }, new() { ClientPath = "c:/downloads/", LocalPath = Path.GetTempPath() }] };
        MaintenanceConfigValidation.Validate(config).Should().Contain("duplicates");
    }

    [Fact]
    public void Mappings_KeepDistinctPosixCaseAndLiteralBackslashes()
    {
        var root = Path.GetTempPath();
        var storage = new MaintenanceConfig
        {
            PathMappings =
            [
                new() { ClientPath = "/downloads/Movies", LocalPath = root },
                new() { ClientPath = "/downloads/movies", LocalPath = root },
                new() { ClientPath = @"/downloads/A\B", LocalPath = root },
                new() { ClientPath = "/downloads/A/B", LocalPath = root }
            ]
        };
        MaintenanceConfigValidation.Validate(storage).Should().BeNull();
        StorageConfigurationValidation.Validate(new() { Maintenance = storage }).Should().BeNull();
    }

    [Theory]
    [InlineData("relative", false)]
    [InlineData("/downloads/../other", false)]
    [InlineData(@"/downloads/A\B", true)]
    [InlineData(@"\\server\share\downloads", true)]
    [InlineData("//server", false)]
    public void CategoryMappings_RequireVerifiedNativeAbsolutePrefix(string path, bool valid)
    {
        var config = new MaintenanceConfig { CategoryMappings = [new() { ClientPath = path, Category = "seed" }] };
        (MaintenanceConfigValidation.Validate(config) == null).Should().Be(valid);
    }

}
