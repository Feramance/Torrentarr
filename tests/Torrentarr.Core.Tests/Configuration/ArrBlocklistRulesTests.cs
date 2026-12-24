using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ArrBlocklistRulesTests
{
    [Theory]
    [InlineData("sonarr", "arr-rule:sample", "Sample", true)]
    [InlineData("sonarr", "arr-rule:sample", "Unable to determine if file is a sample", false)]
    [InlineData("sonarr", "arr-rule:sample-indeterminate", "Sample", false)]
    [InlineData("radarr", "arr-rule:invalid-movie", "Invalid movie", true)]
    [InlineData("sonarr", "arr-rule:invalid-movie", "Invalid movie", false)]
    [InlineData("lidarr", "arr-rule:track-quality", "Not an upgrade for existing track file(s). New Quality is FLAC", true)]
    [InlineData("readarr", "arr-rule:book-match", "Book match is not close enough: 10% vs 80% mismatch", true)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV.", true)]
    [InlineData("sonarr", "arr-rule:episode-quality-legacy", "Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV.", false)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Prefix Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV.", false)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV. Extra", false)]
    [InlineData("sonarr", "arr-rule:custom-format-upgrade", "Not a Custom Format upgrade for existing episode file(s). New: [HD] (10) do not improve on Existing: [HDR] (20)", true)]
    [InlineData("radarr", "arr-rule:custom-format-upgrade", "Not a Custom Format upgrade for existing episode file(s). New: [HD] (10) do not improve on Existing: [HDR] (20)", false)]
    [InlineData("radarr", "Not a preferred word upgrade for existing movie file(s)", "Not a Custom Format upgrade for existing movie file(s).", true)]
    [InlineData("sonarr", "arr-exact:arr-rule:sample", "arr-rule:sample", true)]
    [InlineData("sonarr", "arr-exact:arr-rule:sample", "Sample", false)]
    [InlineData("sonarr", "custom user rejection", "custom user rejection", true)]
    [InlineData("sonarr", "custom user rejection", "Custom user rejection", false)]
    [InlineData("sonarr", "custom user rejection", "a custom user rejection", false)]
    public void OnlySelectedRuleMatchesItsArrAndMessage(string arrType, string entry, string message, bool expected)
    {
        ArrBlocklistRules.Matches(arrType, [entry], message).Should().Be(expected);
        ArrBlocklistRules.Matches(arrType, [], message).Should().BeFalse();
    }

    [Fact]
    public void NormalizePreservesSpecificStringsAndDisabledLists()
    {
        const string specific = "No files found are eligible for import in /some-folder";
        const string score = "Not a Custom Format upgrade for existing episode file(s). New: [] (1) do not improve on Existing: [HD] (2)";
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances["Sonarr-TV"] = new ArrInstanceConfig
        {
            Type = "sonarr",
            ArrErrorCodesToBlocklist = ["Sample", specific, score, "  unknown  ", "Sample"]
        };
        cfg.ArrInstances["Radarr"] = new ArrInstanceConfig { Type = "radarr" };
        ArrBlocklistRules.Normalize(cfg);
        var choices = cfg.ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist;
        choices.Should().Equal("arr-rule:sample", specific, score, "  unknown  ");
        ArrBlocklistRules.Matches("sonarr", choices, specific).Should().BeTrue();
        ArrBlocklistRules.Matches("sonarr", choices, specific + "2").Should().BeFalse();
        ArrBlocklistRules.Matches("sonarr", choices, score.Replace("(1)", "(3)")).Should().BeFalse();
        ArrBlocklistRules.Matches("sonarr", choices, "  unknown  ").Should().BeTrue();
        ArrBlocklistRules.Matches("sonarr", choices, "unknown").Should().BeFalse();
        cfg.ArrInstances["Radarr"].ArrErrorCodesToBlocklist.Should().BeEmpty();

        ArrBlocklistRules.Normalize(cfg);
        cfg.ArrInstances["Sonarr-TV"].ArrErrorCodesToBlocklist.Should().Equal(choices);
    }

    [Fact]
    public void TitleOnlyMatchesRequireVerifiedKnownWarning()
    {
        const string title = "One or more episodes expected in this release were not imported or missing from the release";
        ArrBlocklistRules.MatchesTitle("sonarr", ["arr-rule:episodes-not-imported"], title).Should().BeTrue();
        ArrBlocklistRules.MatchesTitle("radarr", ["arr-rule:episodes-not-imported"], title).Should().BeFalse();
        ArrBlocklistRules.MatchesTitle("sonarr", ["Sample"], "Sample").Should().BeFalse();
        ArrBlocklistRules.MatchesTitle("sonarr", ["any user string"], "any user string").Should().BeFalse();
    }

    [Fact]
    public void SchemaUsesUniqueAppSpecificCatalogueIds()
    {
        var field = ConfigSchemaBuilder.Sections["Arr"].Single(field => field.key == "ArrErrorCodesToBlocklist");
        field.ruleOptions.Should().BeEquivalentTo(ArrBlocklistRules.Options);
        var choices = field.ruleOptions!;
        choices.Select(choice => choice.id).Should().OnlyHaveUniqueItems();
        choices.Should().AllSatisfy(choice => choice.arrKinds.Should().NotBeEmpty());
        choices.Single(choice => choice.id == "arr-rule:sample").arrKinds.Should().BeEquivalentTo(new[] { "radarr", "sonarr" });
    }
}
