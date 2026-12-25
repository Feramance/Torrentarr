using FluentAssertions;
using Torrentarr.Core.Configuration;
using Xunit;

namespace Torrentarr.Core.Tests.Configuration;

public class ArrBlocklistRulesTests
{
    [Theory]
    [InlineData("sonarr", "arr-rule:sample", "Sample", true)]
    [InlineData("sonarr", "arr-rule:executable-extension", "Caution: Found executable file", true)]
    [InlineData("sonarr", "arr-rule:dangerous-extension", "Caution: Found potentially dangerous file", true)]
    [InlineData("sonarr", "arr-rule:series-title-mismatch", "Series title mismatch, automatic import is not possible.", true)]
    [InlineData("radarr", "arr-rule:movie-title-mismatch", "Movie title mismatch, Manual Import required.", true)]
    [InlineData("sonarr", "arr-rule:series-grab-title-mismatch-legacy", "Found matching series via grab history, but release title doesn't match series title. Automatic import is not possible.", true)]
    [InlineData("sonarr", "arr-rule:series-id-match", "Found matching series via grab history, but release title doesn't match series title. Automatic import is not possible.", false)]
    [InlineData("sonarr", "arr-rule:multi-season-download", "Multi-season download, unable to import automatically", true)]
    [InlineData("sonarr", "arr-rule:episode-multi-season", "Multi-season download, unable to import automatically", false)]
    [InlineData("sonarr", "arr-rule:ambiguous-series-import", "Unable to import automatically, found multiple series: Example 1, Example 2", true)]
    [InlineData("sonarr", "arr-rule:sonarr-failed-ungrabbed-legacy", "Download wasn't grabbed by sonarr, skipping", true)]
    [InlineData("readarr", "arr-rule:readarr-failed-ungrabbed", "Download wasn't grabbed by Readarr, skipping", true)]
    [InlineData("readarr", "arr-rule:readarr-ungrabbed", "Download wasn't grabbed by Readarr, skipping", false)]
    [InlineData("lidarr", "arr-rule:readarr-failed-ungrabbed", "Download wasn't grabbed by Readarr, skipping", false)]
    [InlineData("radarr", "arr-rule:radarr-failed-ungrabbed-legacy", "Download wasn't grabbed by Radarr, skipping", true)]
    [InlineData("sonarr", "arr-rule:sonarr-ungrabbed", "Download wasn't grabbed by sonarr, skipping", false)]
    [InlineData("radarr", "arr-rule:radarr-ungrabbed", "Download wasn't grabbed by Radarr, skipping", false)]
    [InlineData("sonarr", "arr-rule:sonarr-failed-ungrabbed", "Download has failed wasn't grabbed by Sonarr, skipping automatic download handling", true)]
    [InlineData("sonarr", "arr-rule:sonarr-failed-ungrabbed", "Download is encrypted and wasn't grabbed by Sonarr, skipping automatic download handling", false)]
    [InlineData("radarr", "arr-rule:radarr-encrypted-ungrabbed", "Download is encrypted and wasn't grabbed by Radarr, skipping automatic download handling", true)]
    [InlineData("radarr", "arr-rule:movie-multipart", "File is suspected multi-part file, Radarr doesn't support", true)]
    [InlineData("radarr", "arr-rule:dangerous-file", "Caution: Found potentially dangerous file with extension: .lnk", true)]
    [InlineData("radarr", "arr-rule:dangerous-file", "Caution: Found potentially dangerous file", true)]
    [InlineData("radarr", "arr-rule:executable-file", "Caution: Found executable file with extension: '.exe'", true)]
    [InlineData("sonarr", "arr-rule:executable-extension", "Caution: Found executable file with extension: .exe, .sh", true)]
    [InlineData("sonarr", "arr-rule:executable-extension", "Caution: Found executable file with extension: '.exe'", true)]
    [InlineData("sonarr", "arr-rule:rejected-extension", "Caution: Found file with user defined rejected extension: .abc, .def", true)]
    [InlineData("sonarr", "arr-rule:rejected-extension", "Caution: Found executable file with user defined rejected extension: '.abc'", true)]
    [InlineData("sonarr", "arr-rule:unsupported-video-extension", "Invalid video file, unsupported extension: '.abc'", true)]
    [InlineData("radarr", "arr-rule:unsupported-video-extension", "Invalid video file, unsupported extension: '.abc'", true)]
    [InlineData("lidarr", "arr-rule:unsupported-video-extension", "Invalid video file, unsupported extension: '.abc'", false)]
    [InlineData("sonarr", "arr-rule:series-title-mismatch", "Series title mismatch; automatic import is not possible.", true)]
    [InlineData("sonarr", "arr-rule:series-id-match", "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible.", true)]
    [InlineData("radarr", "arr-rule:movie-title-mismatch", "Movie title mismatch, automatic import is not possible.", true)]
    [InlineData("sonarr", "arr-rule:invalid-local-sonarr-path", "[/downloads/example] is not a valid local path. You may need a Remote Path Mapping.", true)]
    [InlineData("radarr", "arr-rule:invalid-local-sonarr-path", "[/downloads/example] is not a valid local path. You may need a Remote Path Mapping.", false)]
    [InlineData("sonarr", "arr-rule:ambiguous-series-import", "Unable to import automatically. Matches multiple series: Example 1, Example 2", true)]
    [InlineData("sonarr", "arr-rule:ambiguous-series-import", "Matches multiple series: Example 1, Example 2", false)]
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
    [InlineData("sonarr", "Series title mismatch, automatic import is not possible.", "arr-rule:series-title-mismatch")]
    [InlineData("radarr", "Movie title mismatch, Manual Import required.", "arr-rule:movie-title-mismatch")]
    [InlineData("sonarr", "Caution: Found potentially dangerous file", "arr-rule:dangerous-extension")]
    [InlineData("sonarr", "Caution: Found executable file", "arr-rule:executable-extension")]
    [InlineData("sonarr", "Series title mismatch; automatic import is not possible.", "arr-rule:series-title-mismatch")]
    [InlineData("sonarr", "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible.", "arr-rule:series-id-match")]
    [InlineData("radarr", "Movie title mismatch, automatic import is not possible.", "arr-rule:movie-title-mismatch")]
    [InlineData("sonarr", "[/downloads/example] is not a valid local path. You may need a Remote Path Mapping.", "[/downloads/example] is not a valid local path. You may need a Remote Path Mapping.")]
    [InlineData("sonarr", "arr-rule:episode-full-season-legacy", "arr-rule:episode-full-season")]
    [InlineData("sonarr", "Single episode file contains all episodes in seasons", "arr-rule:episode-full-season")]
    [InlineData("radarr", "Not an upgrade for existing episode file(s)", "arr-rule:movie-quality")]
    [InlineData("radarr", "Not a preferred word upgrade for existing episode file(s)", "arr-rule:custom-format-upgrade")]
    [InlineData("sonarr", "Not a quality revision upgrade for existing movie file(s)", "arr-rule:episode-revision")]
    [InlineData("lidarr", "Not a preferred word upgrade for existing album file(s)", "Not a preferred word upgrade for existing album file(s)")]
    [InlineData("readarr", "Download wasn't grabbed by Readarr, skipping", "arr-rule:readarr-failed-ungrabbed")]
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
        const string legacyTitle = "One or more episodes expected in this release were not imported or missing";
        ArrBlocklistRules.MatchesTitle("sonarr", ["arr-rule:episodes-not-imported"], legacyTitle).Should().BeTrue();
        ArrBlocklistRules.MatchesTitle("sonarr", [legacyTitle], title).Should().BeTrue();
        ArrBlocklistRules.MatchesTitle("sonarr", ["arr-exact:" + legacyTitle], title).Should().BeFalse();
        ArrBlocklistRules.MatchesTitle("sonarr", ["arr-exact:" + legacyTitle], legacyTitle).Should().BeTrue();
        ArrBlocklistRules.MatchesTitle("radarr", ["arr-rule:episodes-not-imported"], legacyTitle).Should().BeFalse();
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
    [InlineData("sonarr", "4.0.0.741", "arr-rule:executable-extension", "Caution: Found executable file")]
    [InlineData("sonarr", "4.0.11.2724", "arr-rule:dangerous-extension", "Caution: Found potentially dangerous file")]
    [InlineData("sonarr", "3.0.7.1477", "arr-rule:series-grab-title-mismatch-legacy", "Found matching series via grab history, but release title doesn't match series title. Automatic import is not possible.")]
    [InlineData("sonarr", "5.0.0.2569", "arr-rule:multi-season-download", "Multi-season download, unable to import automatically")]
    [InlineData("sonarr", "3.0.5.1144", "arr-rule:series-title-mismatch", "Series title mismatch, automatic import is not possible.")]
    [InlineData("sonarr", "4.0.0.741", "arr-rule:ambiguous-series-import", "Unable to import automatically, found multiple series: {series}")]
    [InlineData("radarr", "4.5.1.7282", "arr-rule:movie-title-mismatch", "Movie title mismatch, Manual Import required.")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:episodes-not-imported", "One or more episodes expected in this release were not imported or missing")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:sonarr-failed-ungrabbed-legacy", "Download wasn't grabbed by sonarr, skipping")]
    [InlineData("radarr", "3.2.2.5080", "arr-rule:radarr-failed-ungrabbed-legacy", "Download wasn't grabbed by Radarr, skipping")]
    [InlineData("radarr", "3.2.2.5080", "arr-rule:movie-multipart", "File is suspected multi-part file, Radarr doesn't support")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:executable-extension", "Caution: Found executable file with extension: {extensions}")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:rejected-extension", "Caution: Found file with user defined rejected extension: {extensions}")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:unsupported-video-extension", "Invalid video file, unsupported extension: '{extension}'")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:dangerous-file", "Caution: Found potentially dangerous file with extension: {extension}")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:executable-file", "Caution: Found executable file with extension: '{extension}'")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:unsupported-video-extension", "Invalid video file, unsupported extension: '{extension}'")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:sonarr-encrypted-ungrabbed", "Download is encrypted and wasn't grabbed by Sonarr, skipping automatic download handling")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:radarr-failed-ungrabbed", "Download has failed wasn't grabbed by Radarr, skipping automatic download handling")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:series-title-mismatch", "Series title mismatch; automatic import is not possible.")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:series-id-match", "Found matching series via grab history, but release was matched to series by ID. Automatic import is not possible.")]
    [InlineData("sonarr", "3.0.10.1567", "arr-rule:invalid-local-sonarr-path", "[{path}] is not a valid local path. You may need a Remote Path Mapping.")]
    [InlineData("radarr", "3.2.2.5080", "arr-rule:movie-title-mismatch", "Movie title mismatch, automatic import is not possible.")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:ambiguous-series-import", "Unable to import automatically. Matches multiple series: {series}")]
    [InlineData("sonarr", "5.0.0.3190", "arr-rule:series-title-mismatch", "Series title mismatch; automatic import is not possible. Check the download troubleshooting entry on the wiki for common causes.")]
    [InlineData("radarr", "7.1.2.11103", "arr-rule:movie-title-mismatch", "Movie title mismatch, automatic import is not possible. Manual Import required.")]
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
    [InlineData("readarr", "0.1.0.1248", "arr-rule:readarr-failed-ungrabbed", "Download wasn't grabbed by Readarr, skipping")]
    [InlineData("readarr", "0.4.18.2805", "arr-rule:readarr-failed-ungrabbed", "Download wasn't grabbed by Readarr, skipping")]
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
        ArrBlocklistRules.OptionsForVersion("sonarr", "3.0.10.1567").Should().NotContain(option => option.id == "arr-rule:ambiguous-series-import");
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0.0.3190").Should().NotContain(option => option.id == "arr-rule:episode-language-legacy");
        ArrBlocklistRules.OptionsForVersion("radarr", "3.2.2.5080").Should().NotContain(option => option.id == "arr-rule:custom-format-upgrade");
        ArrBlocklistRules.OptionsForVersion("lidarr", "3.1.6.5079").Should().NotContain(option => option.id == "arr-rule:track-preferred-word-legacy");
        ArrBlocklistRules.OptionsForVersion("sonarr", "7.1.2.11103").Should().BeEmpty("another Arr's tag is not valid");
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0").Should().BeEmpty("no exact source identity");
        ArrBlocklistRules.OptionsForVersion("sonarr", null).Should().BeEmpty();
        ArrBlocklistRules.OptionsForVersion("sonarr", "5.0.0.99999").Should().BeEmpty("a future build is not source-verified");
    }

}
