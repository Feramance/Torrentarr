using System.Collections.Concurrent;
using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Core.Configuration;
using Torrentarr.Core.Interfaces;
using Torrentarr.Core.Services;
using Torrentarr.Infrastructure.Database;
using Torrentarr.Infrastructure.Services;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class QBittorrentCompatibilityTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string ActionFields = "\"name\":\"fixture\",\"save_path\":\"/downloads\",\"state\":\"uploading\",\"progress\":1,\"ratio\":0,\"added_on\":1,\"completion_on\":2,\"last_activity\":2,\"time_active\":2,\"seeding_time\":1,\"eta\":0,\"size\":123,\"total_size\":123";
    private static string Torrent(string hash, string protectedFields = "\"category\":\"\",\"tags\":\"\",\"super_seeding\":false")
        => $"{{\"hash\":\"{hash}\",{protectedFields},{ActionFields}}}";

    [Theory]
    [InlineData("v4.1.0", "Movies", true)]
    [InlineData("v4.1.0", "Other", false)]
    [InlineData("v4.1.0", "Movies/4K", true)]
    [InlineData("v5.3.1", "Movies", true)]
    [InlineData("v5.3.1", "Movies/4K", true)]
    [InlineData("v5.3.1", "movies", false)]
    [InlineData("v5.3.1", "MoviesExtra", false)]
    [InlineData("v5.3.1", "", false)]
    public async Task CategoryInventoryRejectsTheEntireResponseOutsideNativeSubtree(string version, string secondCategory, bool valid)
    {
        string Row(string hash, string category) => Torrent(hash,
            $"\"category\":\"{category}\",\"tags\":\"\",\"super_seeding\":false");
        await using var server = new QBitServer(version)
        {
            Inventory = $"[{Row(Hash, "Movies")},{Row(OtherHash, secondCategory)}]"
        };
        var legacy = version == "v4.1.0";
        if (legacy) server.Inventory = server.Inventory!.Replace(",\"seeding_time\":1", "");
        using var client = server.Client();
        if (valid)
            (await client.GetTorrentsAsync("Movies")).Select(t => t.Category).Should().Equal("Movies", secondCategory);
        else
            (await FluentActions.Awaiting(() => client.GetTorrentsAsync("Movies")).Should().ThrowAsync<HttpRequestException>())
                .Which.Should().BeAssignableTo<IFailureDiagnostic>().Which.Diagnosis.Cause.Should().Be("malformed-response");
        server.Requests.Select(r => r.Path).Should().Equal(legacy
            ? ["/api/v2/torrents/info", "/api/v2/app/version", "/api/v2/torrents/info"]
            : ["/api/v2/torrents/info"]);
        server.Requests.Where(r => r.Path == "/api/v2/torrents/info").Should().OnlyContain(r => r.Query == "?category=Movies");
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("duplicate-hash")]
    [InlineData("ambiguous-field")]
    [InlineData("nested-duplicate")]
    [InlineData("trailing")]
    [InlineData("legacy")]
    public async Task LargeNativeInventoryPreservesWholeSnapshotValidationAndLegacyRefresh(string variant)
    {
        var rows = Enumerable.Range(1, 500).Select(i => Torrent(i.ToString("x40"),
            "\"category\":\"Movies\",\"tags\":\"\",\"super_seeding\":false,\"amount_left\":null,\"uploaded\":null,\"content_path\":\"/downloads/fixture\",\"extra\":{\"flag\":true}")).ToArray();
        if (variant == "duplicate-hash") rows[^1] = rows[0];
        if (variant == "ambiguous-field") rows[^1] = rows[^1].Replace("\"ratio\":0", "\"ratio\":0,\"Ratio\":1");
        if (variant == "nested-duplicate") rows[^1] = rows[^1].Replace("\"flag\":true", "\"flag\":true,\"flag\":false");
        if (variant == "legacy") rows[^1] = rows[^1].Replace(",\"seeding_time\":1", "");
        var body = "[" + string.Join(',', rows) + "]" + (variant == "trailing" ? "{}" : "");
        body.Length.Should().BeGreaterThan(64 * 1024);
        await using var server = new QBitServer(variant == "legacy" ? "v4.3.3" : "v5.3.1") { Inventory = body };
        using var client = server.Client();
        if (variant is "valid" or "legacy")
        {
            var inventory = await client.GetTorrentsAsync("Movies");
            inventory.Select(t => t.Hash).Should().Equal(Enumerable.Range(1, 500).Select(i => i.ToString("x40")));
            inventory.Should().OnlyContain(t => t.Category == "Movies" && t.ObservedAmountLeft == null
                && t.ObservedUploaded == null && t.ContentPath == "/downloads/fixture");
            inventory[^1].SeedingTime.Should().Be(variant == "legacy" ? -1 : 1);
            server.Requests.Select(r => r.Path).Should().Equal(variant == "legacy"
                ? ["/api/v2/torrents/info", "/api/v2/app/version", "/api/v2/torrents/info"]
                : ["/api/v2/torrents/info"]);
        }
        else await FluentActions.Awaiting(() => client.GetTorrentsAsync("Movies")).Should().ThrowAsync<HttpRequestException>();
    }

    private const string UnlimitedPreferences = """
        {"max_ratio_enabled":false,"max_ratio":-1,"max_seeding_time_enabled":false,"max_seeding_time":-1,
         "max_inactive_seeding_time_enabled":false,"max_inactive_seeding_time":-1,"max_ratio_act":3,"share_limits_mode":"MatchAny"}
        """;

    [Theory]
    [InlineData("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":\"false\"")]
    [InlineData("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":true,\"max_ratio_enabled\":false")]
    [InlineData("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":false,\"Max_Ratio_Enabled\":true")]
    [InlineData("\"max_ratio\":-1", "\"max_ratio\":0.5")]
    [InlineData("\"max_ratio_act\":3", "\"max_ratio_act\":\"2\"")]
    [InlineData("\"share_limits_mode\":\"MatchAny\"", "\"share_limits_mode\":null")]
    public async Task MalformedGlobalShareLimitsCannotBecomeUnlimited(string field, string replacement)
    {
        await using var server = new QBitServer("v5.3.1") { Preferences = UnlimitedPreferences.Replace(field, replacement) };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetGlobalShareLimitsAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v4.5.5", true)]
    [InlineData("v5.3.1", false)]
    public async Task MissingGlobalFieldsRequireVerifiedLegacyVersion(string version, bool legacy)
    {
        await using var server = new QBitServer(version) { Preferences = """
            {"max_ratio_enabled":false,"max_ratio":-1,"max_seeding_time_enabled":false,"max_seeding_time":-1,"max_ratio_act":3}
            """ };
        using var client = server.Client();
        if (legacy)
            (await client.GetGlobalShareLimitsAsync()).Should().Be(new NativeShareLimits(-1, -1, -1, "MatchAny", "RemoveWithContent"));
        else
            await FluentActions.Awaiting(() => client.GetGlobalShareLimitsAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v4.1.0", 0, "Stop", 1, true)]
    [InlineData("v4.1.9", 1, "Remove", 1, true)]
    [InlineData("v4.1.9", 2, "Stop", 1, true)]
    [InlineData("v4.1.9", 3, "Stop", 1, true)]
    [InlineData("v4.1.9.1", 0, "Stop", .5, false)]
    [InlineData("v4.1.9.1", 2, "Stop", 1, true)]
    [InlineData("v4.2.5", 2, "EnableSuperSeeding", 1, false)]
    [InlineData("v4.2.5", 3, "RemoveWithContent", 1, true)]
    [InlineData("v5.3.1", 2, "EnableSuperSeeding", 1, false)]
    [InlineData("v5.3.1", 3, "RemoveWithContent", 1, true)]
    public async Task GlobalShareLimitActionsRespectNativeVersionAndBlockFinishedUploadResume(
        string version, int action, string resolvedAction, double ratio, bool blocked)
    {
        var modern = version == "v5.3.1";
        var preferences = Newtonsoft.Json.Linq.JObject.Parse("""
            {"max_ratio_enabled":true,"max_ratio":1,"max_seeding_time_enabled":false,"max_seeding_time":-1}
            """);
        preferences["max_ratio_act"] = action;
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio"] = ratio;
        row["ratio_limit"] = -2;
        row["seeding_time_limit"] = -1;
        row["state"] = "pausedUP";
        if (modern)
        {
            preferences["share_limits_mode"] = "MatchAny";
            preferences["max_inactive_seeding_time"] = -1;
            preferences["max_inactive_seeding_time_enabled"] = false;
            row["inactive_seeding_time_limit"] = -1;
            row["share_limit_action"] = "Default";
            row["share_limits_mode"] = "Default";
        }
        else row.Remove("seeding_time");
        await using var server = new QBitServer(version)
        {
            Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString(),
            Preferences = preferences.ToString()
        };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        (await TorrentProcessor.NativeLimitsBlockResumeAsync(client, observed, 2000, default)).Should().Be(blocked);
        (await client.GetGlobalShareLimitsAsync()).Should().Be(new NativeShareLimits(1, -1, -1, "MatchAny", resolvedAction));
    }

    [Theory]
    [InlineData("v4.1.9.2")]
    [InlineData("v4.1.9-beta")]
    public async Task UnknownLegacyVersionDoesNotResolveMissingNativeLimits(string version)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -2;
        row["seeding_time_limit"] = -1;
        await using var server = new QBitServer(version)
        {
            Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString(),
            Preferences = """
                {"max_ratio_enabled":true,"max_ratio":1,"max_seeding_time_enabled":false,"max_seeding_time":-1,"max_ratio_act":2}
                """
        };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        (await TorrentProcessor.NativeLimitsBlockResumeAsync(client, observed, 2000, default)).Should().BeTrue();
        await FluentActions.Awaiting(() => client.GetGlobalShareLimitsAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v4.1.9.1", false)]
    [InlineData("v4.5.5", false)]
    [InlineData("v5.2.1", true)]
    public async Task LegacyPreferencesVersionProofPrecedesReturnedAction(string version, bool hasInactive)
    {
        var preferences = """
            {"max_ratio_enabled":true,"max_ratio":1,"max_seeding_time_enabled":false,"max_seeding_time":-1,"max_ratio_act":2}
            """;
        var oldHotfix = version == "v4.1.9.1";
        if (oldHotfix) preferences = preferences.Replace("\"max_ratio_act\":2", "\"max_ratio_act\":0");
        if (hasInactive) preferences = preferences.Replace("}", ",\"max_inactive_seeding_time_enabled\":false,\"max_inactive_seeding_time\":-1}");
        await using var server = new QBitServer(version) { Preferences = preferences };
        server.BeforeVersionResponse = () => server.Preferences = oldHotfix
            ? preferences.Replace("\"max_ratio_act\":0", "\"max_ratio_act\":1")
            : preferences.Replace("\"max_ratio_act\":2", "\"max_ratio_act\":3");
        using var client = server.Client();
        (await client.GetGlobalShareLimitsAsync()).Should().Be(new NativeShareLimits(1, -1, -1, "MatchAny",
            oldHotfix ? "Remove" : "RemoveWithContent"));
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/app/preferences", "/api/v2/app/version", "/api/v2/app/preferences");
    }

    [Theory]
    [InlineData("v4.1.9.1", false)]
    [InlineData("v5.1.0", false)]
    [InlineData("v5.2.1", true)]
    public async Task LegacyCategoryVersionProofPrecedesReturnedObservation(string version, bool nativeLimits)
    {
        var categories = nativeLimits ? """
            {"movies":{"name":"movies","savePath":"/downloads","ratio_limit":1,"seeding_time_limit":-1,
              "inactive_seeding_time_limit":-1,"share_limit_action":"EnableSuperSeeding"}}
            """ : """{"movies":{"name":"movies","savePath":"/downloads"}}""";
        await using var server = new QBitServer(version) { Categories = categories };
        server.BeforeVersionResponse = () => server.Categories = categories.Replace("/downloads", "/replacement")
            .Replace("EnableSuperSeeding", "RemoveWithContent");
        using var client = server.Client();
        var entry = (await client.GetCategoriesAsync())["movies"];
        entry.SavePath.Should().Be("/replacement");
        entry.ShareLimits.Action.Should().Be(nativeLimits ? "RemoveWithContent" : "Default");
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/categories", "/api/v2/app/version", "/api/v2/torrents/categories");
    }

    [Theory]
    [InlineData("v4.1.0", false)]
    [InlineData("v4.1.5", true)]
    [InlineData("v4.1.9.1", true)]
    public async Task LegacyTrackerVersionProofPrecedesReturnedObservation(string version, bool pseudo)
    {
        var tracker = pseudo ? """
            [{"url":"** [DHT] **","status":2,"tier":"","msg":""},{"url":"https://tracker.example/announce","status":2,"tier":0,"msg":""}]
            """ : """[{"url":"https://tracker.example/announce","status":"Working","msg":"old"}]""";
        await using var server = new QBitServer(version) { Trackers = tracker };
        server.BeforeVersionResponse = () => server.Trackers = tracker.Replace("tracker.example", "changed.example")
            .Replace("\"status\":2,\"tier\":0,\"msg\":\"\"", "\"status\":4,\"tier\":0,\"msg\":\"new\"")
            .Replace("\"msg\":\"old\"", "\"msg\":\"new\"");
        using var client = server.Client();
        var actual = (await client.GetTorrentTrackersAsync(Hash)).Single(t => !t.Url.StartsWith("**", StringComparison.Ordinal));
        actual.Url.Should().Be("https://changed.example/announce");
        actual.Status.Should().Be(pseudo ? 4 : -1);
        actual.Msg.Should().Be("new");
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/trackers", "/api/v2/app/version", "/api/v2/torrents/trackers");
    }

    [Theory]
    [InlineData("v4.1.9.1")]
    [InlineData("v4.3.4")]
    public async Task LegacyFileVersionProofPrecedesReturnedPathAndPriority(string version)
    {
        await using var server = new QBitServer(version) { Files = "[{" + FileFields + "}]" };
        server.BeforeVersionResponse = () => server.Files = """[{"name":"replacement.mkv","size":321,"progress":1,"priority":0}]""";
        using var client = server.Client();
        var actual = (await client.GetTorrentFilesAsync(Hash)).Should().ContainSingle().Which;
        actual.Name.Should().Be("replacement.mkv");
        actual.Priority.Should().Be(0);
        actual.Index.Should().Be(0);
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/files", "/api/v2/app/version", "/api/v2/torrents/files");
    }

    [Fact]
    public async Task ModernExplicitUnlimitedGlobalLimitsArePreserved()
    {
        await using var server = new QBitServer("v5.3.1") { Preferences = UnlimitedPreferences };
        using var client = server.Client();
        (await client.GetGlobalShareLimitsAsync()).Should().Be(new NativeShareLimits(-1, -1, -1, "MatchAny", "RemoveWithContent"));
        server.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData("\"ratio_limit\":-1", "\"ratio_limit\":\"-1\"")]
    [InlineData("\"ratio_limit\":-1", "\"ratio_limit\":1,\"ratio_limit\":-1")]
    [InlineData("\"share_limits_mode\":\"Default\"", "\"share_limits_mode\":null")]
    [InlineData("\"share_limit_action\":\"Default\"", "\"share_limit_action\":\"Unknown\"")]
    public async Task MalformedCategoryShareLimitsCannotBecomeUnlimited(string field, string replacement)
    {
        await using var server = new QBitServer("v5.3.1") { Categories = """
            {"films":{"name":"films","savePath":"/downloads","ratio_limit":-1,"seeding_time_limit":-1,
              "inactive_seeding_time_limit":-1,"share_limit_action":"Default","share_limits_mode":"Default"}}
            """.Replace(field, replacement) };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetCategoriesAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v5.1.0", true)]
    [InlineData("v5.3.1", false)]
    public async Task MissingCategoryLimitsRequireVerifiedLegacyVersion(string version, bool legacy)
    {
        await using var server = new QBitServer(version) { Categories = """{"movies":{"name":"movies","savePath":"/downloads"}}""" };
        using var client = server.Client();
        if (legacy)
            (await client.GetCategoriesAsync())["movies"].ShareLimits.Should()
                .Be(new NativeShareLimits(-2, -2, -2, "Default", "Default"));
        else
            await FluentActions.Awaiting(() => client.GetCategoriesAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v5.2.1", true)]
    [InlineData("v5.3.1", false)]
    public async Task MissingCategoryModeRequiresVerifiedLegacyVersion(string version, bool legacy)
    {
        await using var server = new QBitServer(version) { Categories = """
            {"movies":{"name":"movies","savePath":"/downloads","ratio_limit":-1,"seeding_time_limit":-1,
              "inactive_seeding_time_limit":-1,"share_limit_action":"Default"}}
            """ };
        using var client = server.Client();
        if (legacy)
            (await client.GetCategoriesAsync())["movies"].ShareLimits.Should().Be(new NativeShareLimits(-1, -1, -1, "Default", "Default"));
        else
            await FluentActions.Awaiting(() => client.GetCategoriesAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v4.5.5", true)]
    [InlineData("v5.3.1", false)]
    public async Task MissingInactiveLimitOnlyVerifiedLegacyCanBeUnsupported(string version, bool legacy)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        await using var server = new QBitServer(version) { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        observed.InactiveSeedingTimeLimit.Should().BeNull();
        observed.HasVerifiedNoInactiveSeedingTimeLimit.Should().Be(legacy);
        (await TorrentProcessor.NativeLimitsBlockResumeAsync(client, observed, 2000, default))
            .Should().Be(!legacy);
    }

    [Theory]
    [InlineData("added_on", "3")]
    [InlineData("category", "\"changed\"")]
    [InlineData("tags", "\"torrentarr-ignored\"")]
    [InlineData("ratio_limit", "1")]
    [InlineData("share_limit_action", "\"Stop\"")]
    [InlineData("inactive_seeding_time_limit", "null")]
    public async Task ExpectedShareLimitMutationDoesNotDispatchAgainstChangedTarget(string field, string value)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1; row["seeding_time_limit"] = -1; row["inactive_seeding_time_limit"] = -1;
        row["share_limit_action"] = "RemoveWithContent"; row["share_limits_mode"] = "MatchAny";
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        row[field] = Newtonsoft.Json.Linq.JToken.Parse(value);
        server.Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString();
        (await client.SetShareLimitsAsync(observed, -1, -1, -1)).Should().BeFalse();
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/setShareLimits"));
    }

    [Theory]
    [InlineData("completion_on", "3", false)]
    [InlineData("progress", "0.5", false)]
    [InlineData("ratio", "0.1", false)]
    [InlineData("seeding_time", "10", false)]
    [InlineData("ratio", "0.6", true)]
    public async Task ShareLimitRestoreRequiresCurrentCompletionAndNondecreasingSeedingEvidence(string field, string value, bool allowed)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1; row["seeding_time_limit"] = -1; row["inactive_seeding_time_limit"] = -1;
        row["share_limit_action"] = "RemoveWithContent"; row["share_limits_mode"] = "MatchAny";
        row["ratio"] = .5; row["seeding_time"] = 100;
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        row[field] = Newtonsoft.Json.Linq.JToken.Parse(value);
        server.Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString();
        (await client.SetShareLimitsAsync(observed, 2, 120, 30)).Should().Be(allowed);
        server.Requests.Count(r => r.Path.EndsWith("/setShareLimits")).Should().Be(allowed ? 1 : 0);
    }

    [Theory]
    [InlineData(1, 100, true)]
    [InlineData(1, 99, false)]
    [InlineData(2, 200, false)]
    public async Task LegacyRestoreRequiresExactNativePropertiesWhenListHasNoSeedTime(long addition, long seedTime, bool allowed)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row.Remove("seeding_time");
        row["ratio_limit"] = -1; row["seeding_time_limit"] = -1;
        await using var server = new QBitServer("v4.3.3")
        {
            Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString(),
            Properties = $"{{\"addition_date\":{addition},\"seeding_time\":{seedTime}}}"
        };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        observed.SeedingTime.Should().Be(-1);
        observed.SeedingTime = 100; // Previously verified exact native properties.
        server.Requests.Clear();
        (await client.SetShareLimitsAsync(observed, 2, 120, null)).Should().Be(allowed);
        server.Requests.Select(r => r.Path.Split('/').Last()).Should().Equal(allowed
            ? new[] { "version", "properties", "info", "setShareLimits" }
            : new[] { "version", "properties" });
    }

    [Theory]
    [InlineData("tags", "\"torrentarr-ignored\"")]
    [InlineData("ratio_limit", "1")]
    public async Task LegacyRestoreRechecksRawTargetAfterPropertiesRead(string field, string changedValue)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row.Remove("seeding_time");
        row["ratio_limit"] = -1; row["seeding_time_limit"] = -1;
        await using var server = new QBitServer("v4.3.3") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        observed.SeedingTime = 100;
        server.ReadProperties = () =>
        {
            row[field] = Newtonsoft.Json.Linq.JToken.Parse(changedValue);
            server.Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString();
            return """{"addition_date":1,"seeding_time":100}""";
        };
        server.Requests.Clear();
        (await client.SetShareLimitsAsync(observed, 2, 120, null)).Should().BeFalse();
        server.Requests.Select(r => r.Path.Split('/').Last()).Should().Equal("version", "properties", "info");
    }

    [Theory]
    [InlineData("add", 400)]
    [InlineData("remove", 504)]
    [InlineData("super", 400)]
    [InlineData("tag", 504)]
    public async Task NativeTrackerMutationCarriesRealFailureWithoutAutomaticReplay(string action, int status)
    {
        await using var server = new QBitServer("v5.3.1") { MutationStatus = status };
        using var client = server.Client();
        using var observation = FailureObservation.Begin();
        var accepted = action switch
        {
            "add" => await client.AddTrackersAsync(Hash, ["https://tracker.example/announce"]),
            "remove" => await client.RemoveTrackersAsync(Hash, ["https://tracker.example/announce"]),
            "super" => await client.SetSuperSeedingAsync(Hash, true),
            _ => await client.AddTagsAsync([Hash], ["fixture"])
        };
        accepted.Should().BeFalse();
        observation.Failure.Should().NotBeNull();
        observation.Failure!.HttpStatus.Should().Be(status);
        server.Requests.Count.Should().Be(1);
    }

    [Theory]
    [InlineData(400, "http-rejected")]
    [InlineData(504, "timeout")]
    public async Task NativeFilePriorityFailureCarriesObservedStatusWithoutMutationReplay(int status, string cause)
    {
        await using var server = new QBitServer("v5.3.1") { MutationStatus = status };
        using var client = server.Client();
        using var observation = FailureObservation.Begin();
        (await client.SetFilePriorityAsync(Hash, [0], 1)).Should().BeFalse();
        observation.Failure.Should().NotBeNull();
        observation.Failure!.HttpStatus.Should().Be(status);
        observation.Failure.Cause.Should().Be(cause);
        server.Requests.Count(r => r.Path.EndsWith("/filePrio")).Should().Be(1);
    }

    [Theory]
    [InlineData(400, true)]
    [InlineData(504, true)]
    [InlineData(400, false)]
    public async Task ProtectedShareLimitRefusalIsDistinctFromPreDispatchHold(int status, bool authorized)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = 1; row["seeding_time_limit"] = 60; row["inactive_seeding_time_limit"] = 30;
        row["share_limit_action"] = "RemoveWithContent"; row["share_limits_mode"] = "MatchAny";
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString(), MutationStatus = status };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        server.Requests.Clear();
        Task<bool> Apply() => RegisteredTorrentClient.SetProtectedShareLimitsAsync(client, observed, -1, -1, -1,
            (_, _) => Task.FromResult(authorized), _ => true, default);
        if (authorized)
        {
            var failure = (await FluentActions.Awaiting(Apply).Should().ThrowAsync<HttpRequestException>()).Which;
            failure.Should().BeAssignableTo<Torrentarr.Core.Services.IFailureDiagnostic>().Which.Diagnosis.HttpStatus.Should().Be(status);
        }
        else (await Apply()).Should().BeFalse();
        server.Requests.Count(r => r.Path.EndsWith("/setShareLimits")).Should().Be(authorized ? 1 : 0);
    }

    [Theory]
    [InlineData("v4.5.5", null)]
    [InlineData("v5.3.1", -1L)]
    public async Task ExpectedShareLimitMutationPreservesVerifiedStockSettings(string version, long? inactive)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = 1; row["seeding_time_limit"] = 60;
        if (inactive.HasValue)
        {
            row["inactive_seeding_time_limit"] = 30;
            row["share_limit_action"] = "RemoveWithContent";
            row["share_limits_mode"] = "MatchAny";
        }
        await using var server = new QBitServer(version) { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        server.Requests.Clear();
        (await client.SetShareLimitsAsync(observed, -1, -1, inactive)).Should().BeTrue();
        server.Requests.Select(r => r.Path.Split('/').Last()).Should().Equal("version", "info", "setShareLimits");
        var sent = server.Requests.Should().ContainSingle(r => r.Path.EndsWith("/setShareLimits")).Which;
        sent.Form["ratioLimit"].Should().Be("-1");
        sent.Form["seedingTimeLimit"].Should().Be("-1");
        if (inactive.HasValue)
        {
            sent.Form["shareLimitAction"].Should().Be("RemoveWithContent");
            sent.Form["shareLimitsMode"].Should().Be("MatchAny");
            sent.Form["inactiveSeedingTimeLimit"].Should().Be("-1");
        }
        else sent.Form.Should().NotContainKey("inactiveSeedingTimeLimit");
    }

    [Theory]
    [InlineData("malformed", 0)]
    [InlineData("late change", 0)]
    [InlineData("route global change", 0)]
    [InlineData("route category change", 0)]
    [InlineData("final ratio change", 0)]
    [InlineData("unlimited", 1)]
    public async Task FinishedUploadNeverResumesAgainstUnverifiedOrNewlyRestrictiveNativeLimits(string scenario, int resumes)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash, "\"category\":\"movies\",\"tags\":\"\",\"super_seeding\":false"));
        row["state"] = "stoppedUP";
        row["amount_left"] = 0; row["upspeed"] = 0; row["private"] = true;
        row["ratio_limit"] = -2; row["seeding_time_limit"] = -1; row["inactive_seeding_time_limit"] = -1;
        row["share_limit_action"] = "Default"; row["share_limits_mode"] = "Default";
        var reads = 0;
        var routePrepared = false;
        await using var server = new QBitServer("v5.3.1")
        {
            Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString(),
            Categories = """
                {"movies":{"name":"movies","savePath":"/downloads","ratio_limit":-2,"seeding_time_limit":-2,
                  "inactive_seeding_time_limit":-2,"share_limit_action":"Default","share_limits_mode":"Default"}}
                """,
        };
        server.ReadPreferences = () =>
        {
            reads++;
            if (reads == 1 && scenario == "malformed")
                return UnlimitedPreferences.Replace("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":\"false\"");
            if (scenario == "final ratio change")
            {
                if (routePrepared)
                {
                    row["ratio"] = 1;
                    server.Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString();
                }
                return UnlimitedPreferences.Replace("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":true")
                    .Replace("\"max_ratio\":-1", "\"max_ratio\":1");
            }
            return (reads >= 2 && scenario == "late change" || routePrepared && scenario == "route global change")
                ? UnlimitedPreferences.Replace("\"max_ratio_enabled\":false", "\"max_ratio_enabled\":true")
                    .Replace("\"max_ratio\":-1", "\"max_ratio\":0")
                : UnlimitedPreferences;
        };
        server.BeforeVersionResponse = () =>
        {
            routePrepared = true;
            if (scenario == "route category change")
                server.Categories = server.Categories!.Replace("\"ratio_limit\":-2", "\"ratio_limit\":0")
                    .Replace("\"share_limit_action\":\"Default\"", "\"share_limit_action\":\"RemoveWithContent\"");
        };
        using var client = server.Client();
        using var db = new TorrentarrDbContext(
            new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var config = new TorrentarrConfig();
        config.Settings.Tagless = true;
        config.TorrentClients["qBit"] = new();
        config.ArrInstances["Radarr"] = new() { Category = "movies", Type = "radarr" };
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(x => x.GetClient("qBit")).Returns(client);
        registry.Setup(x => x.GetAllClients()).Returns(new Dictionary<string, ITorrentClient> { ["qBit"] = client });
        var seeding = new Mock<ISeedingService>();
        seeding.Setup(x => x.FinishedUploadLimitsMet(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>())).Returns(false);
        seeding.Setup(x => x.GetProtectionDecisions(It.IsAny<TorrentInfo>(), It.IsAny<IReadOnlyList<TorrentTracker>>(), false))
            .Returns([new() { State = "protected" }]);
        var processor = new TorrentProcessor(
            NullLogger<TorrentProcessor>.Instance,
            registry.Object, db, config,
            new TorrentCacheService(NullLogger<TorrentCacheService>.Instance),
            seedingService: seeding.Object);
        var observed = (await client.GetTorrentAsync(Hash))!;
        var resume = typeof(TorrentProcessor).GetMethod("ResumeFinishedUploadAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        await (Task)resume.Invoke(processor, [client, observed, 0, true, CancellationToken.None])!;
        reads.Should().Be(scenario == "malformed" ? 1 : scenario == "late change" ? 2 : 3);
        server.Requests.Count(r => r.Path.EndsWith("/start")).Should().Be(resumes);
    }

    [Theory]
    [InlineData("v4.1.1")]
    [InlineData("v5.3.1")]
    public async Task ValidProtectionFieldsArePreservedWithoutVersionProbe(string version)
    {
        var entry = Torrent(Hash, "\"category\":\"movies\",\"tags\":\"torrentarr-ignored\",\"super_seeding\":true");
        await using var server = new QBitServer(version) { Inventory = $"[{entry}]" };
        using var client = server.Client();
        var full = (await client.GetTorrentsAsync()).Should().ContainSingle().Which;
        var target = await client.GetTorrentAsync(Hash);
        foreach (var torrent in new[] { full, target! })
        {
            torrent.Category.Should().Be("movies");
            torrent.IsAutomationExcluded().Should().BeTrue();
            torrent.SuperSeeding.Should().BeTrue();
        }
        server.Requests.Select(r => r.Query).Should().Equal("", "?hashes=" + Hash);
    }

    [Theory]
    [InlineData("\"tags\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":null,\"tags\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":42,\"tags\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"tags\":null,\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"tags\":[],\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"tags\":\"\"")]
    [InlineData("\"category\":\"\",\"tags\":\"\",\"super_seeding\":null")]
    [InlineData("\"category\":\"\",\"tags\":\"\",\"super_seeding\":\"false\"")]
    [InlineData("\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"private\":\"false\"")]
    [InlineData("\"category\":\"\",\"tags\":\"torrentarr-ignored\",\"tags\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"tags\":\"torrentarr-ignored\",\"Tags\":\"\",\"super_seeding\":false")]
    [InlineData("\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"Private\":false")]
    public async Task MissingNullOrMalformedProtectionFlagsRejectWholeResponse(string fields)
    {
        await using var server = new QBitServer("v5.3.1") { Inventory = $"[{Torrent(Hash, fields)}]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentsAsync()).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        server.Requests.Should().OnlyContain(r => r.Path.EndsWith("/info"));
    }

    [Theory]
    [InlineData("progress", null)]
    [InlineData("progress", "null")]
    [InlineData("progress", "\"0\"")]
    [InlineData("progress", "-0.1")]
    [InlineData("progress", "1.1")]
    [InlineData("ratio", null)]
    [InlineData("ratio", "\"0\"")]
    [InlineData("ratio", "-0.5")]
    [InlineData("state", null)]
    [InlineData("save_path", null)]
    [InlineData("added_on", "\"1\"")]
    [InlineData("total_size", null)]
    [InlineData("size", "\"0\"")]
    [InlineData("completion_on", null)]
    [InlineData("last_activity", "\"0\"")]
    [InlineData("time_active", null)]
    [InlineData("seeding_time", "\"0\"")]
    [InlineData("uploaded", "\"0\"")]
    [InlineData("amount_left", "false")]
    [InlineData("has_metadata", "\"false\"")]
    [InlineData("dlspeed", "\"0\"")]
    public async Task InvalidActionEvidenceNeverDefaultsToPermission(string field, string? value)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        if (value == null) row.Remove(field);
        else row[field] = Newtonsoft.Json.Linq.JToken.Parse(value);
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentsAsync()).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeMetadataObservationDoesNotDefaultOrCoerce(bool? hasMetadata)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        if (hasMetadata.HasValue) row["has_metadata"] = hasMetadata.Value;
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        (await client.GetTorrentsAsync()).Should().ContainSingle().Which.ReportedHasMetadata.Should().Be(hasMetadata);
    }

    [Theory]
    [InlineData("v4.1.0", true)]
    [InlineData("v4.1.9.1", true)]
    [InlineData("v4.1.9.2", false)]
    [InlineData("v4.3.3", true)]
    [InlineData("v4.3.4", false)]
    [InlineData("v5.3.1", false)]
    public async Task MissingListSeedingTimeIsUnknownOnlyForVerifiedLegacyVersion(string version, bool legacy)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row.Remove("seeding_time");
        await using var server = new QBitServer(version) { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        if (legacy)
        {
            var torrent = (await client.GetTorrentsAsync()).Should().ContainSingle().Which;
            torrent.SeedingTime.Should().Be(-1);
            server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/info", "/api/v2/app/version", "/api/v2/torrents/info");
        }
        else await FluentActions.Awaiting(() => client.GetTorrentsAsync()).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task NativeSentinelsAndNullableCountersRemainDistinctFromZero()
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio"] = -1; row["num_complete"] = -1; row["num_seeds"] = -1; row["availability"] = -1; row["total_size"] = -1;
        row["amount_left"] = Newtonsoft.Json.Linq.JValue.CreateNull();
        await using var server = new QBitServer("v5.3.1") { Inventory = new Newtonsoft.Json.Linq.JArray(row).ToString() };
        using var client = server.Client();
        var torrent = (await client.GetTorrentsAsync()).Should().ContainSingle().Which;
        torrent.Ratio.Should().Be(-1);
        torrent.ObservedSeeders.Should().Be(-1);
        torrent.ObservedConnectedSeeds.Should().Be(-1);
        torrent.ReportedAvailability.Should().Be(-1);
        torrent.ObservedTotalSize.Should().Be(-1);
        torrent.ObservedAmountLeft.Should().BeNull();
        torrent.ObservedUploaded.Should().BeNull();
        torrent.ReportedUploadSpeed.Should().BeNull();
        server.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy410SelectsOnlyExactHashFromCompleteInventory(bool present)
    {
        var inventory = present ? $"[{Torrent(OtherHash)},{Torrent(Hash)}]" : $"[{Torrent(OtherHash)}]";
        await using var server = new QBitServer("v4.1.0") { Inventory = inventory };
        using var client = server.Client();
        var result = await client.GetTorrentAsync(Hash);
        if (present) result!.Hash.Should().Be(Hash);
        else result.Should().BeNull();
        server.Requests.Select(r => r.Path + r.Query).Should().Equal("/api/v2/torrents/info?hashes=" + Hash, "/api/v2/app/version", "/api/v2/torrents/info");
    }

    [Theory]
    [InlineData("v4.1.1")]
    [InlineData("v5.3.1")]
    [InlineData("unverified")]
    public async Task ModernOrUnknownVersionCannotUseUnfilteredTargetedResponse(string version)
    {
        await using var server = new QBitServer(version) { Inventory = $"[{Torrent(OtherHash)},{Torrent(Hash)}]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Legacy410CannotTreatMalformedInventoryAsAbsence()
    {
        await using var server = new QBitServer("v4.1.0") { Inventory = $"[{Torrent(OtherHash)},{{}}]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task Legacy410RequiresFreshValidInventory()
    {
        await using var server = new QBitServer("v4.1.0")
        {
            Inventory = $"[{Torrent(OtherHash)},{Torrent(Hash)}]",
            FullInventory = $"[{Torrent(OtherHash)},{{}}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        server.Requests.Count.Should().Be(3);
    }

    [Fact]
    public async Task DuplicateHashInventoryIsNeverTrusted()
    {
        await using var server = new QBitServer("v4.1.0") { Inventory = $"[{Torrent(Hash)},{Torrent(Hash.ToUpperInvariant())}]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentsAsync()).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("{\"private\":null,\"is_private\":false,\"has_metadata\":false}", null)]
    [InlineData("{\"is_private\":false,\"private\":true}", true)]
    [InlineData("{\"private\":false,\"is_private\":true}", false)]
    [InlineData("{\"private\":false,\"has_metadata\":false}", null)]
    [InlineData("{\"private\":\"false\",\"is_private\":false,\"has_metadata\":true}", null)]
    [InlineData("{\"is_private\":false,\"piece_size\":262144,\"pieces_num\":10}", false)]
    [InlineData("{\"is_private\":true,\"piece_size\":262144,\"pieces_num\":10}", true)]
    [InlineData("{\"is_private\":false,\"piece_size\":-1,\"pieces_num\":-1}", null)]
    [InlineData("{\"is_private\":false}", null)]
    [InlineData("{\"is_private\":false,\"has_metadata\":false,\"piece_size\":262144,\"pieces_num\":10}", null)]
    [InlineData("{\"is_private\":false,\"has_metadata\":true}", false)]
    public async Task PropertyPrivacyRequiresKnownMetadataAndCanonicalFieldTakesPriority(string body, bool? expected)
    {
        await using var server = new QBitServer("v5.3.1") { Properties = body };
        using var client = server.Client();
        var properties = await ((ITorrentClient)client).GetTorrentPropertiesAsync(Hash);
        properties!.IsPrivate.Should().Be(expected);
    }

    [Theory]
    [InlineData("{\"addition_date\":1,\"seeding_time\":7200,\"private\":false}", 7200, false)]
    [InlineData("{\"addition_date\":2,\"seeding_time\":7200,\"private\":false}", -1, null)]
    [InlineData("{\"addition_date\":\"1\",\"seeding_time\":7200,\"private\":false}", -1, null)]
    [InlineData("{\"seeding_time\":7200,\"private\":false}", -1, null)]
    [InlineData("{\"addition_date\":1,\"seeding_time\":\"7200\",\"private\":false}", -1, false)]
    [InlineData("{\"addition_date\":1,\"private\":false}", -1, false)]
    public async Task PropertiesCanSupplyOnlyExactNativeIdentityAndTypedSeedingTime(string body, long seedTime, bool? privacy)
    {
        await using var server = new QBitServer("v4.3.3") { Properties = body };
        using var client = server.Client();
        var torrent = new TorrentInfo { Hash = Hash, AddedOn = 1, SeedingTime = -1 };
        await Torrentarr.Infrastructure.Services.TrackerObservation.RefreshPropertiesAsync(client, torrent, default, readPrivacy: true, readSeedingTime: true);
        torrent.SeedingTime.Should().Be(seedTime);
        torrent.IsPrivate.Should().Be(privacy);
        server.Requests.Should().ContainSingle();
    }

    [Theory]
    [InlineData(404, true, true)]
    [InlineData(404, false, false)]
    [InlineData(403, true, false)]
    public async Task LegacyPropertyNotFoundIsRoutineOnlyAfterExactNativeAbsence(int status, bool absent, bool confirmed)
    {
        await using var server = new QBitServer("v4.3.3") { PropertiesStatus = status, Inventory = absent ? "[]" : null };
        using var client = new RegisteredTorrentClient(server.Client("non-default-fixture"));
        // A fresh native DTO can still have its default client name; the registered
        // request's identity and endpoint are the authoritative 404 scope.
        var torrent = new TorrentInfo
        {
            Hash = Hash,
            AddedOn = 1,
            SeedingTime = -1,
            EndpointBinding = client.EndpointBinding
        };
        using var failure = FailureObservation.Begin();
        Func<Task> read = () => TrackerObservation.RefreshPropertiesAsync(client, torrent, default, readPrivacy: true, readSeedingTime: true);
        if (confirmed) await read.Should().ThrowAsync<NativeTorrentAbsentException>();
        else await read();
        if (confirmed) failure.Failure.Should().BeNull();
        else failure.Failure!.HttpStatus.Should().Be(status);
        server.Requests.Count(request => request.Path.EndsWith("/info", StringComparison.Ordinal)).Should().Be(status == 404 ? 1 : 0);
        torrent.IsPrivate.Should().BeNull();
        torrent.SeedingTime.Should().Be(-1);
    }

    [Fact]
    public async Task LegacyPropertyAbsenceStopsSeedingRateChecksWithoutWarning()
    {
        await using var server = new QBitServer("v4.3.3") { PropertiesStatus = 404, Inventory = "[]" };
        using var client = new RegisteredTorrentClient(server.Client());
        var id = client.Identity.InstanceId;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(id)).Returns(client);
        var config = new TorrentarrConfig();
        config.TorrentClients[id] = new()
        {
            Host = "127.0.0.1",
            Port = server.Port,
            ManagedCategories = ["movies"],
            CategorySeeding = new() { DownloadRateLimitPerTorrent = 123 }
        };
        using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<SeedingService>>();
        var service = new SeedingService(logger.Object, db, config, registry.Object);
        var torrent = new TorrentInfo
        {
            Hash = Hash,
            ClientInstanceId = id,
            EndpointBinding = client.EndpointBinding,
            Category = "movies",
            AddedOn = 1,
            SeedingTime = -1
        };
        using var failure = FailureObservation.Begin();
        await Assert.ThrowsAsync<NativeTorrentAbsentException>(() => service.ApplySeedingLimitsAsync(torrent));
        failure.Failure.Should().BeNull();
        logger.Invocations.Where(i => i.Method.Name == "Log" && i.Arguments[0] is Microsoft.Extensions.Logging.LogLevel.Warning).Should().BeEmpty();
        server.Requests.Select(request => request.Path.Split('/').Last()).Should().Equal("properties", "info");
    }

    [Fact]
    public async Task LegacyPropertyAbsenceSkipsOnlyDisappearedInventoryItem()
    {
        var sibling = Newtonsoft.Json.Linq.JObject.Parse(Torrent(OtherHash));
        sibling["private"] = false;
        await using var server = new QBitServer("v4.3.3")
        {
            PropertiesStatus = 404,
            Inventory = "[]",
            FullInventory = $"[{Torrent(Hash)},{sibling.ToString(Newtonsoft.Json.Formatting.None)}]"
        };
        using var client = new RegisteredTorrentClient(server.Client());
        var id = client.Identity.InstanceId;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient(id)).Returns(client);
        var config = new TorrentarrConfig();
        config.TorrentClients[id] = new() { Host = "127.0.0.1", Port = server.Port };
        var inventory = new TorrentInventoryService(registry.Object, config, new PathMappingService(), NullLogger<TorrentInventoryService>.Instance);
        using var failure = FailureObservation.Begin();
        var result = await inventory.CollectAsync(new Dictionary<string, InventoryRequirements> { [id] = InventoryRequirements.Metadata | InventoryRequirements.Properties });
        result.Torrents.Select(item => item.Torrent.Hash).Should().Equal(OtherHash);
        result.Diagnostics.Should().BeEmpty();
        failure.Failure.Should().BeNull();
    }

    [Fact]
    public async Task KnownModernPropertiesAvoidAnyExtraRequest()
    {
        await using var server = new QBitServer("v5.3.1");
        using var client = server.Client();
        var torrent = new TorrentInfo { Hash = Hash, AddedOn = 1, SeedingTime = 500, IsPrivate = true };
        await Torrentarr.Infrastructure.Services.TrackerObservation.RefreshPropertiesAsync(client, torrent, default, readPrivacy: true, readSeedingTime: true);
        server.Requests.Should().BeEmpty();
    }

    private const string FileFields = "\"name\":\"media/file.mkv\",\"size\":123,\"progress\":0.5,\"priority\":7";
    private const string TrackerFields = "\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":0,\"msg\":\"\"";

    [Fact]
    public async Task ModernFilesUseExplicitIndicesWithoutVersionProbe()
    {
        await using var server = new QBitServer("v5.3.1")
        {
            Files = "[{\"index\":1," + FileFields + "},{\"index\":0," + FileFields + "}]"
        };
        using var client = server.Client();
        var rows = await client.GetTorrentFilesAsync(Hash);
        rows.Select(f => f.Index).Should().Equal(1, 0);
        rows.Should().OnlyContain(f => f.Name == "media/file.mkv" && f.Size == 123 && f.Progress == 0.5 && f.Priority == 7);
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/files");
    }

    [Theory]
    [InlineData("v4.1.0")]
    [InlineData("4.3.4")]
    public async Task OldUnfilteredFilesUseVerifiedArrayOrder(string version)
    {
        await using var server = new QBitServer(version)
        {
            Files = "[{" + FileFields + "},{\"name\":\"next.mkv\",\"size\":321,\"progress\":1,\"priority\":1}]"
        };
        using var client = server.Client();
        var rows = await client.GetTorrentFilesAsync(Hash);
        rows.Select(f => f.Index).Should().Equal(0, 1);
        rows.Select(f => f.Name).Should().Equal("media/file.mkv", "next.mkv");
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/files", "/api/v2/app/version", "/api/v2/torrents/files");
    }

    [Theory]
    [InlineData("v4.3.5")]
    [InlineData("v5.3.1")]
    [InlineData("unknown")]
    public async Task UnverifiedMissingFileIndicesCannotBecomeZero(string version)
    {
        await using var server = new QBitServer(version) { Files = "[{" + FileFields + "}]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentFilesAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("[{\"index\":0,\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":null,\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":2,\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":\"1\",\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":-1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":\"1\",\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1.1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":\"0\"}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":8}]")]
    [InlineData("[{\"index\":null,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":\"0\",\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":-1,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":1,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1,\"Priority\":0}]")]
    [InlineData("[{\"index\":0,\"name\":\"a\",\"size\":1,\"progress\":1,\"priority\":1,\"is_seed\":\"true\"}]")]
    public async Task MalformedFileEvidenceIsRejected(string files)
    {
        await using var server = new QBitServer("v5.3.1") { Files = files };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentFilesAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/files");
    }

    [Theory]
    [InlineData("v4.3.4", "\"index\":0,")]
    [InlineData("v5.3.1", "\"index\":0,")]
    [InlineData("v4.3.4", "")]
    [InlineData("v5.3.1", "\"index\":2,")]
    public async Task FileIndicesCannotBeDuplicateMixedOrGapped(string version, string index)
    {
        await using var server = new QBitServer(version)
        {
            Files = "[{\"index\":0," + FileFields + "},{" + index + FileFields + "}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentFilesAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData("v4.1.5", "\"\"", true)]
    [InlineData("v4.3.9", "\"\"", true)]
    [InlineData("v4.4.0", "-1", false)]
    [InlineData("v5.3.1", "-1", false)]
    public async Task StockPseudoTrackersRemainDistinctFromRealTrackers(string version, string tier, bool probe)
    {
        await using var server = new QBitServer(version)
        {
            Trackers = "[{\"url\":\"** [DHT] **\",\"status\":2,\"tier\":" + tier + ",\"msg\":\"\"},{" + TrackerFields + "}]"
        };
        using var client = server.Client();
        var trackers = await client.GetTorrentTrackersAsync(Hash);
        trackers.Select(t => t.Tier).Should().Equal(-1, 0);
        trackers[1].Status.Should().Be(2);
        trackers[1].Msg.Should().BeEmpty();
        server.Requests.Select(r => r.Path).Should().Equal(probe
            ? ["/api/v2/torrents/trackers", "/api/v2/app/version", "/api/v2/torrents/trackers"] : ["/api/v2/torrents/trackers"]);
    }

    [Theory]
    [InlineData("v4.1.0", "Working")]
    [InlineData("4.1.4", "En cours")]
    public async Task OldLocalizedTrackerStatusRemainsUnknown(string version, string localizedStatus)
    {
        await using var server = new QBitServer(version)
        {
            Trackers = "[{\"url\":\"https://tracker.example/announce\",\"status\":\"" + localizedStatus + "\",\"msg\":\"unchanged\"}]"
        };
        using var client = server.Client();
        var tracker = (await client.GetTorrentTrackersAsync(Hash)).Should().ContainSingle().Which;
        tracker.Status.Should().Be(-1);
        tracker.Tier.Should().Be(0);
        tracker.Msg.Should().Be("unchanged");
        tracker.Url.Should().Be("https://tracker.example/announce");
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/trackers", "/api/v2/app/version", "/api/v2/torrents/trackers");
    }

    [Theory]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":0}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":0,\"msg\":null}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":0,\"msg\":42}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"tier\":0,\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":\"2\",\"tier\":0,\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":\"0\",\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":-1,\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":\"\",\"msg\":\"\"}")]
    [InlineData("{\"url\":\"** [DHT] **\",\"status\":2,\"tier\":0,\"msg\":\"\"}")]
    [InlineData("{\"status\":2,\"tier\":0,\"msg\":\"\"}")]
    [InlineData("{\"url\":null,\"status\":2,\"tier\":0,\"msg\":\"\"}")]
    [InlineData("{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":0,\"msg\":\"error\",\"Msg\":\"\"}")]
    public async Task MalformedRealTrackerCannotProvideHealthyEvidence(string row)
    {
        await using var server = new QBitServer("v5.3.1") { Trackers = "[" + row + "]" };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/trackers");
    }

    [Theory]
    [InlineData("v4.1.5")]
    [InlineData("v5.3.1")]
    [InlineData("unknown")]
    public async Task OldLocalizedStatusRequiresFreshVerifiedVersion(string version)
    {
        await using var server = new QBitServer(version)
        {
            Trackers = "[{\"url\":\"https://tracker.example/announce\",\"status\":\"Working\",\"msg\":\"\"}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task TrackerShapesCannotBeMixedOrInventLegacyPseudoStatus()
    {
        await using var server = new QBitServer("v4.1.0")
        {
            Trackers = "[{\"url\":\"https://legacy.example/announce\",\"status\":\"Working\",\"msg\":\"\"},{" + TrackerFields + "}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task ModernVersionCannotTreatEmptyPseudoTierAsLegacy()
    {
        await using var server = new QBitServer("v4.4.0")
        {
            Trackers = "[{\"url\":\"** [DHT] **\",\"status\":2,\"tier\":\"\",\"msg\":\"\"}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task CachedMutationVersionCannotAuthorizeLegacyInventoryInference()
    {
        await using var server = new QBitServer("v4.1.0")
        {
            Files = "[{" + FileFields + "}]",
            Trackers = "[{\"url\":\"https://tracker.example/announce\",\"status\":\"Working\",\"msg\":\"\"}]"
        };
        using var client = server.Client();
        (await client.PauseTorrentAsync(Hash)).Should().BeTrue();
        server.VersionStatus = 400;
        await FluentActions.Awaiting(() => client.GetTorrentFilesAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(3);
    }

    [Fact]
    public async Task DuplicateTrackerIdentityCannotProvideConflictingEvidence()
    {
        await using var server = new QBitServer("v5.3.1")
        {
            Trackers = "[{" + TrackerFields + "},{\"url\":\"https://tracker.example/announce\",\"status\":5,\"tier\":0,\"msg\":\"error\"}]"
        };
        using var client = server.Client();
        await FluentActions.Awaiting(() => client.GetTorrentTrackersAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task RepeatedNativeTrackerTiersWithConsistentEvidenceRemainUsable()
    {
        await using var server = new QBitServer("v5.3.1")
        {
            Trackers = "[{" + TrackerFields + "},{\"url\":\"https://tracker.example/announce\",\"status\":2,\"tier\":1,\"msg\":\"\"}]"
        };
        using var client = server.Client();
        var rows = await client.GetTorrentTrackersAsync(Hash);
        rows.Select(t => t.Tier).Should().Equal(0, 1);
        rows.Should().OnlyContain(t => t.Status == 2 && t.Msg == "");
        server.Requests.Select(r => r.Path).Should().Equal("/api/v2/torrents/trackers");
    }

    public static IEnumerable<object[]> Versions()
    {
        foreach (var version in new[] { "v4.1.0", "v4.1.9.1", "4.3.9", "v4.5.5", "v4.6.0", "v5.0.0", "v5.1.0", "v5.2.0", "v5.3.0", "v5.3.0rc1", "v5.3.0-beta1" })
            foreach (var inactive in new[] { false, true }) yield return [version, inactive];
    }

    [Theory]
    [MemberData(nameof(Versions))]
    public async Task Requests_MatchEachVersionAndPreserveOmittedSettings(string version, bool explicitInactive)
    {
        await using var server = new QBitServer(version);
        using var client = server.Client();
        (await client.PauseTorrentsAsync([Hash, OtherHash])).Should().BeTrue();
        (await client.ResumeTorrentAsync(Hash)).Should().BeTrue();
        (await (explicitInactive ? client.SetShareLimitsAsync(Hash, -1, -1, -1) : client.SetShareLimitsAsync(Hash, -1, -1))).Should().BeTrue();
        var modern = version.Contains("5.3");
        var actionSupported = modern || version.Contains("5.2");
        var inactiveSupported = version.Contains("4.6") || version.TrimStart('v').StartsWith("5.");
        var requests = server.Requests.ToArray();
        requests.Count(r => r.Path == "/api/v2/app/version").Should().Be(1);
        requests[1].Path.Should().Be(version.TrimStart('v').StartsWith("5.") ? "/api/v2/torrents/stop" : "/api/v2/torrents/pause");
        requests[1].Form["hashes"].Should().Be(Hash + "|" + OtherHash);
        requests[2].Path.Should().Be(version.TrimStart('v').StartsWith("5.") ? "/api/v2/torrents/start" : "/api/v2/torrents/resume");
        var form = requests.Last().Form;
        var expected = new Dictionary<string, string> { ["hashes"] = Hash, ["ratioLimit"] = "-1", ["seedingTimeLimit"] = "-1" };
        if (inactiveSupported) expected["inactiveSeedingTimeLimit"] = explicitInactive ? "-1" : "45";
        if (actionSupported) expected["shareLimitAction"] = "RemoveWithContent";
        if (modern) expected["shareLimitsMode"] = "MatchAll";
        form.Should().BeEquivalentTo(expected);
        var reads = requests.Where(r => r.Path == "/api/v2/torrents/info").ToList();
        reads.Count.Should().Be(actionSupported || (inactiveSupported && !explicitInactive) ? 1 : 0);
        reads.Should().OnlyContain(r => r.Query == "?hashes=" + Hash);
    }

    [Fact]
    public async Task MixedClients_DoNotShareVersionDetection()
    {
        await using var oldServer = new QBitServer("v4.1.0");
        await using var newServer = new QBitServer("v5.3.0");
        using var oldClient = oldServer.Client();
        using var newClient = newServer.Client();
        await Task.WhenAll(oldClient.PauseTorrentAsync(Hash), newClient.PauseTorrentAsync(Hash));
        oldServer.Requests.Last().Path.Should().EndWith("/pause");
        newServer.Requests.Last().Path.Should().EndWith("/stop");
    }

    [Fact]
    public async Task CachedVersion_RefreshesAfterUpgradeAtSameAddress()
    {
        await using var server = new QBitServer("v4.5.5");
        using var client = server.Client();
        var clock = new ManualClock(); client.Clock = clock;
        await client.PauseTorrentAsync(Hash);
        server.Version = "v5.3.0";
        clock.Now += TimeSpan.FromMinutes(29);
        await client.PauseTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/pause");
        clock.Now += TimeSpan.FromMinutes(1);
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeTrue();
        server.Requests.Last().Form["shareLimitsMode"].Should().Be("MatchAll");
        await client.ResumeTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/start");
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(2);
    }

    [Fact]
    public async Task FailedVersionRefresh_UsesBoundedLastKnownVersionAndKeepsRetrying()
    {
        await using var server = new QBitServer("v5.3.0");
        using var client = server.Client();
        var clock = new ManualClock(); client.Clock = clock;
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeTrue();
        server.VersionStatus = 400;
        clock.Now += TimeSpan.FromMinutes(31);
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeTrue();
        server.Requests.Last().Form["shareLimitsMode"].Should().Be("MatchAll");
        clock.Now += TimeSpan.FromMinutes(29);
        var writes = server.Requests.Count(r => r.Path.EndsWith("/setShareLimits"));
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeFalse();
        server.Requests.Count(r => r.Path.EndsWith("/setShareLimits")).Should().Be(writes);
        await client.ResumeTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/resume");
        server.VersionStatus = 200;
        await client.ResumeTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/start");
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(5);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("unrecognized", 200)]
    [InlineData("v5.3.0", 400)]
    public async Task DetectionFailure_SkipsShareLimitsWithoutInventingSettings(string version, int status)
    {
        await using var server = new QBitServer(version) { VersionStatus = status };
        using var client = server.Client();
        (await client.PauseTorrentAsync(Hash)).Should().BeTrue();
        (await client.SetShareLimitsAsync(Hash, 2, 60)).Should().BeFalse();
        (await client.SetShareLimitsAsync(Hash, 2, 60, -1)).Should().BeFalse();
        server.Requests.ElementAt(1).Path.Should().EndWith("/pause");
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/setShareLimits"));
    }

    [Fact]
    public async Task FailedDetection_IsRetriedAfterRecovery()
    {
        await using var server = new QBitServer("v5.3.0") { VersionStatus = 400 };
        using var client = server.Client();
        await client.PauseTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/pause");
        server.VersionStatus = 200;
        await client.PauseTorrentAsync(Hash);
        server.Requests.Last().Path.Should().EndWith("/stop");
        await client.ResumeTorrentAsync(Hash);
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(2);
    }

    [Theory]
    [InlineData("v5.2.0", "[]")]
    [InlineData("v5.2.0", "[{\"hash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"inactive_seeding_time_limit\":45}]")]
    [InlineData("v5.2.0", "[{\"hash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"share_limit_action\":\"Stop\"}]")]
    [InlineData("v5.3.0", "[]")]
    [InlineData("v5.3.0", "[{\"hash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"inactive_seeding_time_limit\":45}]")]
    [InlineData("v5.3.0", "[{\"hash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"inactive_seeding_time_limit\":45,\"share_limit_action\":\"Stop\"}]")]
    [InlineData("v5.3.0", "[{\"hash\":\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\",\"category\":\"\",\"tags\":\"\",\"super_seeding\":false,\"inactive_seeding_time_limit\":45,\"share_limit_action\":\"Stop\",\"share_limits_mode\":\"Default\"}]")]
    public async Task MissingRequiredSettings_DoesNotMutate(string version, string inventory)
    {
        var rows = Newtonsoft.Json.Linq.JArray.Parse(inventory);
        var defaults = Newtonsoft.Json.Linq.JObject.Parse("{" + ActionFields + "}");
        foreach (var row in rows.OfType<Newtonsoft.Json.Linq.JObject>())
            foreach (var field in defaults.Properties()) row[field.Name] ??= field.Value.DeepClone();
        await using var server = new QBitServer(version) { Inventory = rows.ToString() };
        using var client = server.Client();
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeFalse();
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/setShareLimits"));
    }

    [Theory]
    [InlineData(400, "[]")]
    [InlineData(200, "invalid")]
    public async Task CurrentSettingsReadFailure_ReportsRejectionWithoutMutating(int status, string inventory)
    {
        await using var server = new QBitServer("v5.3.0") { InventoryStatus = status, Inventory = inventory };
        using var client = server.Client();
        (await client.SetShareLimitsAsync(Hash, -1, -1)).Should().BeFalse();
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/setShareLimits"));
    }

    [Theory]
    [InlineData("v4.3.3", true, true, false)]
    [InlineData("v4.3.3", false, true, false)]
    [InlineData("v4.5.5", true, false, false)]
    [InlineData("v4.5.5", false, false, false)]
    [InlineData("v4.5.5", true, false, true)]
    public async Task LegacyInventoryVersionProofMustPrecedeReturnedObservation(string version, bool byHash,
        bool missingSeedingTime, bool unavailableVersion)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        if (missingSeedingTime) row.Remove("seeding_time");
        await using var server = new QBitServer(version)
        {
            Inventory = JsonConvert.SerializeObject(new[] { row }),
            VersionStatus = unavailableVersion ? 400 : 200
        };
        server.BeforeVersionResponse = () =>
        {
            var replacement = (Newtonsoft.Json.Linq.JObject)row.DeepClone();
            replacement["added_on"] = 42;
            replacement["tags"] = TorrentTags.Ignored;
            replacement["category"] = "other";
            server.Inventory = JsonConvert.SerializeObject(new[] { replacement });
        };
        using var client = server.Client();
        var observed = byHash ? await client.GetTorrentAsync(Hash) : (await client.GetTorrentsAsync()).Single();
        observed.Should().NotBeNull();
        observed!.AddedOn.Should().Be(42);
        observed.IsAutomationExcluded().Should().BeTrue();
        observed.Category.Should().Be("other");
        observed.SeedingTime.Should().Be(missingSeedingTime ? -1 : 1);
        observed.HasVerifiedNoInactiveSeedingTimeLimit.Should().Be(!unavailableVersion);
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(1);
        server.Requests.Count(r => r.Path.EndsWith("/info")).Should().Be(2);
    }

    [Fact]
    public async Task LegacyByHashInventoryReturnsAbsenceIfTorrentDisappearsDuringVersionProof()
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row.Remove("seeding_time");
        await using var server = new QBitServer("v4.3.3") { Inventory = JsonConvert.SerializeObject(new[] { row }) };
        server.BeforeVersionResponse = () => server.Inventory = "[]";
        using var client = server.Client();
        (await client.GetTorrentAsync(Hash)).Should().BeNull();
        server.Requests.Count(r => r.Path.EndsWith("/info")).Should().Be(2);
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(1);
    }

    [Fact]
    public async Task Legacy410HashFilterFallbackReusesVerifiedLayoutAndCurrentUnfilteredInventory()
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        var other = Newtonsoft.Json.Linq.JObject.Parse(Torrent(OtherHash));
        row.Remove("seeding_time");
        other.Remove("seeding_time");
        await using var server = new QBitServer("v4.1.0") { Inventory = JsonConvert.SerializeObject(new[] { other, row }) };
        server.BeforeVersionResponse = () =>
        {
            var replacement = (Newtonsoft.Json.Linq.JObject)row.DeepClone();
            replacement["added_on"] = 42;
            replacement["tags"] = TorrentTags.Ignored;
            server.Inventory = JsonConvert.SerializeObject(new[] { other, replacement });
        };
        using var client = server.Client();
        var observed = (await client.GetTorrentAsync(Hash))!;
        observed.AddedOn.Should().Be(42);
        observed.IsAutomationExcluded().Should().BeTrue();
        observed.SeedingTime.Should().Be(-1);
        server.Requests.Select(r => r.Path + r.Query).Should().Equal("/api/v2/torrents/info?hashes=" + Hash,
            "/api/v2/app/version", "/api/v2/torrents/info?hashes=" + Hash, "/api/v2/torrents/info");
    }

    [Theory]
    [InlineData("added", false)]
    [InlineData("healthy", false)]
    [InlineData("unchanged", true)]
    public async Task NativeLimitRestorationRechecksAllTrackersAfterVersionProof(string change, bool restores)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["private"] = true;
        row["tracker"] = "https://first.example/announce";
        row["amount_left"] = 0;
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        row["inactive_seeding_time_limit"] = -1;
        row["share_limit_action"] = "RemoveWithContent";
        row["share_limits_mode"] = "MatchAny";
        const string deleted = """{"url":"https://first.example/announce","status":4,"tier":0,"msg":"torrent has been deleted"}""";
        const string healthy = """{"url":"https://first.example/announce","status":2,"tier":0,"msg":""}""";
        const string additional = """{"url":"https://second.example/announce","status":2,"tier":1,"msg":""}""";
        await using var server = new QBitServer("v5.3.0") { Inventory = JsonConvert.SerializeObject(new[] { row }), Trackers = "[" + deleted + "]" };
        using var registered = new RegisteredTorrentClient(server.Client());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(registered);
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new()
        {
            Host = "fixture",
            Trackers = [new() { Uri = "first.example", Protection = new() { MinimumSeedHours = 48 } },
                new() { Uri = "second.example", Protection = new() { MinimumSeedHours = 48 } }]
        };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var expected = (await registered.GetTorrentAsync(Hash))!;
        expected.ClientInstanceId = "qBit";
        var key = MaintenancePersistence.Key("qBit", Hash, "native-limits:" + expected.EndpointBinding);
        MaintenancePersistence.Write(db, key, new ProtectionObservation
        {
            AddedOn = expected.AddedOn,
            PreviousRatioLimit = 1,
            PreviousTimeLimit = 120,
            PreviousInactiveTimeLimit = 30,
            NativeLimitsObserved = true
        });
        var initial = await registered.GetTorrentTrackersAsync(Hash);
        server.BeforeVersionResponse = () =>
        {
            if (change == "added") server.Trackers = "[" + deleted + "," + additional + "]";
            else if (change == "healthy") server.Trackers = "[" + healthy + "]";
        };
        var seeding = new SeedingService(NullLogger<SeedingService>.Instance, db, config, registry.Object);

        await seeding.ReconcileProtectionLimitsAsync(expected, initial, default);

        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(1);
        server.Requests.Count(r => r.Path.EndsWith("/setShareLimits")).Should().Be(restores ? 1 : 0);
        MaintenancePersistence.Read<ProtectionObservation>(db, key).PreviousRatioLimit.Should().Be(1);
    }

    [Fact]
    public async Task CompleteModernInventoryNeedsNoVersionProofOrSecondRead()
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        row["inactive_seeding_time_limit"] = -1;
        await using var server = new QBitServer("v5.3.0") { Inventory = JsonConvert.SerializeObject(new[] { row }) };
        using var client = server.Client();
        (await client.GetTorrentAsync(Hash))!.AddedOn.Should().Be(1);
        server.Requests.Should().ContainSingle(r => r.Path.EndsWith("/info"));
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/version"));
    }

    [Theory]
    [InlineData("v5.3.1", "{\"use_unwanted_folder\":true,\"incomplete_files_ext\":true}", NativeUnwantedFolderMode.Hidden, true)]
    [InlineData("v5.0.0", "{\"use_unwanted_folder\":false,\"incomplete_files_ext\":false}", NativeUnwantedFolderMode.Direct, false)]
    [InlineData("v4.1.9.1", "{\"incomplete_files_ext\":false}", NativeUnwantedFolderMode.LegacyExposed, false)]
    [InlineData("v4.2.5", "{}", NativeUnwantedFolderMode.LegacyExposed, null)]
    [InlineData("v4.3.0", "{}", NativeUnwantedFolderMode.Direct, null)]
    [InlineData("v4.1.9.2", "{}", NativeUnwantedFolderMode.Unknown, null)]
    [InlineData("v4.2.999", "{}", NativeUnwantedFolderMode.Unknown, null)]
    [InlineData("v5.3.1", "{}", NativeUnwantedFolderMode.Unknown, null)]
    [InlineData("v5.3.1", "{\"use_unwanted_folder\":\"false\",\"incomplete_files_ext\":0}", NativeUnwantedFolderMode.Unknown, null)]
    public async Task NativeFileLayoutRequiresExactBooleanOrVerifiedLegacyCapability(string version, string preferences,
        NativeUnwantedFolderMode mode, bool? append)
    {
        await using var server = new QBitServer(version) { Preferences = preferences };
        using var client = server.Client();
        (await client.GetNativeFileStorageLayoutAsync()).Should().Be(new NativeFileStorageLayout(mode, append));
    }

    [Theory]
    [InlineData("omitted", null, true)]
    [InlineData("null", null, true)]
    [InlineData("empty", "", true)]
    [InlineData("alternate", "/downloads/incomplete", true)]
    [InlineData("numeric", null, false)]
    [InlineData("wrong-case", null, false)]
    public async Task NativeDownloadPathPreservesOnlyExplicitStringEvidence(string scenario, string? expected, bool valid)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        row["inactive_seeding_time_limit"] = -1;
        if (scenario == "null") row["download_path"] = Newtonsoft.Json.Linq.JValue.CreateNull();
        else if (scenario == "numeric") row["download_path"] = 1;
        else if (scenario == "wrong-case") row["Download_Path"] = "/downloads/incomplete";
        else if (scenario != "omitted") row["download_path"] = expected;
        await using var server = new QBitServer("v5.3.0") { Inventory = JsonConvert.SerializeObject(new[] { row }) };
        using var client = server.Client();
        if (!valid)
            await FluentActions.Awaiting(() => client.GetTorrentAsync(Hash)).Should().ThrowAsync<HttpRequestException>();
        else
            (await client.GetTorrentAsync(Hash))!.ReportedDownloadPath.Should().Be(expected);
    }

    [Theory]
    [InlineData("v4.1.0", "omitted", true)]
    [InlineData("v4.1.9.1", "omitted", true)]
    [InlineData("v4.3.0", "omitted", true)]
    [InlineData("v4.3.1", "omitted", false)]
    [InlineData("v4.3.2", "omitted", false)]
    [InlineData("v4.1.0", "null", false)]
    [InlineData("v4.1.0", "present", false)]
    [InlineData("v5.3.0", "omitted", false)]
    public async Task MissingContentPathIsAnExpectedCapabilityOnlyOnVerifiedOldNativeVersion(string version, string field, bool expected)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row.Remove("content_path");
        if (version.StartsWith("v4", StringComparison.Ordinal)) row.Remove("seeding_time");
        if (field == "null") row["content_path"] = Newtonsoft.Json.Linq.JValue.CreateNull();
        if (field == "present") row["content_path"] = "/downloads/file.mkv";
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        if (version.StartsWith("v5", StringComparison.Ordinal)) row["inactive_seeding_time_limit"] = -1;
        await using var server = new QBitServer(version) { Inventory = JsonConvert.SerializeObject(new[] { row }) };
        using var client = server.Client();
        var torrent = (await client.GetTorrentAsync(Hash))!;
        torrent.HasVerifiedNoContentPath.Should().Be(expected);
        if (expected) torrent.ContentPath.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, 403, false)]
    [InlineData(true, 403, false)]
    [InlineData(false, 404, false)]
    [InlineData(true, 404, false)]
    [InlineData(false, 500, true)]
    [InlineData(true, 500, true)]
    [InlineData(false, 503, true)]
    [InlineData(true, 503, true)]
    [InlineData(false, 504, true)]
    [InlineData(true, 504, true)]
    public async Task NativeRunningFailurePersistsCorrectReceiptAndDoesNotReplayUnknown(bool run, int status, bool uncertain)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["state"] = run ? "stoppedUP" : "uploading";
        row["amount_left"] = 0;
        row["content_path"] = "/downloads/fixture";
        row["private"] = false;
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        row["inactive_seeding_time_limit"] = -1;
        await using var server = new QBitServer("v5.3.0")
        {
            Inventory = JsonConvert.SerializeObject(new[] { row }),
            FirstMutationStatus = status,
            MutationStatus = 200
        };
        using var registered = new RegisteredTorrentClient(server.Client());
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(registered);
        var config = new TorrentarrConfig(); config.TorrentClients["qBit"] = new() { Host = "fixture" };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
        var expected = (await registered.GetTorrentAsync(Hash))!; expected.ClientInstanceId = "qBit";
        Task<bool> Dispatch() => TorrentStateCommands.SetRunningAsync(db, config, registry.Object, registered, expected,
            run, DateTime.UtcNow.Ticks, default, ownRoutinePause: true, throwOnFailure: true);
        var refused = (await FluentActions.Awaiting(Dispatch).Should().ThrowAsync<HttpRequestException>()).Which;
        refused.StatusCode.Should().Be((System.Net.HttpStatusCode)status);
        var receiptRow = await db.MaintenanceState.AsNoTracking().SingleAsync(r => r.Key.EndsWith("|state-command"));
        var receipt = JsonConvert.DeserializeObject<TorrentStateCommands.Receipt>(receiptRow.Data)!;
        receipt.Stage.Should().Be(uncertain ? "uncertain" : "rejected");
        if (uncertain)
        {
            (await Dispatch()).Should().BeFalse();
            row["state"] = run ? "uploading" : "stoppedUP";
            server.Inventory = JsonConvert.SerializeObject(new[] { row });
            var observed = (await registered.GetTorrentAsync(Hash))!; observed.ClientInstanceId = "qBit";
            TorrentStateCommands.Reconcile(db, observed, DateTime.UtcNow.Ticks);
            TorrentStateCommands.PendingCommand(db, observed).Should().BeNull();
        }
        else (await Dispatch()).Should().BeTrue();
        server.Requests.Count(r => r.Path.EndsWith(run ? "/start" : "/stop")).Should().Be(uncertain ? 1 : 2);
    }

    [Theory]
    [InlineData("v4.6.7", false, "unchanged", true)]
    [InlineData("v4.6.7", true, "unchanged", true)]
    [InlineData("v5.3.0", false, "unchanged", true)]
    [InlineData("v5.3.0", true, "unchanged", true)]
    [InlineData("v4.6.7", false, "readded", false)]
    [InlineData("v5.3.0", true, "readded", false)]
    [InlineData("v4.6.7", true, "ignored", false)]
    [InlineData("v5.3.0", false, "ignored", false)]
    [InlineData("v4.6.7", false, "repointed", false)]
    [InlineData("v5.3.0", true, "repointed", false)]
    public async Task RoutineRunningDispatchRevalidatesAfterNativeVersionProbe(string version, bool run, string change, bool allowed)
    {
        var row = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
        row["state"] = run ? version.StartsWith("v5", StringComparison.Ordinal) ? "stoppedUP" : "pausedUP" : "uploading";
        row["amount_left"] = 0;
        row["content_path"] = "/downloads/fixture";
        row["private"] = false;
        row["ratio_limit"] = -1;
        row["seeding_time_limit"] = -1;
        row["inactive_seeding_time_limit"] = -1;
        await using var server = new QBitServer(version) { Inventory = JsonConvert.SerializeObject(new[] { row }) };
        using var registered = new RegisteredTorrentClient(server.Client());
        ITorrentClient selected = registered;
        var registry = new Mock<ITorrentClientRegistry>();
        registry.Setup(r => r.GetClient("qBit")).Returns(() => Volatile.Read(ref selected));
        var config = new TorrentarrConfig();
        config.TorrentClients["qBit"] = new() { Host = "fixture", AutoResume = true };
        await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        var expected = (await registered.GetTorrentAsync(Hash))!;
        expected.ClientInstanceId = "qBit";
        server.BeforeVersionResponse = () =>
        {
            var replacement = (Newtonsoft.Json.Linq.JObject)row.DeepClone();
            if (change == "readded") replacement["added_on"] = 42;
            if (change == "ignored") replacement["tags"] = TorrentTags.Ignored;
            if (change == "repointed") Volatile.Write(ref selected, Mock.Of<ITorrentClient>());
            server.Inventory = JsonConvert.SerializeObject(new[] { replacement });
        };

        var accepted = await TorrentStateCommands.SetRunningAsync(db, config, registry.Object, registered, expected,
            run, DateTime.UtcNow.Ticks, default, ownRoutinePause: true);

        accepted.Should().Be(allowed);
        var route = run ? version.StartsWith("v5", StringComparison.Ordinal) ? "/start" : "/resume"
            : version.StartsWith("v5", StringComparison.Ordinal) ? "/stop" : "/pause";
        server.Requests.Count(r => r.Path.EndsWith("/version")).Should().Be(1);
        server.Requests.Count(r => r.Path.EndsWith(route)).Should().Be(allowed ? 1 : 0);
        if (!allowed)
        {
            TorrentStateCommands.PendingCommand(db, expected).Should().BeNull();
            MaintenancePersistence.Read<PauseAttribution>(db, MaintenancePersistence.Key("qBit", Hash, "routine-pause")).Owned.Should().BeFalse();
        }
        else server.Requests.Last(r => r.Path.EndsWith(route)).Form["hashes"].Should().Be(Hash);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisteredRunningDispatchRetiredDuringVersionProbeIsKnownUnsent(bool run)
    {
        await using var server = new QBitServer("v5.3.0");
        using var registered = new RegisteredTorrentClient(server.Client());
        server.BeforeVersionResponse = registered.Dispose;
        await Assert.ThrowsAsync<Torrentarr.Infrastructure.Http.RetiredTorrentClientException>(() =>
            run ? registered.ResumeTorrentAsync(Hash) : registered.PauseTorrentAsync(Hash));
        server.Requests.Should().ContainSingle(r => r.Path.EndsWith("/version"));
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/stop") || r.Path.EndsWith("/start"));
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("limits")]
    public async Task ExpiredMutationSessionRenewsButRequiresAFreshInvocation(string operation)
    {
        await using var server = new QBitServer("v5.3.0") { ExpireMutation = true };
        using var client = server.Client();
        Task<bool> SendAsync() => operation switch
        {
            "pause" => client.PauseTorrentAsync(Hash),
            "resume" => client.ResumeTorrentAsync(Hash),
            _ => client.SetShareLimitsAsync(Hash, -1, -1, -1)
        };
        var route = operation switch { "pause" => "/stop", "resume" => "/start", _ => "/setShareLimits" };
        (await SendAsync()).Should().BeFalse();
        server.Requests.Count(r => r.Path.EndsWith("/login")).Should().Be(1);
        server.Requests.Count(r => r.Path.EndsWith(route)).Should().Be(1);
        (await SendAsync()).Should().BeTrue();
        server.Requests.Count(r => r.Path.EndsWith(route)).Should().Be(2);
        server.Requests.Last().Cookie.Should().Contain("QBT_SID_8080=renewed");
    }

    [Theory]
    [InlineData("pause", 503)]
    [InlineData("pause", -1)]
    [InlineData("tag", 503)]
    [InlineData("file", 503)]
    public async Task AmbiguousMutationNeverReplaysAndCannotBecomeADefiniteRefusal(string operation, int firstStatus)
    {
        await using var server = new QBitServer("v5.3.0") { FirstMutationStatus = firstStatus, MutationStatus = 400 };
        using var client = server.Client();
        using var observed = Torrentarr.Core.Services.FailureObservation.Begin();
        var accepted = operation switch
        {
            "pause" => await client.PauseTorrentAsync(Hash),
            "tag" => await client.AddTagsAsync([Hash], ["fixture"]),
            _ => await client.SetFilePriorityAsync(Hash, [0], 1)
        };
        accepted.Should().BeFalse();
        var route = operation switch { "pause" => "/stop", "tag" => "/addTags", _ => "/filePrio" };
        server.Requests.Count(r => r.Path.EndsWith(route)).Should().Be(1);
        observed.Failure.Should().NotBeNull();
        if (firstStatus != -1) observed.Failure!.HttpStatus.Should().Be(503);
        Torrentarr.Infrastructure.Services.TorrentStateCommands.IsDefinitiveRejection(observed.Failure).Should().BeFalse();
    }

    [Theory]
    [InlineData(307)]
    [InlineData(308)]
    public async Task RedirectDoesNotReplayMutation(int status)
    {
        await using var server = new QBitServer("v5.3.0") { FirstMutationStatus = status, RedirectMutation = true };
        using var client = server.Client();
        (await client.PauseTorrentAsync(Hash)).Should().BeFalse();
        server.Requests.Count(r => r.Path.EndsWith("/stop")).Should().Be(1);
        server.Requests.Should().NotContain(r => r.Path.EndsWith("/replayed"));
    }

    [Fact]
    public async Task FailedRefreshPreservesInitialDefiniteMutationRefusal()
    {
        await using var server = new QBitServer("v5.3.0") { ExpireMutation = true, LoginStatus = 503 };
        using var client = server.Client();
        using var observed = Torrentarr.Core.Services.FailureObservation.Begin();
        (await client.PauseTorrentAsync(Hash)).Should().BeFalse();
        server.Requests.Count(r => r.Path.EndsWith("/stop")).Should().Be(1);
        observed.Failure!.HttpStatus.Should().Be(403);
        Torrentarr.Infrastructure.Services.TorrentStateCommands.IsDefinitiveRejection(observed.Failure).Should().BeTrue();
    }

    [Theory]
    [InlineData("pause", 400)]
    [InlineData("resume", 400)]
    [InlineData("limits", 400)]
    [InlineData("pause", 403)]
    [InlineData("resume", 403)]
    [InlineData("limits", 403)]
    public async Task RejectedMutation_RemainsFalse(string operation, int status)
    {
        await using var server = new QBitServer("v5.3.0") { MutationStatus = status };
        using var client = server.Client();
        var accepted = operation switch
        {
            "pause" => await client.PauseTorrentAsync(Hash),
            "resume" => await client.ResumeTorrentAsync(Hash),
            _ => await client.SetShareLimitsAsync(Hash, -1, -1, -1)
        };
        accepted.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_DoesNotSendMutations()
    {
        await using var server = new QBitServer("v5.3.0");
        using var client = server.Client();
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await FluentActions.Awaiting(() => client.PauseTorrentAsync(Hash, canceled.Token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => client.SetShareLimitsAsync(Hash, -1, -1, canceled.Token)).Should().ThrowAsync<OperationCanceledException>();
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public void OldInventory_LeavesNewFieldsAbsentAndOutOfPublicJson()
    {
        var torrent = JsonConvert.DeserializeObject<TorrentInfo>("{\"hash\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")!;
        torrent.InactiveSeedingTimeLimit.Should().BeNull();
        torrent.ShareLimitAction.Should().BeNull();
        torrent.ShareLimitsMode.Should().BeNull();
        torrent.ShareLimitAction = "Stop"; torrent.ShareLimitsMode = "MatchAny";
        System.Text.Json.JsonSerializer.Serialize(torrent).Should().NotContain("ShareLimitAction").And.NotContain("ShareLimitsMode");
    }

    [Fact]
    public async Task HostAutomaticallyMigratesManagedLegacyTagsOnStartupAndReconnect()
    {
        await using var server = new QBitServer("v5.3.1");
        const string old = "qBitrr-allowed_seeding";
        var assignments = new HashSet<string>(StringComparer.Ordinal) { old };
        var definitions = new HashSet<string>(StringComparer.Ordinal) { old };
        void UpdateInventory()
        {
            server.TagInventory = JsonConvert.SerializeObject(definitions);
            server.Inventory = "[" + Torrent(Hash, $"\"category\":\"movies\",\"tags\":{JsonConvert.SerializeObject(string.Join(',', assignments))},\"super_seeding\":false") + "]";
        }
        UpdateInventory();
        server.TagMutation = (path, form) =>
        {
            var names = form["tags"].Split(',');
            if (path.EndsWith("/createTags")) definitions.UnionWith(names);
            else if (path.EndsWith("/addTags")) assignments.UnionWith(names);
            else if (path.EndsWith("/removeTags")) assignments.ExceptWith(names);
            UpdateInventory();
        };
        var directory = Directory.CreateTempSubdirectory("torrentarr-tag-migration-");
        try
        {
            var path = Path.Combine(directory.FullName, "config.toml");
            await File.WriteAllTextAsync(path, "");
            var config = new TorrentarrConfig();
            config.TorrentClients["qBit"] = new()
            {
                Host = "127.0.0.1",
                Port = server.Port,
                UserName = "user",
                Password = "password",
                ManagedCategories = ["movies"]
            };
            var declared = TorrentClientTagTarget.From(config.TorrentClients["qBit"]);
            using var first = new RegisteredTorrentClient(server.Client(), declared);
            using var second = new RegisteredTorrentClient(server.Client(), declared);
            ITorrentClient? current = first;
            var registry = new Mock<ITorrentClientRegistry>();
            registry.Setup(r => r.GetClient("qBit")).Returns(() => current);
            await using var db = new TorrentarrDbContext(new DbContextOptionsBuilder<TorrentarrDbContext>()
                .UseSqlite("Data Source=:memory:").Options);
            await db.Database.OpenConnectionAsync(); await db.Database.EnsureCreatedAsync();
            await using var provider = new ServiceCollection().AddSingleton(db).BuildServiceProvider();
            using var service = new LegacyTagMigrationService(config, new ConfigurationLoader(path), registry.Object,
                provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LegacyTagMigrationService>.Instance);
            await service.ReconcileAsync(default);
            assignments.Should().BeEquivalentTo(new[] { TorrentTags.AllowedSeeding });
            definitions.Should().Contain(old); // Never globally delete a legacy tag.
            server.Requests.Where(request => request.Path.EndsWith("Tags")).Select(request => request.Path)
                .Should().Equal("/api/v2/torrents/createTags", "/api/v2/torrents/addTags", "/api/v2/torrents/removeTags");
            assignments.Clear(); assignments.Add(old); UpdateInventory();
            server.Requests.Clear();
            await service.ReconcileAsync(default);
            server.Requests.Should().BeEmpty("an unchanged, successfully scanned connection is throttled");
            current = null;
            await service.ReconcileAsync(default);
            server.Requests.Should().BeEmpty("disconnected clients cannot authorize migration");
            current = second;
            await service.ReconcileAsync(default);
            assignments.Should().BeEquivalentTo(new[] { TorrentTags.AllowedSeeding });
            server.Requests.Where(request => request.Path.EndsWith("Tags")).Select(request => request.Path)
                .Should().Equal("/api/v2/torrents/addTags", "/api/v2/torrents/removeTags");
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed record Request(string Path, string Query, Dictionary<string, string> Form, string Cookie);

    private sealed class QBitServer : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly int _port;
        public ConcurrentQueue<Request> Requests { get; } = new();
        public int Port => _port;
        public string? TagInventory { get; set; }
        public Action<string, Dictionary<string, string>>? TagMutation { get; set; }
        public string Version { get; set; }
        public int VersionStatus { get; set; } = 200;
        public Action? BeforeVersionResponse { get; set; }
        public int InventoryStatus { get; init; } = 200;
        public int MutationStatus { get; init; } = 200;
        public int? FirstMutationStatus { get; set; }
        public int LoginStatus { get; init; } = 204;
        public bool RedirectMutation { get; init; }
        public bool ExpireMutation { get; set; }
        public string? Inventory { get; set; }
        public string? FullInventory { get; init; }
        public string? Properties { get; init; }
        public int PropertiesStatus { get; init; } = 200;
        public Func<string>? ReadProperties { get; set; }
        public string? Files { get; set; }
        public string? Trackers { get; set; }
        public string? Preferences { get; set; }
        public Func<string>? ReadPreferences { get; set; }
        public string? Categories { get; set; }

        private string[] RequiredShareLimitParameters => Version.StartsWith("v5.3", StringComparison.Ordinal)
            ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit", "shareLimitAction", "shareLimitsMode"]
            : Version.StartsWith("v5.2", StringComparison.Ordinal)
                ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit", "shareLimitAction"]
                : Version.StartsWith("v4.6", StringComparison.Ordinal) || Version.StartsWith("v5.", StringComparison.Ordinal)
                    ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit"]
                    : ["hashes", "ratioLimit", "seedingTimeLimit"];

        private string DefaultInventory()
        {
            var torrent = Newtonsoft.Json.Linq.JObject.Parse(Torrent(Hash));
            if (RequiredShareLimitParameters.Contains("inactiveSeedingTimeLimit")) torrent["inactive_seeding_time_limit"] = 45;
            if (RequiredShareLimitParameters.Contains("shareLimitAction")) torrent["share_limit_action"] = "RemoveWithContent";
            if (RequiredShareLimitParameters.Contains("shareLimitsMode")) torrent["share_limits_mode"] = "MatchAll";
            return JsonConvert.SerializeObject(new[] { torrent });
        }

        public QBitServer(string version)
        {
            Version = version;
            _listener = LoopbackHttpListener.Start(out _port);
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                        var path = context.Request.Url!.AbsolutePath;
                        var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                        var form = body.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                            .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p.Length > 1 ? p[1] : ""));
                        Requests.Enqueue(new(path, context.Request.Url.Query, form, context.Request.Headers["Cookie"] ?? ""));
                        var content = "";
                        if (path.EndsWith("/version"))
                        {
                            BeforeVersionResponse?.Invoke();
                            context.Response.StatusCode = VersionStatus; content = Version;
                        }
                        else if (path.EndsWith("/info")) { context.Response.StatusCode = InventoryStatus; content = (context.Request.Url.Query.Length == 0 ? FullInventory : null) ?? Inventory ?? DefaultInventory(); }
                        else if (path.EndsWith("/preferences")) { context.Response.StatusCode = 200; content = ReadPreferences?.Invoke() ?? Preferences ?? "{}"; }
                        else if (path.EndsWith("/categories")) { context.Response.StatusCode = 200; content = Categories ?? "{}"; }
                        else if (path.EndsWith("/files")) { context.Response.StatusCode = 200; content = Files ?? "[]"; }
                        else if (path.EndsWith("/trackers")) { context.Response.StatusCode = 200; content = Trackers ?? "[]"; }
                        else if (path.EndsWith("/properties")) { context.Response.StatusCode = PropertiesStatus; content = ReadProperties?.Invoke() ?? Properties ?? "{}"; }
                        else if (path.EndsWith("/tags") && TagInventory != null) { context.Response.StatusCode = 200; content = TagInventory; }
                        else if ((path.EndsWith("/createTags") || path.EndsWith("/addTags") || path.EndsWith("/removeTags")) && TagMutation != null)
                        { TagMutation(path, form); context.Response.StatusCode = 200; }
                        else if (path.EndsWith("/login"))
                        {
                            context.Response.StatusCode = LoginStatus;
                            if (LoginStatus == 204) context.Response.Headers.Add("Set-Cookie", "QBT_SID_8080=renewed; Path=/");
                        }
                        else if (ExpireMutation) { context.Response.StatusCode = 403; ExpireMutation = false; }
                        else if (FirstMutationStatus is { } first)
                        {
                            FirstMutationStatus = null;
                            if (first == -1)
                            {
                                context.Response.ContentLength64 = 100;
                                await context.Response.OutputStream.WriteAsync(new byte[] { 1 });
                                await context.Response.OutputStream.FlushAsync();
                                context.Response.Abort();
                                continue;
                            }
                            context.Response.StatusCode = first;
                            if (RedirectMutation) context.Response.RedirectLocation = $"http://127.0.0.1:{_port}/api/v2/torrents/replayed";
                        }
                        else if (path.EndsWith("/setShareLimits") && RequiredShareLimitParameters.Any(p => !form.ContainsKey(p)))
                            context.Response.StatusCode = 400;
                        else context.Response.StatusCode = MutationStatus;
                        var bytes = Encoding.UTF8.GetBytes(content);
                        context.Response.ContentLength64 = bytes.Length;
                        await context.Response.OutputStream.WriteAsync(bytes);
                        context.Response.Close();
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            });
        }

        public QBittorrentClient Client(string instanceId = "qBit") => new("127.0.0.1", _port, "user", "password", instanceId: instanceId);
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            _listener.Close(); _stop.Dispose();
        }
    }
}
