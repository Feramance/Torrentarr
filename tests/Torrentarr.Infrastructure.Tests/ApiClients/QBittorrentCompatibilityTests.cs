using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Newtonsoft.Json;
using Torrentarr.Core.Models;
using Torrentarr.Infrastructure.ApiClients.QBittorrent;
using Xunit;

namespace Torrentarr.Infrastructure.Tests.ApiClients;

public sealed class QBittorrentCompatibilityTests
{
    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string OtherHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static string Torrent(string hash, string protectedFields = "\"category\":\"\",\"tags\":\"\",\"super_seeding\":false")
        => $"{{\"hash\":\"{hash}\",{protectedFields}}}";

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
        var properties = await ((Torrentarr.Core.Interfaces.ITorrentClient)client).GetTorrentPropertiesAsync(Hash);
        properties!.IsPrivate.Should().Be(expected);
    }

    public static IEnumerable<object[]> Versions()
    {
        foreach (var version in new[] { "v4.1.0", "4.3.9", "v4.5.5", "v4.6.0", "v5.0.0", "v5.1.0", "v5.2.0", "v5.3.0", "v5.3.0rc1", "v5.3.0-beta1" })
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
        await using var server = new QBitServer(version) { Inventory = inventory };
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
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("limits")]
    public async Task ExpiredMutationSession_RenewsOnceAndUsesNewCookie(string operation)
    {
        await using var server = new QBitServer("v5.3.0") { ExpireMutation = true };
        using var client = server.Client();
        var accepted = operation switch
        {
            "pause" => await client.PauseTorrentAsync(Hash),
            "resume" => await client.ResumeTorrentAsync(Hash),
            _ => await client.SetShareLimitsAsync(Hash, -1, -1, -1)
        };
        accepted.Should().BeTrue();
        server.Requests.Count(r => r.Path.EndsWith("/login")).Should().Be(1);
        server.Requests.Last().Cookie.Should().Contain("QBT_SID_8080=renewed");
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

    private sealed record Request(string Path, string Query, Dictionary<string, string> Form, string Cookie);

    private sealed class QBitServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly int _port;
        public ConcurrentQueue<Request> Requests { get; } = new();
        public string Version { get; set; }
        public int VersionStatus { get; set; } = 200;
        public int InventoryStatus { get; init; } = 200;
        public int MutationStatus { get; init; } = 200;
        public bool ExpireMutation { get; set; }
        public string? Inventory { get; init; }
        public string? FullInventory { get; init; }
        public string? Properties { get; init; }

        private string[] RequiredShareLimitParameters => Version.StartsWith("v5.3", StringComparison.Ordinal)
            ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit", "shareLimitAction", "shareLimitsMode"]
            : Version.StartsWith("v5.2", StringComparison.Ordinal)
                ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit", "shareLimitAction"]
                : Version.StartsWith("v4.6", StringComparison.Ordinal) || Version.StartsWith("v5.", StringComparison.Ordinal)
                    ? ["hashes", "ratioLimit", "seedingTimeLimit", "inactiveSeedingTimeLimit"]
                    : ["hashes", "ratioLimit", "seedingTimeLimit"];

        private string DefaultInventory()
        {
            var torrent = new Dictionary<string, object> { ["hash"] = Hash, ["category"] = "", ["tags"] = "", ["super_seeding"] = false };
            if (RequiredShareLimitParameters.Contains("inactiveSeedingTimeLimit")) torrent["inactive_seeding_time_limit"] = 45;
            if (RequiredShareLimitParameters.Contains("shareLimitAction")) torrent["share_limit_action"] = "RemoveWithContent";
            if (RequiredShareLimitParameters.Contains("shareLimitsMode")) torrent["share_limits_mode"] = "MatchAll";
            return JsonConvert.SerializeObject(new[] { torrent });
        }

        public QBitServer(string version)
        {
            Version = version;
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start(); _port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/"); _listener.Start();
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
                        if (path.EndsWith("/version")) { context.Response.StatusCode = VersionStatus; content = Version; }
                        else if (path.EndsWith("/info")) { context.Response.StatusCode = InventoryStatus; content = (context.Request.Url.Query.Length == 0 ? FullInventory : null) ?? Inventory ?? DefaultInventory(); }
                        else if (path.EndsWith("/properties")) { context.Response.StatusCode = 200; content = Properties ?? "{}"; }
                        else if (path.EndsWith("/login"))
                        {
                            context.Response.StatusCode = 204;
                            context.Response.Headers.Add("Set-Cookie", "QBT_SID_8080=renewed; Path=/");
                        }
                        else if (ExpireMutation) { context.Response.StatusCode = 403; ExpireMutation = false; }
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

        public QBittorrentClient Client() => new("127.0.0.1", _port, "user", "password");
        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(5));
            _listener.Close(); _stop.Dispose();
        }
    }
}
