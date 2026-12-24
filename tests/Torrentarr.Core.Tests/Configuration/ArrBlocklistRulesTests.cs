using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ArrBlocklistRulesTests
{
    [Theory]
    [InlineData("sonarr", "arr-rule:sample", "Sample", true)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). New Quality is HDTV", true)]
    [InlineData("radarr", "arr-rule:movie-quality", "Not an upgrade for existing movie file. New Quality is HDTV", true)]
    [InlineData("radarr", "arr-rule:movie-quality", "Not a quality upgrade for existing movie file(s)", true)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing movie file. New Quality is HDTV", false)]
    [InlineData("sonarr", "arr-rule:sample", "Unable to determine if file is a sample", false)]
    [InlineData("sonarr", "arr-rule:sample-indeterminate", "Sample", false)]
    [InlineData("radarr", "arr-rule:invalid-movie", "Invalid movie", true)]
    [InlineData("sonarr", "arr-rule:invalid-movie", "Invalid movie", false)]
    [InlineData("lidarr", "arr-rule:track-quality", "Not an upgrade for existing track file(s). New Quality is FLAC", true)]
    [InlineData("readarr", "arr-rule:book-match", "Book match is not close enough: 10% vs 80% mismatch", true)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV.", true)]
    [InlineData("sonarr", "arr-rule:episode-quality-legacy", "Not an upgrade for existing episode file(s). Existing quality: WEB 1080p. New Quality HDTV.", true)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s)", true)]
    [InlineData("radarr", "arr-rule:movie-quality", "Not an upgrade for existing movie file(s)", true)]
    [InlineData("radarr", "arr-rule:movie-quality-legacy", "Not an upgrade for existing movie file. Existing quality: WEB 1080p. New Quality HDTV.", true)]
    [InlineData("radarr", "Not an upgrade for existing episode file(s)", "Not an upgrade for existing movie file. Existing quality: WEB 1080p. New Quality HDTV.", true)]
    [InlineData("radarr", "Not a preferred word upgrade for existing episode file(s)", "Not a Custom Format upgrade for existing movie file(s). New: [HD] (10) do not improve on Existing: [HDR] (20)", true)]
    [InlineData("radarr", "arr-rule:movie-quality", "Not an upgrade for existing episode file(s)", false)]
    [InlineData("sonarr", "arr-rule:episode-quality", "Not a quality revision upgrade for existing episode file(s)", false)]
    [InlineData("sonarr", "arr-rule:episode-full-season", "Single episode file contains all episodes in seasons", true)]
    [InlineData("sonarr", "arr-rule:episode-full-season-legacy", "Single episode file contains all episodes in seasons. Review file name or manually import", true)]
    [InlineData("radarr", "arr-rule:episode-full-season", "Single episode file contains all episodes in seasons", false)]
    [InlineData("radarr", "arr-rule:movie-quality", "Not an upgrade for existing movie file. Existing quality: WEB 1080p. New Quality HDTV. Extra", false)]
    [InlineData("lidarr", "Not a preferred word upgrade for existing album file(s)", "Not an upgrade for existing track file(s)", false)]
    [InlineData("radarr", "arr-exact:Not an upgrade for existing episode file(s)", "Not an upgrade for existing movie file(s)", false)]
    [InlineData("radarr", "arr-rule:episode-full-season-legacy", "arr-rule:episode-full-season-legacy", false)]
    [InlineData("lidarr", "arr-rule:movie-quality-legacy", "arr-rule:movie-quality-legacy", false)]
    [InlineData("lidarr", "arr-exact:arr-rule:movie-quality-legacy", "arr-rule:movie-quality-legacy", true)]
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

    [Theory]
    [InlineData("sonarr", "arr-rule:movie-quality-legacy", "arr-rule:episode-quality")]
    [InlineData("sonarr", "arr-rule:episode-full-season-legacy", "arr-rule:episode-full-season")]
    [InlineData("sonarr", "Single episode file contains all episodes in seasons", "arr-rule:episode-full-season")]
    [InlineData("radarr", "Not an upgrade for existing episode file(s)", "arr-rule:movie-quality")]
    [InlineData("radarr", "Not a preferred word upgrade for existing episode file(s)", "arr-rule:custom-format-upgrade")]
    [InlineData("sonarr", "Not a quality revision upgrade for existing movie file(s)", "arr-rule:episode-revision")]
    [InlineData("lidarr", "Not a preferred word upgrade for existing album file(s)", "Not a preferred word upgrade for existing album file(s)")]
    [InlineData("readarr", "Not an upgrade for existing movie file(s)", "Not an upgrade for existing movie file(s)")]
    [InlineData("readarr", "arr-rule:movie-quality-legacy", "arr-rule:movie-quality-legacy")]
    [InlineData("radarr", "arr-rule:episode-full-season-legacy", "arr-rule:episode-full-season-legacy")]
    [InlineData("radarr", "arr-exact:Not an upgrade for existing episode file(s)", "arr-exact:Not an upgrade for existing episode file(s)")]
    public void NormalizeMigratesOnlyVerifiedEquivalentRules(string kind, string entry, string expected)
    {
        var cfg = new TorrentarrConfig();
        cfg.ArrInstances[kind] = new ArrInstanceConfig { Type = kind, ArrErrorCodesToBlocklist = [entry] };
        ArrBlocklistRules.Normalize(cfg);
        cfg.ArrInstances[kind].ArrErrorCodesToBlocklist.Should().Equal(expected);
        ArrBlocklistRules.Normalize(cfg);
        cfg.ArrInstances[kind].ArrErrorCodesToBlocklist.Should().Equal(expected);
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
        field.ruleOptions.Should().NotBeNull().And.BeEmpty("static schema only marks the versioned selector, never exposes stale wording");
        var choices = ArrBlocklistRules.Options;
        choices.Select(choice => choice.id).Should().OnlyHaveUniqueItems();
        choices.Select(choice => choice.id).Should().NotContain(new[] { "arr-rule:episode-quality-legacy", "arr-rule:movie-quality-legacy", "arr-rule:episode-full-season-legacy" });
        choices.Should().AllSatisfy(choice => choice.arrKinds.Should().NotBeEmpty());
        choices.Single(choice => choice.id == "arr-rule:sample").arrKinds.Should().BeEquivalentTo(new[] { "radarr", "sonarr" });
    }

    [Theory]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s)")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:custom-format-upgrade", "Not a preferred word upgrade for existing episode file(s)")]
    [InlineData("sonarr", "4.0.20.3014", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). Existing quality: {quality}. New Quality {quality}.")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:episode-full-season", "Single episode file contains all episodes in seasons. Review file name or manually import")]
    [InlineData("radarr", "3.2.2.5080", "arr-rule:movie-quality", "Not an upgrade for existing movie file(s)")]
    [InlineData("radarr", "4.0.5.5981", "arr-rule:movie-quality", "Not an upgrade for existing movie file(s)")]
    [InlineData("sonarr", "3.0.10.1566", "arr-rule:episode-quality", "Not an upgrade for existing episode file(s). New Quality is {quality}")]
    [InlineData("radarr", "4.2.0.6438", "arr-rule:movie-quality", "Not a quality upgrade for existing movie file(s)")]
    [InlineData("radarr", "5.0.0.7952", "arr-rule:movie-quality", "Not an upgrade for existing movie file. New Quality is {quality}")]
    [InlineData("radarr", "6.0.0.10217", "arr-rule:movie-quality", "Not an upgrade for existing movie file. Existing quality: {quality}. New Quality {quality}.")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:movie-quality", "Not an upgrade for existing movie file. Existing quality: {quality}. New Quality {quality}.")]
    [InlineData("lidarr", "3.1.6.5079", "arr-rule:track-quality", "Not an upgrade for existing track file(s). New Quality is {quality}")]
    [InlineData("readarr", "0.4.9.2730", "arr-rule:book-upgrade", "Not an upgrade for existing book file(s)")]
    public void UsesExactReleasedVersionWording(string arr, string version, string id, string expected)
    {
        var options = ArrBlocklistRules.OptionsForVersion(arr, version);
        options.Should().ContainSingle(option => option.id == id).Which.label.Should().Be(expected);
        options.Should().OnlyContain(option => option.arrKinds.Contains(arr));
        options.Select(option => option.id).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void DoesNotShowHistoricalOrUnverifiedWording()
    {
        ArrBlocklistRules.OptionsForVersion("sonarr", "3.0.10.1567").Should().Contain(option => option.id == "arr-rule:episode-language-legacy");
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0.0.3190").Should().NotContain(option => option.id == "arr-rule:episode-language-legacy");
        ArrBlocklistRules.OptionsForVersion("radarr", "3.2.2.5080").Should().NotContain(option => option.id == "arr-rule:custom-format-upgrade");
        ArrBlocklistRules.OptionsForVersion("lidarr", "3.1.6.5079").Should().NotContain(option => option.id == "arr-rule:track-preferred-word-legacy");
        ArrBlocklistRules.OptionsForVersion("sonarr", "7.1.2.11103").Should().BeEmpty("another Arr's tag is not valid");
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0").Should().BeEmpty("no exact source identity");
        ArrBlocklistRules.OptionsForVersion("sonarr", null).Should().BeEmpty();
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0.0.99999").Should().BeEmpty("a future build is not source-verified");
    }

}
