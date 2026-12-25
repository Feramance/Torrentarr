using System.Net;
using System.Text;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Torrentarr.Infrastructure.ApiClients.Arr;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class ArrQualityProfileEvidenceTests
{
    private static readonly string[] Apps = ["radarr", "sonarr", "lidarr", "readarr"];

    public static IEnumerable<object[]> InvalidProfiles()
    {
        string[] payloads = [
            """[{"id":"7","name":"Main"}]""", """[{"id":7,"name":42}]""",
            """[{"id":7,"id":8,"name":"Main"}]""", """[{"id":7,"Id":8,"name":"Main"}]""",
            """[{"id":7,"name":"Main"},{"id":7,"name":"Temp"}]""",
            """[{"id":7,"name":"Main","minFormatScore":"10"}]""", """[{"id":7,"name":"Main","cutoff":"2"}]""",
            """[{"id":7,"name":"Main","upgradeAllowed":"false"}]""", "[{ 'id':7, 'name':'Main' }]"
        ];
        foreach (var app in Apps)
            foreach (var payload in payloads)
                yield return [app, payload];
    }

    [Theory]
    [MemberData(nameof(InvalidProfiles))]
    public async Task PublicProfileListCannotExposeUnverifiedRows(string app, string payload)
    {
        await using var server = new Fixture { Profiles = payload };
        await FluentActions.Awaiting(() => ProfilesAsync(app, server.Url)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task ValidEmptyAndLegacyProfileInventoryAreDistinctFromPartialResponse(string app)
    {
        await using var server = new Fixture { Profiles = "[]" };
        (await ProfilesAsync(app, server.Url)).Should().BeEmpty();
        server.Profiles = """[{"id":7,"name":"Main","cutoff":0,"upgradeAllowed":false},{"id":8,"name":"Temp","minFormatScore":-100}]""";
        var profiles = await ProfilesAsync(app, server.Url);
        profiles.Select(profile => profile.Id).Should().Equal(7, 8);
        profiles[0].MinCustomFormatScore.Should().BeNull();
        profiles[1].MinCustomFormatScore.Should().Be(-100);
        server.Profiles = """[{"id":7,"name":"Main"},{"id":8,"name":"Temp"},{"id":9,"name":"TEMP"}]""";
        (await ProfilesAsync(app, server.Url)).Should().HaveCount(3, "unrelated duplicate labels are not missing identity evidence");
        server.Status = 206;
        await FluentActions.Awaiting(() => ProfilesAsync(app, server.Url)).Should().ThrowAsync<IOException>();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RawMediaAndProfilePutRequireExactCurrentIdentityAndPreservePayload(string app)
    {
        await using var server = new Fixture();
        var (field, identity) = app switch
        {
            "radarr" => ("tmdbId", "42"),
            "sonarr" => ("tvdbId", "42"),
            "lidarr" => ("foreignArtistId", "\"42\""),
            _ => ("foreignAuthorId", "\"42\"")
        };
        var valid = $$"""{"id":7,"qualityProfileId":2,"{{field}}":{{identity}},"tags":[3,8],"customDate":"2026-03-04T05:06:07+02:00"}""";
        string[] malformed = [
            valid.Replace("\"id\":7", "\"id\":\"7\""), valid.Replace("\"id\":7", "\"id\":8,\"id\":7"),
            valid.Replace("\"id\":7", "\"id\":7,\"Id\":8"), valid.Replace("\"id\":7,", ""),
            valid.Replace("\"qualityProfileId\":2", "\"qualityProfileId\":\"2\""),
            valid.Replace("\"qualityProfileId\":2", "\"qualityProfileId\":3,\"qualityProfileId\":2"),
            valid.Replace("\"qualityProfileId\":2", "\"qualityProfileId\":2,\"QualityProfileId\":3"),
            valid.Replace("\"qualityProfileId\":2,", ""),
            valid.Replace($"\"{field}\":{identity}", $"\"{field}\":{(identity == "42" ? "\"42\"" : "42")}"),
            valid.Replace($"\"{field}\":{identity}", $"\"{field}\":{identity},\"{field}\":{identity}"),
            valid.Replace($"\"{field}\":{identity},", "")
        ];
        foreach (var body in malformed)
        {
            server.Media = body;
            (await ReadMediaAsync(app, server.Url)).Should().BeNull();
            (await PutAsync(app, server.Url, expectedMedia: "42", expectedProfile: 2)).Should().BeFalse();
            (await PutAsync(app, server.Url, expectedMedia: null, expectedProfile: null)).Should().BeFalse();
        }
        server.Media = valid.Replace("\"id\":7", "\"id\":8");
        (await PutAsync(app, server.Url, null, null)).Should().BeFalse();
        server.Media = valid;
        (await PutAsync(app, server.Url, "other", 2)).Should().BeFalse();
        (await PutAsync(app, server.Url, "42", 3)).Should().BeFalse();
        server.Status = 206;
        (await PutAsync(app, server.Url, "42", 2)).Should().BeFalse();
        server.Puts.Should().Be(0);
        server.Status = 200;
        (await ReadMediaAsync(app, server.Url)).Should().NotBeNull();
        (await PutAsync(app, server.Url, "42", 2)).Should().BeTrue();
        server.Puts.Should().Be(1);
        var expected = (JObject)ArrEvidenceJson.Read(valid, DateParseHandling.None);
        expected["qualityProfileId"] = 9;
        JToken.DeepEquals(ArrEvidenceJson.Read(server.LastPut, DateParseHandling.None), expected).Should().BeTrue();
    }

    [Theory]
    [InlineData("radarr")]
    [InlineData("sonarr")]
    [InlineData("lidarr")]
    [InlineData("readarr")]
    public async Task RawPutCannotCoerceCurrentProfileOrOverwriteWrongResource(string app)
    {
        await using var server = new Fixture();
        var external = app switch
        {
            "radarr" => "\"tmdbId\":42",
            "sonarr" => "\"tvdbId\":42",
            "lidarr" => "\"foreignArtistId\":\"42\"",
            _ => "\"foreignAuthorId\":\"42\""
        };
        server.Media = "{\"id\":7,\"qualityProfileId\":\"2\"," + external + "}";
        (await PutAsync(app, server.Url, "42", 2)).Should().BeFalse();
        server.Media = "{\"id\":8,\"qualityProfileId\":2," + external + "}";
        (await PutAsync(app, server.Url, null, null)).Should().BeFalse();
        server.Media = "{\"id\":7,\"qualityProfileId\":3,\"qualityProfileId\":2," + external + "}";
        (await PutAsync(app, server.Url, "42", 2)).Should().BeFalse();
        server.Puts.Should().Be(0);
    }

    private static async Task<List<QualityProfile>> ProfilesAsync(string app, string url)
    {
        using var r = new RadarrClient(url, "fixture"); using var s = new SonarrClient(url, "fixture");
        using var l = new LidarrClient(url, "fixture"); using var b = new ReadarrClient(url, "fixture");
        return app switch
        {
            "radarr" => await r.GetQualityProfilesAsync(),
            "sonarr" => await s.GetQualityProfilesAsync(),
            "lidarr" => await l.GetQualityProfilesAsync(),
            _ => await b.GetQualityProfilesAsync()
        };
    }

    private static async Task<object?> ReadMediaAsync(string app, string url)
    {
        using var r = new RadarrClient(url, "fixture"); using var s = new SonarrClient(url, "fixture");
        using var l = new LidarrClient(url, "fixture"); using var b = new ReadarrClient(url, "fixture");
        return app switch
        {
            "radarr" => await r.GetMovieAsync(7),
            "sonarr" => await s.GetSeriesAsync(7),
            "lidarr" => await l.GetArtistAsync(7),
            _ => await b.GetAuthorAsync(7)
        };
    }

    private static async Task<bool> PutAsync(string app, string url, string? expectedMedia, int? expectedProfile)
    {
        using var r = new RadarrClient(url, "fixture"); using var s = new SonarrClient(url, "fixture");
        using var l = new LidarrClient(url, "fixture"); using var b = new ReadarrClient(url, "fixture");
        return app switch
        {
            "radarr" => await r.UpdateMovieQualityProfileAsync(7, 9, expectedProfileId: expectedProfile, expectedMedia: expectedMedia),
            "sonarr" => await s.UpdateSeriesQualityProfileAsync(7, 9, expectedProfileId: expectedProfile, expectedMedia: expectedMedia),
            "lidarr" => await l.UpdateArtistQualityProfileAsync(7, 9, expectedProfileId: expectedProfile, expectedMedia: expectedMedia),
            _ => await b.UpdateAuthorQualityProfileAsync(7, 9, expectedProfileId: expectedProfile, expectedMedia: expectedMedia)
        };
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly HttpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public string Url { get; }
        public string Profiles { get; set; } = "[]";
        public string Media { get; set; } = "{}";
        public int Status { get; set; } = 200;
        public int Puts { get; private set; }
        public string? LastPut { get; private set; }
        public Fixture()
        {
            _listener = LoopbackHttpListener.Start(out var port);
            Url = $"http://127.0.0.1:{port}";
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        var ctx = await _listener.GetContextAsync().WaitAsync(_stop.Token);
                        var path = ctx.Request.Url!.AbsolutePath;
                        var discovery = path == "/api" || path.EndsWith("/system/status");
                        var body = path == "/api" ? """{"current":"v3"}""" : path.EndsWith("/system/status")
                            ? """{"version":"4.0.0"}""" : path.EndsWith("/qualityprofile") ? Profiles : Media;
                        if (ctx.Request.HttpMethod == "PUT")
                        {
                            Puts++;
                            using var reader = new StreamReader(ctx.Request.InputStream);
                            LastPut = body = await reader.ReadToEndAsync(_stop.Token);
                        }
                        ctx.Response.StatusCode = discovery ? 200 : Status;
                        var bytes = Encoding.UTF8.GetBytes(body);
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes, _stop.Token);
                        ctx.Response.Close();
                    }
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            });
        }
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            _listener.Close(); _stop.Dispose();
        }
    }
}
